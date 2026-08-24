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
}