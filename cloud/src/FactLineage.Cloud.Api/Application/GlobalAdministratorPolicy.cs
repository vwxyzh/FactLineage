using FactLineage.Cloud.Api.Configuration;
using Microsoft.Extensions.Options;

namespace FactLineage.Cloud.Api.Application;

public sealed class GlobalAdministratorPolicy
{
    private readonly HashSet<string> _actorIds;

    public GlobalAdministratorPolicy(IOptions<CloudOptions> options)
    {
        _actorIds = new HashSet<string>(
            options.Value.Authorization.GlobalAdministratorActorIds,
            StringComparer.Ordinal);
    }

    public bool IsAdministrator(string actorId) =>
        !string.IsNullOrWhiteSpace(actorId) && _actorIds.Contains(actorId);

    public IReadOnlyCollection<string> ActorIds => _actorIds;
}