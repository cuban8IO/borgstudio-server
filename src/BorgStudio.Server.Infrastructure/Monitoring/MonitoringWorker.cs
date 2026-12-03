using BorgStudio.Server.Application.Abstractions.Messaging;
using BorgStudio.Server.Application.Monitoring;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BorgStudio.Server.Infrastructure.Monitoring;

/// <summary>Looks for problems every minute and sends what is due: new problems, recoveries, daily summaries.</summary>
internal sealed class MonitoringWorker(IDispatcher dispatcher, TimeProvider timeProvider, ILogger<MonitoringWorker> logger) : BackgroundService
{
    /// <summary>Gives the apps and the first measurement time to report after a start.</summary>
    private static readonly TimeSpan FirstRun = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(FirstRun, timeProvider, stoppingToken);
            using var timer = new PeriodicTimer(Interval, timeProvider);
            do
            {
                try
                {
                    await dispatcher.SendAsync(new RunMonitoringCommand(), stoppingToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogWarning(exception, "Looking for problems failed.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The server stops.
        }
    }
}
