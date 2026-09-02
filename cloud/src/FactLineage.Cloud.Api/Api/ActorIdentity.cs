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
        if (!HasScope(principal, "access_as_user"))
        {
            throw new DomainException("HUMAN_GOVERNANCE_FORBIDDEN", "This governance operation requires the delegated access_as_user scope and must be completed through the Web UI.");
        }

        return FromClaims(principal);
    }

    public static bool HasScope(ClaimsPrincipal? principal, string requiredScope) =>
        principal?.Claims
            .Where(claim => claim.Type is "scp" or "http://schemas.microsoft.com/identity/claims/scope")
            .SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Contains(requiredScope, StringComparer.Ordinal) == true;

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