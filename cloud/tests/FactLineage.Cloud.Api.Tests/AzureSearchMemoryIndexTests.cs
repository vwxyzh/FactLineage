using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Azure.Core.Pipeline;
using FactLineage.Cloud.Api.Configuration;
using FactLineage.Cloud.Api.Infrastructure;
using Microsoft.Extensions.Options;

namespace FactLineage.Cloud.Api.Tests;

public sealed class AzureSearchMemoryIndexTests
{
    [Fact]
    public async Task InitializeAsync_UsesApiVersionCompatibleWithSerializedFields()
    {
        using var handler = new RecordingHandler();
        var options = Options.Create(new CloudOptions
        {
            Search = new SearchOptions
            {
                Endpoint = "https://search.example.test",
                IndexName = "memories",
                SemanticConfigurationName = "semantic"
            }
        });
        var index = new AzureSearchMemoryIndex(new TestCredential(), options, new HttpClientTransport(handler));

        await index.InitializeAsync(CancellationToken.None);

        Assert.NotNull(handler.RequestUri);
        Assert.NotNull(handler.RequestBody);
        var version = handler.RequestUri.Query.TrimStart('?').Split('&')
            .Single(part => part.StartsWith("api-version=", StringComparison.Ordinal))["api-version=".Length..];
        using var body = JsonDocument.Parse(handler.RequestBody);
        var hasPermissionFilter = body.RootElement.GetProperty("fields").EnumerateArray()
            .Any(field => field.TryGetProperty("permissionFilter", out _));
        Assert.False(
            hasPermissionFilter && DateOnly.ParseExact(version, "yyyy-MM-dd", CultureInfo.InvariantCulture) < new DateOnly(2026, 10, 1),
            "The Search API version must support the serialized permissionFilter field.");
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public Uri? RequestUri { get; private set; }
        public string? RequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUri = request.RequestUri;
            RequestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(RequestBody, Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class TestCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new("test-token", DateTimeOffset.UtcNow.AddMinutes(5));

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }
}
