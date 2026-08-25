using FactLineage.Cloud.Api.Domain;

namespace FactLineage.Cloud.Api.Application;

public interface IEmbeddingService
{
    Task<ReadOnlyMemory<float>> CreateAsync(string text, CancellationToken cancellationToken);
}

public interface IMemoryRepository
{
    Task InitializeAsync(CancellationToken cancellationToken);
    Task<ProjectRecord> CreateProjectAsync(CreateProjectRequest request, string actorId, CancellationToken cancellationToken);
    Task<ProjectDeletionResult> DeleteProjectAsync(Guid projectId, string actorId, CancellationToken cancellationToken);
    Task<IReadOnlyList<ProjectRecord>> ListProjectsAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<ProjectActivitySummary>> GetProjectActivitySummaryAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken);
    Task<IReadOnlyList<MemoryTitleMatch>> FindMemoriesByTitleAsync(Guid projectId, string title, CancellationToken cancellationToken);
    Task IncrementSearchCountAsync(Guid projectId, DateTimeOffset occurredAt, CancellationToken cancellationToken);
    Task<MemoryRecord> CreateMemoryAsync(Guid projectId, ReportMemoryRequest request, string contentText, string actorId, CancellationToken cancellationToken);
    Task<MemoryRecord> ReviseMemoryAsync(Guid memoryId, ReviseMemoryRequest request, string contentText, string actorId, bool isGlobalAdministrator, CancellationToken cancellationToken);
    Task<MemoryDeletionResult> DeleteMemoryAsync(Guid memoryId, string actorId, bool isGlobalAdministrator, string? reason, CancellationToken cancellationToken);
    Task<MemoryRecord?> GetMemoryAsync(Guid memoryId, CancellationToken cancellationToken);
    Task<IReadOnlyList<MemoryRecord>> GetMemoriesAsync(IReadOnlyList<Guid> memoryIds, CancellationToken cancellationToken);
    Task<IReadOnlyList<MemoryRecord>> ListCurrentMemoriesAsync(CancellationToken cancellationToken);
    Task<MemoryFeedbackResult> UpsertFeedbackAsync(Guid memoryId, int version, string actorId, MemoryFeedbackRequest request, CancellationToken cancellationToken);
    Task<MemoryFeedbackSummary> DeleteFeedbackAsync(Guid memoryId, int version, string actorId, CancellationToken cancellationToken);
    Task<MemoryFeedbackSummary> GetFeedbackSummaryAsync(Guid memoryId, int version, CancellationToken cancellationToken);
    Task<IReadOnlyDictionary<Guid, MemoryFeedbackSummary>> GetCurrentFeedbackSummariesAsync(IReadOnlyList<Guid> memoryIds, CancellationToken cancellationToken);
}

public interface IMemorySearchIndex
{
    Task InitializeAsync(CancellationToken cancellationToken);
    Task UpsertAsync(MemoryRecord memory, ReadOnlyMemory<float>? embedding, CancellationToken cancellationToken);
    Task DeleteAsync(Guid memoryId, CancellationToken cancellationToken);
    Task<IReadOnlyList<SearchHit>> SearchAsync(Guid projectId, string query, string? type, int limit, ReadOnlyMemory<float>? embedding, CancellationToken cancellationToken);
}

public interface IIndexingWorkStore
{
    Task<IReadOnlyList<IndexingWorkItem>> ClaimAsync(int batchSize, TimeSpan leaseDuration, CancellationToken cancellationToken);
    Task CompleteAsync(Guid memoryId, int version, IndexingWorkAction action, CancellationToken cancellationToken);
    Task RetryAsync(Guid memoryId, int version, DateTimeOffset nextAttemptAt, string error, CancellationToken cancellationToken);
}

public enum IndexingWorkAction
{
    Upsert,
    Delete
}

public sealed record IndexingWorkItem(MemoryRecord Memory, int Attempt, IndexingWorkAction Action = IndexingWorkAction.Upsert);

public sealed record SearchHit(Guid MemoryId, double Score);