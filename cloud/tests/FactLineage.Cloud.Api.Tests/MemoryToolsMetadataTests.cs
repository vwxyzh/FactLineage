using System.ComponentModel;
using System.Reflection;
using FactLineage.Cloud.Api.Api;

namespace FactLineage.Cloud.Api.Tests;

public sealed class MemoryToolsMetadataTests
{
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
        Assert.Contains("never infer irrelevant from a low score alone", reasonDescription, StringComparison.Ordinal);
        Assert.Contains("do not rate an unused low-score result", reasonDescription, StringComparison.Ordinal);
    }

    [Fact]
    public void FindByTitleDescription_StatesDuplicateCheckSemantics()
    {
        var findByTitle = typeof(MemoryTools).GetMethod(nameof(MemoryTools.FindMemoriesByTitleAsync))!;

        var description = findByTitle.GetCustomAttribute<DescriptionAttribute>()!.Description;

        Assert.Contains("one project", description, StringComparison.Ordinal);
        Assert.Contains("exactly matches", description, StringComparison.Ordinal);
        Assert.Contains("ignoring case", description, StringComparison.Ordinal);
        Assert.Contains("detect duplicates", description, StringComparison.Ordinal);
    }

    [Fact]
    public void DeleteDescription_StatesAuthorizationBoundary()
    {
        var delete = typeof(MemoryTools).GetMethod(nameof(MemoryTools.DeleteMemoryAsync))!;

        var description = delete.GetCustomAttribute<DescriptionAttribute>()!.Description;

        Assert.Contains("original reporter", description, StringComparison.Ordinal);
        Assert.Contains("project owner", description, StringComparison.Ordinal);
        Assert.Contains("global FactLineage administrator", description, StringComparison.Ordinal);
    }

    [Fact]
    public void ReviseDescription_StatesAuthorizationBoundary()
    {
        var revise = typeof(MemoryTools).GetMethod(nameof(MemoryTools.ReviseMemoryAsync))!;

        var description = revise.GetCustomAttribute<DescriptionAttribute>()!.Description;

        Assert.Contains("original reporter", description, StringComparison.Ordinal);
        Assert.Contains("project owner or editor", description, StringComparison.Ordinal);
        Assert.Contains("global FactLineage administrator", description, StringComparison.Ordinal);
    }
}