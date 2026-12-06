// SPDX-License-Identifier: GPL-3.0-only
namespace Shoko.Plugin.Jimaku.Tests;

public class PageTests
{
    [Fact]
    public void ThePageNeverSuggestsPuttingTheApiKeyInTheAddress()
    {
        Assert.DoesNotContain("?apikey=", SettingsPageController.Html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("YOUR_KEY", SettingsPageController.Html, StringComparison.Ordinal);
    }

    [Fact]
    public void ThePageHasTheFetchAnywayButton_AndTheAlwaysFetchList()
    {
        Assert.Contains("\"Fetch anyway\"", SettingsPageController.Html, StringComparison.Ordinal);
        Assert.Contains("/fetch-anyway", SettingsPageController.Html, StringComparison.Ordinal);
        Assert.Contains("/respect-embedded", SettingsPageController.Html, StringComparison.Ordinal);
        Assert.Contains("AlwaysFetchSeries", SettingsPageController.Html, StringComparison.Ordinal);
    }

    [Fact]
    public void ThePageHasTheRepairButtons_DryRunFirst()
    {
        Assert.Contains("/repair?dryRun=", SettingsPageController.Html, StringComparison.Ordinal);
        Assert.Contains("Check subtitle names (dry run)", SettingsPageController.Html, StringComparison.Ordinal);
        Assert.Contains("repairConfirm", SettingsPageController.Html, StringComparison.Ordinal);
    }
}
