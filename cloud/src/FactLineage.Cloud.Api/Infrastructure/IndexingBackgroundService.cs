using FactLineage.Cloud.Api.Application;

namespace FactLineage.Cloud.Api.Infrastructure;

public sealed class IndexingBackgroundService(
    IIndexingWorkStore workStore,
    MemoryIndexer indexer,
    ILogger<IndexingBackgroundService> logger) : BackgroundService
{
    private const int BatchSize = 10;
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            IReadOnlyList<IndexingWorkItem> workItems;
            try
            {
                workItems = await workStore.ClaimAsync(BatchSize, LeaseDuration, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Failed to claim pending indexing work.");
                await Task.Delay(PollInterval, stoppingToken);
                continue;
            }

            if (workItems.Count == 0)
            {
                await Task.Delay(PollInterval, stoppingToken);
                continue;
            }

            foreach (var workItem in workItems)
            {
                try
                {
                    await indexer.ProcessAsync(workItem, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    logger.LogError(
                        exception,
                        "Unexpected failure processing memory {MemoryId} version {Version}; its lease will expire for retry.",
                        workItem.Memory.MemoryId,
                        workItem.Memory.Version);
                }
            }
        }
    }
}