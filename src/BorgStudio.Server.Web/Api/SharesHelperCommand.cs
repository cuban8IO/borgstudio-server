using BorgStudio.Server.Infrastructure.Shares;
using BorgStudio.Server.Infrastructure.Ssh;
using BorgStudio.Server.Web.Hosting;

namespace BorgStudio.Server.Web.Api;

/// <summary>
/// The share helper as systemd runs it (as root): borg comes from the server's configuration, like
/// for the server itself; it stops with the service.
/// </summary>
internal static class SharesHelperCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, ServerHosting.ConfigurationFile), optional: true, reloadOnChange: false)
            .Build();
        var ssh = new SshOptions();
        configuration.GetSection(SshOptions.SectionName).Bind(ssh);
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => stop.Cancel();
        return await ShareHelper.RunAsync(args, ssh.ResolvedBorgPath, stop.Token);
    }
}
