using BorgStudio.Server.Application.Abstractions.Archives;
using BorgStudio.Server.Application.Abstractions.Messaging;
using BorgStudio.Server.Application.Archives;
using BorgStudio.Server.Application.Maintenance;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BorgStudio.Server.Infrastructure.Archives;

/// <summary>
/// Runs the repositories' maintenance: what the schedules say is due and what users started, one job
/// at a time, each when no client uses its repository. Afterwards the server reads the archives again.
/// </summary>
internal sealed class MaintenanceWorker(
    IDispatcher dispatcher,
    IBorgReader borg,
    MaintenanceRunner runner,
    ILogger<MaintenanceWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!borg.IsAvailable)
        {
            return;
        }

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    foreach (var changed in await dispatcher.SendAsync(new RunMaintenanceCommand(), stoppingToken))
                    {
                        await dispatcher.SendAsync(new ReadRepositoryArchivesCommand(null, changed), stoppingToken);
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogWarning(exception, "Maintenance failed.");
                }

                await runner.WaitAsync(Interval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The server stops.
        }
    }
}
