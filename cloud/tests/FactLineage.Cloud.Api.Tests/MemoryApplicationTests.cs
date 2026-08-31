using FactLineage.Cloud.Api.Application;
using FactLineage.Cloud.Api.Configuration;
using FactLineage.Cloud.Api.Domain;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace FactLineage.Cloud.Api.Tests;

public sealed class MemoryApplicationTests
{
    [Fact]
    public async Task ListProjectDirectory_ShowsPendingAccessRequestsOnlyToProjectAdministrator()
    {
        var repository = new FakeRepository();
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);
        await application.CreateProjectAccessRequestAsync(
            repository.ProjectId,
            "tenant:member",
            new CreateProjectAccessRequest("reader"),
            CancellationToken.None);

        var ownerProject = Assert.Single(await application.ListProjectDirectoryAsync("tenant:owner", CancellationToken.None));
        var readerProject = Assert.Single(await application.ListProjectDirectoryAsync("tenant:reader", CancellationToken.None));

        Assert.Equal(1, ownerProject.PendingAccessRequestCount);
        Assert.Equal(0, readerProject.PendingAccessRequestCount);
    }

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
    public async Task CreateProject_AllowsAnyAuthenticatedActor()
    {
        var repository = new FakeRepository();
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        var project = await application.CreateProjectAsync(new CreateProjectRequest("Project", null), "tenant:member", CancellationToken.None);

        Assert.Equal("Project", project.Name);
        Assert.Equal("tenant:member", repository.LastProjectActorId);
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
            "tenant:editor",
            CancellationToken.None);

        Assert.Equal("pending", result.IndexingStatus);
        Assert.Equal(result.Memory, await repository.GetMemoryAsync(result.Memory.MemoryId, CancellationToken.None));
        Assert.Equal(0, embeddings.CallCount);
        Assert.Equal(0, search.UpsertCallCount);
    }

    [Theory]
    [InlineData("tenant:reader", "PROJECT_READER_WRITE_FORBIDDEN")]
    [InlineData("tenant:member", "PROJECT_NOT_FOUND")]
    public async Task Report_RejectsActorsWithoutWriteAccess(string actorId, string expectedCode)
    {
        var application = new MemoryApplication(new FakeRepository(), new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        var exception = await Assert.ThrowsAsync<DomainException>(() => application.ReportAsync(
            Guid.NewGuid(),
            new ReportMemoryRequest("feature", "Denied", "Denied.", null, [], AgentName: "test"),
            actorId,
            CancellationToken.None));

        Assert.Equal(expectedCode, exception.Code);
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

        var result = Assert.Single(await application.SearchAsync(repository.ProjectId, "authentication", null, 10, null, "tenant:reader", CancellationToken.None));

        Assert.Equal(memory.MemoryId, result.Memory.MemoryId);
        Assert.Null(search.LastSearchEmbedding);
        Assert.Equal(0.75, result.Score);
        Assert.True(result.RankingScore < result.Score);
        Assert.True(result.FeedbackSummary.NeedsReview);
        Assert.Equal(1, result.FeedbackSummary.StaleCount);
        Assert.Equal(1, repository.SearchCount);
    }

    [Fact]
    public async Task Search_FiltersResultsBelowInclusiveMinimumScore()
    {
        var repository = new FakeRepository();
        var below = await repository.CreateMemoryAsync(
            repository.ProjectId,
            new ReportMemoryRequest("feature", "Below", "Below threshold.", null, [], AgentName: "test"),
            "Below threshold",
            "tenant:actor",
            CancellationToken.None);
        var boundary = await repository.CreateMemoryAsync(
            repository.ProjectId,
            new ReportMemoryRequest("feature", "Boundary", "At threshold.", null, [], AgentName: "test"),
            "At threshold",
            "tenant:actor",
            CancellationToken.None);
        var search = new FakeSearchIndex
        {
            SearchHits = [new SearchHit(below.MemoryId, 0.49), new SearchHit(boundary.MemoryId, 0.5)]
        };
        var application = new MemoryApplication(repository, search, new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        var result = await application.SearchAsync(repository.ProjectId, "threshold", null, 10, 0.5, "tenant:reader", CancellationToken.None);

        Assert.Collection(result, item => Assert.Equal(boundary.MemoryId, item.Memory.MemoryId));
    }

    [Fact]
    public async Task Search_ReranksCandidatesUsingQualityFeedbackAndPreservesProviderScore()
    {
        var repository = new FakeRepository();
        var penalized = await repository.CreateMemoryAsync(
            repository.ProjectId,
            new ReportMemoryRequest("feature", "Penalized", "Has stale feedback.", null, [], AgentName: "test"),
            "Has stale feedback",
            "tenant:actor",
            CancellationToken.None);
        var unpenalized = await repository.CreateMemoryAsync(
            repository.ProjectId,
            new ReportMemoryRequest("feature", "Unpenalized", "Has no feedback.", null, [], AgentName: "test"),
            "Has no feedback",
            "tenant:actor",
            CancellationToken.None);
        repository.FeedbackSummaries[penalized.MemoryId] = new MemoryFeedbackSummary(
            penalized.MemoryId, 1, 0, 3, 0, 3, 0, 0, true);
        var search = new FakeSearchIndex
        {
            SearchHits = [new SearchHit(penalized.MemoryId, 1), new SearchHit(unpenalized.MemoryId, 0.8)]
        };
        var application = new MemoryApplication(repository, search, new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        var results = await application.SearchAsync(repository.ProjectId, "quality", null, 1, null, "tenant:reader", CancellationToken.None);

        var result = Assert.Single(results);
        Assert.Equal(unpenalized.MemoryId, result.Memory.MemoryId);
        Assert.Equal(0.8, result.Score);
        Assert.Equal(result.Score, result.RankingScore);
        Assert.Equal(3, search.LastSearchLimit);
    }

    [Fact]
    public async Task Search_UsefulFeedbackReducesNegativePenalty()
    {
        var repository = new FakeRepository();
        var withoutUseful = await repository.CreateMemoryAsync(
            repository.ProjectId,
            new ReportMemoryRequest("feature", "Without useful", "Only negative feedback.", null, [], AgentName: "test"),
            "Only negative feedback",
            "tenant:actor",
            CancellationToken.None);
        var withUseful = await repository.CreateMemoryAsync(
            repository.ProjectId,
            new ReportMemoryRequest("feature", "With useful", "Mixed feedback.", null, [], AgentName: "test"),
            "Mixed feedback",
            "tenant:actor",
            CancellationToken.None);
        repository.FeedbackSummaries[withoutUseful.MemoryId] = new MemoryFeedbackSummary(
            withoutUseful.MemoryId, 1, 0, 3, 3, 0, 0, 0, true);
        repository.FeedbackSummaries[withUseful.MemoryId] = new MemoryFeedbackSummary(
            withUseful.MemoryId, 1, 10, 3, 3, 0, 0, 0, true);
        var search = new FakeSearchIndex
        {
            SearchHits = [new SearchHit(withoutUseful.MemoryId, 1), new SearchHit(withUseful.MemoryId, 1)]
        };
        var application = new MemoryApplication(repository, search, new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        var results = await application.SearchAsync(repository.ProjectId, "quality", null, 2, null, "tenant:reader", CancellationToken.None);

        Assert.Equal(withUseful.MemoryId, results[0].Memory.MemoryId);
        Assert.True(results[0].RankingScore > results[1].RankingScore);
        Assert.All(results, result => Assert.True(result.RankingScore <= result.Score));
    }

    [Fact]
    public async Task Search_DoesNotApplyQuerySpecificIrrelevantFeedbackToGlobalRanking()
    {
        var repository = new FakeRepository();
        var memory = await repository.CreateMemoryAsync(
            repository.ProjectId,
            new ReportMemoryRequest("feature", "Contextual", "Relevant for other queries.", null, [], AgentName: "test"),
            "Relevant for other queries",
            "tenant:actor",
            CancellationToken.None);
        repository.FeedbackSummaries[memory.MemoryId] = new MemoryFeedbackSummary(
            memory.MemoryId, 1, 0, 100, 0, 0, 100, 0, false);
        var search = new FakeSearchIndex { SearchHits = [new SearchHit(memory.MemoryId, 1)] };
        var application = new MemoryApplication(repository, search, new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        var result = Assert.Single(await application.SearchAsync(repository.ProjectId, "context", null, 1, null, "tenant:reader", CancellationToken.None));

        Assert.Equal(result.Score, result.RankingScore);
    }

    [Fact]
    public async Task Search_CapsQualityFeedbackPenaltyAtFortyPercent()
    {
        var repository = new FakeRepository();
        var memory = await repository.CreateMemoryAsync(
            repository.ProjectId,
            new ReportMemoryRequest("feature", "Poor quality", "Has substantial negative feedback.", null, [], AgentName: "test"),
            "Has substantial negative feedback",
            "tenant:actor",
            CancellationToken.None);
        repository.FeedbackSummaries[memory.MemoryId] = new MemoryFeedbackSummary(
            memory.MemoryId, 1, 0, 1000, 1000, 0, 0, 0, true);
        var search = new FakeSearchIndex { SearchHits = [new SearchHit(memory.MemoryId, 1)] };
        var application = new MemoryApplication(repository, search, new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        var result = Assert.Single(await application.SearchAsync(repository.ProjectId, "quality", null, 1, null, "tenant:reader", CancellationToken.None));

        Assert.Equal(0.6, result.RankingScore, precision: 10);
    }

    [Theory]
    [InlineData(-0.01)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public async Task Search_RejectsInvalidMinimumScore(double minScore)
    {
        var repository = new FakeRepository();
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        var exception = await Assert.ThrowsAsync<DomainException>(() => application.SearchAsync(
            repository.ProjectId,
            "search",
            null,
            10,
            minScore,
            "tenant:reader",
            CancellationToken.None));

        Assert.Equal("INVALID_MIN_SCORE", exception.Code);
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

        var result = await application.SearchAsync(repository.ProjectId, "search", null, 10, null, "tenant:reader", CancellationToken.None);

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

        var matches = await application.FindByTitleAsync(repository.ProjectId, "  LOGIN FLOW  ", "tenant:reader", CancellationToken.None);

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
            application.FindByTitleAsync(repository.ProjectId, "  ", "tenant:reader", CancellationToken.None));

        Assert.Equal("INVALID_MEMORY_TITLE", exception.Code);
        Assert.Equal(0, repository.SearchCount);
    }

    [Fact]
    public async Task GetProjectActivitySummary_UsesRequestedWindow()
    {
        var repository = new FakeRepository();
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        var result = await application.GetProjectActivitySummaryAsync(24, "tenant:owner", null, CancellationToken.None);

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
            application.GetProjectActivitySummaryAsync(hours, "tenant:member", null, CancellationToken.None));

        Assert.Equal("INVALID_ACTIVITY_WINDOW", exception.Code);
    }

    [Fact]
    public async Task GetProjectActivitySummary_ExposesDeleteCapabilityOnlyToProjectAdministrator()
    {
        var repository = new FakeRepository
        {
            ActivitySummaries = [new ProjectActivitySummary(
                new ProjectRecord(Guid.NewGuid(), "Project", null, DateTimeOffset.UtcNow),
                1, 1, 0, 0, 0, false, false,
                [new ProjectAdministrator("tenant:owner", "Owner", true, false)])]
        };
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(["tenant:administrator"]), NullLogger<MemoryApplication>.Instance);

        var owner = await application.GetProjectActivitySummaryAsync(24, "tenant:owner", null, CancellationToken.None);
        var globalAdministrator = await application.GetProjectActivitySummaryAsync(24, "tenant:administrator", null, CancellationToken.None);

        Assert.True(owner.CanDeleteProjects);
        Assert.False(globalAdministrator.CanDeleteProjects);
        Assert.False(Assert.Single(globalAdministrator.Projects).CanDeleteProject);
    }

    [Fact]
    public async Task GetProjectActivitySummary_ReturnsProjectAdministratorActorIds()
    {
        var repository = new FakeRepository
        {
            ActivitySummaries = [new ProjectActivitySummary(
                new ProjectRecord(Guid.NewGuid(), "Project", null, DateTimeOffset.UtcNow),
                1, 1, 0, 0, 0, false, false,
                [new ProjectAdministrator("tenant:owner", "Owner Name", true, false)])]
        };
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        var result = await application.GetProjectActivitySummaryAsync(24, "tenant:owner", null, CancellationToken.None);

        var owner = Assert.Single(Assert.Single(result.Projects).Administrators);
        Assert.Equal("tenant:owner", owner.ActorId);
        Assert.Equal("Owner Name", owner.DisplayName);
    }

    [Fact]
    public async Task GetProjectActivitySummary_AllowsGlobalAdministratorToViewOverviewWithoutProjectRole()
    {
        var repository = new FakeRepository
        {
            ActivitySummaries = [new ProjectActivitySummary(
                new ProjectRecord(Guid.NewGuid(), "Historical Project", null, DateTimeOffset.UtcNow),
                1, 1, 0, 0, 0, false, false,
                [new ProjectAdministrator("tenant:owner", "Owner Name", true, false)])],
            ActorDisplayNames = new Dictionary<string, string> { ["tenant:administrator"] = "Administrator Name" }
        };
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(["tenant:administrator"]), NullLogger<MemoryApplication>.Instance);

        var result = await application.GetProjectActivitySummaryAsync(24, "tenant:administrator", null, CancellationToken.None);

        var project = Assert.Single(result.Projects);
        Assert.Equal(1, project.TotalMemories);
        Assert.Equal("tenant:owner", Assert.Single(project.Administrators).ActorId);
        Assert.False(project.CanManageAdministrators);
        Assert.False(project.CanDeleteProject);
    }

    [Fact]
    public async Task GetProjectActivitySummary_RecordsCurrentActorDisplayName()
    {
        var repository = new FakeRepository();
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        await application.GetProjectActivitySummaryAsync(24, "tenant:owner", " Owner Name ", CancellationToken.None);

        Assert.Equal("tenant:owner", repository.LastProfileActorId);
        Assert.Equal("Owner Name", repository.LastProfileDisplayName);
    }

    [Fact]
    public async Task AccessRequest_ApprovalGrantsEditorAndEnablesReport()
    {
        var repository = new FakeRepository();
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);
        var request = await application.CreateProjectAccessRequestAsync(
            repository.ProjectId,
            "tenant:member",
            new CreateProjectAccessRequest("editor", "Need to report findings."),
            CancellationToken.None);

        var reviewed = await application.ReviewProjectAccessRequestAsync(
            repository.ProjectId,
            request.Id,
            new ReviewProjectAccessRequest("approved", "editor"),
            "tenant:owner",
            CancellationToken.None);
        var result = await application.ReportAsync(
            repository.ProjectId,
            new ReportMemoryRequest("feature", "Approved", "Approved write.", null, [], AgentName: "test"),
            "tenant:member",
            CancellationToken.None);

        Assert.Equal("approved", reviewed.Status);
        Assert.Equal("editor", reviewed.ReviewedRole);
        Assert.Equal("tenant:member", result.Memory.ActorId);
    }

    [Fact]
    public async Task AccessRequest_RejectsExistingMember()
    {
        var application = new MemoryApplication(new FakeRepository(), new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        var exception = await Assert.ThrowsAsync<DomainException>(() => application.CreateProjectAccessRequestAsync(
            Guid.NewGuid(),
            "tenant:reader",
            new CreateProjectAccessRequest("editor"),
            CancellationToken.None));

        Assert.Equal("ACCESS_REQUEST_MEMBERSHIP_EXISTS", exception.Code);
    }

    [Fact]
    public async Task GetProjectActivitySummary_AllowsProjectOwnerToManageAdministrators()
    {
        var repository = new FakeRepository
        {
            ActivitySummaries = [new ProjectActivitySummary(
                new ProjectRecord(Guid.NewGuid(), "Project", null, DateTimeOffset.UtcNow),
                1, 1, 0, 0, 0, false, false,
                [new ProjectAdministrator("tenant:owner", "Owner", true, false)])]
        };
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        var result = await application.GetProjectActivitySummaryAsync(24, "tenant:owner", null, CancellationToken.None);

        Assert.True(Assert.Single(result.Projects).CanManageAdministrators);
    }

    [Theory]
    [InlineData("tenant:owner", false)]
    [InlineData("tenant:global", true)]
    public async Task AddProjectAdministrator_AllowsProjectOwnerOrGlobalAdministrator(string callerActorId, bool isGlobalAdministrator)
    {
        var repository = new FakeRepository();
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(isGlobalAdministrator ? [callerActorId] : []), NullLogger<MemoryApplication>.Instance);

        var result = await application.AddProjectAdministratorAsync(repository.ProjectId, " tenant:new-admin ", callerActorId, CancellationToken.None);

        Assert.Equal("tenant:new-admin", result.ActorId);
        Assert.Contains("tenant:new-admin", repository.ProjectAdministratorActorIds);
    }

    [Fact]
    public async Task AddProjectAdministrator_RejectsNonAdministrator()
    {
        var repository = new FakeRepository();
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        var exception = await Assert.ThrowsAsync<DomainException>(() =>
            application.AddProjectAdministratorAsync(repository.ProjectId, "tenant:new-admin", "tenant:member", CancellationToken.None));

        Assert.Equal("PROJECT_ADMINISTRATOR_FORBIDDEN", exception.Code);
    }

    [Fact]
    public async Task SearchProjectAdministratorCandidates_FindsNamesAndExcludesExistingOwners()
    {
        var repository = new FakeRepository
        {
            ActorDisplayNames = new Dictionary<string, string>
            {
                ["tenant:owner"] = "Existing Owner",
                ["tenant:candidate"] = "Candidate Person",
                ["tenant:other"] = "Other Person"
            }
        };
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        var result = await application.SearchProjectAdministratorCandidatesAsync(repository.ProjectId, " candidate ", "tenant:owner", CancellationToken.None);

        var candidate = Assert.Single(result);
        Assert.Equal("tenant:candidate", candidate.ActorId);
        Assert.Equal("Candidate Person", candidate.DisplayName);
        Assert.Equal("candidate", repository.LastAdministratorQuery);
    }

    [Fact]
    public async Task SearchProjectAdministratorCandidates_AllowsGlobalAdministrator()
    {
        var repository = new FakeRepository
        {
            ActorDisplayNames = new Dictionary<string, string> { ["tenant:candidate"] = "Candidate Person" }
        };
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(["tenant:global"]), NullLogger<MemoryApplication>.Instance);

        var result = await application.SearchProjectAdministratorCandidatesAsync(repository.ProjectId, "Person", "tenant:global", CancellationToken.None);

        Assert.Single(result);
    }

    [Fact]
    public async Task GlobalAdministrator_RequiresProjectRoleForOtherGovernanceOperations()
    {
        var repository = new FakeRepository
        {
            ProjectAdministratorActorIds = ["tenant:owner-1", "tenant:owner-2", "tenant:owner-3"]
        };
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(["tenant:global"]), NullLogger<MemoryApplication>.Instance);

        var listMembers = await Assert.ThrowsAsync<DomainException>(() =>
            application.ListProjectMembersAsync(repository.ProjectId, "tenant:global", CancellationToken.None));
        var setRole = await Assert.ThrowsAsync<DomainException>(() =>
            application.SetProjectMemberRoleAsync(repository.ProjectId, "tenant:member", new SetProjectMemberRoleRequest("reader"), "tenant:global", CancellationToken.None));
        var removeAdministrator = await Assert.ThrowsAsync<DomainException>(() =>
            application.RemoveProjectAdministratorAsync(repository.ProjectId, "tenant:owner-3", "tenant:global", CancellationToken.None));
        var deleteProject = await Assert.ThrowsAsync<DomainException>(() =>
            application.DeleteProjectAsync(repository.ProjectId, "tenant:global", CancellationToken.None));

        Assert.Equal("PROJECT_ADMINISTRATOR_FORBIDDEN", listMembers.Code);
        Assert.Equal("PROJECT_ADMINISTRATOR_FORBIDDEN", setRole.Code);
        Assert.Equal("PROJECT_ADMINISTRATOR_FORBIDDEN", removeAdministrator.Code);
        Assert.Equal("PROJECT_NOT_FOUND", deleteProject.Code);
    }

    [Fact]
    public async Task SearchProjectAdministratorCandidates_RejectsShortQuery()
    {
        var application = new MemoryApplication(new FakeRepository(), new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        var exception = await Assert.ThrowsAsync<DomainException>(() =>
            application.SearchProjectAdministratorCandidatesAsync(Guid.NewGuid(), "a", "tenant:owner", CancellationToken.None));

        Assert.Equal("INVALID_ADMINISTRATOR_QUERY", exception.Code);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task RemoveProjectAdministrator_RejectsWhenOnlyMinimumOrBootstrapOwnersRemain(int ownerCount)
    {
        var repository = new FakeRepository
        {
            ProjectAdministratorActorIds = Enumerable.Range(1, ownerCount).Select(index => $"tenant:owner-{index}").ToHashSet()
        };
        var caller = repository.ProjectAdministratorActorIds.First();
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        var exception = await Assert.ThrowsAsync<DomainException>(() =>
            application.RemoveProjectAdministratorAsync(repository.ProjectId, caller, caller, CancellationToken.None));

        Assert.Equal("PROJECT_MINIMUM_ADMINISTRATORS", exception.Code);
        Assert.Equal(ownerCount, repository.ProjectAdministratorActorIds.Count);
    }

    [Fact]
    public async Task RemoveProjectAdministrator_AllowsThreeOwnersToReduceToTwo()
    {
        var repository = new FakeRepository
        {
            ProjectAdministratorActorIds = ["tenant:owner-1", "tenant:owner-2", "tenant:owner-3"]
        };
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        await application.RemoveProjectAdministratorAsync(repository.ProjectId, "tenant:owner-3", "tenant:owner-1", CancellationToken.None);

        Assert.Equal(2, repository.ProjectAdministratorActorIds.Count);
        Assert.DoesNotContain("tenant:owner-3", repository.ProjectAdministratorActorIds);
    }

    [Fact]
    public async Task DeleteProject_AllowsProjectAdministrator()
    {
        var repository = new FakeRepository();
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        var result = await application.DeleteProjectAsync(repository.ProjectId, "tenant:owner", CancellationToken.None);

        Assert.Equal(repository.ProjectId, result.ProjectId);
        Assert.Equal("tenant:owner", repository.LastProjectDeletionActorId);
    }

    [Fact]
    public async Task DeleteProject_RejectsUnconfiguredActor()
    {
        var repository = new FakeRepository();
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);

        var exception = await Assert.ThrowsAsync<DomainException>(() =>
            application.DeleteProjectAsync(repository.ProjectId, "tenant:member", CancellationToken.None));

        Assert.Equal("PROJECT_NOT_FOUND", exception.Code);
        Assert.Null(repository.LastProjectDeletionActorId);
    }

    [Fact]
    public async Task Report_PersistsTrustedActorAndPrefersAgentName()
    {
        var application = new MemoryApplication(new FakeRepository(), new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(["tenant:object-id"]), NullLogger<MemoryApplication>.Instance);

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
        var application = new MemoryApplication(new FakeRepository(), new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(["tenant:object-id"]), NullLogger<MemoryApplication>.Instance);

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
            "tenant:editor",
            CancellationToken.None);

        var revised = await application.ReviseAsync(
            original.Memory.MemoryId,
            new ReviseMemoryRequest("Version two.", null, [], AgentName: "Second Agent"),
            "tenant:editor",
            CancellationToken.None);

        Assert.Equal(2, revised.Memory.Version);
        Assert.Equal("Second Agent", revised.Memory.AgentName);
        Assert.Equal("tenant:editor", revised.Memory.ActorId);
    }

    [Theory]
    [InlineData("tenant:owner")]
    [InlineData("tenant:editor")]
    public async Task Revise_AllowsEditorOrProjectAdministrator(string revisingActorId)
    {
        var repository = new FakeRepository();
        var application = new MemoryApplication(
            repository,
            new FakeSearchIndex(),
            new FakeEmbeddingService(),
            CreateGlobalAdministrators(),
            NullLogger<MemoryApplication>.Instance);
        var original = await application.ReportAsync(
            repository.ProjectId,
            new ReportMemoryRequest("feature", "Revise", "Version one.", null, [], AgentName: "Reporter"),
            "tenant:editor",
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
    public async Task Revise_RejectsGlobalAdministratorWithoutProjectRole()
    {
        var repository = new FakeRepository();
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(["tenant:global"]), NullLogger<MemoryApplication>.Instance);
        var original = await application.ReportAsync(
            repository.ProjectId,
            new ReportMemoryRequest("feature", "Revise", "Version one.", null, [], AgentName: "Reporter"),
            "tenant:editor",
            CancellationToken.None);

        var exception = await Assert.ThrowsAsync<DomainException>(() => application.ReviseAsync(
            original.Memory.MemoryId,
            new ReviseMemoryRequest("Version two.", null, [], AgentName: "Reviser"),
            "tenant:global",
            CancellationToken.None));

        Assert.Equal("PROJECT_NOT_FOUND", exception.Code);
    }

    [Fact]
    public async Task Revise_RejectsActorWithoutEditPermission()
    {
        var repository = new FakeRepository();
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);
        var original = await application.ReportAsync(
            repository.ProjectId,
            new ReportMemoryRequest("feature", "Revise", "Version one.", null, [], AgentName: "Reporter"),
            "tenant:editor",
            CancellationToken.None);

        var exception = await Assert.ThrowsAsync<DomainException>(() => application.ReviseAsync(
            original.Memory.MemoryId,
            new ReviseMemoryRequest("Version two.", null, [], AgentName: "Member"),
            "tenant:reader",
            CancellationToken.None));

        Assert.Equal("PROJECT_READER_WRITE_FORBIDDEN", exception.Code);
    }

    [Fact]
    public async Task Revise_RejectsOriginalReporterAfterReaderDowngrade()
    {
        var repository = new FakeRepository();
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);
        var original = await application.ReportAsync(
            repository.ProjectId,
            new ReportMemoryRequest("feature", "Downgrade", "Created as editor.", null, [], AgentName: "Reporter"),
            "tenant:editor",
            CancellationToken.None);
        await application.SetProjectMemberRoleAsync(
            repository.ProjectId,
            "tenant:editor",
            new SetProjectMemberRoleRequest("reader"),
            "tenant:owner",
            CancellationToken.None);

        var exception = await Assert.ThrowsAsync<DomainException>(() => application.ReviseAsync(
            original.Memory.MemoryId,
            new ReviseMemoryRequest("Should fail.", null, [], AgentName: "Reporter"),
            "tenant:editor",
            CancellationToken.None));

        Assert.Equal("PROJECT_READER_WRITE_FORBIDDEN", exception.Code);
    }

    [Fact]
    public async Task Delete_AllowsProjectAdministrator()
    {
        var repository = new FakeRepository();
        var application = new MemoryApplication(
            repository,
            new FakeSearchIndex(),
            new FakeEmbeddingService(),
            CreateGlobalAdministrators(),
            NullLogger<MemoryApplication>.Instance);
        var original = await application.ReportAsync(
            repository.ProjectId,
            new ReportMemoryRequest("feature", "Delete", "Delete me.", null, [], AgentName: "Reporter"),
            "tenant:editor",
            CancellationToken.None);

        var result = await application.DeleteAsync(original.Memory.MemoryId, "tenant:owner", " no longer valid ", CancellationToken.None);

        Assert.Equal("pending", result.IndexingStatus);
        Assert.Equal("no longer valid", result.Reason);
        Assert.Null(await repository.GetMemoryAsync(original.Memory.MemoryId, CancellationToken.None));
    }

    [Fact]
    public async Task Delete_RejectsGlobalAdministratorWithoutProjectRole()
    {
        var repository = new FakeRepository();
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(["tenant:global"]), NullLogger<MemoryApplication>.Instance);
        var original = await application.ReportAsync(
            repository.ProjectId,
            new ReportMemoryRequest("feature", "Delete", "Delete me.", null, [], AgentName: "Reporter"),
            "tenant:editor",
            CancellationToken.None);

        var exception = await Assert.ThrowsAsync<DomainException>(() =>
            application.DeleteAsync(original.Memory.MemoryId, "tenant:global", null, CancellationToken.None));

        Assert.Equal("PROJECT_NOT_FOUND", exception.Code);
    }

    [Fact]
    public async Task Delete_RejectsActorWithoutDeletePermission()
    {
        var repository = new FakeRepository();
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);
        var original = await application.ReportAsync(
            repository.ProjectId,
            new ReportMemoryRequest("feature", "Delete", "Delete me.", null, [], AgentName: "Reporter"),
            "tenant:editor",
            CancellationToken.None);

        var exception = await Assert.ThrowsAsync<DomainException>(() =>
            application.DeleteAsync(original.Memory.MemoryId, "tenant:editor", null, CancellationToken.None));

        Assert.Equal("PROJECT_ADMINISTRATOR_FORBIDDEN", exception.Code);
    }

    [Fact]
    public async Task SubmitFeedback_NormalizesAndForwardsAuthenticatedActor()
    {
        var repository = new FakeRepository();
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(), NullLogger<MemoryApplication>.Instance);
        var memory = await repository.CreateMemoryAsync(
            repository.ProjectId,
            new ReportMemoryRequest("feature", "Feedback", "Feedback target.", null, [], AgentName: "test"),
            "Feedback target",
            "tenant:editor",
            CancellationToken.None);

        var result = await application.SubmitFeedbackAsync(
            memory.MemoryId,
            1,
            "tenant:reader",
            new MemoryFeedbackRequest(" NOT_USEFUL ", " STALE ", "  verify source  ", "  original query  "),
            CancellationToken.None);

        Assert.Equal("tenant:reader", repository.LastActorId);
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

    [Fact]
    public async Task Reindex_AllowsOnlyGlobalAdministrator()
    {
        var repository = new FakeRepository();
        var application = new MemoryApplication(repository, new FakeSearchIndex(), new FakeEmbeddingService(), CreateGlobalAdministrators(["tenant:global"]), NullLogger<MemoryApplication>.Instance);

        var exception = await Assert.ThrowsAsync<DomainException>(() => application.ReindexAsync("tenant:owner", CancellationToken.None));
        var result = await application.ReindexAsync("tenant:global", CancellationToken.None);

        Assert.Equal("GLOBAL_ADMINISTRATOR_FORBIDDEN", exception.Code);
        Assert.Equal(0, result.Scanned);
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
        public int LastSearchLimit { get; private set; }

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
            LastSearchLimit = limit;
            return Task.FromResult(SearchHits);
        }
    }

    private sealed class FakeRepository : IMemoryRepository
    {
        private readonly Dictionary<Guid, ProjectAccessRequestRecord> _accessRequests = [];
        private readonly Dictionary<Guid, MemoryRecord> _memories = [];
        private readonly Dictionary<Guid, string> _reporterActorIds = [];
        private readonly Dictionary<string, string> _roleOverrides = [];
        public Guid ProjectId { get; } = Guid.NewGuid();
        public bool NeedsReview { get; init; }
        public Dictionary<Guid, MemoryFeedbackSummary> FeedbackSummaries { get; } = [];
        public bool ThrowOnSearchCount { get; init; }
        public IReadOnlyList<ProjectActivitySummary> ActivitySummaries { get; init; } = [];
        public IReadOnlyDictionary<string, string> ActorDisplayNames { get; init; } = new Dictionary<string, string>();
        public HashSet<string> ProjectAdministratorActorIds { get; init; } = ["tenant:owner"];
        public string? LastProjectActorId { get; private set; }
        public CreateProjectRequest? LastProjectRequest { get; private set; }
        public string? LastActorId { get; private set; }
        public MemoryFeedbackRequest? LastFeedbackRequest { get; private set; }
        public int SearchCount { get; private set; }
        public DateTimeOffset? LastActivityFrom { get; private set; }
        public DateTimeOffset? LastActivityTo { get; private set; }
        public string? LastTitleQuery { get; private set; }
        public string? LastProjectDeletionActorId { get; private set; }
        public string? LastProfileActorId { get; private set; }
        public string? LastProfileDisplayName { get; private set; }
        public string? LastAdministratorQuery { get; private set; }

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task EnsureProjectOwnersAsync(IReadOnlyCollection<string> actorIds, CancellationToken cancellationToken)
        {
            if (ProjectAdministratorActorIds.Count == 0)
            {
                foreach (var actorId in actorIds) ProjectAdministratorActorIds.Add(actorId);
            }
            return Task.CompletedTask;
        }

        public Task<string?> GetProjectRoleAsync(Guid projectId, string actorId, CancellationToken cancellationToken)
        {
            string? role = _roleOverrides.GetValueOrDefault(actorId) ?? (ProjectAdministratorActorIds.Contains(actorId)
                ? ProjectRoles.Owner
                : actorId switch
                {
                    "tenant:actor" => ProjectRoles.Editor,
                    "tenant:object-id" => ProjectRoles.Editor,
                    "tenant:first-actor" => ProjectRoles.Editor,
                    "tenant:reporter" => ProjectRoles.Editor,
                    "tenant:editor" => ProjectRoles.Editor,
                    "tenant:reader" => ProjectRoles.Reader,
                    _ => null
                });
            return Task.FromResult(role);
        }

        public async Task<IReadOnlyList<ProjectDirectoryRecord>> ListProjectDirectoryAsync(string actorId, bool isGlobalAdministrator, CancellationToken cancellationToken)
        {
            var projects = ActivitySummaries.Count == 0
                ? [new ProjectRecord(ProjectId, "first", null, DateTimeOffset.UtcNow)]
                : ActivitySummaries.Select(summary => summary.Project).ToList();
            var result = new List<ProjectDirectoryRecord>();
            foreach (var project in projects)
            {
                var role = await GetProjectRoleAsync(project.Id, actorId, cancellationToken);
                var requestStatus = _accessRequests.Values
                    .Where(request => request.ProjectId == project.Id && request.ActorId == actorId)
                    .OrderByDescending(request => request.CreatedAt)
                    .Select(request => request.Status)
                    .FirstOrDefault();
                var requestId = _accessRequests.Values
                    .Where(request => request.ProjectId == project.Id && request.ActorId == actorId)
                    .OrderByDescending(request => request.CreatedAt)
                    .Select(request => (Guid?)request.Id)
                    .FirstOrDefault();
                var pendingAccessRequestCount = role == ProjectRoles.Owner
                    ? _accessRequests.Values.Count(request => request.ProjectId == project.Id && request.Status == "pending")
                    : 0;
                result.Add(new ProjectDirectoryRecord(project.Id, project.Name, role, isGlobalAdministrator, requestId, requestStatus, pendingAccessRequestCount));
            }
            return result;
        }

        public async Task<ProjectAccessRequestRecord> CreateProjectAccessRequestAsync(Guid projectId, string actorId, string requestedRole, string? message, CancellationToken cancellationToken)
        {
            if (await GetProjectRoleAsync(projectId, actorId, cancellationToken) is not null)
            {
                throw new DomainException("ACCESS_REQUEST_MEMBERSHIP_EXISTS", "Membership exists.");
            }
            if (_accessRequests.Values.Any(request => request.ProjectId == projectId && request.ActorId == actorId && request.Status == "pending"))
            {
                throw new DomainException("ACCESS_REQUEST_ALREADY_PENDING", "Pending request exists.");
            }
            var now = DateTimeOffset.UtcNow;
            var request = new ProjectAccessRequestRecord(Guid.NewGuid(), projectId, actorId, ActorDisplayNames.GetValueOrDefault(actorId), requestedRole, message, "pending", null, null, null, now, now, null);
            _accessRequests[request.Id] = request;
            return request;
        }

        public Task<ProjectAccessRequestRecord?> GetMyProjectAccessRequestAsync(Guid projectId, string actorId, CancellationToken cancellationToken) =>
            Task.FromResult(_accessRequests.Values.Where(request => request.ProjectId == projectId && request.ActorId == actorId).OrderByDescending(request => request.CreatedAt).FirstOrDefault());

        public Task WithdrawProjectAccessRequestAsync(Guid projectId, Guid requestId, string actorId, CancellationToken cancellationToken)
        {
            if (!_accessRequests.TryGetValue(requestId, out var request) || request.ProjectId != projectId || request.ActorId != actorId)
                throw new DomainException("ACCESS_REQUEST_NOT_FOUND", "Request not found.");
            if (request.Status != "pending") throw new DomainException("ACCESS_REQUEST_NOT_PENDING", "Request is not pending.");
            _accessRequests[requestId] = request with { Status = "withdrawn", UpdatedAt = DateTimeOffset.UtcNow };
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ProjectAccessRequestRecord>> ListProjectAccessRequestsAsync(Guid projectId, string status, string reviewedByActorId, bool isGlobalAdministrator, CancellationToken cancellationToken)
        {
            RequireFakeAdministrator(reviewedByActorId, isGlobalAdministrator);
            return Task.FromResult<IReadOnlyList<ProjectAccessRequestRecord>>(_accessRequests.Values.Where(request => request.ProjectId == projectId && request.Status == status).ToList());
        }

        public Task<ProjectAccessRequestRecord> ReviewProjectAccessRequestAsync(Guid projectId, Guid requestId, string decision, string? role, string? comment, string reviewedByActorId, bool isGlobalAdministrator, CancellationToken cancellationToken)
        {
            RequireFakeAdministrator(reviewedByActorId, isGlobalAdministrator);
            if (!_accessRequests.TryGetValue(requestId, out var request) || request.ProjectId != projectId) throw new DomainException("ACCESS_REQUEST_NOT_FOUND", "Request not found.");
            if (request.Status != "pending") throw new DomainException("ACCESS_REQUEST_NOT_PENDING", "Request is not pending.");
            if (decision == "approved") _roleOverrides[request.ActorId] = role!;
            var now = DateTimeOffset.UtcNow;
            var reviewed = request with { Status = decision, ReviewedRole = role, ReviewedByActorId = reviewedByActorId, ReviewComment = comment, UpdatedAt = now, ReviewedAt = now };
            _accessRequests[requestId] = reviewed;
            return Task.FromResult(reviewed);
        }

        public Task<IReadOnlyList<ProjectMemberRecord>> ListProjectMembersAsync(Guid projectId, string requestedByActorId, bool isGlobalAdministrator, CancellationToken cancellationToken)
        {
            RequireFakeAdministrator(requestedByActorId, isGlobalAdministrator);
            var actors = ProjectAdministratorActorIds.Concat(_roleOverrides.Keys).Distinct();
            return Task.FromResult<IReadOnlyList<ProjectMemberRecord>>(actors.Select(actor => new ProjectMemberRecord(actor, ActorDisplayNames.GetValueOrDefault(actor), ProjectAdministratorActorIds.Contains(actor) ? ProjectRoles.Owner : _roleOverrides[actor], DateTimeOffset.UtcNow)).ToList());
        }

        public Task<ProjectMemberRecord> SetProjectMemberRoleAsync(Guid projectId, string actorId, string role, string changedByActorId, bool isGlobalAdministrator, CancellationToken cancellationToken)
        {
            RequireFakeAdministrator(changedByActorId, isGlobalAdministrator);
            if (ProjectAdministratorActorIds.Contains(actorId) && role != ProjectRoles.Owner && ProjectAdministratorActorIds.Count <= 2)
                throw new DomainException("PROJECT_MINIMUM_ADMINISTRATORS", "Minimum administrators.");
            if (role == ProjectRoles.Owner)
            {
                ProjectAdministratorActorIds.Add(actorId);
                _roleOverrides.Remove(actorId);
            }
            else
            {
                ProjectAdministratorActorIds.Remove(actorId);
                _roleOverrides[actorId] = role;
            }
            return Task.FromResult(new ProjectMemberRecord(actorId, ActorDisplayNames.GetValueOrDefault(actorId), role, DateTimeOffset.UtcNow));
        }

        public Task RemoveProjectMemberAsync(Guid projectId, string actorId, string removedByActorId, bool isGlobalAdministrator, CancellationToken cancellationToken)
        {
            RequireFakeAdministrator(removedByActorId, isGlobalAdministrator);
            if (ProjectAdministratorActorIds.Contains(actorId) && ProjectAdministratorActorIds.Count <= 2)
                throw new DomainException("PROJECT_MINIMUM_ADMINISTRATORS", "Minimum administrators.");
            if (!ProjectAdministratorActorIds.Remove(actorId) && !_roleOverrides.Remove(actorId))
                throw new DomainException("PROJECT_MEMBER_NOT_FOUND", "Member not found.");
            return Task.CompletedTask;
        }

        private void RequireFakeAdministrator(string actorId, bool isGlobalAdministrator)
        {
            if (!isGlobalAdministrator && !ProjectAdministratorActorIds.Contains(actorId))
                throw new DomainException("PROJECT_ADMINISTRATOR_FORBIDDEN", "Administrator required.");
        }

        public Task<ProjectRecord> CreateProjectAsync(CreateProjectRequest request, string actorId, CancellationToken cancellationToken)
        {
            LastProjectRequest = request;
            LastProjectActorId = actorId;
            return Task.FromResult(new ProjectRecord(ProjectId, request.Name, request.RepositoryUrl, DateTimeOffset.UtcNow));
        }

        public Task<ProjectDeletionResult> DeleteProjectAsync(Guid projectId, string actorId, bool isGlobalAdministrator, CancellationToken cancellationToken)
        {
            if (!isGlobalAdministrator && GetFakeRole(actorId) != ProjectRoles.Owner)
                throw new DomainException("PROJECT_ADMINISTRATOR_FORBIDDEN", "Administrator required.");
            LastProjectDeletionActorId = actorId;
            var memoriesPending = _memories.Values.Count(memory => memory.ProjectId == projectId);
            foreach (var memoryId in _memories.Values.Where(memory => memory.ProjectId == projectId).Select(memory => memory.MemoryId).ToList())
            {
                _memories.Remove(memoryId);
            }

            return Task.FromResult(new ProjectDeletionResult(projectId, DateTimeOffset.UtcNow, actorId, memoriesPending, memoriesPending == 0 ? "complete" : "pending"));
        }

        public Task<ProjectAdministrator> AddProjectAdministratorAsync(Guid projectId, string actorId, string addedByActorId, bool isGlobalAdministrator, CancellationToken cancellationToken)
        {
            if (!isGlobalAdministrator && !ProjectAdministratorActorIds.Contains(addedByActorId))
            {
                throw new DomainException("PROJECT_ADMINISTRATOR_FORBIDDEN", "The actor cannot manage administrators.");
            }

            if (!ProjectAdministratorActorIds.Add(actorId))
            {
                throw new DomainException("PROJECT_ADMINISTRATOR_ALREADY_EXISTS", "The actor is already an administrator.");
            }

            return Task.FromResult(new ProjectAdministrator(actorId, ActorDisplayNames.GetValueOrDefault(actorId), true, false));
        }

        public Task RemoveProjectAdministratorAsync(Guid projectId, string actorId, string removedByActorId, bool isGlobalAdministrator, CancellationToken cancellationToken)
        {
            if (!isGlobalAdministrator && !ProjectAdministratorActorIds.Contains(removedByActorId))
            {
                throw new DomainException("PROJECT_ADMINISTRATOR_FORBIDDEN", "The actor cannot manage administrators.");
            }

            if (ProjectAdministratorActorIds.Count <= 2)
            {
                throw new DomainException("PROJECT_MINIMUM_ADMINISTRATORS", "At least two administrators are required.");
            }

            if (!ProjectAdministratorActorIds.Remove(actorId))
            {
                throw new DomainException("PROJECT_ADMINISTRATOR_NOT_FOUND", "The actor is not an administrator.");
            }

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ProjectAdministratorCandidate>> SearchProjectAdministratorCandidatesAsync(Guid projectId, string query, string requestedByActorId, bool isGlobalAdministrator, CancellationToken cancellationToken)
        {
            if (!isGlobalAdministrator && !ProjectAdministratorActorIds.Contains(requestedByActorId))
            {
                throw new DomainException("PROJECT_ADMINISTRATOR_FORBIDDEN", "The actor cannot search administrators.");
            }

            LastAdministratorQuery = query;
            return Task.FromResult<IReadOnlyList<ProjectAdministratorCandidate>>(ActorDisplayNames
                .Where(pair => !ProjectAdministratorActorIds.Contains(pair.Key))
                .Where(pair => pair.Value.Contains(query, StringComparison.OrdinalIgnoreCase) || pair.Key.Contains(query, StringComparison.OrdinalIgnoreCase))
                .Select(pair => new ProjectAdministratorCandidate(pair.Key, pair.Value))
                .ToList());
        }

        public Task<IReadOnlyList<ProjectRecord>> ListProjectsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ProjectRecord>>([new ProjectRecord(ProjectId, "first", null, DateTimeOffset.UtcNow)]);

        public Task UpsertActorProfileAsync(string actorId, string displayName, DateTimeOffset observedAt, CancellationToken cancellationToken)
        {
            LastProfileActorId = actorId;
            LastProfileDisplayName = displayName;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyDictionary<string, string>> GetActorDisplayNamesAsync(IReadOnlyCollection<string> actorIds, CancellationToken cancellationToken) =>
            Task.FromResult(ActorDisplayNames);

        public Task<IReadOnlyList<ProjectActivitySummary>> GetProjectActivitySummaryAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
        {
            LastActivityFrom = from;
            LastActivityTo = to;
            return Task.FromResult(ActivitySummaries);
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

        public Task<MemoryRecord> CreateMemoryAsync(Guid projectId, ReportMemoryRequest request, string contentText, string actorId, CancellationToken cancellationToken) =>
            CreateMemoryAsync(projectId, request, contentText, actorId, false, cancellationToken);

        public Task<MemoryRecord> CreateMemoryAsync(Guid projectId, ReportMemoryRequest request, string contentText, string actorId, bool isGlobalAdministrator, CancellationToken cancellationToken)
        {
            if (!isGlobalAdministrator && GetFakeRole(actorId) is not (ProjectRoles.Owner or ProjectRoles.Editor))
                throw new DomainException("PROJECT_READER_WRITE_FORBIDDEN", "Editor required.");
            var memory = new MemoryRecord(Guid.NewGuid(), projectId, request.Type, request.Title, 1, request.Summary, request.Details, request.CodeReferences, contentText, request.AgentName!, DateTimeOffset.UtcNow, actorId);
            _memories[memory.MemoryId] = memory;
            _reporterActorIds[memory.MemoryId] = actorId;
            return Task.FromResult(memory);
        }

        public Task<MemoryRecord> ReviseMemoryAsync(Guid memoryId, ReviseMemoryRequest request, string contentText, string actorId, bool isGlobalAdministrator, CancellationToken cancellationToken)
        {
            var current = _memories[memoryId];
            if (!isGlobalAdministrator && GetFakeRole(actorId) is not (ProjectRoles.Owner or ProjectRoles.Editor))
            {
                throw new DomainException("PROJECT_READER_WRITE_FORBIDDEN", "The actor cannot revise this memory.");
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

            if (!isGlobalAdministrator && GetFakeRole(actorId) != ProjectRoles.Owner)
            {
                throw new DomainException("PROJECT_ADMINISTRATOR_FORBIDDEN", "The actor cannot delete this memory.");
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

        public Task<int> QueueCurrentMemoriesForIndexingAsync(CancellationToken cancellationToken) =>
            Task.FromResult(_memories.Count);

        public Task<MemoryFeedbackResult> UpsertFeedbackAsync(Guid memoryId, int version, string actorId, bool isGlobalAdministrator, MemoryFeedbackRequest request, CancellationToken cancellationToken)
        {
            if (!isGlobalAdministrator && GetFakeRole(actorId) is null) throw new DomainException("PROJECT_NOT_FOUND", "Project not found.");
            LastActorId = actorId;
            LastFeedbackRequest = request;
            var needsReview = request.Reason is "incorrect" or "stale" or "missing_evidence";
            var summary = Summary(memoryId, version, needsReview);
            return Task.FromResult(new MemoryFeedbackResult(memoryId, version, request.Sentiment, request.Reason, request.Comment, DateTimeOffset.UtcNow, summary));
        }

        public Task<MemoryFeedbackSummary> DeleteFeedbackAsync(Guid memoryId, int version, string actorId, bool isGlobalAdministrator, CancellationToken cancellationToken) =>
            !isGlobalAdministrator && GetFakeRole(actorId) is null
                ? Task.FromException<MemoryFeedbackSummary>(new DomainException("PROJECT_NOT_FOUND", "Project not found."))
                : Task.FromResult(Summary(memoryId, version, false));

        public Task<MemoryFeedbackSummary> GetFeedbackSummaryAsync(Guid memoryId, int version, CancellationToken cancellationToken) =>
            Task.FromResult(Summary(memoryId, version, NeedsReview));

        public Task<IReadOnlyDictionary<Guid, MemoryFeedbackSummary>> GetCurrentFeedbackSummariesAsync(IReadOnlyList<Guid> memoryIds, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<Guid, MemoryFeedbackSummary>>(memoryIds.ToDictionary(
                memoryId => memoryId,
                memoryId => FeedbackSummaries.GetValueOrDefault(memoryId) ?? Summary(memoryId, _memories[memoryId].Version, NeedsReview)));

        private static MemoryFeedbackSummary Summary(Guid memoryId, int version, bool needsReview) =>
            new(memoryId, version, 0, needsReview ? 1 : 0, 0, needsReview ? 1 : 0, 0, 0, needsReview);

        private string? GetFakeRole(string actorId) =>
            _roleOverrides.GetValueOrDefault(actorId) ?? (ProjectAdministratorActorIds.Contains(actorId)
                ? ProjectRoles.Owner
                : actorId switch
                {
                    "tenant:actor" => ProjectRoles.Editor,
                    "tenant:object-id" => ProjectRoles.Editor,
                    "tenant:first-actor" => ProjectRoles.Editor,
                    "tenant:reporter" => ProjectRoles.Editor,
                    "tenant:editor" => ProjectRoles.Editor,
                    "tenant:reader" => ProjectRoles.Reader,
                    _ => null
                });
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