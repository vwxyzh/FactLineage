using FactLineage.Cloud.Api.Api;
using FactLineage.Cloud.Api.Configuration;

namespace FactLineage.Cloud.Api.Tests;

public sealed class McpDiscoveryDocumentTests
{
    [Fact]
    public void Create_ReturnsPublicEntraAndEndpointConfigurationOnly()
    {
        var options = new CloudOptions
        {
            ManagedIdentityClientId = "11111111-1111-1111-1111-111111111111",
            TenantId = "22222222-2222-2222-2222-222222222222",
            ApiAudience = "api://33333333-3333-3333-3333-333333333333"
        };

        var document = McpDiscoveryDocument.Create(options, "https://factlineage.example.test/");

        Assert.Equal("/.well-known/factlineage-mcp.json", McpDiscoveryDocument.DiscoveryPath);
        Assert.Equal("/.well-known/aidoc-mcp.json", McpDiscoveryDocument.LegacyDiscoveryPath);
        Assert.Equal("33333333-3333-3333-3333-333333333333", document.ClientId);
        Assert.Equal("api://33333333-3333-3333-3333-333333333333/access_as_user", document.DelegatedScope);
        Assert.Equal("https://login.microsoftonline.com/22222222-2222-2222-2222-222222222222/v2.0", document.Authority);
        Assert.Equal("https://factlineage.example.test/mcp", document.McpEndpoint);
        Assert.DoesNotContain(options.ManagedIdentityClientId, System.Text.Json.JsonSerializer.Serialize(document), StringComparison.Ordinal);
    }

    [Fact]
    public void OAuthMetadata_AdvertisesMcpResourceEntraAuthorityAndScope()
    {
        var options = CreateOptions();

        var metadata = McpOAuthProtectedResourceMetadata.Create(options, "https://factlineage.example.test/");

        Assert.Equal("/.well-known/oauth-protected-resource/mcp", McpOAuthProtectedResourceMetadata.MetadataPath);
        Assert.Equal("https://factlineage.example.test/mcp", metadata.Resource);
        Assert.Equal(["https://login.microsoftonline.com/22222222-2222-2222-2222-222222222222/v2.0"], metadata.AuthorizationServers);
        Assert.Equal(["api://33333333-3333-3333-3333-333333333333/access_as_user"], metadata.ScopesSupported);
        Assert.Equal(["header"], metadata.BearerMethodsSupported);
    }

    [Fact]
    public void OAuthChallenge_ProvidesStandardMetadataAndDirectEntraHints()
    {
        var challenge = McpOAuthProtectedResourceMetadata.CreateChallenge(CreateOptions(), "https://factlineage.example.test/");

        Assert.Equal(
            "Bearer resource_metadata=\"https://factlineage.example.test/.well-known/oauth-protected-resource/mcp\", authority=\"https://login.microsoftonline.com/22222222-2222-2222-2222-222222222222/v2.0\", authorization_uri=\"https://login.microsoftonline.com/22222222-2222-2222-2222-222222222222/oauth2/v2.0/authorize\", scope=\"api://33333333-3333-3333-3333-333333333333/access_as_user\"",
            challenge);
    }

    private static CloudOptions CreateOptions() => new()
    {
        ManagedIdentityClientId = "11111111-1111-1111-1111-111111111111",
        TenantId = "22222222-2222-2222-2222-222222222222",
        ApiAudience = "api://33333333-3333-3333-3333-333333333333"
    };
}