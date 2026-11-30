using System.Net.Sockets;
using System.Text;
using System.Text.Json;

using BorgStudio.Server.Application.Abstractions.Shares;

using Microsoft.Extensions.Configuration;

namespace BorgStudio.Server.Infrastructure.Shares;

/// <summary>Talks to the share helper over its Unix socket; when it does not run, nothing can be mounted or shared.</summary>
internal sealed class ShareHelperClient(IConfiguration configuration) : IShareHelper
{
    public const string SocketKey = "BorgStudio:Shares:Socket";

    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);

    private string SocketPath => configuration[SocketKey] ?? ShareHelperProtocol.DefaultSocket;

    public async Task<ShareHelperStatus> StatusAsync(CancellationToken cancellationToken)
    {
        var response = await SendAsync(new ShareHelperRequest(ShareHelperProtocol.Status), cancellationToken);
        return response.Error is null ? new ShareHelperStatus(true, response.Mount, response.Smb, response.Nfs) : ShareHelperStatus.Unreachable;
    }

    public async Task<ShareHelperResult> MountAsync(MountRequest request, CancellationToken cancellationToken) => Result(await SendAsync(
        new ShareHelperRequest(ShareHelperProtocol.Mount, Path: request.MountPath, Location: request.Location, Archive: request.Archive,
            Passphrase: request.Passphrase, KeyFile: request.KeyFile, DatastoreId: request.DatastoreId, RemoteBorg: request.RemoteBorg),
        cancellationToken));

    public async Task<ShareHelperResult> UnmountAsync(string mountPath, CancellationToken cancellationToken) =>
        Result(await SendAsync(new ShareHelperRequest(ShareHelperProtocol.Unmount, Path: mountPath), cancellationToken));

    public async Task<ShareHelperResult> ResetAsync(CancellationToken cancellationToken) =>
        Result(await SendAsync(new ShareHelperRequest(ShareHelperProtocol.Reset), cancellationToken));

    public async Task<ShareHelperResult> ShareAsync(string name, string mountPath, IReadOnlyList<string> userNames, CancellationToken cancellationToken) =>
        Result(await SendAsync(new ShareHelperRequest(ShareHelperProtocol.Share, Name: name, Path: mountPath, Users: [.. userNames]), cancellationToken));

    public async Task<ShareHelperResult> UnshareAsync(string name, CancellationToken cancellationToken) =>
        Result(await SendAsync(new ShareHelperRequest(ShareHelperProtocol.Unshare, Name: name), cancellationToken));

    public async Task<ShareHelperResult> ExportAsync(string name, string mountPath, IReadOnlyList<string> clients, CancellationToken cancellationToken) =>
        Result(await SendAsync(new ShareHelperRequest(ShareHelperProtocol.Export, Name: name, Path: mountPath, Clients: [.. clients]), cancellationToken));

    public async Task<ShareHelperResult> UnexportAsync(string name, CancellationToken cancellationToken) =>
        Result(await SendAsync(new ShareHelperRequest(ShareHelperProtocol.Unexport, Name: name), cancellationToken));

    public async Task<ShareHelperResult> SetSmbPasswordAsync(string userName, string password, CancellationToken cancellationToken) =>
        Result(await SendAsync(new ShareHelperRequest(ShareHelperProtocol.SmbPassword, Name: userName, Password: password), cancellationToken));

    public async Task<ShareHelperResult> RemoveSmbUserAsync(string userName, CancellationToken cancellationToken) =>
        Result(await SendAsync(new ShareHelperRequest(ShareHelperProtocol.SmbRemove, Name: userName), cancellationToken));

    public async Task<IReadOnlySet<string>> ActiveSharesAsync(CancellationToken cancellationToken) =>
        (await SendAsync(new ShareHelperRequest(ShareHelperProtocol.Active), cancellationToken)).Active?.ToHashSet(StringComparer.Ordinal)
        ?? new HashSet<string>();

    private static ShareHelperResult Result(ShareHelperResponse response) => new(response.Error);

    private async Task<ShareHelperResponse> SendAsync(ShareHelperRequest request, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists(SocketPath))
        {
            return new ShareHelperResponse("The share helper is not installed (install.sh --with-shares).");
        }

        using var timer = new CancellationTokenSource(Timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(SocketPath), linked.Token);
            await using var stream = new NetworkStream(socket, ownsSocket: false);
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
            using var reader = new StreamReader(stream, Encoding.UTF8);
            await writer.WriteLineAsync(JsonSerializer.Serialize(request, ShareHelperProtocol.Json).AsMemory(), linked.Token);
            var line = await reader.ReadLineAsync(linked.Token);
            return line is null
                ? new ShareHelperResponse("The share helper did not answer.")
                : JsonSerializer.Deserialize<ShareHelperResponse>(line, ShareHelperProtocol.Json) ?? new ShareHelperResponse("The share helper did not answer.");
        }
        catch (Exception exception) when (exception is SocketException or IOException or JsonException
            || (exception is OperationCanceledException && timer.IsCancellationRequested && !cancellationToken.IsCancellationRequested))
        {
            return new ShareHelperResponse($"The share helper could not be reached: {exception.Message}");
        }
    }
}
