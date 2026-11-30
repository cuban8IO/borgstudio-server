using System.Text.Json;
using System.Text.Json.Serialization;

namespace BorgStudio.Server.Infrastructure.Shares;

/// <summary>One request to the share helper: a line of JSON on its socket, answered by one line.</summary>
internal sealed record ShareHelperRequest(
    string Op,
    string? Name = null,
    string? Path = null,
    string[]? Users = null,
    string? Password = null,
    string? Location = null,
    string? Archive = null,
    string? Passphrase = null,
    string? KeyFile = null,
    Guid? DatastoreId = null,
    string? RemoteBorg = null,
    string[]? Clients = null);

/// <param name="Error">Why it did not work; <c>null</c> when it did.</param>
internal sealed record ShareHelperResponse(string? Error = null, bool Mount = false, bool Smb = false, string[]? Active = null, bool Nfs = false);

internal static class ShareHelperProtocol
{
    public const string Status = "status";
    public const string Mount = "mount";
    public const string Unmount = "unmount";
    public const string Reset = "reset";
    public const string Share = "share";
    public const string Unshare = "unshare";
    public const string SmbPassword = "smb-password";
    public const string SmbRemove = "smb-remove";
    public const string Active = "active";
    public const string Export = "nfs-export";
    public const string Unexport = "nfs-unexport";

    /// <summary>Where the helper listens; only the service account may connect.</summary>
    public const string DefaultSocket = "/run/borgstudio-server-shares/shares.sock";

    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

/// <summary>The share helper's entry point for the program ("BorgStudio.Server shares-helper …").</summary>
public static class ShareHelper
{
    public const string Command = ShareHelperDaemon.Command;

    public static Task<int> RunAsync(string[] args, string borgPath, CancellationToken cancellationToken) =>
        ShareHelperDaemon.RunAsync(args, borgPath, cancellationToken);
}
