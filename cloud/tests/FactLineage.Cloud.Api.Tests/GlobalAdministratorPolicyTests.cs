using FactLineage.Cloud.Api.Application;
using FactLineage.Cloud.Api.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FactLineage.Cloud.Api.Tests;

public sealed class GlobalAdministratorPolicyTests
{
    [Fact]
    public void IsAdministrator_MatchesConfiguredStableActorId()
    {
        var policy = CreatePolicy(["tenant:admin", "tenant:second-admin"]);

        Assert.True(policy.IsAdministrator("tenant:admin"));
        Assert.True(policy.IsAdministrator("tenant:second-admin"));
        Assert.False(policy.IsAdministrator("tenant:member"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("TENANT:ADMIN")]
    public void IsAdministrator_DoesNotGrantUnconfiguredActor(string actorId)
    {
        var policy = CreatePolicy(["tenant:admin"]);

        Assert.False(policy.IsAdministrator(actorId));
    }

    [Fact]
    public void Configuration_BindsIndexedGlobalAdministratorActorIds()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Cloud:Authorization:GlobalAdministratorActorIds:0"] = "tenant:configured-admin"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddOptions<CloudOptions>().Bind(configuration.GetSection(CloudOptions.SectionName));
        services.AddSingleton<GlobalAdministratorPolicy>();

        using var provider = services.BuildServiceProvider();

        Assert.True(provider.GetRequiredService<GlobalAdministratorPolicy>().IsAdministrator("tenant:configured-admin"));
    }

    private static GlobalAdministratorPolicy CreatePolicy(string[] actorIds) =>
        new(Options.Create(new CloudOptions
        {
            Authorization = new AuthorizationOptions
            {
                GlobalAdministratorActorIds = actorIds
            }
        }));
}