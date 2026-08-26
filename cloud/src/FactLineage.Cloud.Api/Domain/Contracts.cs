using System.Text.Json;

namespace FactLineage.Cloud.Api.Domain;

public sealed record CodeReference(string Path, string? Symbol, int StartLine, int EndLine);

public sealed record CreateProjectRequest(string Name, string? RepositoryUrl);

public sealed record ProjectRecord(
    Guid Id,
    string Name,
    string? RepositoryUrl,
    DateTimeOffset CreatedAt);

public static class ProjectRoles
{
    public const string Owner = "owner";
    public const string Editor = "editor";
    public const string Reader = "reader";

    public static bool IsValid(string? role) => role is Owner or Editor or Reader;
}

public sealed record ProjectAccess(
    Guid ProjectId,
    string? Role,
    bool IsGlobalAdministrator)
{
    public bool CanRead => IsGlobalAdministrator || ProjectRoles.IsValid(Role);
    public bool CanWrite => IsGlobalAdministrator || Role is ProjectRoles.Owner or ProjectRoles.Editor;
    public bool CanAdminister => IsGlobalAdministrator || Role == ProjectRoles.Owner;
}

public sealed record ProjectDirectoryRecord(
    Guid Id,
    string Name,
    string? Role,
    bool IsGlobalAdministrator,
    Guid? AccessRequestId,
    string? AccessRequestStatus);

public sealed record ProjectAdministrator(
    string ActorId,
    string? DisplayName,
    bool IsProjectOwner,
    bool IsGlobalAdministrator);

public sealed record AddProjectAdministratorRequest(string ActorId);

public sealed record ProjectAdministratorCandidate(string ActorId, string DisplayName);

public sealed record CreateProjectAccessRequest(string RequestedRole, string? Message = null);

public sealed record ReviewProjectAccessRequest(string Decision, string? Role = null, string? Comment = null);

public sealed record ProjectAccessRequestRecord(
    Guid Id,
    Guid ProjectId,
    string ActorId,
    string? DisplayName,
    string RequestedRole,
    string? Message,
    string Status,
    string? ReviewedRole,
    string? ReviewedByActorId,
    string? ReviewComment,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ReviewedAt);

public sealed record ProjectMemberRecord(string ActorId, string? DisplayName, string Role, DateTimeOffset UpdatedAt);

public sealed record SetProjectMemberRoleRequest(string Role);

public sealed record ProjectActivitySummary(
    ProjectRecord Project,
    long TotalMemories,
    long MemoriesReported,
    long MemoriesRevised,
    long Searches,
    long FeedbackSubmitted,
    bool CanManageAdministrators,
    bool CanDeleteProject,
    IReadOnlyList<ProjectAdministrator> Administrators);

public sealed record ProjectActivitySummaryResponse(
    DateTimeOffset From,
    DateTimeOffset To,
    bool CanDeleteProjects,
    IReadOnlyList<ProjectActivitySummary> Projects);

public sealed record ProjectDeletionResult(
    Guid ProjectId,
    DateTimeOffset RequestedAt,
    string RequestedByActorId,
    int MemoriesPending,
    string Status);

public sealed record ReportMemoryRequest(
    string Type,
    string Title,
    string Summary,
    JsonElement? Details,
    IReadOnlyList<CodeReference> CodeReferences,
    string? CreatedBy = null,
    string? AgentName = null);

public sealed record ReviseMemoryRequest(
    string Summary,
    JsonElement? Details,
    IReadOnlyList<CodeReference> CodeReferences,
    string? CreatedBy = null,
    string? AgentName = null);

public sealed record MemoryRecord(
    Guid MemoryId,
    Guid ProjectId,
    string Type,
    string Title,
    int Version,
    string Summary,
    JsonElement? Details,
    IReadOnlyList<CodeReference> CodeReferences,
    string ContentText,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    string? ActorId = null,
    MemoryFeedbackSummary? FeedbackSummary = null)
{
    public string AgentName => CreatedBy;
}

public sealed record MemoryWriteResult(MemoryRecord Memory, string IndexingStatus);

public sealed record MemoryDeletionResult(
    Guid MemoryId,
    DateTimeOffset DeletedAt,
    string DeletedByActorId,
    string? Reason,
    string IndexingStatus);

public sealed record MemoryFeedbackRequest(
    string Sentiment,
    string Reason,
    string? Comment = null,
    string? SearchQuery = null);

public sealed record MemoryFeedbackSummary(
    Guid MemoryId,
    int Version,
    int UsefulCount,
    int NotUsefulCount,
    int IncorrectCount,
    int StaleCount,
    int IrrelevantCount,
    int MissingEvidenceCount,
    bool NeedsReview);

public sealed record MemoryFeedbackResult(
    Guid MemoryId,
    int Version,
    string Sentiment,
    string Reason,
    string? Comment,
    DateTimeOffset UpdatedAt,
    MemoryFeedbackSummary Summary);

public sealed record MemorySearchResult(MemoryRecord Memory, double Score, MemoryFeedbackSummary FeedbackSummary);

public sealed record MemoryTitleMatch(
    Guid MemoryId,
    Guid ProjectId,
    string Type,
    string Title,
    int Version,
    string Summary,
    DateTimeOffset CreatedAt);

public sealed record ReindexResult(int Scanned, int Indexed, int Pending);

public sealed class DomainException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}