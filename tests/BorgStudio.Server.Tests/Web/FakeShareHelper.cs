using BorgStudio.Server.Application.Abstractions.Shares;

namespace BorgStudio.Server.Tests.Web;

/// <summary>The share helper without root: what is mounted and shared, and the SMB passwords.</summary>
public sealed class FakeShareHelper : IShareHelper
{
    public ShareHelperStatus Status { get; set; } = new(true, true, true, true);

    /// <summary>Mount folder name → clients.</summary>
    public Dictionary<string, IReadOnlyList<string>> Exports { get; } = [];

    public Dictionary<string, MountRequest> Mounted { get; } = [];

    /// <summary>Share name → (folder, users).</summary>
    public Dictionary<string, (string Path, IReadOnlyList<string> Users)> Shares { get; } = [];

    public Dictionary<string, string> Passwords { get; } = [];

    /// <summary>Shares someone is connected to.</summary>
    public HashSet<string> Active { get; } = [];

    /// <summary>The next mount fails with this.</summary>
    public string? MountError { get; set; }

    public int Resets { get; private set; }

    public Task<ShareHelperStatus> StatusAsync(CancellationToken cancellationToken) => Task.FromResult(Status);

    public Task<ShareHelperResult> MountAsync(MountRequest request, CancellationToken cancellationToken)
    {
        if (MountError is { } error)
        {
            MountError = null;
            return Task.FromResult(new ShareHelperResult(error));
        }

        Mounted[request.MountPath] = request;
        return Task.FromResult(ShareHelperResult.Ok);
    }

    public Task<ShareHelperResult> UnmountAsync(string mountPath, CancellationToken cancellationToken)
    {
        Mounted.Remove(mountPath);
        return Task.FromResult(ShareHelperResult.Ok);
    }

    public Task<ShareHelperResult> ResetAsync(CancellationToken cancellationToken)
    {
        Resets++;
        Mounted.Clear();
        Shares.Clear();
        return Task.FromResult(ShareHelperResult.Ok);
    }

    public Task<ShareHelperResult> ShareAsync(string name, string mountPath, IReadOnlyList<string> userNames, CancellationToken cancellationToken)
    {
        Shares[name] = (mountPath, userNames);
        return Task.FromResult(ShareHelperResult.Ok);
    }

    public Task<ShareHelperResult> UnshareAsync(string name, CancellationToken cancellationToken)
    {
        Shares.Remove(name);
        return Task.FromResult(ShareHelperResult.Ok);
    }

    public Task<ShareHelperResult> ExportAsync(string name, string mountPath, IReadOnlyList<string> clients, CancellationToken cancellationToken)
    {
        Exports[name] = clients;
        return Task.FromResult(ShareHelperResult.Ok);
    }

    public Task<ShareHelperResult> UnexportAsync(string name, CancellationToken cancellationToken)
    {
        Exports.Remove(name);
        return Task.FromResult(ShareHelperResult.Ok);
    }

    public Task<ShareHelperResult> SetSmbPasswordAsync(string userName, string password, CancellationToken cancellationToken)
    {
        Passwords[userName] = password;
        return Task.FromResult(ShareHelperResult.Ok);
    }

    public Task<ShareHelperResult> RemoveSmbUserAsync(string userName, CancellationToken cancellationToken)
    {
        Passwords.Remove(userName);
        return Task.FromResult(ShareHelperResult.Ok);
    }

    public Task<IReadOnlySet<string>> ActiveSharesAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlySet<string>>(Active.ToHashSet());
}
