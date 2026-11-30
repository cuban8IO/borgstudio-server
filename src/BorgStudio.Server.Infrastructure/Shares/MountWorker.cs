using BorgStudio.Server.Application.Abstractions.Messaging;
using BorgStudio.Server.Application.Shares;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BorgStudio.Server.Infrastructure.Shares;

/// <summary>
/// Cleans up what an earlier run of the server left mounted, then unmounts every minute what nobody
/// used for the idle time (SMB connections count as use).
/// </summary>
internal sealed class MountWorker(IDispatcher dispatcher, TimeProvider timeProvider, ILogger<MountWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await RunAsync(new ResetMountsCommand(), stoppingToken);
            using var timer = new PeriodicTimer(Interval, timeProvider);
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await RunAsync(new RunMountsCommand(), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The server stops.
        }
    }

    private async Task RunAsync(ICommand command, CancellationToken stoppingToken)
    {
        try
        {
            await dispatcher.SendAsync(command, stoppingToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Mounts: {Command} failed.", command.GetType().Name);
        }
    }
}
