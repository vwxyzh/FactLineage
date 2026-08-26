using FactLineage.Cloud.Api.Domain;

namespace FactLineage.Cloud.Api.Application;

public interface IEmbeddingService
{
    Task<ReadOnlyMemory<float>> CreateAsync(string text, CancellationToken cancellationToken);
}

public interface IMemoryRepository
{
    Task InitializeAsync(CancellationToken cancellationToken);
    Task EnsureProjectOwnersAsync(IReadOnlyCollection<string> actorIds, CancellationToken cancellationToken);
    Task<string?> GetProjectRoleAsync(Guid projectId, string actorId, CancellationToken cancellationToken);
    Task<IReadOnlyList<ProjectDirectoryRecord>> ListProjectDirectoryAsync(string actorId, bool isGlobalAdministrator, CancellationToken cancellationToken);
    Task<ProjectAccessRequestRecord> CreateProjectAccessRequestAsync(Guid projectId, string actorId, string requestedRole, string? message, CancellationToken cancellationToken);
    Task<ProjectAccessRequestRecord?> GetMyProjectAccessRequestAsync(Guid projectId, string actorId, CancellationToken cancellationToken);
    Task WithdrawProjectAccessRequestAsync(Guid projectId, Guid requestId, string actorId, CancellationToken cancellationToken);
    Task<IReadOnlyList<ProjectAccessRequestRecord>> ListProjectAccessRequestsAsync(Guid projectId, string status, string reviewedByActorId, bool isGlobalAdministrator, CancellationToken cancellationToken);
    Task<ProjectAccessRequestRecord> ReviewProjectAccessRequestAsync(Guid projectId, Guid requestId, string decision, string? role, string? comment, string reviewedByActorId, bool isGlobalAdministrator, CancellationToken cancellationToken);
    Task<IReadOnlyList<ProjectMemberRecord>> ListProjectMembersAsync(Guid projectId, string requestedByActorId, bool isGlobalAdministrator, CancellationToken cancellationToken);
    Task<ProjectMemberRecord> SetProjectMemberRoleAsync(Guid projectId, string actorId, string role, string changedByActorId, bool isGlobalAdministrator, CancellationToken cancellationToken);
    Task RemoveProjectMemberAsync(Guid projectId, string actorId, string removedByActorId, bool isGlobalAdministrator, CancellationToken cancellationToken);
    Task<ProjectRecord> CreateProjectAsync(CreateProjectRequest request, string actorId, CancellationToken cancellationToken);
    Task<ProjectDeletionResult> DeleteProjectAsync(Guid projectId, string actorId, bool isGlobalAdministrator, CancellationToken cancellationToken);
    Task<ProjectAdministrator> AddProjectAdministratorAsync(Guid projectId, string actorId, string addedByActorId, bool isGlobalAdministrator, CancellationToken cancellationToken);
    Task RemoveProjectAdministratorAsync(Guid projectId, string actorId, string removedByActorId, bool isGlobalAdministrator, CancellationToken cancellationToken);
    Task<IReadOnlyList<ProjectAdministratorCandidate>> SearchProjectAdministratorCandidatesAsync(Guid projectId, string query, string requestedByActorId, bool isGlobalAdministrator, CancellationToken cancellationToken);
    Task<IReadOnlyList<ProjectRecord>> ListProjectsAsync(CancellationToken cancellationToken);
    Task UpsertActorProfileAsync(string actorId, string displayName, DateTimeOffset observedAt, CancellationToken cancellationToken);
    Task<IReadOnlyDictionary<string, string>> GetActorDisplayNamesAsync(IReadOnlyCollection<string> actorIds, CancellationToken cancellationToken);
    Task<IReadOnlyList<ProjectActivitySummary>> GetProjectActivitySummaryAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken);
    Task<IReadOnlyList<MemoryTitleMatch>> FindMemoriesByTitleAsync(Guid projectId, string title, CancellationToken cancellationToken);
    Task IncrementSearchCountAsync(Guid projectId, DateTimeOffset occurredAt, CancellationToken cancellationToken);
    Task<MemoryRecord> CreateMemoryAsync(Guid projectId, ReportMemoryRequest request, string contentText, string actorId, bool isGlobalAdministrator, CancellationToken cancellationToken);
    Task<MemoryRecord> ReviseMemoryAsync(Guid memoryId, ReviseMemoryRequest request, string contentText, string actorId, bool isGlobalAdministrator, CancellationToken cancellationToken);
    Task<MemoryDeletionResult> DeleteMemoryAsync(Guid memoryId, string actorId, bool isGlobalAdministrator, string? reason, CancellationToken cancellationToken);
    Task<MemoryRecord?> GetMemoryAsync(Guid memoryId, CancellationToken cancellationToken);
    Task<IReadOnlyList<MemoryRecord>> GetMemoriesAsync(IReadOnlyList<Guid> memoryIds, CancellationToken cancellationToken);
    Task<IReadOnlyList<MemoryRecord>> ListCurrentMemoriesAsync(CancellationToken cancellationToken);
    Task<int> QueueCurrentMemoriesForIndexingAsync(CancellationToken cancellationToken);
    Task<MemoryFeedbackResult> UpsertFeedbackAsync(Guid memoryId, int version, string actorId, bool isGlobalAdministrator, MemoryFeedbackRequest request, CancellationToken cancellationToken);
    Task<MemoryFeedbackSummary> DeleteFeedbackAsync(Guid memoryId, int version, string actorId, bool isGlobalAdministrator, CancellationToken cancellationToken);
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