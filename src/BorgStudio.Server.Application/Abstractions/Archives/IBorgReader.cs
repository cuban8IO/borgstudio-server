using BorgStudio.Server.Application.Abstractions.Storage;
using BorgStudio.Server.Domain.Archives;

namespace BorgStudio.Server.Application.Abstractions.Archives;

/// <summary>
/// The server as a borg client of its own repositories (with a stored passphrase): reading only,
/// for the repository pages. Callers make sure no borg connection uses the repository meanwhile
/// (see <see cref="IRepositoryGate"/>).
/// </summary>
public interface IBorgReader
{
    /// <summary>Whether borg runs on this server at all (only Linux serves repositories).</summary>
    bool IsAvailable { get; }

    /// <summary>All archives (<c>borg list</c>), with computer, user and comment.</summary>
    Task<BorgReadResult> ListAsync(BorgTarget target, BorgSecrets secrets, CancellationToken cancellationToken);

    /// <summary>The newest <paramref name="last"/> archives with duration and sizes (<c>borg info --last</c>; slow for big archives).</summary>
    Task<BorgReadResult> DetailsAsync(BorgTarget target, BorgSecrets secrets, int last, CancellationToken cancellationToken);

    // The following read without borg's lock (--bypass-lock): they may take long, and backups go on meanwhile.

    /// <summary>Everything in an archive (<c>borg list --json-lines</c>), as borg reads it.</summary>
    /// <exception cref="BorgReadException">borg failed.</exception>
    IAsyncEnumerable<ArchiveEntry> ListContentsAsync(BorgTarget target, BorgSecrets secrets, string archive, CancellationToken cancellationToken);

    /// <summary>Writes one file of an archive to <paramref name="output"/> (<c>borg extract --stdout</c>).</summary>
    /// <exception cref="BorgReadException">borg failed.</exception>
    Task WriteFileAsync(BorgTarget target, BorgSecrets secrets, string archive, string path, Stream output, CancellationToken cancellationToken);

    /// <summary>
    /// Writes <paramref name="paths"/> of an archive as a tar stream (<c>borg export-tar</c>), the first
    /// <paramref name="stripComponents"/> path segments dropped, gzip-compressed if <paramref name="gzip"/>.
    /// </summary>
    /// <exception cref="BorgReadException">borg failed.</exception>
    Task WriteTarAsync(
        BorgTarget target,
        BorgSecrets secrets,
        string archive,
        IReadOnlyList<string> paths,
        int stripComponents,
        bool gzip,
        Stream output,
        CancellationToken cancellationToken);
}

/// <summary>borg failed while streaming (listing contents or writing a download).</summary>
public sealed class BorgReadException(BorgReadResult result) : Exception(result.Message)
{
    public BorgReadResult Result { get; } = result;
}

/// <summary>Where the repository is: a folder on this server, or a path in the home of an external datastore's account.</summary>
public sealed record BorgTarget(Guid RepositoryId, string Path, RemoteTarget? Remote = null);

/// <param name="Passphrase">Empty for an unencrypted repository.</param>
/// <param name="KeyFile">The exported key of a keyfile repository; <c>null</c> when the key is in the repository.</param>
public sealed record BorgSecrets(string Passphrase, string? KeyFile);

public enum BorgReadProblem
{
    /// <summary>The passphrase does not open the repository.</summary>
    WrongPassphrase,

    /// <summary>A keyfile repository, but no (or the wrong) key.</summary>
    KeyMissing,

    /// <summary>There is no borg repository in the folder (yet).</summary>
    NotARepository,

    /// <summary>Another borg holds the repository's lock.</summary>
    Locked,

    /// <summary>The external datastore cannot be reached.</summary>
    Unreachable,

    Other,
}

/// <param name="Archives">Newest first; <c>null</c> when it failed.</param>
/// <param name="Message">What borg said when it failed.</param>
public sealed record BorgReadResult(IReadOnlyList<ArchiveFacts>? Archives, BorgReadProblem? Problem = null, string? Message = null)
{
    public bool Succeeded => Archives is not null;

    public static BorgReadResult Failed(BorgReadProblem problem, string message) => new(null, problem, message);
}

/// <summary>Keeps the stored passphrases and keys unreadable at rest (ASP.NET Core Data Protection).</summary>
public interface IRepositoryKeyProtector
{
    string Protect(string secret);

    /// <summary>The secret again; <c>null</c> if it cannot be decrypted any more (e.g. the server's key ring was lost).</summary>
    string? Unprotect(string protectedSecret);
}

/// <summary>
/// Keeps the server's own reading and the clients' borg connections apart, across processes (the SSH
/// service runs each connection in a process of its own). A client registers its connection while
/// holding the gate; the server holds it for the whole time it reads, and starts only when no
/// connection is open – so borg's lock never makes a client's backup fail.
/// </summary>
public interface IRepositoryGate
{
    /// <summary>Takes the repository's gate, waiting up to <paramref name="wait"/>; <c>null</c> if it stayed taken.</summary>
    Task<IAsyncDisposable?> EnterAsync(Guid repositoryId, TimeSpan wait, CancellationToken cancellationToken);
}
