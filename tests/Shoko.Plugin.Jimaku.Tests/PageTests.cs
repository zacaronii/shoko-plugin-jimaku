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
}
