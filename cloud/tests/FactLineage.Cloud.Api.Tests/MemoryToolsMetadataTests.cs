using System.ComponentModel;
using System.Reflection;
using FactLineage.Cloud.Api.Api;

namespace FactLineage.Cloud.Api.Tests;

public sealed class MemoryToolsMetadataTests
{
    [Fact]
    public void ToolSurface_ExcludesHumanGovernanceOperations()
    {
        var toolNames = typeof(MemoryTools).GetMethods()
            .Select(method => method.GetCustomAttribute<ModelContextProtocol.Server.McpServerToolAttribute>())
            .Where(attribute => attribute is not null)
            .Select(attribute => attribute!.Name)
            .ToHashSet(StringComparer.Ordinal);

        Assert.DoesNotContain("create_project", toolNames);
        Assert.DoesNotContain("request_project_access", toolNames);
        Assert.DoesNotContain("review_project_access_request", toolNames);
        Assert.DoesNotContain("set_project_member_role", toolNames);
        Assert.DoesNotContain("delete_project", toolNames);
        Assert.DoesNotContain("reindex", toolNames);
    }

    [Fact]
    public void SearchAndFeedbackDescriptions_DoNotTreatLowScoreAsIrrelevant()
    {
        var search = typeof(MemoryTools).GetMethod(nameof(MemoryTools.SearchMemoriesAsync))!;
        var feedback = typeof(MemoryTools).GetMethod(nameof(MemoryTools.SubmitMemoryFeedbackAsync))!;

        var searchDescription = search.GetCustomAttribute<DescriptionAttribute>()!.Description;
        var reasonDescription = feedback.GetParameters()
            .Single(parameter => parameter.Name == "reason")
            .GetCustomAttribute<DescriptionAttribute>()!
            .Description;

        Assert.Contains("low score alone must not trigger irrelevant feedback", searchDescription, StringComparison.Ordinal);
        Assert.Contains("ordered by rankingScore", searchDescription, StringComparison.Ordinal);
        Assert.Contains("bounded quality-feedback penalty", searchDescription, StringComparison.Ordinal);
        Assert.Contains("never infer irrelevant from a low score alone", reasonDescription, StringComparison.Ordinal);
        Assert.Contains("do not rate an unused low-score result", reasonDescription, StringComparison.Ordinal);
    }

    [Fact]
    public void SearchMinimumScoreDescription_StatesInclusiveProviderSpecificSemantics()
    {
        var search = typeof(MemoryTools).GetMethod(nameof(MemoryTools.SearchMemoriesAsync))!;
        var minScoreDescription = search.GetParameters()
            .Single(parameter => parameter.Name == "minScore")
            .GetCustomAttribute<DescriptionAttribute>()!
            .Description;

        Assert.Contains("inclusive", minScoreDescription, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("provider-specific", minScoreDescription, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not normalized", minScoreDescription, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FindByTitleDescription_StatesDuplicateCheckSemantics()
    {
        var findByTitle = typeof(MemoryTools).GetMethod(nameof(MemoryTools.FindMemoriesByTitleAsync))!;

        var description = findByTitle.GetCustomAttribute<DescriptionAttribute>()!.Description;

        Assert.Contains("authorized project", description, StringComparison.Ordinal);
        Assert.Contains("exactly matches", description, StringComparison.Ordinal);
        Assert.Contains("ignoring case", description, StringComparison.Ordinal);
        Assert.Contains("detect duplicates", description, StringComparison.Ordinal);
    }

    [Fact]
    public void DeleteDescription_StatesAuthorizationBoundary()
    {
        var delete = typeof(MemoryTools).GetMethod(nameof(MemoryTools.DeleteMemoryAsync))!;

        var description = delete.GetCustomAttribute<DescriptionAttribute>()!.Description;

        Assert.DoesNotContain("original reporter", description, StringComparison.Ordinal);
        Assert.Contains("project administrator", description, StringComparison.Ordinal);
        Assert.Contains("global administrator status does not bypass", description, StringComparison.Ordinal);
    }

    [Fact]
    public void ReviseDescription_StatesAuthorizationBoundary()
    {
        var revise = typeof(MemoryTools).GetMethod(nameof(MemoryTools.ReviseMemoryAsync))!;

        var description = revise.GetCustomAttribute<DescriptionAttribute>()!.Description;

        Assert.Contains("editor", description, StringComparison.Ordinal);
        Assert.Contains("global administrator status do not bypass", description, StringComparison.Ordinal);
        Assert.Contains("current project role", description, StringComparison.Ordinal);
    }
}