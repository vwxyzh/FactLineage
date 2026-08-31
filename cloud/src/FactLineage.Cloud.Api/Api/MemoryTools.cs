using System.ComponentModel;
using FactLineage.Cloud.Api.Application;
using FactLineage.Cloud.Api.Domain;
using ModelContextProtocol.Server;

namespace FactLineage.Cloud.Api.Api;

[McpServerToolType]
public sealed class MemoryTools(MemoryApplication application, IHttpContextAccessor httpContextAccessor)
{
    [McpServerTool(Name = "list_projects")]
    [Description("Lists only projects where the authenticated actor already has reader-or-higher access.")]
    public Task<IReadOnlyList<ProjectRecord>> ListProjectsAsync(CancellationToken cancellationToken = default) =>
        application.ListAuthorizedProjectsAsync(ActorIdentity.FromClaims(httpContextAccessor.HttpContext?.User), cancellationToken);

    [McpServerTool(Name = "report_memory")]
    [Description("Creates a project memory and indexes its current version for semantic search. Requires editor-or-higher access in the project.")]
    public Task<MemoryWriteResult> ReportMemoryAsync(
        [Description("Project identifier.")] Guid projectId,
        [Description("Memory report including type, title, summary, details, code references, and agentName. Legacy createdBy is accepted as the agent display label.")] ReportMemoryRequest request,
        CancellationToken cancellationToken) =>
        application.ReportAsync(
            projectId,
            request,
            ActorIdentity.FromClaims(httpContextAccessor.HttpContext?.User),
            cancellationToken);

    [McpServerTool(Name = "search_memories")]
    [Description("Searches current memory versions within one authorized project. Requires reader-or-higher access. Results are ordered by rankingScore, which applies a bounded quality-feedback penalty to the provider-specific score. Scores are not normalized quality ratings; a low score alone must not trigger irrelevant feedback.")]
    public Task<IReadOnlyList<MemorySearchResult>> SearchMemoriesAsync(
        [Description("Project identifier.")] Guid projectId,
        [Description("Natural-language search query.")] string query,
        [Description("Optional feature, api, or decision filter.")] string? type = null,
        [Description("Maximum number of results from 1 through 100.")] int limit = 10,
        [Description("Optional inclusive minimum provider-specific relevance score. Must be non-negative and finite. Scores are not normalized across search strategies.")] double? minScore = null,
        CancellationToken cancellationToken = default) =>
        application.SearchAsync(projectId, query, type, limit, minScore, ActorIdentity.FromClaims(httpContextAccessor.HttpContext?.User), cancellationToken);

    [McpServerTool(Name = "find_memories_by_title")]
    [Description("Finds active memories in one authorized project whose trimmed title exactly matches the requested title, ignoring case. Requires reader-or-higher access. Use this before reporting a memory to detect duplicates; an empty result means no exact title match.")]
    public Task<IReadOnlyList<MemoryTitleMatch>> FindMemoriesByTitleAsync(
        [Description("Project identifier.")] Guid projectId,
        [Description("Exact memory title to match after trimming, ignoring case.")] string title,
        CancellationToken cancellationToken = default) =>
        application.FindByTitleAsync(projectId, title, ActorIdentity.FromClaims(httpContextAccessor.HttpContext?.User), cancellationToken);

    [McpServerTool(Name = "get_memory")]
    [Description("Gets the current immutable version of a memory and its code references. Requires reader-or-higher project access.")]
    public Task<MemoryRecord> GetMemoryAsync(
        [Description("Memory identifier.")] Guid memoryId,
        CancellationToken cancellationToken) =>
        application.GetAsync(memoryId, ActorIdentity.FromClaims(httpContextAccessor.HttpContext?.User), cancellationToken);

    [McpServerTool(Name = "revise_memory")]
    [Description("Appends an immutable memory version. Requires editor-or-higher access in the project; original reporter identity and global administrator status do not bypass the current project role.")]
    public Task<MemoryWriteResult> ReviseMemoryAsync(
        [Description("Memory identifier.")] Guid memoryId,
        [Description("Revision including summary, details, code references, and agentName. Legacy createdBy is accepted as the agent display label.")] ReviseMemoryRequest request,
        CancellationToken cancellationToken) =>
        application.ReviseAsync(
            memoryId,
            request,
            ActorIdentity.FromClaims(httpContextAccessor.HttpContext?.User),
            cancellationToken);

    [McpServerTool(Name = "delete_memory")]
    [Description("Soft-deletes a memory. Requires project administrator access in the project; global administrator status does not bypass the project role.")]
    public Task<MemoryDeletionResult> DeleteMemoryAsync(
        [Description("Memory identifier.")] Guid memoryId,
        [Description("Optional deletion reason, up to 1000 characters.")] string? reason = null,
        CancellationToken cancellationToken = default) =>
        application.DeleteAsync(
            memoryId,
            ActorIdentity.FromClaims(httpContextAccessor.HttpContext?.User),
            reason,
            cancellationToken);

    [McpServerTool(Name = "submit_memory_feedback")]
    [Description("Submits or replaces the authenticated caller's quality feedback for one immutable memory version. Requires reader-or-higher project access.")]
    public Task<MemoryFeedbackResult> SubmitMemoryFeedbackAsync(
        [Description("Memory identifier.")] Guid memoryId,
        [Description("Immutable memory version number.")] int version,
        [Description("useful or not_useful.")] string sentiment,
        [Description("useful, incorrect, stale, irrelevant, or missing_evidence. Use irrelevant only after inspecting the result and confirming it does not match the search intent; never infer irrelevant from a low score alone, and do not rate an unused low-score result.")] string reason,
        [Description("Optional concise correction or context, up to 2000 characters.")] string? comment = null,
        [Description("Optional search query that produced the result, up to 2000 characters.")] string? searchQuery = null,
        CancellationToken cancellationToken = default) =>
        application.SubmitFeedbackAsync(
            memoryId,
            version,
            ActorIdentity.FromClaims(httpContextAccessor.HttpContext?.User),
            new MemoryFeedbackRequest(sentiment, reason, comment, searchQuery),
            cancellationToken);

    [McpServerTool(Name = "get_memory_feedback_summary")]
    [Description("Gets aggregate quality signals and review state for one immutable memory version. Requires reader-or-higher project access.")]
    public Task<MemoryFeedbackSummary> GetMemoryFeedbackSummaryAsync(
        [Description("Memory identifier.")] Guid memoryId,
        [Description("Immutable memory version number.")] int version,
        CancellationToken cancellationToken = default) =>
        application.GetFeedbackSummaryAsync(memoryId, version, ActorIdentity.FromClaims(httpContextAccessor.HttpContext?.User), cancellationToken);
}