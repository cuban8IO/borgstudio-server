namespace BorgStudio.Server.Domain.Shares;

/// <summary>
/// A repository (or one archive of it) mounted read only on the server, optionally shared over SMB.
/// It is unmounted when nobody used it for a while (see <see cref="ExpiresAt"/>).
/// </summary>
public sealed class ArchiveMount
{
    public const int ShareNameMaxLength = 63;

    public const int NfsClientsMaxLength = 1000;

    private ArchiveMount()
    {
    }

    public Guid Id { get; private set; }

    public Guid RepositoryId { get; private set; }

    /// <summary>The archive (borg id) when only one is mounted; <c>null</c> for the whole repository.</summary>
    public string? BorgId { get; private set; }

    public string? ArchiveName { get; private set; }

    /// <summary>The SMB share's name (\\server\name); <c>null</c> when it is not shared.</summary>
    public string? ShareName { get; private set; }

    /// <summary>Who may mount it over NFS (addresses, networks, host names; space-separated); <c>null</c> when not exported.</summary>
    public string? NfsClients { get; private set; }

    public string MountedByUserId { get; private set; } = string.Empty;

    public DateTimeOffset MountedAt { get; private set; }

    public DateTimeOffset ExpiresAt { get; private set; }

    public static ArchiveMount Create(
        Guid repositoryId, string? borgId, string? archiveName, string? shareName, string userId, DateTimeOffset now, TimeSpan idle, string? nfsClients = null) => new()
    {
        Id = Guid.NewGuid(),
        RepositoryId = repositoryId,
        BorgId = borgId,
        ArchiveName = archiveName,
        ShareName = shareName,
        NfsClients = nfsClients,
        MountedByUserId = userId,
        MountedAt = now,
        ExpiresAt = now + idle,
    };

    /// <summary>Someone uses it (or asked for more time): it stays mounted <paramref name="idle"/> longer from now.</summary>
    public void KeepUntil(DateTimeOffset until)
    {
        if (until > ExpiresAt)
        {
            ExpiresAt = until;
        }
    }
}

/// <summary>A user who set an SMB password: the share helper keeps the account, BorgStudio only remembers that there is one.</summary>
public sealed class SmbAccount
{
    private SmbAccount()
    {
    }

    public string UserId { get; private set; } = string.Empty;

    public DateTimeOffset SetAt { get; private set; }

    public static SmbAccount Create(string userId, DateTimeOffset now) => new() { UserId = userId, SetAt = now };

    public void Changed(DateTimeOffset now) => SetAt = now;
}
