using System.Security.Claims;
using FactLineage.Cloud.Api.Api;
using FactLineage.Cloud.Api.Domain;

namespace FactLineage.Cloud.Api.Tests;

public sealed class ActorIdentityTests
{
    [Fact]
    public void FromClaims_CombinesTenantAndObjectIdentifier()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("tid", "tenant"),
            new Claim("oid", "actor")
        ], "test"));

        Assert.Equal("tenant:actor", ActorIdentity.FromClaims(principal));
    }

    [Fact]
    public void FromClaims_AcceptsMappedEntraClaimNames()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("http://schemas.microsoft.com/identity/claims/tenantid", "tenant"),
            new Claim("http://schemas.microsoft.com/identity/claims/objectidentifier", "actor")
        ], "test"));

        Assert.Equal("tenant:actor", ActorIdentity.FromClaims(principal));
    }

    [Fact]
    public void FromClaims_RejectsMissingStableIdentity()
    {
        var exception = Assert.Throws<DomainException>(() => ActorIdentity.FromClaims(new ClaimsPrincipal()));

        Assert.Equal("ACTOR_IDENTITY_REQUIRED", exception.Code);
    }

    [Fact]
    public void DisplayNameFromClaims_PrefersValidatedNameClaim()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("name", "Owner Name"),
            new Claim("preferred_username", "owner@example.test")
        ], "test"));

        Assert.Equal("Owner Name", ActorIdentity.DisplayNameFromClaims(principal));
    }

    [Fact]
    public void DisplayNameFromClaims_FallsBackToPreferredUsername()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("preferred_username", "owner@example.test")
        ], "test"));

        Assert.Equal("owner@example.test", ActorIdentity.DisplayNameFromClaims(principal));
    }

    [Fact]
    public void FromDelegatedUserClaims_RequiresScopeClaim()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("tid", "tenant"),
            new Claim("oid", "actor")
        ], "test"));

        var exception = Assert.Throws<DomainException>(() => ActorIdentity.FromDelegatedUserClaims(principal));

        Assert.Equal("HUMAN_GOVERNANCE_FORBIDDEN", exception.Code);
    }

    [Fact]
    public void FromDelegatedUserClaims_AcceptsDelegatedScope()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("tid", "tenant"),
            new Claim("oid", "actor"),
            new Claim("scp", "access_as_user")
        ], "test"));

        Assert.Equal("tenant:actor", ActorIdentity.FromDelegatedUserClaims(principal));
    }

    [Theory]
    [InlineData("scp", "openid access_as_user profile")]
    [InlineData("http://schemas.microsoft.com/identity/claims/scope", "access_as_user")]
    public void HasScope_AcceptsEntraScopeClaimFormats(string claimType, string claimValue)
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(claimType, claimValue)], "test"));

        Assert.True(ActorIdentity.HasScope(principal, "access_as_user"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("other_scope")]
    [InlineData("access_as_user_extra")]
    public void HasScope_RejectsMissingOrDifferentScope(string claimValue)
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("scp", claimValue)], "test"));

        Assert.False(ActorIdentity.HasScope(principal, "access_as_user"));
    }
}