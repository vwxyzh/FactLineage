using FactLineage.Cloud.Api.Configuration;
using System.Text.Json.Serialization;

namespace FactLineage.Cloud.Api.Api;

public sealed record McpDiscoveryDocument(
    int SchemaVersion,
    string TenantId,
    string ClientId,
    string ApiAudience,
    string DelegatedScope,
    string Authority,
    string McpEndpoint,
    string Documentation,
    string Llms)
{
    public const string DiscoveryPath = "/.well-known/factlineage-mcp.json";
    public const string LegacyDiscoveryPath = "/.well-known/aidoc-mcp.json";

    public static McpDiscoveryDocument Create(CloudOptions cloud, string origin)
    {
        var clientId = cloud.ApiAudience["api://".Length..];
        var normalizedOrigin = origin.TrimEnd('/');
        return new McpDiscoveryDocument(
            1,
            cloud.TenantId,
            clientId,
            cloud.ApiAudience,
            $"{cloud.ApiAudience}/access_as_user",
            $"https://login.microsoftonline.com/{cloud.TenantId}/v2.0",
            $"{normalizedOrigin}/mcp",
            $"{normalizedOrigin}/docs/",
            $"{normalizedOrigin}/llms.txt");
    }
}

public sealed record McpOAuthProtectedResourceMetadata(
    [property: JsonPropertyName("resource")] string Resource,
    [property: JsonPropertyName("authorization_servers")] IReadOnlyList<string> AuthorizationServers,
    [property: JsonPropertyName("scopes_supported")] IReadOnlyList<string> ScopesSupported,
    [property: JsonPropertyName("bearer_methods_supported")] IReadOnlyList<string> BearerMethodsSupported,
    [property: JsonPropertyName("resource_name")] string ResourceName,
    [property: JsonPropertyName("resource_documentation")] string ResourceDocumentation)
{
    public const string MetadataPath = "/.well-known/oauth-protected-resource/mcp";

    public static McpOAuthProtectedResourceMetadata Create(CloudOptions cloud, string origin)
    {
        var normalizedOrigin = origin.TrimEnd('/');
        return new McpOAuthProtectedResourceMetadata(
            $"{normalizedOrigin}/mcp",
            [$"https://login.microsoftonline.com/{cloud.TenantId}/v2.0"],
            [$"{cloud.ApiAudience}/access_as_user"],
            ["header"],
            "FactLineage MCP",
            $"{normalizedOrigin}/docs/");
    }

    public static string CreateChallenge(CloudOptions cloud, string origin)
    {
        var normalizedOrigin = origin.TrimEnd('/');
        var authority = $"https://login.microsoftonline.com/{cloud.TenantId}/v2.0";
        var authorizationUri = $"https://login.microsoftonline.com/{cloud.TenantId}/oauth2/v2.0/authorize";
        var scope = $"{cloud.ApiAudience}/access_as_user";
        return $"Bearer resource_metadata=\"{normalizedOrigin}{MetadataPath}\", authority=\"{authority}\", authorization_uri=\"{authorizationUri}\", scope=\"{scope}\"";
    }
}