namespace BorgStudio.Server.Domain.Archives;

/// <summary>
/// An archive of a repository as a BorgStudio app last listed it. The server cannot read an
/// encrypted repository, so this list is what the apps report: it is as fresh as the last report
/// (see <see cref="ArchiveListState"/>).
/// </summary>
public sealed class ReportedArchive
{
    /// <summary>borg's archive id: 64 hexadecimal characters.</summary>
    public const int BorgIdLength = 64;

    public const int NameMaxLength = 200;

    public const int TextMaxLength = 200;

    public const int CommentMaxLength = 1000;

    private ReportedArchive()
    {
    }

    public Guid Id { get; private set; }

    public Guid RepositoryId { get; private set; }

    /// <summary>borg's id of the archive; stays the same when it is renamed.</summary>
    public string BorgId { get; private set; } = string.Empty;

    public string Name { get; private set; } = string.Empty;

    public DateTimeOffset Start { get; private set; }

    /// <summary>The computer and user that created the archive, as borg recorded them.</summary>
    public string? Hostname { get; private set; }

    public string? Username { get; private set; }

    public string? Comment { get; private set; }

    /// <summary>How long creating it took; <c>null</c> until an app reported its details.</summary>
    public double? DurationSeconds { get; private set; }

    /// <summary>Size of the files in it, compressed, and how many; <c>null</c> until an app reported its details.</summary>
    public long? OriginalBytes { get; private set; }

    public long? CompressedBytes { get; private set; }

    public long? Files { get; private set; }

    public static ReportedArchive Create(Guid repositoryId, ArchiveFacts facts)
    {
        var archive = new ReportedArchive
        {
            Id = Guid.NewGuid(),
            RepositoryId = repositoryId,
            BorgId = facts.BorgId,
        };
        archive.Update(facts);
        return archive;
    }

    /// <summary>
    /// Takes what an app listed now: name and comment as they are (an archive can be renamed), the
    /// details only where the app knew them (apps load them for the newest archives only).
    /// </summary>
    public void Update(ArchiveFacts facts)
    {
        Name = facts.Name;
        Start = facts.Start;
        Hostname = facts.Hostname ?? Hostname;
        Username = facts.Username ?? Username;
        Comment = facts.Comment;
        DurationSeconds = facts.DurationSeconds ?? DurationSeconds;
        OriginalBytes = facts.OriginalBytes ?? OriginalBytes;
        CompressedBytes = facts.CompressedBytes ?? CompressedBytes;
        Files = facts.Files ?? Files;
    }

    /// <summary>Whether <paramref name="borgId"/> looks like borg's archive id.</summary>
    public static bool IsBorgId(string? borgId) =>
        borgId is { Length: BorgIdLength } && borgId.All(char.IsAsciiHexDigit);
}

/// <summary>What an app says about one archive; <c>null</c> where it did not know.</summary>
public sealed record ArchiveFacts(string BorgId, string Name, DateTimeOffset Start)
{
    public string? Hostname { get; init; }

    public string? Username { get; init; }

    public string? Comment { get; init; }

    public double? DurationSeconds { get; init; }

    public long? OriginalBytes { get; init; }

    public long? CompressedBytes { get; init; }

    public long? Files { get; init; }
}

/// <summary>When and by whom a repository's archive list was last reported – or that the server read it itself.</summary>
public sealed class ArchiveListState
{
    private ArchiveListState()
    {
    }

    public Guid RepositoryId { get; private set; }

    public DateTimeOffset ReportedAt { get; private set; }

    /// <summary>Whose app reported the list; empty when the server read it itself.</summary>
    public string UserId { get; private set; } = string.Empty;

    /// <summary>The paired app that reported, if it was one.</summary>
    public string? By { get; private set; }

    /// <summary>The server read the list itself with the stored passphrase (see <see cref="RepositoryKey"/>).</summary>
    public bool ReadByServer { get; private set; }

    public static ArchiveListState Create(Guid repositoryId, DateTimeOffset reportedAt, string userId, string? by) => new()
    {
        RepositoryId = repositoryId,
        ReportedAt = reportedAt,
        UserId = userId,
        By = by,
    };

    public static ArchiveListState CreateReadByServer(Guid repositoryId, DateTimeOffset readAt) => new()
    {
        RepositoryId = repositoryId,
        ReportedAt = readAt,
        ReadByServer = true,
    };

    public void Reported(DateTimeOffset reportedAt, string userId, string? by)
    {
        ReportedAt = reportedAt;
        UserId = userId;
        By = by;
        ReadByServer = false;
    }

    public void ReadByTheServer(DateTimeOffset readAt)
    {
        ReportedAt = readAt;
        UserId = string.Empty;
        By = null;
        ReadByServer = true;
    }
}
