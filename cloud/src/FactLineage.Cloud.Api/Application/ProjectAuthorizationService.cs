using FactLineage.Cloud.Api.Domain;

namespace FactLineage.Cloud.Api.Application;

public sealed class ProjectAuthorizationService(
    IMemoryRepository repository,
    GlobalAdministratorPolicy globalAdministrators)
{
    public async Task<ProjectAccess> GetAccessAsync(Guid projectId, string actorId, CancellationToken cancellationToken)
    {
        var role = await repository.GetProjectRoleAsync(projectId, actorId, cancellationToken);
        return new ProjectAccess(projectId, role, globalAdministrators.IsAdministrator(actorId));
    }

    public async Task<ProjectAccess> RequireReadAsync(Guid projectId, string actorId, CancellationToken cancellationToken)
    {
        var access = await GetAccessAsync(projectId, actorId, cancellationToken);
        if (!access.CanRead)
        {
            throw new DomainException("PROJECT_NOT_FOUND", $"Project '{projectId}' was not found.");
        }

        return access;
    }

    public async Task<ProjectAccess> RequireWriteAsync(Guid projectId, string actorId, CancellationToken cancellationToken)
    {
        var access = await GetAccessAsync(projectId, actorId, cancellationToken);
        if (!access.CanRead)
        {
            throw new DomainException("PROJECT_NOT_FOUND", $"Project '{projectId}' was not found.");
        }
        if (!access.CanWrite)
        {
            throw new DomainException("PROJECT_READER_WRITE_FORBIDDEN", "Editor or administrator access is required for this project operation.");
        }

        return access;
    }

    public async Task<ProjectAccess> RequireAdminAsync(Guid projectId, string actorId, CancellationToken cancellationToken)
    {
        var access = await GetAccessAsync(projectId, actorId, cancellationToken);
        if (!access.CanRead)
        {
            throw new DomainException("PROJECT_NOT_FOUND", $"Project '{projectId}' was not found.");
        }
        if (!access.CanAdminister)
        {
            throw new DomainException("PROJECT_ADMINISTRATOR_FORBIDDEN", "Project administrator access is required for this operation.");
        }

        return access;
    }

    public void RequireGlobalAdministrator(string actorId)
    {
        if (!globalAdministrators.IsAdministrator(actorId))
        {
            throw new DomainException("GLOBAL_ADMINISTRATOR_FORBIDDEN", "Global FactLineage administrator access is required for this operation.");
        }
    }
}