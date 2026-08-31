using FactLineage.Cloud.Api.Application;
using FactLineage.Cloud.Api.Domain;
using System.Security.Claims;

namespace FactLineage.Cloud.Api.Api;

public static class ApiEndpoints
{
    public static IEndpointRouteBuilder MapFactLineageApi(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/v1").RequireAuthorization();
        api.MapPost("/projects", async (CreateProjectRequest request, ClaimsPrincipal user, MemoryApplication application, CancellationToken cancellationToken) =>
            Results.Created($"/v1/projects/{request.Name}", await application.CreateProjectAsync(request, ActorIdentity.FromDelegatedUserClaims(user), cancellationToken)));
        api.MapGet("/projects", async (ClaimsPrincipal user, MemoryApplication application, CancellationToken cancellationToken) =>
            Results.Ok(await application.ListProjectDirectoryAsync(ActorIdentity.FromDelegatedUserClaims(user), cancellationToken)));
        api.MapGet("/projects/activity-summary", async (int hours, ClaimsPrincipal user, MemoryApplication application, CancellationToken cancellationToken) =>
            Results.Ok(await application.GetProjectActivitySummaryAsync(
                hours,
                ActorIdentity.FromDelegatedUserClaims(user),
                ActorIdentity.DisplayNameFromClaims(user),
                cancellationToken)));
        api.MapDelete("/projects/{projectId:guid}", async (Guid projectId, ClaimsPrincipal user, MemoryApplication application, CancellationToken cancellationToken) =>
        {
            var result = await application.DeleteProjectAsync(projectId, ActorIdentity.FromDelegatedUserClaims(user), cancellationToken);
            return result.Status == "pending"
                ? Results.Accepted($"/v1/projects/{projectId}", result)
                : Results.Ok(result);
        });
        api.MapPost("/projects/{projectId:guid}/administrators", async (Guid projectId, AddProjectAdministratorRequest request, ClaimsPrincipal user, MemoryApplication application, CancellationToken cancellationToken) =>
        {
            var administrator = await application.AddProjectAdministratorAsync(projectId, request.ActorId, ActorIdentity.FromDelegatedUserClaims(user), cancellationToken);
            return Results.Created($"/v1/projects/{projectId}/administrators", administrator);
        });
        api.MapDelete("/projects/{projectId:guid}/administrators", async (Guid projectId, string actorId, ClaimsPrincipal user, MemoryApplication application, CancellationToken cancellationToken) =>
        {
            await application.RemoveProjectAdministratorAsync(projectId, actorId, ActorIdentity.FromDelegatedUserClaims(user), cancellationToken);
            return Results.NoContent();
        });
        api.MapGet("/projects/{projectId:guid}/administrator-candidates", async (Guid projectId, string query, ClaimsPrincipal user, MemoryApplication application, CancellationToken cancellationToken) =>
            Results.Ok(await application.SearchProjectAdministratorCandidatesAsync(projectId, query, ActorIdentity.FromDelegatedUserClaims(user), cancellationToken)));
        api.MapPost("/projects/{projectId:guid}/access-requests", async (Guid projectId, CreateProjectAccessRequest request, ClaimsPrincipal user, MemoryApplication application, CancellationToken cancellationToken) =>
            Results.Created($"/v1/projects/{projectId}/access-requests/me", await application.CreateProjectAccessRequestAsync(projectId, ActorIdentity.FromDelegatedUserClaims(user), request, cancellationToken)));
        api.MapGet("/projects/{projectId:guid}/access-requests/me", async (Guid projectId, ClaimsPrincipal user, MemoryApplication application, CancellationToken cancellationToken) =>
            Results.Ok(await application.GetMyProjectAccessRequestAsync(projectId, ActorIdentity.FromDelegatedUserClaims(user), cancellationToken)));
        api.MapDelete("/projects/{projectId:guid}/access-requests/{requestId:guid}", async (Guid projectId, Guid requestId, ClaimsPrincipal user, MemoryApplication application, CancellationToken cancellationToken) =>
        {
            await application.WithdrawProjectAccessRequestAsync(projectId, requestId, ActorIdentity.FromDelegatedUserClaims(user), cancellationToken);
            return Results.NoContent();
        });
        api.MapGet("/projects/{projectId:guid}/access-requests", async (Guid projectId, string? status, ClaimsPrincipal user, MemoryApplication application, CancellationToken cancellationToken) =>
            Results.Ok(await application.ListProjectAccessRequestsAsync(projectId, status, ActorIdentity.FromDelegatedUserClaims(user), cancellationToken)));
        api.MapPut("/projects/{projectId:guid}/access-requests/{requestId:guid}", async (Guid projectId, Guid requestId, ReviewProjectAccessRequest request, ClaimsPrincipal user, MemoryApplication application, CancellationToken cancellationToken) =>
            Results.Ok(await application.ReviewProjectAccessRequestAsync(projectId, requestId, request, ActorIdentity.FromDelegatedUserClaims(user), cancellationToken)));
        api.MapGet("/projects/{projectId:guid}/members", async (Guid projectId, ClaimsPrincipal user, MemoryApplication application, CancellationToken cancellationToken) =>
            Results.Ok(await application.ListProjectMembersAsync(projectId, ActorIdentity.FromDelegatedUserClaims(user), cancellationToken)));
        api.MapPut("/projects/{projectId:guid}/members/{actorId}", async (Guid projectId, string actorId, SetProjectMemberRoleRequest request, ClaimsPrincipal user, MemoryApplication application, CancellationToken cancellationToken) =>
            Results.Ok(await application.SetProjectMemberRoleAsync(projectId, actorId, request, ActorIdentity.FromDelegatedUserClaims(user), cancellationToken)));
        api.MapDelete("/projects/{projectId:guid}/members/{actorId}", async (Guid projectId, string actorId, ClaimsPrincipal user, MemoryApplication application, CancellationToken cancellationToken) =>
        {
            await application.RemoveProjectMemberAsync(projectId, actorId, ActorIdentity.FromDelegatedUserClaims(user), cancellationToken);
            return Results.NoContent();
        });
        api.MapPost("/projects/{projectId:guid}/memories", async (Guid projectId, ReportMemoryRequest request, ClaimsPrincipal user, MemoryApplication application, CancellationToken cancellationToken) =>
        {
            var result = await application.ReportAsync(projectId, request, ActorIdentity.FromClaims(user), cancellationToken);
            return Results.Created($"/v1/memories/{result.Memory.MemoryId}", result);
        });
        api.MapPost("/memories/{memoryId:guid}/versions", async (Guid memoryId, ReviseMemoryRequest request, ClaimsPrincipal user, MemoryApplication application, CancellationToken cancellationToken) =>
            Results.Ok(await application.ReviseAsync(memoryId, request, ActorIdentity.FromClaims(user), cancellationToken)));
        api.MapGet("/memories/{memoryId:guid}", async (Guid memoryId, ClaimsPrincipal user, MemoryApplication application, CancellationToken cancellationToken) =>
            Results.Ok(await application.GetAsync(memoryId, ActorIdentity.FromClaims(user), cancellationToken)));
        api.MapGet("/projects/{projectId:guid}/memories/by-title", async (Guid projectId, string title, ClaimsPrincipal user, MemoryApplication application, CancellationToken cancellationToken) =>
            Results.Ok(await application.FindByTitleAsync(projectId, title, ActorIdentity.FromClaims(user), cancellationToken)));
        api.MapDelete("/memories/{memoryId:guid}", async (Guid memoryId, string? reason, ClaimsPrincipal user, MemoryApplication application, CancellationToken cancellationToken) =>
            Results.Ok(await application.DeleteAsync(memoryId, ActorIdentity.FromClaims(user), reason, cancellationToken)));
        api.MapPost("/projects/{projectId:guid}/search", async (Guid projectId, SearchMemoriesRequest request, ClaimsPrincipal user, MemoryApplication application, CancellationToken cancellationToken) =>
            Results.Ok(await application.SearchAsync(projectId, request.Query, request.Type, request.Limit, request.MinScore, ActorIdentity.FromClaims(user), cancellationToken)));
        api.MapPut("/memories/{memoryId:guid}/versions/{version:int}/feedback", async (Guid memoryId, int version, MemoryFeedbackRequest request, ClaimsPrincipal user, MemoryApplication application, CancellationToken cancellationToken) =>
            Results.Ok(await application.SubmitFeedbackAsync(memoryId, version, ActorIdentity.FromClaims(user), request, cancellationToken)));
        api.MapDelete("/memories/{memoryId:guid}/versions/{version:int}/feedback", async (Guid memoryId, int version, ClaimsPrincipal user, MemoryApplication application, CancellationToken cancellationToken) =>
            Results.Ok(await application.DeleteFeedbackAsync(memoryId, version, ActorIdentity.FromClaims(user), cancellationToken)));
        api.MapGet("/memories/{memoryId:guid}/versions/{version:int}/feedback-summary", async (Guid memoryId, int version, ClaimsPrincipal user, MemoryApplication application, CancellationToken cancellationToken) =>
            Results.Ok(await application.GetFeedbackSummaryAsync(memoryId, version, ActorIdentity.FromClaims(user), cancellationToken)));

        endpoints.MapPost("/internal/reindex", async (ClaimsPrincipal user, MemoryApplication application, CancellationToken cancellationToken) =>
            Results.Ok(await application.ReindexAsync(ActorIdentity.FromDelegatedUserClaims(user), cancellationToken)))
            .RequireAuthorization();
        return endpoints;
    }
}

public sealed record SearchMemoriesRequest(string Query, string? Type = null, int Limit = 10, double? MinScore = null);