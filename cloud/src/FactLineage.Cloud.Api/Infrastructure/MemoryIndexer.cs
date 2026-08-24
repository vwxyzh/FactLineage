using FactLineage.Cloud.Api.Application;
using FactLineage.Cloud.Api.Domain;

namespace FactLineage.Cloud.Api.Infrastructure;

public sealed class MemoryIndexer(
    IEmbeddingService embeddings,
    IMemorySearchIndex searchIndex,
    IIndexingWorkStore workStore,
    TimeProvider timeProvider,
    ILogger<MemoryIndexer> logger)
{
    public async Task ProcessAsync(IndexingWorkItem workItem, CancellationToken cancellationToken)
    {
        if (workItem.Action == IndexingWorkAction.Delete)
        {
            try
            {
                await searchIndex.DeleteAsync(workItem.Memory.MemoryId, cancellationToken);
                await workStore.CompleteAsync(workItem.Memory.MemoryId, workItem.Memory.Version, workItem.Action, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                await HandleIndexingFailureAsync(workItem, exception, cancellationToken);
            }

            return;
        }

        ReadOnlyMemory<float> embedding;
        try
        {
            embedding = await embeddings.CreateAsync(workItem.Memory.ContentText, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            await HandleIndexingFailureAsync(workItem, exception, cancellationToken);
            return;
        }

        try
        {
            await searchIndex.UpsertAsync(workItem.Memory, embedding, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            await HandleIndexingFailureAsync(workItem, exception, cancellationToken);
            return;
        }

        await workStore.CompleteAsync(workItem.Memory.MemoryId, workItem.Memory.Version, workItem.Action, cancellationToken);
    }

    private async Task HandleIndexingFailureAsync(IndexingWorkItem workItem, Exception exception, CancellationToken cancellationToken)
    {
        logger.LogWarning(
            exception,
            "Indexing memory {MemoryId} version {Version} failed on attempt {Attempt}; scheduling a retry.",
            workItem.Memory.MemoryId,
            workItem.Memory.Version,
            workItem.Attempt);

        if (workItem.Action == IndexingWorkAction.Upsert)
        {
            await TryUpsertKeywordProjectionAsync(workItem.Memory, cancellationToken);
        }
        var nextAttemptAt = timeProvider.GetUtcNow() + CalculateRetryDelay(workItem);
        await workStore.RetryAsync(
            workItem.Memory.MemoryId,
            workItem.Memory.Version,
            nextAttemptAt,
            $"{exception.GetType().Name}: {exception.Message}",
            cancellationToken);
    }

    private async Task TryUpsertKeywordProjectionAsync(MemoryRecord memory, CancellationToken cancellationToken)
    {
        try
        {
            await searchIndex.UpsertAsync(memory, null, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Keyword-only indexing also failed for memory {MemoryId} version {Version}.",
                memory.MemoryId,
                memory.Version);
        }
    }

    private static TimeSpan CalculateRetryDelay(IndexingWorkItem workItem)
    {
        var exponentialSeconds = Math.Min(5 * Math.Pow(2, Math.Max(0, workItem.Attempt - 1)), 300);
        var jitterMilliseconds = (uint)HashCode.Combine(workItem.Memory.MemoryId, workItem.Memory.Version, workItem.Attempt) % 1000;
        return TimeSpan.FromSeconds(exponentialSeconds) + TimeSpan.FromMilliseconds(jitterMilliseconds);
    }
}