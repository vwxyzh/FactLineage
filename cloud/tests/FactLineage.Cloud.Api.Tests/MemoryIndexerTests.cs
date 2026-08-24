using FactLineage.Cloud.Api.Application;
using FactLineage.Cloud.Api.Domain;
using FactLineage.Cloud.Api.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace FactLineage.Cloud.Api.Tests;

public sealed class MemoryIndexerTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 24, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Process_CompletesWorkAfterVectorIndexingSucceeds()
    {
        var workStore = new FakeWorkStore();
        var searchIndex = new FakeSearchIndex();
        var workItem = CreateWorkItem(attempt: 1);
        var indexer = new MemoryIndexer(
            new FakeEmbeddingService(),
            searchIndex,
            workStore,
            new FixedTimeProvider(Now),
            NullLogger<MemoryIndexer>.Instance);

        await indexer.ProcessAsync(workItem, CancellationToken.None);

        Assert.Equal((workItem.Memory.MemoryId, workItem.Memory.Version), workStore.Completed);
        Assert.Null(workStore.Retried);
        Assert.Equal(1, searchIndex.UpsertCallCount);
        Assert.True(searchIndex.LastEmbedding.HasValue);
    }

    [Fact]
    public async Task Process_SchedulesRetryAndKeepsKeywordProjectionWhenEmbeddingFails()
    {
        var workStore = new FakeWorkStore();
        var searchIndex = new FakeSearchIndex();
        var workItem = CreateWorkItem(attempt: 2);
        var indexer = new MemoryIndexer(
            new ThrowingEmbeddingService(),
            searchIndex,
            workStore,
            new FixedTimeProvider(Now),
            NullLogger<MemoryIndexer>.Instance);

        await indexer.ProcessAsync(workItem, CancellationToken.None);

        Assert.Null(workStore.Completed);
        Assert.NotNull(workStore.Retried);
        Assert.Equal((workItem.Memory.MemoryId, workItem.Memory.Version), (workStore.Retried!.Value.MemoryId, workStore.Retried.Value.Version));
        Assert.InRange(workStore.Retried.Value.NextAttemptAt, Now.AddSeconds(10), Now.AddSeconds(11));
        Assert.Equal(1, searchIndex.UpsertCallCount);
        Assert.Null(searchIndex.LastEmbedding);
    }

    [Fact]
    public async Task Process_DoesNotClearVectorWhenCompletingWorkFails()
    {
        var workStore = new FakeWorkStore { ThrowOnComplete = true };
        var searchIndex = new FakeSearchIndex();
        var workItem = CreateWorkItem(attempt: 1);
        var indexer = new MemoryIndexer(
            new FakeEmbeddingService(),
            searchIndex,
            workStore,
            new FixedTimeProvider(Now),
            NullLogger<MemoryIndexer>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() => indexer.ProcessAsync(workItem, CancellationToken.None));

        Assert.Equal(1, searchIndex.UpsertCallCount);
        Assert.True(searchIndex.LastEmbedding.HasValue);
        Assert.Null(workStore.Retried);
    }

    private static IndexingWorkItem CreateWorkItem(int attempt) =>
        new(
            new MemoryRecord(
                Guid.NewGuid(),
                Guid.NewGuid(),
                "feature",
                "Login",
                1,
                "Issues a token.",
                null,
                [],
                "Login\nIssues a token.",
                "test",
                Now,
                "tenant:actor"),
            attempt);

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class FakeEmbeddingService : IEmbeddingService
    {
        public Task<ReadOnlyMemory<float>> CreateAsync(string text, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<float>>(new float[] { 1, 0 });
    }

    private sealed class ThrowingEmbeddingService : IEmbeddingService
    {
        public Task<ReadOnlyMemory<float>> CreateAsync(string text, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Embedding service unavailable.");
    }

    private sealed class FakeSearchIndex : IMemorySearchIndex
    {
        public int UpsertCallCount { get; private set; }
        public ReadOnlyMemory<float>? LastEmbedding { get; private set; }

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task UpsertAsync(MemoryRecord memory, ReadOnlyMemory<float>? embedding, CancellationToken cancellationToken)
        {
            UpsertCallCount++;
            LastEmbedding = embedding;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<SearchHit>> SearchAsync(Guid projectId, string query, string? type, int limit, ReadOnlyMemory<float>? embedding, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<SearchHit>>([]);
    }

    private sealed class FakeWorkStore : IIndexingWorkStore
    {
        public bool ThrowOnComplete { get; init; }
        public (Guid MemoryId, int Version)? Completed { get; private set; }
        public (Guid MemoryId, int Version, DateTimeOffset NextAttemptAt, string Error)? Retried { get; private set; }

        public Task<IReadOnlyList<IndexingWorkItem>> ClaimAsync(int batchSize, TimeSpan leaseDuration, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<IndexingWorkItem>>([]);

        public Task CompleteAsync(Guid memoryId, int version, CancellationToken cancellationToken)
        {
            if (ThrowOnComplete) throw new InvalidOperationException("Database unavailable.");
            Completed = (memoryId, version);
            return Task.CompletedTask;
        }

        public Task RetryAsync(Guid memoryId, int version, DateTimeOffset nextAttemptAt, string error, CancellationToken cancellationToken)
        {
            Retried = (memoryId, version, nextAttemptAt, error);
            return Task.CompletedTask;
        }
    }
}