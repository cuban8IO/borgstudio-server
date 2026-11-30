namespace BorgStudio.Server.Domain.Archives;

/// <summary>
/// What the server needs to read a repository itself: its passphrase and, for a repository whose
/// key is not inside it (keyfile mode), the key as <c>borg key export</c> wrote it. Both are stored
/// encrypted (the values here are already protected). Only owners and administrators turn this on;
/// with it, the server can read every archive of the repository.
/// </summary>
public sealed class RepositoryKey
{
    public const int ErrorMaxLength = 500;

    private RepositoryKey()
    {
    }

    public Guid RepositoryId { get; private set; }

    public string ProtectedPassphrase { get; private set; } = string.Empty;

    /// <summary>The exported key of a keyfile repository; <c>null</c> when the key is in the repository.</summary>
    public string? ProtectedKeyFile { get; private set; }

    public DateTimeOffset StoredAt { get; private set; }

    public string StoredByUserId { get; private set; } = string.Empty;

    /// <summary>When the server last read the repository, and why that failed (<c>null</c> = it worked).</summary>
    public DateTimeOffset? LastReadAt { get; private set; }

    public string? LastError { get; private set; }

    public static RepositoryKey Create(Guid repositoryId, string protectedPassphrase, string? protectedKeyFile, DateTimeOffset now, string userId) => new()
    {
        RepositoryId = repositoryId,
        ProtectedPassphrase = protectedPassphrase,
        ProtectedKeyFile = protectedKeyFile,
        StoredAt = now,
        StoredByUserId = userId,
    };

    public void Replace(string protectedPassphrase, string? protectedKeyFile, DateTimeOffset now, string userId)
    {
        ProtectedPassphrase = protectedPassphrase;
        ProtectedKeyFile = protectedKeyFile;
        StoredAt = now;
        StoredByUserId = userId;
        LastError = null;
    }

    public void Read(DateTimeOffset now, string? error)
    {
        LastReadAt = now;
        LastError = error is { Length: > ErrorMaxLength } text ? text[..ErrorMaxLength] : error;
    }
}
