using System.ComponentModel.DataAnnotations;

using BorgStudio.Server.Application.Abstractions.Access;
using BorgStudio.Server.Application.Abstractions.Accounts;
using BorgStudio.Server.Application.Abstractions.Archives;
using BorgStudio.Server.Application.Abstractions.Messaging;
using BorgStudio.Server.Application.Abstractions.Statistics;
using BorgStudio.Server.Application.Abstractions.Storage;
using BorgStudio.Server.Application.Access;
using BorgStudio.Server.Application.Storage;
using BorgStudio.Server.Domain.Archives;
using BorgStudio.Server.Domain.Storage;

using Microsoft.Extensions.Logging;

namespace BorgStudio.Server.Application.Archives;

/// <summary>
/// The server reading a repository itself, with the passphrase its owner or an administrator stored:
/// the archive list and, for the newest archives, their details. It waits for no one: when a client
/// uses the repository, it does not read now (the next finished connection brings it back).
/// </summary>
internal sealed class ServerReader(
    StorageContext storage,
    IArchiveListStore archives,
    IBorgReader borg,
    IRepositoryGate gate,
    IAccessStore access,
    IProcessInfo processes)
{
    /// <summary>How many of the newest archives get their details (duration, sizes) when they have none yet.</summary>
    public const int DetailsPerRead = 10;

    /// <summary>How long to wait for a client that is registering its connection right now.</summary>
    public static readonly TimeSpan GateWait = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Reads the repository and, if that worked, replaces its archive list (not yet saved). <c>null</c> when a
    /// client uses the repository right now.
    /// </summary>
    public async Task<BorgReadResult?> ReadAsync(BackupRepository repository, BorgSecrets secrets, CancellationToken cancellationToken)
    {
        await using var entered = await gate.EnterAsync(repository.Id, GateWait, cancellationToken);
        if (entered is null)
        {
            return null;
        }

        await OpenBorgSessionCommandHandler.RemoveDeadSessionsAsync(access, processes, repository.Id, cancellationToken);
        await access.SaveChangesAsync(cancellationToken);
        if ((await access.GetSessionsAsync(repository.Id, cancellationToken)).Count > 0)
        {
            return null;
        }

        var target = await TargetAsync(repository, cancellationToken);
        var listed = await borg.ListAsync(target, secrets, cancellationToken);
        if (!listed.Succeeded)
        {
            return listed;
        }

        var rows = await ArchiveLists.ApplyAsync(archives, repository.Id, listed.Archives!, cancellationToken);

        // The newest archives without details: borg info works through each of them, so only a few at a time.
        var newest = rows.OrderByDescending(a => a.Start).Take(DetailsPerRead).ToList();
        var missing = newest.FindLastIndex(a => a.OriginalBytes is null);
        if (missing >= 0)
        {
            var details = await borg.DetailsAsync(target, secrets, missing + 1, cancellationToken);
            if (details.Succeeded)
            {
                var byId = rows.ToDictionary(a => a.BorgId, StringComparer.OrdinalIgnoreCase);
                foreach (var facts in details.Archives!)
                {
                    if (byId.TryGetValue(facts.BorgId, out var row))
                    {
                        row.Update(facts with { Name = row.Name, Comment = row.Comment });
                    }
                }
            }
        }

        return listed;
    }

    public string Describe(BorgReadResult failed) => failed.Problem switch
    {
        BorgReadProblem.WrongPassphrase => storage.Texts.ServerReadWrongPassphrase,
        BorgReadProblem.KeyMissing => storage.Texts.ServerReadKeyMissing,
        BorgReadProblem.NotARepository => storage.Texts.ServerReadNotARepository,
        BorgReadProblem.Locked => storage.Texts.ServerReadBusy,
        _ => string.Format(storage.Texts.ServerReadFailed, failed.Message),
    };

    public bool IsAvailable => borg.IsAvailable;

    private async Task<BorgTarget> TargetAsync(BackupRepository repository, CancellationToken cancellationToken)
    {
        var datastore = await storage.Store.FindDatastoreAsync(repository.DatastoreId, cancellationToken)
            ?? throw new InvalidOperationException("The repository's datastore does not exist.");
        return datastore.IsExternal
            ? new BorgTarget(repository.Id, repository.RelativePath, RemoteTarget.Of(datastore))
            : new BorgTarget(repository.Id, StorageContext.LocationOf(datastore, repository.RelativePath));
    }
}

internal static class ArchiveLists
{
    /// <summary>
    /// Makes the stored list what was listed now: renamed archives keep their row (by borg's id), the
    /// others are added or removed; details listed now replace the stored ones. Returns the rows (not saved).
    /// </summary>
    public static async Task<IReadOnlyList<ReportedArchive>> ApplyAsync(
        IArchiveListStore archives, Guid repositoryId, IEnumerable<ArchiveFacts> listed, CancellationToken cancellationToken)
    {
        var known = (await archives.GetArchivesAsync(repositoryId, cancellationToken))
            .ToDictionary(a => a.BorgId, StringComparer.OrdinalIgnoreCase);
        var rows = new List<ReportedArchive>();
        foreach (var facts in listed)
        {
            if (known.Remove(facts.BorgId, out var archive))
            {
                archive.Update(facts);
            }
            else
            {
                archive = ReportedArchive.Create(repositoryId, facts);
                archives.Add(archive);
            }

            rows.Add(archive);
        }

        // What is no longer listed was deleted (by a prune, by hand, or by another computer).
        foreach (var gone in known.Values)
        {
            archives.Remove(gone);
        }

        return rows;
    }
}

/// <summary>
/// The owner or an administrator lets the server read the repository: the passphrase (and, for a
/// keyfile repository, the exported key) is checked by reading the archives, then stored encrypted.
/// </summary>
public sealed record StoreRepositoryKeyCommand(
    [property: Required] string ActingUserId,
    Guid RepositoryId,
    string? Passphrase,
    string? KeyFile) : ICommand<AccountResult>;

internal sealed class StoreRepositoryKeyCommandHandler(
    StorageContext storage,
    IArchiveListStore archives,
    IRepositoryKeyProtector protector,
    ServerReader reader,
    ArchiveIndexing indexing,
    ILogger<StoreRepositoryKeyCommandHandler> logger) : ICommandHandler<StoreRepositoryKeyCommand, AccountResult>
{
    public async Task<AccountResult> HandleAsync(StoreRepositoryKeyCommand command, CancellationToken cancellationToken)
    {
        var acting = await storage.RequireActingAsync(command.ActingUserId, cancellationToken);
        var repository = await storage.Store.FindRepositoryAsync(command.RepositoryId, cancellationToken);
        if (repository is null || repository.IsDeleted || !StorageContext.CanManage(acting, repository))
        {
            return AccountResult.Failed(storage.Texts.NoAccessToRepository);
        }

        if (!reader.IsAvailable)
        {
            return AccountResult.Failed(storage.Texts.ServerReadNotAvailable);
        }

        var keyFile = string.IsNullOrWhiteSpace(command.KeyFile) ? null : command.KeyFile.Trim() + "\n";
        if (keyFile is not null && !keyFile.StartsWith("BORG_KEY ", StringComparison.Ordinal))
        {
            return AccountResult.Failed(storage.Texts.ServerReadKeyFileInvalid);
        }

        var secrets = new BorgSecrets(command.Passphrase ?? string.Empty, keyFile);
        var read = await reader.ReadAsync(repository, secrets, cancellationToken);
        if (read is null)
        {
            return AccountResult.Failed(storage.Texts.ServerReadBusy);
        }

        if (!read.Succeeded)
        {
            return AccountResult.Failed(reader.Describe(read));
        }

        var protectedPassphrase = protector.Protect(secrets.Passphrase);
        var protectedKeyFile = keyFile is null ? null : protector.Protect(keyFile);
        if (await archives.GetKeyAsync(repository.Id, cancellationToken) is { } key)
        {
            key.Replace(protectedPassphrase, protectedKeyFile, storage.Now, acting.Id);
        }
        else
        {
            key = RepositoryKey.Create(repository.Id, protectedPassphrase, protectedKeyFile, storage.Now, acting.Id);
            archives.Add(key);
        }

        key.Read(storage.Now, null);
        await MarkReadAsync(archives, repository.Id, storage.Now, cancellationToken);
        await archives.SaveChangesAsync(cancellationToken);
        logger.LogInformation("{User} let the server read repository {Name}.", acting.UserName, repository.Name);
        indexing.Wake();
        return AccountResult.Success;
    }

    internal static async Task MarkReadAsync(IArchiveListStore archives, Guid repositoryId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (await archives.GetStateAsync(repositoryId, cancellationToken) is { } state)
        {
            state.ReadByTheServer(now);
        }
        else
        {
            archives.Add(ArchiveListState.CreateReadByServer(repositoryId, now));
        }
    }
}

/// <summary>The owner or an administrator takes the server's access back: the stored passphrase and key are deleted.</summary>
public sealed record RemoveRepositoryKeyCommand([property: Required] string ActingUserId, Guid RepositoryId) : ICommand<AccountResult>;

internal sealed class RemoveRepositoryKeyCommandHandler(
    StorageContext storage,
    IArchiveListStore archives,
    IArchiveIndex index,
    Abstractions.Shares.IMountStore mounts,
    Shares.Mounting mounting,
    ILogger<RemoveRepositoryKeyCommandHandler> logger) : ICommandHandler<RemoveRepositoryKeyCommand, AccountResult>
{
    public async Task<AccountResult> HandleAsync(RemoveRepositoryKeyCommand command, CancellationToken cancellationToken)
    {
        var acting = await storage.RequireActingAsync(command.ActingUserId, cancellationToken);
        var repository = await storage.Store.FindRepositoryAsync(command.RepositoryId, cancellationToken);
        if (repository is null || repository.IsDeleted || !StorageContext.CanManage(acting, repository))
        {
            return AccountResult.Failed(storage.Texts.NoAccessToRepository);
        }

        if (await archives.GetKeyAsync(repository.Id, cancellationToken) is { } key)
        {
            archives.Remove(key);
            await archives.SaveChangesAsync(cancellationToken);

            // What the archives contain is the server's knowledge only while it may read them.
            index.Delete(repository.Id);
            foreach (var mount in await mounts.GetMountsAsync(repository.Id, cancellationToken))
            {
                await mounting.UnmountAsync(mount, cancellationToken);
            }

            await mounts.SaveChangesAsync(cancellationToken);
            logger.LogInformation("{User} took the server's access to repository {Name} back.", acting.UserName, repository.Name);
        }

        return AccountResult.Success;
    }
}

public enum ServerReadOutcome
{
    Read,

    /// <summary>A client uses the repository right now; it is read after the connection ends.</summary>
    Busy,

    /// <summary>The server has no passphrase for the repository.</summary>
    NoKey,

    Failed,
}

/// <param name="Message">Why it failed, for the user.</param>
public sealed record ServerReadResult(ServerReadOutcome Outcome, string? Message = null);

/// <summary>
/// Reads a repository's archives with the stored passphrase – for a user who can see the repository
/// ("Refresh" on its page), or for the server itself (<see cref="ActingUserId"/> <c>null</c>) after a
/// borg connection ended.
/// </summary>
public sealed record ReadRepositoryArchivesCommand(string? ActingUserId, Guid RepositoryId) : ICommand<ServerReadResult>;

internal sealed class ReadRepositoryArchivesCommandHandler(
    StorageContext storage,
    IArchiveListStore archives,
    IRepositoryKeyProtector protector,
    ServerReader reader,
    ArchiveIndexing indexing,
    ILogger<ReadRepositoryArchivesCommandHandler> logger) : ICommandHandler<ReadRepositoryArchivesCommand, ServerReadResult>
{
    public async Task<ServerReadResult> HandleAsync(ReadRepositoryArchivesCommand command, CancellationToken cancellationToken)
    {
        var repository = await storage.Store.FindRepositoryAsync(command.RepositoryId, cancellationToken);
        if (repository is null || repository.IsDeleted || repository.IsMoving)
        {
            return new ServerReadResult(ServerReadOutcome.Failed, storage.Texts.NoAccessToRepository);
        }

        if (command.ActingUserId is { } actingUserId
            && !StorageContext.CanSee(await storage.RequireActingAsync(actingUserId, cancellationToken), repository))
        {
            return new ServerReadResult(ServerReadOutcome.Failed, storage.Texts.NoAccessToRepository);
        }

        var key = await archives.GetKeyAsync(repository.Id, cancellationToken);
        if (key is null)
        {
            return new ServerReadResult(ServerReadOutcome.NoKey);
        }

        if (!reader.IsAvailable)
        {
            return new ServerReadResult(ServerReadOutcome.Failed, storage.Texts.ServerReadNotAvailable);
        }

        var passphrase = protector.Unprotect(key.ProtectedPassphrase);
        var keyFile = key.ProtectedKeyFile is { } protectedKeyFile ? protector.Unprotect(protectedKeyFile) : null;
        if (passphrase is null || (key.ProtectedKeyFile is not null && keyFile is null))
        {
            key.Read(storage.Now, storage.Texts.ServerReadKeyUnreadable);
            await archives.SaveChangesAsync(cancellationToken);
            return new ServerReadResult(ServerReadOutcome.Failed, storage.Texts.ServerReadKeyUnreadable);
        }

        var read = await reader.ReadAsync(repository, new BorgSecrets(passphrase, keyFile), cancellationToken);
        if (read is null)
        {
            return new ServerReadResult(ServerReadOutcome.Busy, storage.Texts.ServerReadBusy);
        }

        if (read.Problem == BorgReadProblem.Locked)
        {
            // Someone else's borg (e.g. a client outside the SSH service): not a fault, try again later.
            return new ServerReadResult(ServerReadOutcome.Busy, storage.Texts.ServerReadBusy);
        }

        if (!read.Succeeded)
        {
            var message = reader.Describe(read);
            key.Read(storage.Now, message);
            await archives.SaveChangesAsync(cancellationToken);
            logger.LogWarning("Reading repository {Name} failed: {Problem} {Message}", repository.Name, read.Problem, read.Message);
            return new ServerReadResult(ServerReadOutcome.Failed, message);
        }

        key.Read(storage.Now, null);
        await StoreRepositoryKeyCommandHandler.MarkReadAsync(archives, repository.Id, storage.Now, cancellationToken);
        await archives.SaveChangesAsync(cancellationToken);
        indexing.Wake();
        return new ServerReadResult(ServerReadOutcome.Read);
    }
}

/// <summary>Whether and since when the server reads a repository itself, for its page.</summary>
/// <param name="Available">borg runs on this server (Linux).</param>
/// <param name="CanManage">The user may store or delete the passphrase (owner, administrators).</param>
/// <param name="StoredBy">Who stored the passphrase.</param>
/// <param name="LastError">Why the last reading failed; <c>null</c> if it worked.</param>
public sealed record ServerReading(
    bool Available,
    bool CanManage,
    bool Enabled,
    DateTimeOffset? StoredAt,
    string? StoredBy,
    DateTimeOffset? LastReadAt,
    string? LastError);

public sealed record GetServerReadingQuery([property: Required] string ActingUserId, Guid RepositoryId) : IQuery<ServerReading?>;

internal sealed class GetServerReadingQueryHandler(StorageContext storage, IArchiveListStore archives, IBorgReader borg)
    : IQueryHandler<GetServerReadingQuery, ServerReading?>
{
    public async Task<ServerReading?> HandleAsync(GetServerReadingQuery query, CancellationToken cancellationToken)
    {
        var acting = await storage.RequireActingAsync(query.ActingUserId, cancellationToken);
        var repository = await storage.Store.FindRepositoryAsync(query.RepositoryId, cancellationToken);
        if (repository is null || repository.IsDeleted || !StorageContext.CanSee(acting, repository))
        {
            return null;
        }

        var key = await archives.GetKeyAsync(repository.Id, cancellationToken);
        var users = await storage.UsersByIdAsync(cancellationToken);
        return new ServerReading(
            borg.IsAvailable,
            StorageContext.CanManage(acting, repository),
            key is not null,
            key?.StoredAt,
            key is not null && users.TryGetValue(key.StoredByUserId, out var user) ? user.UserName : null,
            key?.LastReadAt,
            key?.LastError);
    }
}

/// <summary>
/// The repositories the server should read again: it has their passphrase, and a borg connection
/// ended since it last read them (or it never did).
/// </summary>
public sealed record GetRepositoriesToReadQuery : IQuery<IReadOnlyList<Guid>>;

internal sealed class GetRepositoriesToReadQueryHandler(IArchiveListStore archives, IStatisticsStore statistics)
    : IQueryHandler<GetRepositoriesToReadQuery, IReadOnlyList<Guid>>
{
    public async Task<IReadOnlyList<Guid>> HandleAsync(GetRepositoriesToReadQuery query, CancellationToken cancellationToken)
    {
        var due = new List<Guid>();
        foreach (var key in await archives.GetKeysAsync(cancellationToken))
        {
            if (key.LastReadAt is not { } lastRead)
            {
                due.Add(key.RepositoryId);
                continue;
            }

            // A connection that ended after the last reading may have changed the archives.
            var connections = await statistics.GetConnectionsAsync(key.RepositoryId, lastRead.AddDays(-1), cancellationToken);
            if (connections.Any(c => c.EndedAt > lastRead))
            {
                due.Add(key.RepositoryId);
            }
        }

        return due;
    }
}
