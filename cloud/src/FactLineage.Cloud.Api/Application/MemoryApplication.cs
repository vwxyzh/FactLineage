using System.Text.Json;
using FactLineage.Cloud.Api.Domain;

namespace FactLineage.Cloud.Api.Application;

public sealed class MemoryApplication(
    IMemoryRepository repository,
    IMemorySearchIndex searchIndex,
    IEmbeddingService embeddings,
    GlobalAdministratorPolicy globalAdministrators,
    ProjectAuthorizationService authorization,
    ILogger<MemoryApplication> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public MemoryApplication(
        IMemoryRepository repository,
        IMemorySearchIndex searchIndex,
        IEmbeddingService embeddings,
        GlobalAdministratorPolicy globalAdministrators,
        ILogger<MemoryApplication> logger)
        : this(repository, searchIndex, embeddings, globalAdministrators, new ProjectAuthorizationService(repository, globalAdministrators), logger)
    {
    }

    public Task<ProjectRecord> CreateProjectAsync(CreateProjectRequest request, string actorId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            throw new DomainException("INVALID_PROJECT_NAME", "Project name is required.");
        }

        if (string.IsNullOrWhiteSpace(actorId))
        {
            throw new DomainException("ACTOR_IDENTITY_REQUIRED", "A stable authenticated actor identity is required.");
        }

        return repository.CreateProjectAsync(request with { Name = request.Name.Trim() }, actorId, cancellationToken);
    }

    public Task<IReadOnlyList<ProjectDirectoryRecord>> ListProjectDirectoryAsync(string actorId, CancellationToken cancellationToken) =>
        repository.ListProjectDirectoryAsync(actorId, globalAdministrators.IsAdministrator(actorId), cancellationToken);

    public async Task<IReadOnlyList<ProjectRecord>> ListAuthorizedProjectsAsync(string actorId, CancellationToken cancellationToken)
    {
        var directory = await repository.ListProjectDirectoryAsync(actorId, globalAdministrators.IsAdministrator(actorId), cancellationToken);
        var allowedIds = directory
            .Where(project => project.IsGlobalAdministrator || ProjectRoles.IsValid(project.Role))
            .Select(project => project.Id)
            .ToHashSet();
        return (await repository.ListProjectsAsync(cancellationToken)).Where(project => allowedIds.Contains(project.Id)).ToList();
    }

    public async Task<ProjectActivitySummaryResponse> GetProjectActivitySummaryAsync(int hours, string actorId, string? displayName, CancellationToken cancellationToken)
    {
        if (hours is < 1 or > 8760)
        {
            throw new DomainException("INVALID_ACTIVITY_WINDOW", "Activity window must be between 1 and 8760 hours.");
        }

        var to = DateTimeOffset.UtcNow;
        if (!string.IsNullOrWhiteSpace(displayName))
        {
            await repository.UpsertActorProfileAsync(actorId, displayName.Trim(), to, cancellationToken);
        }
        var from = to.AddHours(-hours);
        var directory = await repository.ListProjectDirectoryAsync(actorId, globalAdministrators.IsAdministrator(actorId), cancellationToken);
        var roleByProject = directory.ToDictionary(project => project.Id);
        var projects = (await repository.GetProjectActivitySummaryAsync(from, to, cancellationToken))
            .Where(project => roleByProject.TryGetValue(project.Project.Id, out var access) && (access.IsGlobalAdministrator || ProjectRoles.IsValid(access.Role)))
            .ToList();
        var globalActorIds = globalAdministrators.ActorIds;
        var globalDisplayNames = await repository.GetActorDisplayNamesAsync(globalActorIds, cancellationToken);
        var globalProjectAdministrators = globalActorIds
            .Select(globalActorId => new ProjectAdministrator(
                globalActorId,
                globalDisplayNames.GetValueOrDefault(globalActorId),
                false,
                true))
            .ToList();
        var enrichedProjects = projects
            .Select(project =>
            {
                var isProjectOwner = roleByProject.GetValueOrDefault(project.Project.Id)?.Role == ProjectRoles.Owner;
                var administrators = project.Administrators.ToDictionary(administrator => administrator.ActorId, StringComparer.Ordinal);
                foreach (var globalAdministrator in globalProjectAdministrators)
                {
                    if (administrators.TryGetValue(globalAdministrator.ActorId, out var existing))
                    {
                        administrators[globalAdministrator.ActorId] = existing with
                        {
                            DisplayName = existing.DisplayName ?? globalAdministrator.DisplayName,
                            IsGlobalAdministrator = true
                        };
                    }
                    else
                    {
                        administrators[globalAdministrator.ActorId] = globalAdministrator;
                    }
                }

                return project with
                {
                    CanManageAdministrators = globalAdministrators.IsAdministrator(actorId) || isProjectOwner,
                    CanDeleteProject = globalAdministrators.IsAdministrator(actorId) || isProjectOwner,
                    Administrators = administrators.Values.ToList()
                };
            })
            .ToList();
        return new ProjectActivitySummaryResponse(from, to, globalAdministrators.IsAdministrator(actorId), enrichedProjects);
    }

    public async Task<ProjectAdministrator> AddProjectAdministratorAsync(Guid projectId, string actorId, string addedByActorId, CancellationToken cancellationToken)
    {
        var normalizedActorId = NormalizeActorId(actorId);
        var member = await repository.SetProjectMemberRoleAsync(
            projectId,
            normalizedActorId,
            ProjectRoles.Owner,
            addedByActorId,
            globalAdministrators.IsAdministrator(addedByActorId),
            cancellationToken);
        return new ProjectAdministrator(member.ActorId, member.DisplayName, true, globalAdministrators.IsAdministrator(member.ActorId));
    }

    public Task RemoveProjectAdministratorAsync(Guid projectId, string actorId, string removedByActorId, CancellationToken cancellationToken)
    {
        var normalizedActorId = NormalizeActorId(actorId);
        return repository.RemoveProjectMemberAsync(
            projectId,
            normalizedActorId,
            removedByActorId,
            globalAdministrators.IsAdministrator(removedByActorId),
            cancellationToken);
    }

    public Task<IReadOnlyList<ProjectAdministratorCandidate>> SearchProjectAdministratorCandidatesAsync(Guid projectId, string query, string requestedByActorId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Trim().Length < 2)
        {
            throw new DomainException("INVALID_ADMINISTRATOR_QUERY", "Administrator search query must contain at least two characters.");
        }

        var normalizedQuery = query.Trim();
        if (normalizedQuery.Length > 200)
        {
            throw new DomainException("INVALID_ADMINISTRATOR_QUERY", "Administrator search query must not exceed 200 characters.");
        }

        return repository.SearchProjectAdministratorCandidatesAsync(
            projectId,
            normalizedQuery,
            requestedByActorId,
            globalAdministrators.IsAdministrator(requestedByActorId),
            cancellationToken);
    }

    public Task<ProjectDeletionResult> DeleteProjectAsync(Guid projectId, string actorId, CancellationToken cancellationToken)
    {
        return DeleteProjectAuthorizedAsync(projectId, actorId, cancellationToken);
    }

    private async Task<ProjectDeletionResult> DeleteProjectAuthorizedAsync(Guid projectId, string actorId, CancellationToken cancellationToken)
    {
        await authorization.RequireAdminAsync(projectId, actorId, cancellationToken);
        return await repository.DeleteProjectAsync(projectId, actorId, globalAdministrators.IsAdministrator(actorId), cancellationToken);
    }

    public Task<ProjectAccessRequestRecord> CreateProjectAccessRequestAsync(Guid projectId, string actorId, CreateProjectAccessRequest request, CancellationToken cancellationToken)
    {
        var role = NormalizeRequestableRole(request.RequestedRole);
        var message = NormalizeOptionalText(request.Message, 1000, "INVALID_ACCESS_REQUEST_MESSAGE", "Access request message must not exceed 1000 characters.");
        return repository.CreateProjectAccessRequestAsync(projectId, actorId, role, message, cancellationToken);
    }

    public Task<ProjectAccessRequestRecord?> GetMyProjectAccessRequestAsync(Guid projectId, string actorId, CancellationToken cancellationToken) =>
        repository.GetMyProjectAccessRequestAsync(projectId, actorId, cancellationToken);

    public Task WithdrawProjectAccessRequestAsync(Guid projectId, Guid requestId, string actorId, CancellationToken cancellationToken) =>
        repository.WithdrawProjectAccessRequestAsync(projectId, requestId, actorId, cancellationToken);

    public Task<IReadOnlyList<ProjectAccessRequestRecord>> ListProjectAccessRequestsAsync(Guid projectId, string? status, string actorId, CancellationToken cancellationToken)
    {
        var normalizedStatus = string.IsNullOrWhiteSpace(status) ? "pending" : status.Trim().ToLowerInvariant();
        if (normalizedStatus is not ("pending" or "approved" or "rejected" or "withdrawn"))
            throw new DomainException("INVALID_ACCESS_REQUEST_STATUS", "Access request status is invalid.");
        return repository.ListProjectAccessRequestsAsync(projectId, normalizedStatus, actorId, globalAdministrators.IsAdministrator(actorId), cancellationToken);
    }

    public Task<ProjectAccessRequestRecord> ReviewProjectAccessRequestAsync(Guid projectId, Guid requestId, ReviewProjectAccessRequest request, string actorId, CancellationToken cancellationToken)
    {
        var decision = request.Decision?.Trim().ToLowerInvariant() ?? string.Empty;
        if (decision is not ("approved" or "rejected")) throw new DomainException("INVALID_ACCESS_REQUEST_DECISION", "Decision must be approved or rejected.");
        var role = decision == "approved" ? NormalizeRequestableRole(request.Role) : null;
        var comment = NormalizeOptionalText(request.Comment, 1000, "INVALID_ACCESS_REQUEST_COMMENT", "Access request review comment must not exceed 1000 characters.");
        return repository.ReviewProjectAccessRequestAsync(projectId, requestId, decision, role, comment, actorId, globalAdministrators.IsAdministrator(actorId), cancellationToken);
    }

    public Task<IReadOnlyList<ProjectMemberRecord>> ListProjectMembersAsync(Guid projectId, string actorId, CancellationToken cancellationToken) =>
        repository.ListProjectMembersAsync(projectId, actorId, globalAdministrators.IsAdministrator(actorId), cancellationToken);

    public Task<ProjectMemberRecord> SetProjectMemberRoleAsync(Guid projectId, string memberActorId, SetProjectMemberRoleRequest request, string actorId, CancellationToken cancellationToken)
    {
        var role = NormalizeProjectRole(request.Role);
        return repository.SetProjectMemberRoleAsync(projectId, NormalizeActorId(memberActorId), role, actorId, globalAdministrators.IsAdministrator(actorId), cancellationToken);
    }

    public Task RemoveProjectMemberAsync(Guid projectId, string memberActorId, string actorId, CancellationToken cancellationToken) =>
        repository.RemoveProjectMemberAsync(projectId, NormalizeActorId(memberActorId), actorId, globalAdministrators.IsAdministrator(actorId), cancellationToken);

    public async Task<MemoryWriteResult> ReportAsync(Guid projectId, ReportMemoryRequest request, string actorId, CancellationToken cancellationToken)
    {
        await authorization.RequireWriteAsync(projectId, actorId, cancellationToken);
        var agentName = ResolveAgentName(request.AgentName, request.CreatedBy);
        Validate(request.Type, request.Title, request.Summary, request.CodeReferences, agentName, actorId);
        var normalized = request with
        {
            Type = request.Type.Trim().ToLowerInvariant(),
            Title = request.Title.Trim(),
            Summary = request.Summary.Trim(),
            CreatedBy = agentName,
            AgentName = agentName
        };
        var contentText = CreateContentText(normalized.Title, normalized.Summary, normalized.Details, normalized.CodeReferences);
        var memory = await repository.CreateMemoryAsync(projectId, normalized, contentText, actorId, globalAdministrators.IsAdministrator(actorId), cancellationToken);
        return new MemoryWriteResult(memory, "pending");
    }

    public async Task<MemoryWriteResult> ReviseAsync(Guid memoryId, ReviseMemoryRequest request, string actorId, CancellationToken cancellationToken)
    {
        var agentName = ResolveAgentName(request.AgentName, request.CreatedBy);
        Validate("feature", "revision", request.Summary, request.CodeReferences, agentName, actorId);
        var current = await repository.GetMemoryAsync(memoryId, cancellationToken)
            ?? throw new DomainException("MEMORY_NOT_FOUND", $"Memory '{memoryId}' was not found.");
        await authorization.RequireWriteAsync(current.ProjectId, actorId, cancellationToken);
        var normalized = request with { Summary = request.Summary.Trim(), CreatedBy = agentName, AgentName = agentName };
        var contentText = CreateContentText(current.Title, normalized.Summary, normalized.Details, normalized.CodeReferences);
        var memory = await repository.ReviseMemoryAsync(
            memoryId,
            normalized,
            contentText,
            actorId,
            globalAdministrators.IsAdministrator(actorId),
            cancellationToken);
        return new MemoryWriteResult(memory, "pending");
    }

    public Task<MemoryDeletionResult> DeleteAsync(Guid memoryId, string actorId, string? reason, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(actorId))
        {
            throw new DomainException("ACTOR_IDENTITY_REQUIRED", "A stable authenticated actor identity is required.");
        }

        return DeleteMemoryAuthorizedAsync(memoryId, actorId, reason, cancellationToken);
    }

    private async Task<MemoryDeletionResult> DeleteMemoryAuthorizedAsync(Guid memoryId, string actorId, string? reason, CancellationToken cancellationToken)
    {
        var current = await repository.GetMemoryAsync(memoryId, cancellationToken)
            ?? throw new DomainException("MEMORY_NOT_FOUND", $"Memory '{memoryId}' was not found.");
        await authorization.RequireAdminAsync(current.ProjectId, actorId, cancellationToken);
        var normalizedReason = NormalizeOptionalText(reason, 1000, "INVALID_DELETION_REASON", "Deletion reason must not exceed 1000 characters.");
        return await repository.DeleteMemoryAsync(
            memoryId,
            actorId,
            globalAdministrators.IsAdministrator(actorId),
            normalizedReason,
            cancellationToken);
    }

    public async Task<MemoryRecord> GetAsync(Guid memoryId, string actorId, CancellationToken cancellationToken)
    {
        var memory = await repository.GetMemoryAsync(memoryId, cancellationToken)
            ?? throw new DomainException("MEMORY_NOT_FOUND", $"Memory '{memoryId}' was not found.");
        await authorization.RequireReadAsync(memory.ProjectId, actorId, cancellationToken);
        var feedbackSummary = await repository.GetFeedbackSummaryAsync(memory.MemoryId, memory.Version, cancellationToken);
        return memory with { FeedbackSummary = feedbackSummary };
    }

    public async Task<IReadOnlyList<MemoryTitleMatch>> FindByTitleAsync(Guid projectId, string title, string actorId, CancellationToken cancellationToken)
    {
        await authorization.RequireReadAsync(projectId, actorId, cancellationToken);
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new DomainException("INVALID_MEMORY_TITLE", "Memory title is required.");
        }

        var matches = await repository.FindMemoriesByTitleAsync(projectId, title.Trim(), cancellationToken);
        await TryIncrementSearchCountAsync(projectId, cancellationToken);
        return matches;
    }

    public async Task<IReadOnlyList<MemorySearchResult>> SearchAsync(Guid projectId, string query, string? type, int limit, string actorId, CancellationToken cancellationToken)
    {
        await authorization.RequireReadAsync(projectId, actorId, cancellationToken);
        if (string.IsNullOrWhiteSpace(query))
        {
            throw new DomainException("INVALID_SEARCH_QUERY", "Search query is required.");
        }

        if (limit is < 1 or > 100)
        {
            throw new DomainException("INVALID_LIMIT", "Search limit must be between 1 and 100.");
        }

        var embedding = await TryCreateEmbeddingAsync(query.Trim(), cancellationToken);
        var hits = await searchIndex.SearchAsync(projectId, query.Trim(), type, limit, embedding, cancellationToken);
        var memories = await repository.GetMemoriesAsync(hits.Select(hit => hit.MemoryId).ToList(), cancellationToken);
        var memoryById = memories.ToDictionary(memory => memory.MemoryId);
        var feedbackByMemoryId = await repository.GetCurrentFeedbackSummariesAsync(memoryById.Keys.ToList(), cancellationToken);
        var results = hits
            .Where(hit => memoryById.ContainsKey(hit.MemoryId))
            .Select(hit => new MemorySearchResult(memoryById[hit.MemoryId], hit.Score, feedbackByMemoryId[hit.MemoryId]))
            .ToList();
        await TryIncrementSearchCountAsync(projectId, cancellationToken);

        return results;
    }

    private async Task TryIncrementSearchCountAsync(Guid projectId, CancellationToken cancellationToken)
    {
        try
        {
            await repository.IncrementSearchCountAsync(projectId, DateTimeOffset.UtcNow, cancellationToken);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Failed to record search activity for project {ProjectId}.", projectId);
        }
    }

    public Task<MemoryFeedbackResult> SubmitFeedbackAsync(Guid memoryId, int version, string actorId, MemoryFeedbackRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(actorId))
        {
            throw new DomainException("ACTOR_IDENTITY_REQUIRED", "A stable authenticated actor identity is required.");
        }

        if (version < 1)
        {
            throw new DomainException("INVALID_MEMORY_VERSION", "Memory version must be greater than zero.");
        }

        var sentiment = request.Sentiment?.Trim().ToLowerInvariant() ?? string.Empty;
        var reason = request.Reason?.Trim().ToLowerInvariant() ?? string.Empty;
        if (sentiment is not ("useful" or "not_useful"))
        {
            throw new DomainException("INVALID_FEEDBACK_SENTIMENT", "Feedback sentiment must be useful or not_useful.");
        }

        var validReason = sentiment == "useful"
            ? reason == "useful"
            : reason is "incorrect" or "stale" or "irrelevant" or "missing_evidence";
        if (!validReason)
        {
            throw new DomainException("INVALID_FEEDBACK_REASON", "Useful feedback requires reason useful; not_useful feedback requires incorrect, stale, irrelevant, or missing_evidence.");
        }

        return SubmitFeedbackAuthorizedAsync(memoryId, version, actorId, request with { Sentiment = sentiment, Reason = reason }, cancellationToken);
    }

    private async Task<MemoryFeedbackResult> SubmitFeedbackAuthorizedAsync(Guid memoryId, int version, string actorId, MemoryFeedbackRequest request, CancellationToken cancellationToken)
    {
        var memory = await repository.GetMemoryAsync(memoryId, cancellationToken)
            ?? throw new DomainException("MEMORY_NOT_FOUND", $"Memory '{memoryId}' was not found.");
        await authorization.RequireReadAsync(memory.ProjectId, actorId, cancellationToken);
        var comment = NormalizeOptionalText(request.Comment, 2000, "INVALID_FEEDBACK_COMMENT", "Feedback comment must not exceed 2000 characters.");
        var searchQuery = NormalizeOptionalText(request.SearchQuery, 2000, "INVALID_FEEDBACK_QUERY", "Feedback search query must not exceed 2000 characters.");
        return await repository.UpsertFeedbackAsync(memoryId, version, actorId, globalAdministrators.IsAdministrator(actorId), request with
        {
            Sentiment = request.Sentiment,
            Reason = request.Reason,
            Comment = comment,
            SearchQuery = searchQuery
        }, cancellationToken);
    }

    public Task<MemoryFeedbackSummary> DeleteFeedbackAsync(Guid memoryId, int version, string actorId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(actorId))
        {
            throw new DomainException("ACTOR_IDENTITY_REQUIRED", "A stable authenticated actor identity is required.");
        }

        return DeleteFeedbackAuthorizedAsync(memoryId, version, actorId, cancellationToken);
    }

    private async Task<MemoryFeedbackSummary> DeleteFeedbackAuthorizedAsync(Guid memoryId, int version, string actorId, CancellationToken cancellationToken)
    {
        var memory = await repository.GetMemoryAsync(memoryId, cancellationToken)
            ?? throw new DomainException("MEMORY_NOT_FOUND", $"Memory '{memoryId}' was not found.");
        await authorization.RequireReadAsync(memory.ProjectId, actorId, cancellationToken);
        return await repository.DeleteFeedbackAsync(memoryId, version, actorId, globalAdministrators.IsAdministrator(actorId), cancellationToken);
    }

    public async Task<MemoryFeedbackSummary> GetFeedbackSummaryAsync(Guid memoryId, int version, string actorId, CancellationToken cancellationToken)
    {
        var memory = await repository.GetMemoryAsync(memoryId, cancellationToken)
            ?? throw new DomainException("MEMORY_NOT_FOUND", $"Memory '{memoryId}' was not found.");
        await authorization.RequireReadAsync(memory.ProjectId, actorId, cancellationToken);
        return await repository.GetFeedbackSummaryAsync(memoryId, version, cancellationToken);
    }

    public async Task<ReindexResult> ReindexAsync(string actorId, CancellationToken cancellationToken)
    {
        authorization.RequireGlobalAdministrator(actorId);
        var queued = await repository.QueueCurrentMemoriesForIndexingAsync(cancellationToken);
        return new ReindexResult(queued, 0, queued);
    }

    private async Task<ReadOnlyMemory<float>?> TryCreateEmbeddingAsync(string text, CancellationToken cancellationToken)
    {
        try
        {
            return await embeddings.CreateAsync(text, cancellationToken);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Embedding generation failed; continuing without a vector.");
            return null;
        }
    }

    private async Task<string> TryIndexAsync(MemoryRecord memory, ReadOnlyMemory<float>? embedding, CancellationToken cancellationToken)
    {
        try
        {
            await searchIndex.UpsertAsync(memory, embedding, cancellationToken);
            return "complete";
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Search indexing failed for memory {MemoryId} version {Version}.", memory.MemoryId, memory.Version);
            return "pending";
        }
    }

    private static string CreateContentText(string title, string summary, JsonElement? details, IReadOnlyList<CodeReference> references)
    {
        var symbols = string.Join(' ', references.Select(reference => reference.Symbol).Where(symbol => !string.IsNullOrWhiteSpace(symbol)));
        return $"{title}\n{summary}\n{JsonSerializer.Serialize(details, JsonOptions)}\n{symbols}";
    }

    private static string? NormalizeOptionalText(string? value, int maximumLength, string code, string message)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var normalized = value.Trim();
        if (normalized.Length > maximumLength) throw new DomainException(code, message);
        return normalized;
    }

    private static string NormalizeActorId(string actorId)
    {
        if (string.IsNullOrWhiteSpace(actorId))
        {
            throw new DomainException("INVALID_ACTOR_ID", "Administrator actor ID is required.");
        }

        var normalized = actorId.Trim();
        var separator = normalized.IndexOf(':');
        if (normalized.Length > 500 || separator <= 0 || separator == normalized.Length - 1)
        {
            throw new DomainException("INVALID_ACTOR_ID", "Administrator actor ID must use the format <tenantId>:<subjectId>.");
        }

        return normalized;
    }

    private static string NormalizeRequestableRole(string? role)
    {
        var normalized = role?.Trim().ToLowerInvariant();
        return normalized is ProjectRoles.Reader or ProjectRoles.Editor
            ? normalized
            : throw new DomainException("INVALID_PROJECT_ROLE", "Requested role must be reader or editor.");
    }

    private static string NormalizeProjectRole(string? role)
    {
        var normalized = role?.Trim().ToLowerInvariant();
        return ProjectRoles.IsValid(normalized)
            ? normalized!
            : throw new DomainException("INVALID_PROJECT_ROLE", "Project role must be owner, editor, or reader.");
    }

    private static string ResolveAgentName(string? agentName, string? createdBy)
    {
        var value = !string.IsNullOrWhiteSpace(agentName) ? agentName : createdBy;
        if (string.IsNullOrWhiteSpace(value)) throw new DomainException("INVALID_AGENT_NAME", "AgentName is required; createdBy is accepted for backward compatibility.");
        var normalized = value.Trim();
        if (normalized.Length > 200) throw new DomainException("INVALID_AGENT_NAME", "AgentName must not exceed 200 characters.");
        return normalized;
    }

    private static void Validate(string type, string title, string summary, IReadOnlyList<CodeReference> references, string agentName, string actorId)
    {
        if (type.Trim().ToLowerInvariant() is not ("feature" or "api" or "decision"))
        {
            throw new DomainException("INVALID_MEMORY_TYPE", "Memory type must be feature, api, or decision.");
        }

        if (string.IsNullOrWhiteSpace(title)) throw new DomainException("INVALID_MEMORY_TITLE", "Memory title is required.");
        if (string.IsNullOrWhiteSpace(summary)) throw new DomainException("INVALID_MEMORY_SUMMARY", "Memory summary is required.");
        if (string.IsNullOrWhiteSpace(agentName)) throw new DomainException("INVALID_AGENT_NAME", "AgentName is required.");
        if (string.IsNullOrWhiteSpace(actorId)) throw new DomainException("ACTOR_IDENTITY_REQUIRED", "A stable authenticated actor identity is required.");
        foreach (var reference in references)
        {
            if (string.IsNullOrWhiteSpace(reference.Path) || reference.StartLine < 1 || reference.EndLine < reference.StartLine)
            {
                throw new DomainException("INVALID_CODE_REFERENCE", "Code references must have a path and valid line range.");
            }
        }
    }
}