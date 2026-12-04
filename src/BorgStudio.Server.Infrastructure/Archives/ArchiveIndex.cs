using System.Globalization;
using System.Runtime.CompilerServices;

using BorgStudio.Server.Application.Abstractions.Archives;

using Microsoft.Data.Sqlite;

namespace BorgStudio.Server.Infrastructure.Archives;

/// <summary>
/// The contents of a repository's archives in an SQLite file of its own (data/archive-index/&lt;id&gt;.db).
/// Successive archives mostly hold the same files, so an item is stored once per version (path,
/// type, size, modification time) with the range of archives that hold it: archives get a number
/// (<c>seq</c>) in the order they are indexed, and a version found again in the archive indexed right
/// after the newest one only gets its range extended. Folders that borg did not store themselves
/// (parents of what was backed up) are added as folders without a time, so browsing reaches everything.
/// </summary>
internal sealed class ArchiveIndex(ServerPaths paths) : IArchiveIndex
{
    private const string Schema = """
        PRAGMA journal_mode = WAL;
        CREATE TABLE IF NOT EXISTS archives (
            seq INTEGER PRIMARY KEY AUTOINCREMENT,
            borg_id TEXT NOT NULL UNIQUE,
            start INTEGER NOT NULL,
            entries INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS paths (
            id INTEGER PRIMARY KEY,
            parent INTEGER NOT NULL,
            name TEXT NOT NULL,
            path TEXT NOT NULL UNIQUE);
        CREATE INDEX IF NOT EXISTS paths_parent ON paths (parent);
        CREATE TABLE IF NOT EXISTS versions (
            id INTEGER PRIMARY KEY,
            path INTEGER NOT NULL,
            type TEXT NOT NULL,
            size INTEGER NOT NULL,
            mtime INTEGER,
            link TEXT,
            first INTEGER NOT NULL,
            last INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS versions_path ON versions (path, last);
        INSERT OR IGNORE INTO paths (id, parent, name, path) VALUES (0, -1, '', '');
        """;

    private string Folder => Path.Combine(paths.DataDirectory, "archive-index");

    private string FileOf(Guid repositoryId) => Path.Combine(Folder, $"{repositoryId:N}.db");

    public async Task<IReadOnlySet<string>> IndexedAsync(Guid repositoryId, CancellationToken cancellationToken)
    {
        if (!File.Exists(FileOf(repositoryId)))
        {
            return new HashSet<string>();
        }

        await using var connection = await OpenAsync(repositoryId, cancellationToken);
        var indexed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT borg_id FROM archives";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            indexed.Add(reader.GetString(0));
        }

        return indexed;
    }

    public async Task AddAsync(
        Guid repositoryId,
        string borgId,
        DateTimeOffset start,
        IAsyncEnumerable<ArchiveEntry> entries,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Folder);
        await using var connection = await OpenAsync(repositoryId, cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        // The archive indexed last, if it is also the newest: then versions it holds may only get longer ranges.
        long? previous = null;
        await using (var last = Command(connection, transaction,
            "SELECT seq, start, (SELECT MAX(start) FROM archives) FROM archives ORDER BY seq DESC LIMIT 1"))
        await using (var reader = await last.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken) && reader.GetInt64(1) == reader.GetInt64(2) && start.ToUnixTimeMilliseconds() >= reader.GetInt64(2))
            {
                previous = reader.GetInt64(0);
            }
        }

        long seq;
        await using (var insert = Command(connection, transaction,
            "INSERT INTO archives (borg_id, start, entries) VALUES ($borg, $start, 0) RETURNING seq"))
        {
            insert.Parameters.AddWithValue("$borg", borgId.ToLowerInvariant());
            insert.Parameters.AddWithValue("$start", start.ToUnixTimeMilliseconds());
            seq = (long)(await insert.ExecuteScalarAsync(cancellationToken))!;
        }

        var writer = new VersionWriter(connection, transaction, seq, previous);
        var folders = new Dictionary<string, long>(StringComparer.Ordinal) { [string.Empty] = 0 };
        var storedFolders = new HashSet<string>(StringComparer.Ordinal);
        long count = 0;
        await foreach (var entry in entries.WithCancellation(cancellationToken))
        {
            var path = entry.Path.Trim('/');
            if (path.Length == 0)
            {
                continue;
            }

            var id = await writer.PathAsync(path, folders, cancellationToken);
            if (entry.IsFolder)
            {
                folders[path] = id;
                storedFolders.Add(path);
            }

            await writer.VersionAsync(id, entry.Type, entry.Size, entry.ModifiedAt == DateTimeOffset.MinValue ? null : entry.ModifiedAt.ToUnixTimeSeconds(),
                entry.LinkTarget, cancellationToken);
            if (++count % 1000 == 0)
            {
                progress?.Report(count);
            }
        }

        // Parents of what was backed up: folders without a version of their own in this archive.
        foreach (var (folder, id) in folders)
        {
            if (folder.Length > 0 && !storedFolders.Contains(folder))
            {
                await writer.VersionAsync(id, 'd', 0, null, null, cancellationToken);
            }
        }

        await using (var update = Command(connection, transaction, "UPDATE archives SET entries = $count WHERE seq = $seq"))
        {
            update.Parameters.AddWithValue("$count", count);
            update.Parameters.AddWithValue("$seq", seq);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        progress?.Report(count);
    }

    public async Task KeepOnlyAsync(Guid repositoryId, IReadOnlyCollection<string> keep, CancellationToken cancellationToken)
    {
        if (!File.Exists(FileOf(repositoryId)))
        {
            return;
        }

        var gone = (await IndexedAsync(repositoryId, cancellationToken)).Except(keep, StringComparer.OrdinalIgnoreCase).ToList();
        if (gone.Count == 0)
        {
            return;
        }

        await using var connection = await OpenAsync(repositoryId, cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        foreach (var borgId in gone)
        {
            await using var delete = Command(connection, transaction, "DELETE FROM archives WHERE borg_id = $borg");
            delete.Parameters.AddWithValue("$borg", borgId.ToLowerInvariant());
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        // What no remaining archive holds goes; then the paths no version uses.
        await using (var versions = Command(connection, transaction,
            "DELETE FROM versions WHERE NOT EXISTS (SELECT 1 FROM archives a WHERE a.seq BETWEEN versions.first AND versions.last)"))
        {
            await versions.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var orphans = Command(connection, transaction,
            "DELETE FROM paths WHERE id <> 0 AND NOT EXISTS (SELECT 1 FROM versions v WHERE v.path = paths.id)"))
        {
            await orphans.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<FolderEntry>?> ListAsync(Guid repositoryId, string borgId, string folder, CancellationToken cancellationToken)
    {
        if (!File.Exists(FileOf(repositoryId)))
        {
            return null;
        }

        await using var connection = await OpenAsync(repositoryId, cancellationToken);
        var seq = await SeqAsync(connection, borgId, cancellationToken);
        if (seq is null)
        {
            return null;
        }

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT p.name, p.path, v.type, v.size, v.mtime, v.link
            FROM paths p JOIN versions v ON v.path = p.id
            WHERE p.parent = (SELECT id FROM paths WHERE path = $folder) AND v.first <= $seq AND v.last >= $seq
            """;
        command.Parameters.AddWithValue("$folder", folder.Trim('/'));
        command.Parameters.AddWithValue("$seq", seq.Value);
        var entries = new List<FolderEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            entries.Add(new FolderEntry(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2)[0],
                reader.GetInt64(3),
                reader.IsDBNull(4) ? null : DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(4)),
                reader.IsDBNull(5) ? null : reader.GetString(5)));
        }

        // Folders first, then by name as people sort.
        return [.. entries.OrderByDescending(e => e.IsFolder).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    public async IAsyncEnumerable<FolderEntry> EntriesAsync(
        Guid repositoryId, string borgId, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!File.Exists(FileOf(repositoryId)))
        {
            yield break;
        }

        await using var connection = await OpenAsync(repositoryId, cancellationToken);
        if (await SeqAsync(connection, borgId, cancellationToken) is not { } seq)
        {
            yield break;
        }

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT p.name, p.path, v.type, v.size, v.mtime, v.link
            FROM paths p JOIN versions v ON v.path = p.id
            WHERE p.id <> 0 AND v.first <= $seq AND v.last >= $seq
            ORDER BY p.path
            """;
        command.Parameters.AddWithValue("$seq", seq);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            yield return new FolderEntry(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2)[0],
                reader.GetInt64(3),
                reader.IsDBNull(4) ? null : DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(4)),
                reader.IsDBNull(5) ? null : reader.GetString(5));
        }
    }

    public async Task<IReadOnlyList<ArchiveSearchHit>> SearchAsync(
        Guid repositoryId, string term, string? borgId, int limit, CancellationToken cancellationToken)
    {
        term = term.Trim();
        if (term.Length == 0 || !File.Exists(FileOf(repositoryId)))
        {
            return [];
        }

        await using var connection = await OpenAsync(repositoryId, cancellationToken);
        var archives = new List<(long Seq, string BorgId)>();
        await using (var all = connection.CreateCommand())
        {
            all.CommandText = "SELECT seq, borg_id FROM archives ORDER BY start DESC";
            await using var reader = await all.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                archives.Add((reader.GetInt64(0), reader.GetString(1)));
            }
        }

        long? only = borgId is null ? null : archives.FirstOrDefault(a => string.Equals(a.BorgId, borgId, StringComparison.OrdinalIgnoreCase)).Seq;
        if (borgId is not null && only is null or 0)
        {
            return [];
        }

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT p.path, v.type, v.size, v.mtime, v.first, v.last
            FROM paths p JOIN versions v ON v.path = p.id
            WHERE p.id <> 0 AND p.name LIKE $term ESCAPE '\' AND ($seq IS NULL OR (v.first <= $seq AND v.last >= $seq))
            ORDER BY p.path, v.last DESC
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$term", "%" + term.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%");
        command.Parameters.AddWithValue("$seq", (object?)only ?? DBNull.Value);
        command.Parameters.AddWithValue("$limit", limit);
        var hits = new List<ArchiveSearchHit>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var (first, last) = (reader.GetInt64(4), reader.GetInt64(5));
                var holding = archives.Where(a => a.Seq >= first && a.Seq <= last).Select(a => a.BorgId).ToList();
                if (holding.Count > 0)
                {
                    hits.Add(new ArchiveSearchHit(
                        reader.GetString(0),
                        reader.GetString(1)[0],
                        reader.GetInt64(2),
                        reader.IsDBNull(3) ? null : DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(3)),
                        holding));
                }
            }
        }

        return hits;
    }

    public IReadOnlyList<Guid> Repositories() => Directory.Exists(Folder)
        ? [.. Directory.EnumerateFiles(Folder, "*.db")
            .Select(f => Guid.TryParseExact(Path.GetFileNameWithoutExtension(f), "N", out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)]
        : [];

    public void Delete(Guid repositoryId)
    {
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { FileOf(repositoryId), FileOf(repositoryId) + "-wal", FileOf(repositoryId) + "-shm" })
        {
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
    }

    private async Task<SqliteConnection> OpenAsync(Guid repositoryId, CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = FileOf(repositoryId) }.ToString());
        await connection.OpenAsync(cancellationToken);
        await using var schema = connection.CreateCommand();
        schema.CommandText = Schema;
        await schema.ExecuteNonQueryAsync(cancellationToken);
        return connection;
    }

    private static async Task<long?> SeqAsync(SqliteConnection connection, string borgId, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT seq FROM archives WHERE borg_id = $borg";
        command.Parameters.AddWithValue("$borg", borgId.ToLowerInvariant());
        return await command.ExecuteScalarAsync(cancellationToken) is long seq ? seq : null;
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction transaction, string text)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = text;
        return command;
    }

    /// <summary>Writes the paths and versions of one archive with prepared commands.</summary>
    private sealed class VersionWriter(SqliteConnection connection, SqliteTransaction transaction, long seq, long? previous)
    {
        private readonly SqliteCommand findPath = Prepare(connection, transaction, "SELECT id FROM paths WHERE path = $path", "$path");

        private readonly SqliteCommand addPath = Prepare(connection, transaction,
            "INSERT INTO paths (parent, name, path) VALUES ($parent, $name, $path) RETURNING id", "$parent", "$name", "$path");

        private readonly SqliteCommand findVersion = Prepare(connection, transaction, """
            SELECT id FROM versions
            WHERE path = $path AND last = $previous AND type = $type AND size = $size AND mtime IS $mtime AND link IS $link
            LIMIT 1
            """, "$path", "$previous", "$type", "$size", "$mtime", "$link");

        private readonly SqliteCommand extend = Prepare(connection, transaction, "UPDATE versions SET last = $seq WHERE id = $id", "$seq", "$id");

        private readonly SqliteCommand addVersion = Prepare(connection, transaction, """
            INSERT INTO versions (path, type, size, mtime, link, first, last) VALUES ($path, $type, $size, $mtime, $link, $seq, $seq)
            """, "$path", "$type", "$size", "$mtime", "$link", "$seq");

        /// <summary>The path's id, created with its parents when new; folders found on the way are remembered.</summary>
        public async Task<long> PathAsync(string path, Dictionary<string, long> folders, CancellationToken cancellationToken)
        {
            if (folders.TryGetValue(path, out var known))
            {
                return known;
            }

            var slash = path.LastIndexOf('/');
            var parentPath = slash < 0 ? string.Empty : path[..slash];
            var parent = await PathAsync(parentPath, folders, cancellationToken);
            folders[parentPath] = parent;

            findPath.Parameters["$path"].Value = path;
            if (await findPath.ExecuteScalarAsync(cancellationToken) is long id)
            {
                return id;
            }

            addPath.Parameters["$parent"].Value = parent;
            addPath.Parameters["$name"].Value = slash < 0 ? path : path[(slash + 1)..];
            addPath.Parameters["$path"].Value = path;
            return (long)(await addPath.ExecuteScalarAsync(cancellationToken))!;
        }

        public async Task VersionAsync(long path, char type, long size, long? mtime, string? link, CancellationToken cancellationToken)
        {
            var typeText = type.ToString(CultureInfo.InvariantCulture);
            if (previous is { } before)
            {
                findVersion.Parameters["$path"].Value = path;
                findVersion.Parameters["$previous"].Value = before;
                findVersion.Parameters["$type"].Value = typeText;
                findVersion.Parameters["$size"].Value = size;
                findVersion.Parameters["$mtime"].Value = (object?)mtime ?? DBNull.Value;
                findVersion.Parameters["$link"].Value = (object?)link ?? DBNull.Value;
                if (await findVersion.ExecuteScalarAsync(cancellationToken) is long id)
                {
                    extend.Parameters["$seq"].Value = seq;
                    extend.Parameters["$id"].Value = id;
                    await extend.ExecuteNonQueryAsync(cancellationToken);
                    return;
                }
            }

            addVersion.Parameters["$path"].Value = path;
            addVersion.Parameters["$type"].Value = typeText;
            addVersion.Parameters["$size"].Value = size;
            addVersion.Parameters["$mtime"].Value = (object?)mtime ?? DBNull.Value;
            addVersion.Parameters["$link"].Value = (object?)link ?? DBNull.Value;
            addVersion.Parameters["$seq"].Value = seq;
            await addVersion.ExecuteNonQueryAsync(cancellationToken);
        }

        private static SqliteCommand Prepare(SqliteConnection connection, SqliteTransaction transaction, string text, params string[] parameters)
        {
            var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = text;
            foreach (var parameter in parameters)
            {
                command.Parameters.Add(new SqliteParameter(parameter, null));
            }

            command.Prepare();
            return command;
        }
    }
}
