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
            Results.Created($"/v1/projects/{request.Name}", await application.CreateProjectAsync(request, ActorIdentity.FromClaims(user), cancellationToken)));
        api.MapGet("/projects", async (MemoryApplication application, CancellationToken cancellationToken) =>
            Results.Ok(await application.ListProjectsAsync(cancellationToken)));
        api.MapGet("/projects/activity-summary", async (int hours, ClaimsPrincipal user, MemoryApplication application, CancellationToken cancellationToken) =>
            Results.Ok(await application.GetProjectActivitySummaryAsync(hours, ActorIdentity.FromClaims(user), cancellationToken)));
        api.MapDelete("/projects/{projectId:guid}", async (Guid projectId, ClaimsPrincipal user, MemoryApplication application, CancellationToken cancellationToken) =>
        {
            var result = await application.DeleteProjectAsync(projectId, ActorIdentity.FromClaims(user), cancellationToken);
            return result.Status == "pending"
                ? Results.Accepted($"/v1/projects/{projectId}", result)
                : Results.Ok(result);
        });
        api.MapPost("/projects/{projectId:guid}/memories", async (Guid projectId, ReportMemoryRequest request, ClaimsPrincipal user, MemoryApplication application, CancellationToken cancellationToken) =>
        {
            var result = await application.ReportAsync(projectId, request, ActorIdentity.FromClaims(user), cancellationToken);
            return Results.Created($"/v1/memories/{result.Memory.MemoryId}", result);
        });
        api.MapPost("/memories/{memoryId:guid}/versions", async (Guid memoryId, ReviseMemoryRequest request, ClaimsPrincipal user, MemoryApplication application, CancellationToken cancellationToken) =>
            Results.Ok(await application.ReviseAsync(memoryId, request, ActorIdentity.FromClaims(user), cancellationToken)));
        api.MapGet("/memories/{memoryId:guid}", async (Guid memoryId, MemoryApplication application, CancellationToken cancellationToken) =>
            Results.Ok(await application.GetAsync(memoryId, cancellationToken)));
        api.MapGet("/projects/{projectId:guid}/memories/by-title", async (Guid projectId, string title, MemoryApplication application, CancellationToken cancellationToken) =>
            Results.Ok(await application.FindByTitleAsync(projectId, title, cancellationToken)));
        api.MapDelete("/memories/{memoryId:guid}", async (Guid memoryId, string? reason, ClaimsPrincipal user, MemoryApplication application, CancellationToken cancellationToken) =>
            Results.Ok(await application.DeleteAsync(memoryId, ActorIdentity.FromClaims(user), reason, cancellationToken)));
        api.MapPost("/projects/{projectId:guid}/search", async (Guid projectId, SearchMemoriesRequest request, MemoryApplication application, CancellationToken cancellationToken) =>
            Results.Ok(await application.SearchAsync(projectId, request.Query, request.Type, request.Limit, cancellationToken)));
        api.MapPut("/memories/{memoryId:guid}/versions/{version:int}/feedback", async (Guid memoryId, int version, MemoryFeedbackRequest request, ClaimsPrincipal user, MemoryApplication application, CancellationToken cancellationToken) =>
            Results.Ok(await application.SubmitFeedbackAsync(memoryId, version, ActorIdentity.FromClaims(user), request, cancellationToken)));
        api.MapDelete("/memories/{memoryId:guid}/versions/{version:int}/feedback", async (Guid memoryId, int version, ClaimsPrincipal user, MemoryApplication application, CancellationToken cancellationToken) =>
            Results.Ok(await application.DeleteFeedbackAsync(memoryId, version, ActorIdentity.FromClaims(user), cancellationToken)));
        api.MapGet("/memories/{memoryId:guid}/versions/{version:int}/feedback-summary", async (Guid memoryId, int version, MemoryApplication application, CancellationToken cancellationToken) =>
            Results.Ok(await application.GetFeedbackSummaryAsync(memoryId, version, cancellationToken)));

        endpoints.MapPost("/internal/reindex", async (MemoryApplication application, CancellationToken cancellationToken) =>
            Results.Ok(await application.ReindexAsync(cancellationToken)))
            .RequireAuthorization();
        return endpoints;
    }
}

public sealed record SearchMemoriesRequest(string Query, string? Type = null, int Limit = 10);