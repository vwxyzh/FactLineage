using FactLineage.Cloud.Api.Application;
using FactLineage.Cloud.Api.Configuration;
using FactLineage.Cloud.Api.Domain;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace FactLineage.Cloud.Api.Tests;

public sealed class MemoryApplicationTests
{
    [Fact]
    public async Task CreateProject_ForwardsAuthenticatedActorAsInitialOwner()
    {
        var repository = new FakeRepository();
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        await application.CreateProjectAsync(
            new CreateProjectRequest(" Project ", null),
            "tenant:owner",
            CancellationToken.None);

        Assert.Equal("tenant:owner", repository.LastProjectActorId);
        Assert.Equal("Project", repository.LastProjectRequest!.Name);
    }

    [Fact]
    public async Task Report_PersistsMemoryWithoutCallingEmbeddingOrSearchIndex()
    {
        var repository = new FakeRepository();
        var search = new FakeSearchIndex { ThrowOnUpsert = true };
        var embeddings = new FakeEmbeddingService();
        var application = new MemoryApplication(repository, search, embeddings, CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        var result = await application.ReportAsync(
            repository.ProjectId,
            new ReportMemoryRequest("feature", "Login", "Issues a token.", null, [new CodeReference("Login.cs", "Login", 1, 2)], "test"),
            "tenant:actor",
            CancellationToken.None);

        Assert.Equal("pending", result.IndexingStatus);
        Assert.Equal(result.Memory, await repository.GetMemoryAsync(result.Memory.MemoryId, CancellationToken.None));
        Assert.Equal(0, embeddings.CallCount);
        Assert.Equal(0, search.UpsertCallCount);
    }

    [Fact]
    public async Task Search_UsesKeywordQueryWhenEmbeddingFails()
    {
        var repository = new FakeRepository { NeedsReview = true };
        var memory = await repository.CreateMemoryAsync(
            repository.ProjectId,
            new ReportMemoryRequest("feature", "Login", "Issues a token.", null, [new CodeReference("Login.cs", "Login", 1, 2)], "test"),
            "Login Issues a token",
            "tenant:actor",
            CancellationToken.None);
        var search = new FakeSearchIndex { SearchHits = [new SearchHit(memory.MemoryId, 0.75)] };
        var application = new MemoryApplication(repository, search, new ThrowingEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        var result = Assert.Single(await application.SearchAsync(repository.ProjectId, "authentication", null, 10, CancellationToken.None));

        Assert.Equal(memory.MemoryId, result.Memory.MemoryId);
        Assert.Null(search.LastSearchEmbedding);
        Assert.Equal(0.75, result.Score);
        Assert.True(result.FeedbackSummary.NeedsReview);
        Assert.Equal(1, result.FeedbackSummary.StaleCount);
        Assert.Equal(1, repository.SearchCount);
    }

    [Fact]
    public async Task Search_ReturnsResultsWhenActivityCounterFails()
    {
        var repository = new FakeRepository { ThrowOnSearchCount = true };
        var memory = await repository.CreateMemoryAsync(
            repository.ProjectId,
            new ReportMemoryRequest("feature", "Search", "Search result.", null, [], AgentName: "test"),
            "Search Search result",
            "tenant:actor",
            CancellationToken.None);
        var search = new FakeSearchIndex { SearchHits = [new SearchHit(memory.MemoryId, 0.5)] };
        var application = new MemoryApplication(repository, search, new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        var result = await application.SearchAsync(repository.ProjectId, "search", null, 10, CancellationToken.None);

        Assert.Single(result);
        Assert.Equal(memory.MemoryId, result[0].Memory.MemoryId);
    }

    [Fact]
    public async Task FindByTitle_TrimsAndReturnsAllCaseInsensitiveMatches()
    {
        var repository = new FakeRepository();
        var first = await repository.CreateMemoryAsync(
            repository.ProjectId,
            new ReportMemoryRequest("feature", "Login Flow", "First.", null, [], AgentName: "test"),
            "Login Flow First",
            "tenant:actor",
            CancellationToken.None);
        var second = await repository.CreateMemoryAsync(
            repository.ProjectId,
            new ReportMemoryRequest("decision", "login flow", "Second.", null, [], AgentName: "test"),
            "login flow Second",
            "tenant:actor",
            CancellationToken.None);
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        var matches = await application.FindByTitleAsync(repository.ProjectId, "  LOGIN FLOW  ", CancellationToken.None);

        Assert.Equal(2, matches.Count);
        Assert.Contains(matches, match => match.MemoryId == first.MemoryId);
        Assert.Contains(matches, match => match.MemoryId == second.MemoryId);
        Assert.Equal("LOGIN FLOW", repository.LastTitleQuery);
        Assert.Equal(1, repository.SearchCount);
    }

    [Fact]
    public async Task FindByTitle_RejectsEmptyTitle()
    {
        var repository = new FakeRepository();
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        var exception = await Assert.ThrowsAsync<DomainException>(() =>
            application.FindByTitleAsync(repository.ProjectId, "  ", CancellationToken.None));

        Assert.Equal("INVALID_MEMORY_TITLE", exception.Code);
        Assert.Equal(0, repository.SearchCount);
    }

    [Fact]
    public async Task GetProjectActivitySummary_UsesRequestedWindow()
    {
        var repository = new FakeRepository();
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        var result = await application.GetProjectActivitySummaryAsync(24, "tenant:member", CancellationToken.None);

        Assert.InRange(result.To - result.From, TimeSpan.FromHours(24), TimeSpan.FromHours(24));
        Assert.False(result.CanDeleteProjects);
        Assert.NotNull(repository.LastActivityFrom);
        Assert.Equal(result.From, repository.LastActivityFrom);
        Assert.Equal(result.To, repository.LastActivityTo);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8761)]
    public async Task GetProjectActivitySummary_RejectsInvalidWindow(int hours)
    {
        var application = new MemoryApplication(new FakeRepository(), new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        var exception = await Assert.ThrowsAsync<DomainException>(() =>
            application.GetProjectActivitySummaryAsync(hours, "tenant:member", CancellationToken.None));

        Assert.Equal("INVALID_ACTIVITY_WINDOW", exception.Code);
    }

    [Fact]
    public async Task GetProjectActivitySummary_ExposesDeleteCapabilityOnlyToGlobalAdministrator()
    {
        var repository = new FakeRepository();
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(["tenant:administrator"]), NullLogger<MemoryApplication>.Instance);

        var administrator = await application.GetProjectActivitySummaryAsync(24, "tenant:administrator", CancellationToken.None);
        var member = await application.GetProjectActivitySummaryAsync(24, "tenant:member", CancellationToken.None);

        Assert.True(administrator.CanDeleteProjects);
        Assert.False(member.CanDeleteProjects);
    }

    [Fact]
    public async Task DeleteProject_AllowsOnlyConfiguredGlobalAdministrator()
    {
        var repository = new FakeRepository();
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(["tenant:administrator"]), NullLogger<MemoryApplication>.Instance);

        var result = await application.DeleteProjectAsync(repository.ProjectId, "tenant:administrator", CancellationToken.None);

        Assert.Equal(repository.ProjectId, result.ProjectId);
        Assert.Equal("tenant:administrator", repository.LastProjectDeletionActorId);
    }

    [Fact]
    public async Task DeleteProject_RejectsUnconfiguredActor()
    {
        var repository = new FakeRepository();
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        var exception = await Assert.ThrowsAsync<DomainException>(() =>
            application.DeleteProjectAsync(repository.ProjectId, "tenant:owner", CancellationToken.None));

        Assert.Equal("PROJECT_DELETE_FORBIDDEN", exception.Code);
        Assert.Null(repository.LastProjectDeletionActorId);
    }

    [Fact]
    public async Task Report_PersistsTrustedActorAndPrefersAgentName()
    {
        var application = new MemoryApplication(new FakeRepository(), new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        var result = await application.ReportAsync(
            Guid.NewGuid(),
            new ReportMemoryRequest("decision", "Identity", "Separates actor and agent.", null, [], "legacy-label", "GitHub Copilot"),
            "tenant:object-id",
            CancellationToken.None);

        Assert.Equal("tenant:object-id", result.Memory.ActorId);
        Assert.Equal("GitHub Copilot", result.Memory.AgentName);
        Assert.Equal("GitHub Copilot", result.Memory.CreatedBy);
    }

    [Fact]
    public async Task Report_AcceptsLegacyCreatedByAsAgentName()
    {
        var application = new MemoryApplication(new FakeRepository(), new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        var result = await application.ReportAsync(
            Guid.NewGuid(),
            new ReportMemoryRequest("feature", "Legacy", "Legacy author label.", null, [], "legacy-agent"),
            "tenant:object-id",
            CancellationToken.None);

        Assert.Equal("legacy-agent", result.Memory.AgentName);
        Assert.Equal("tenant:object-id", result.Memory.ActorId);
    }

    [Fact]
    public async Task Revise_PersistsCurrentTrustedActorAndAgentName()
    {
        var repository = new FakeRepository();
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);
        var original = await application.ReportAsync(
            repository.ProjectId,
            new ReportMemoryRequest("feature", "Versioned", "Version one.", null, [], AgentName: "First Agent"),
            "tenant:first-actor",
            CancellationToken.None);

        var revised = await application.ReviseAsync(
            original.Memory.MemoryId,
            new ReviseMemoryRequest("Version two.", null, [], AgentName: "Second Agent"),
            "tenant:first-actor",
            CancellationToken.None);

        Assert.Equal(2, revised.Memory.Version);
        Assert.Equal("Second Agent", revised.Memory.AgentName);
        Assert.Equal("tenant:first-actor", revised.Memory.ActorId);
    }

    [Theory]
    [InlineData("tenant:reporter", false)]
    [InlineData("tenant:owner", false)]
    [InlineData("tenant:editor", false)]
    [InlineData("tenant:administrator", true)]
    public async Task Revise_AllowsReporterProjectEditorsOrGlobalAdministrator(string revisingActorId, bool configureAsGlobalAdministrator)
    {
        var repository = new FakeRepository();
        var application = new MemoryApplication(
            repository,
            new FakeSearchIndex(),
            new FakeEmbeddingService(),
            CreateGlobalAdministrators(configureAsGlobalAdministrator ? [revisingActorId] : []),
            NullLogger<MemoryApplication>.Instance);
        var original = await application.ReportAsync(
            repository.ProjectId,
            new ReportMemoryRequest("feature", "Revise", "Version one.", null, [], AgentName: "Reporter"),
            "tenant:reporter",
            CancellationToken.None);

        var revised = await application.ReviseAsync(
            original.Memory.MemoryId,
            new ReviseMemoryRequest("Version two.", null, [], AgentName: "Reviser"),
            revisingActorId,
            CancellationToken.None);

        Assert.Equal(2, revised.Memory.Version);
        Assert.Equal(revisingActorId, revised.Memory.ActorId);
    }

    [Fact]
    public async Task Revise_RejectsActorWithoutEditPermission()
    {
        var repository = new FakeRepository();
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);
        var original = await application.ReportAsync(
            repository.ProjectId,
            new ReportMemoryRequest("feature", "Revise", "Version one.", null, [], AgentName: "Reporter"),
            "tenant:reporter",
            CancellationToken.None);

        var exception = await Assert.ThrowsAsync<DomainException>(() => application.ReviseAsync(
            original.Memory.MemoryId,
            new ReviseMemoryRequest("Version two.", null, [], AgentName: "Member"),
            "tenant:member",
            CancellationToken.None));

        Assert.Equal("MEMORY_REVISE_FORBIDDEN", exception.Code);
    }

    [Theory]
    [InlineData("tenant:reporter", false)]
    [InlineData("tenant:owner", false)]
    [InlineData("tenant:administrator", true)]
    public async Task Delete_AllowsReporterProjectOwnerOrGlobalAdministrator(string deletingActorId, bool configureAsGlobalAdministrator)
    {
        var repository = new FakeRepository();
        var application = new MemoryApplication(
            repository,
            new FakeSearchIndex(),
            new FakeEmbeddingService(),
            CreateGlobalAdministrators(configureAsGlobalAdministrator ? [deletingActorId] : []),
            NullLogger<MemoryApplication>.Instance);
        var original = await application.ReportAsync(
            repository.ProjectId,
            new ReportMemoryRequest("feature", "Delete", "Delete me.", null, [], AgentName: "Reporter"),
            "tenant:reporter",
            CancellationToken.None);

        var result = await application.DeleteAsync(original.Memory.MemoryId, deletingActorId, " no longer valid ", CancellationToken.None);

        Assert.Equal("pending", result.IndexingStatus);
        Assert.Equal("no longer valid", result.Reason);
        Assert.Null(await repository.GetMemoryAsync(original.Memory.MemoryId, CancellationToken.None));
    }

    [Fact]
    public async Task Delete_RejectsActorWithoutDeletePermission()
    {
        var repository = new FakeRepository();
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);
        var original = await application.ReportAsync(
            repository.ProjectId,
            new ReportMemoryRequest("feature", "Delete", "Delete me.", null, [], AgentName: "Reporter"),
            "tenant:reporter",
            CancellationToken.None);

        var exception = await Assert.ThrowsAsync<DomainException>(() =>
            application.DeleteAsync(original.Memory.MemoryId, "tenant:member", null, CancellationToken.None));

        Assert.Equal("MEMORY_DELETE_FORBIDDEN", exception.Code);
    }

    [Fact]
    public async Task SubmitFeedback_NormalizesAndForwardsAuthenticatedActor()
    {
        var repository = new FakeRepository();
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        var result = await application.SubmitFeedbackAsync(
            Guid.NewGuid(),
            2,
            "tenant:actor",
            new MemoryFeedbackRequest(" NOT_USEFUL ", " STALE ", "  verify source  ", "  original query  "),
            CancellationToken.None);

        Assert.Equal("tenant:actor", repository.LastActorId);
        Assert.Equal("not_useful", repository.LastFeedbackRequest!.Sentiment);
        Assert.Equal("stale", repository.LastFeedbackRequest.Reason);
        Assert.Equal("verify source", repository.LastFeedbackRequest.Comment);
        Assert.Equal("original query", repository.LastFeedbackRequest.SearchQuery);
        Assert.True(result.Summary.NeedsReview);
    }

    [Theory]
    [InlineData("useful", "stale")]
    [InlineData("not_useful", "useful")]
    [InlineData("not_useful", "unknown")]
    [InlineData("other", "useful")]
    public async Task SubmitFeedback_RejectsInvalidSentimentReasonPairs(string sentiment, string reason)
    {
        var application = new MemoryApplication(new FakeRepository(), new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        await Assert.ThrowsAsync<DomainException>(() => application.SubmitFeedbackAsync(
            Guid.NewGuid(),
            1,
            "tenant:actor",
            new MemoryFeedbackRequest(sentiment, reason),
            CancellationToken.None));
    }

    private sealed class FakeEmbeddingService : IEmbeddingService
    {
        public int CallCount { get; private set; }

        public Task<ReadOnlyMemory<float>> CreateAsync(string text, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult<ReadOnlyMemory<float>>(new float[] { 1, 0 });
        }
    }

    private sealed class ThrowingEmbeddingService : IEmbeddingService
    {
        public Task<ReadOnlyMemory<float>> CreateAsync(string text, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Embedding service unavailable.");
    }

    private sealed class FakeSearchIndex : IMemorySearchIndex
    {
        public bool ThrowOnUpsert { get; init; }
        public IReadOnlyList<SearchHit> SearchHits { get; init; } = [];
        public int UpsertCallCount { get; private set; }
        public ReadOnlyMemory<float>? LastSearchEmbedding { get; private set; }

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task UpsertAsync(MemoryRecord memory, ReadOnlyMemory<float>? embedding, CancellationToken cancellationToken)
        {
            UpsertCallCount++;
            return ThrowOnUpsert ? throw new InvalidOperationException("Index unavailable.") : Task.CompletedTask;
        }

        public Task DeleteAsync(Guid memoryId, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<SearchHit>> SearchAsync(Guid projectId, string query, string? type, int limit, ReadOnlyMemory<float>? embedding, CancellationToken cancellationToken)
        {
            LastSearchEmbedding = embedding;
            return Task.FromResult(SearchHits);
        }
    }

    private sealed class FakeRepository : IMemoryRepository
    {
        private readonly Dictionary<Guid, MemoryRecord> _memories = [];
        private readonly Dictionary<Guid, string> _reporterActorIds = [];
        public Guid ProjectId { get; } = Guid.NewGuid();
        public bool NeedsReview { get; init; }
        public bool ThrowOnSearchCount { get; init; }
        public string? LastProjectActorId { get; private set; }
        public CreateProjectRequest? LastProjectRequest { get; private set; }
        public string? LastActorId { get; private set; }
        public MemoryFeedbackRequest? LastFeedbackRequest { get; private set; }
        public int SearchCount { get; private set; }
        public DateTimeOffset? LastActivityFrom { get; private set; }
        public DateTimeOffset? LastActivityTo { get; private set; }
        public string? LastTitleQuery { get; private set; }
        public string? LastProjectDeletionActorId { get; private set; }

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<ProjectRecord> CreateProjectAsync(CreateProjectRequest request, string actorId, CancellationToken cancellationToken)
        {
            LastProjectRequest = request;
            LastProjectActorId = actorId;
            return Task.FromResult(new ProjectRecord(ProjectId, request.Name, request.RepositoryUrl, DateTimeOffset.UtcNow));
        }

        public Task<ProjectDeletionResult> DeleteProjectAsync(Guid projectId, string actorId, CancellationToken cancellationToken)
        {
            LastProjectDeletionActorId = actorId;
            var memoriesPending = _memories.Values.Count(memory => memory.ProjectId == projectId);
            foreach (var memoryId in _memories.Values.Where(memory => memory.ProjectId == projectId).Select(memory => memory.MemoryId).ToList())
            {
                _memories.Remove(memoryId);
            }

            return Task.FromResult(new ProjectDeletionResult(projectId, DateTimeOffset.UtcNow, actorId, memoriesPending, memoriesPending == 0 ? "complete" : "pending"));
        }

        public Task<IReadOnlyList<ProjectRecord>> ListProjectsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ProjectRecord>>([new ProjectRecord(ProjectId, "first", null, DateTimeOffset.UtcNow)]);

        public Task<IReadOnlyList<ProjectActivitySummary>> GetProjectActivitySummaryAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
        {
            LastActivityFrom = from;
            LastActivityTo = to;
            return Task.FromResult<IReadOnlyList<ProjectActivitySummary>>([]);
        }

        public Task IncrementSearchCountAsync(Guid projectId, DateTimeOffset occurredAt, CancellationToken cancellationToken)
        {
            SearchCount++;
            return ThrowOnSearchCount
                ? Task.FromException(new InvalidOperationException("Activity counter unavailable."))
                : Task.CompletedTask;
        }

        public Task<IReadOnlyList<MemoryTitleMatch>> FindMemoriesByTitleAsync(Guid projectId, string title, CancellationToken cancellationToken)
        {
            LastTitleQuery = title;
            return Task.FromResult<IReadOnlyList<MemoryTitleMatch>>(_memories.Values
                .Where(memory => memory.ProjectId == projectId && string.Equals(memory.Title.Trim(), title, StringComparison.OrdinalIgnoreCase))
                .OrderBy(memory => memory.CreatedAt)
                .ThenBy(memory => memory.MemoryId)
                .Select(memory => new MemoryTitleMatch(
                    memory.MemoryId,
                    memory.ProjectId,
                    memory.Type,
                    memory.Title,
                    memory.Version,
                    memory.Summary,
                    memory.CreatedAt))
                .ToList());
        }

        public Task<MemoryRecord> CreateMemoryAsync(Guid projectId, ReportMemoryRequest request, string contentText, string actorId, CancellationToken cancellationToken)
        {
            var memory = new MemoryRecord(Guid.NewGuid(), projectId, request.Type, request.Title, 1, request.Summary, request.Details, request.CodeReferences, contentText, request.AgentName!, DateTimeOffset.UtcNow, actorId);
            _memories[memory.MemoryId] = memory;
            _reporterActorIds[memory.MemoryId] = actorId;
            return Task.FromResult(memory);
        }

        public Task<MemoryRecord> ReviseMemoryAsync(Guid memoryId, ReviseMemoryRequest request, string contentText, string actorId, bool isGlobalAdministrator, CancellationToken cancellationToken)
        {
            var current = _memories[memoryId];
            if (_reporterActorIds[memoryId] != actorId && actorId is not ("tenant:owner" or "tenant:editor") && !isGlobalAdministrator)
            {
                throw new DomainException("MEMORY_REVISE_FORBIDDEN", "The actor cannot revise this memory.");
            }

            var revised = current with
            {
                Version = current.Version + 1,
                Summary = request.Summary,
                Details = request.Details,
                CodeReferences = request.CodeReferences,
                ContentText = contentText,
                CreatedBy = request.AgentName!,
                CreatedAt = DateTimeOffset.UtcNow,
                ActorId = actorId
            };
            _memories[memoryId] = revised;
            return Task.FromResult(revised);
        }

        public Task<MemoryDeletionResult> DeleteMemoryAsync(Guid memoryId, string actorId, bool isGlobalAdministrator, string? reason, CancellationToken cancellationToken)
        {
            if (!_memories.ContainsKey(memoryId))
            {
                throw new DomainException("MEMORY_NOT_FOUND", $"Memory '{memoryId}' was not found.");
            }

            if (_reporterActorIds[memoryId] != actorId && actorId != "tenant:owner" && !isGlobalAdministrator)
            {
                throw new DomainException("MEMORY_DELETE_FORBIDDEN", "The actor cannot delete this memory.");
            }

            _memories.Remove(memoryId);
            return Task.FromResult(new MemoryDeletionResult(memoryId, DateTimeOffset.UtcNow, actorId, reason, "pending"));
        }

        public Task<MemoryRecord?> GetMemoryAsync(Guid memoryId, CancellationToken cancellationToken) =>
            Task.FromResult(_memories.GetValueOrDefault(memoryId));

        public Task<IReadOnlyList<MemoryRecord>> GetMemoriesAsync(IReadOnlyList<Guid> memoryIds, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MemoryRecord>>(memoryIds.Where(_memories.ContainsKey).Select(id => _memories[id]).ToList());

        public Task<IReadOnlyList<MemoryRecord>> ListCurrentMemoriesAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MemoryRecord>>(_memories.Values.ToList());

        public Task<MemoryFeedbackResult> UpsertFeedbackAsync(Guid memoryId, int version, string actorId, MemoryFeedbackRequest request, CancellationToken cancellationToken)
        {
            LastActorId = actorId;
            LastFeedbackRequest = request;
            var needsReview = request.Reason is "incorrect" or "stale" or "missing_evidence";
            var summary = Summary(memoryId, version, needsReview);
            return Task.FromResult(new MemoryFeedbackResult(memoryId, version, request.Sentiment, request.Reason, request.Comment, DateTimeOffset.UtcNow, summary));
        }

        public Task<MemoryFeedbackSummary> DeleteFeedbackAsync(Guid memoryId, int version, string actorId, CancellationToken cancellationToken) =>
            Task.FromResult(Summary(memoryId, version, false));

        public Task<MemoryFeedbackSummary> GetFeedbackSummaryAsync(Guid memoryId, int version, CancellationToken cancellationToken) =>
            Task.FromResult(Summary(memoryId, version, NeedsReview));

        public Task<IReadOnlyDictionary<Guid, MemoryFeedbackSummary>> GetCurrentFeedbackSummariesAsync(IReadOnlyList<Guid> memoryIds, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<Guid, MemoryFeedbackSummary>>(memoryIds.ToDictionary(memoryId => memoryId, memoryId => Summary(memoryId, _memories[memoryId].Version, NeedsReview)));

        private static MemoryFeedbackSummary Summary(Guid memoryId, int version, bool needsReview) =>
            new(memoryId, version, 0, needsReview ? 1 : 0, 0, needsReview ? 1 : 0, 0, 0, needsReview);
    }

    private static GlobalAdministratorPolicy CreateGlobalAdministrators(string[]? actorIds = null) =>
        new(Options.Create(new CloudOptions
        {
            Authorization = new AuthorizationOptions
            {
                GlobalAdministratorActorIds = actorIds ?? []
            }
        }));
}