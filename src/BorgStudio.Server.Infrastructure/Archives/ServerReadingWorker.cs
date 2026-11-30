using BorgStudio.Server.Application.Abstractions.Archives;
using BorgStudio.Server.Application.Abstractions.Messaging;
using BorgStudio.Server.Application.Archives;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BorgStudio.Server.Infrastructure.Archives;

/// <summary>
/// Reads the repositories whose passphrase the server has again after a borg connection to them
/// ended (a backup, a prune, …), so their archive list is current without anyone reporting it; and,
/// side by side, indexes the contents of their archives for browsing and searching.
/// </summary>
internal sealed class ServerReadingWorker(
    IDispatcher dispatcher,
    IBorgReader borg,
    ArchiveIndexing indexing,
    TimeProvider timeProvider,
    ILogger<ServerReadingWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        borg.IsAvailable ? Task.WhenAll(ReadAsync(stoppingToken), IndexAsync(stoppingToken)) : Task.CompletedTask;

    private async Task ReadAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(Interval, timeProvider);
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    foreach (var repositoryId in await dispatcher.QueryAsync(new GetRepositoriesToReadQuery(), stoppingToken))
                    {
                        var result = await dispatcher.SendAsync(new ReadRepositoryArchivesCommand(null, repositoryId), stoppingToken);
                        logger.LogDebug("Reading repository {Repository}: {Outcome}", repositoryId, result.Outcome);
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogWarning(exception, "Reading repositories failed.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The server stops.
        }
    }

    private async Task IndexAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await dispatcher.SendAsync(new IndexArchivesCommand(), stoppingToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogWarning(exception, "Indexing archives failed.");
                }

                await indexing.WaitAsync(TimeSpan.FromMinutes(10), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The server stops.
        }
    }
}
