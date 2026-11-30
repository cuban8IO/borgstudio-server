namespace BorgStudio.Server.Application.Abstractions.Shares;

/// <summary>What the share helper (a small service running as root) can do on this machine.</summary>
/// <param name="Reachable">The helper runs and answers (installed with "install.sh --with-shares").</param>
/// <param name="Mount">borg can mount archives (FUSE is there).</param>
/// <param name="Smb">Samba is installed and set up for BorgStudio's shares.</param>
/// <param name="Nfs">The kernel's NFS server runs (VMs, privileged containers, the machine itself).</param>
public sealed record ShareHelperStatus(bool Reachable, bool Mount, bool Smb, bool Nfs = false)
{
    public static ShareHelperStatus Unreachable { get; } = new(false, false, false);
}

/// <summary>A repository (or one archive of it) to mount, read only, at a folder in data/mounts.</summary>
/// <param name="Location">The repository: a folder on this server, or "ssh://user@host:port/./path" on an external datastore.</param>
/// <param name="Archive">One archive; <c>null</c> mounts the whole repository (every archive as a folder).</param>
/// <param name="DatastoreId">For an external datastore: whose key and known host key ssh uses.</param>
/// <param name="RemoteBorg">For an external datastore: the borg program there.</param>
public sealed record MountRequest(
    string MountPath,
    string Location,
    string? Archive,
    string Passphrase,
    string? KeyFile,
    Guid? DatastoreId = null,
    string? RemoteBorg = null);

/// <summary>The helper's answer: <c>null</c> when it worked, else why not.</summary>
public sealed record ShareHelperResult(string? Error)
{
    public static ShareHelperResult Ok { get; } = new((string?)null);

    public bool Succeeded => Error is null;
}

/// <summary>
/// The server's way to mount archives and share them over SMB: everything that needs root goes
/// through the share helper, so the server itself keeps running without privileges.
/// </summary>
public interface IShareHelper
{
    Task<ShareHelperStatus> StatusAsync(CancellationToken cancellationToken);

    Task<ShareHelperResult> MountAsync(MountRequest request, CancellationToken cancellationToken);

    Task<ShareHelperResult> UnmountAsync(string mountPath, CancellationToken cancellationToken);

    /// <summary>Unmounts everything under data/mounts and removes every SMB share (after a restart of the server).</summary>
    Task<ShareHelperResult> ResetAsync(CancellationToken cancellationToken);

    /// <summary>Shares a mounted folder read only as \\server\<paramref name="name"/> for these BorgStudio users (with an SMB password).</summary>
    Task<ShareHelperResult> ShareAsync(string name, string mountPath, IReadOnlyList<string> userNames, CancellationToken cancellationToken);

    Task<ShareHelperResult> UnshareAsync(string name, CancellationToken cancellationToken);

    /// <summary>Exports a mounted folder read only over NFS to these clients (addresses, networks, host names).</summary>
    /// <param name="name">The mount folder's name (its id).</param>
    Task<ShareHelperResult> ExportAsync(string name, string mountPath, IReadOnlyList<string> clients, CancellationToken cancellationToken);

    Task<ShareHelperResult> UnexportAsync(string name, CancellationToken cancellationToken);

    /// <summary>Sets a BorgStudio user's SMB password (and creates the SMB account for it).</summary>
    Task<ShareHelperResult> SetSmbPasswordAsync(string userName, string password, CancellationToken cancellationToken);

    Task<ShareHelperResult> RemoveSmbUserAsync(string userName, CancellationToken cancellationToken);

    /// <summary>The shares someone is connected to right now.</summary>
    Task<IReadOnlySet<string>> ActiveSharesAsync(CancellationToken cancellationToken);
}
