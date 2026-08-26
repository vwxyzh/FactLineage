using System.Security.Claims;
using FactLineage.Cloud.Api.Domain;

namespace FactLineage.Cloud.Api.Api;

public static class ActorIdentity
{
    private static readonly string[] TenantClaimTypes = ["tid", "http://schemas.microsoft.com/identity/claims/tenantid"];
    private static readonly string[] SubjectClaimTypes = ["oid", "http://schemas.microsoft.com/identity/claims/objectidentifier", "sub", ClaimTypes.NameIdentifier];
    private static readonly string[] DisplayNameClaimTypes = ["name", ClaimTypes.Name, "preferred_username", "unique_name"];

    public static string FromClaims(ClaimsPrincipal? principal)
    {
        var tenantId = FindFirst(principal, TenantClaimTypes);
        var subjectId = FindFirst(principal, SubjectClaimTypes);
        if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(subjectId))
        {
            throw new DomainException("ACTOR_IDENTITY_REQUIRED", "The authenticated token must contain stable tenant and actor claims.");
        }

        return $"{tenantId}:{subjectId}";
    }

    public static string? DisplayNameFromClaims(ClaimsPrincipal? principal) =>
        FindFirst(principal, DisplayNameClaimTypes)?.Trim();

    public static string FromDelegatedUserClaims(ClaimsPrincipal? principal)
    {
        if (string.IsNullOrWhiteSpace(principal?.FindFirst("scp")?.Value)
            && string.IsNullOrWhiteSpace(principal?.FindFirst("http://schemas.microsoft.com/identity/claims/scope")?.Value))
        {
            throw new DomainException("HUMAN_GOVERNANCE_FORBIDDEN", "This governance operation requires a delegated user token and must be completed through the Web UI.");
        }

        return FromClaims(principal);
    }

    private static string? FindFirst(ClaimsPrincipal? principal, IReadOnlyList<string> claimTypes)
    {
        foreach (var claimType in claimTypes)
        {
            var value = principal?.FindFirst(claimType)?.Value;
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }

        return null;
    }
}