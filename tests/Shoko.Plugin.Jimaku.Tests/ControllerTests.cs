// SPDX-License-Identifier: GPL-3.0-only
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Config.Services;
using Shoko.Abstractions.User;
using Shoko.Abstractions.User.Services;

namespace Shoko.Plugin.Jimaku.Tests;

public class ControllerTests
{
    /// <summary>Shoko's settings store, holding one configuration in memory.</summary>
    private sealed class Store
    {
        public JimakuConfiguration Saved { get; set; } = new();

        public int Saves { get; private set; }

        public ConfigurationProvider<JimakuConfiguration> Provider()
        {
            // The provider may use the typed or the untyped calls; both are answered.
            var service = new Mock<IConfigurationService>();
            JimakuConfiguration Copy() => JsonSerializer.Deserialize<JimakuConfiguration>(JsonSerializer.Serialize(Saved))!;
            bool Keep(JimakuConfiguration c)
            {
                Saved = c;
                Saves++;
                return true;
            }

            var none = new Dictionary<string, IReadOnlyList<string>>();
            service.Setup(s => s.Load<JimakuConfiguration>(It.IsAny<bool>())).Returns((bool _) => Copy());
            service.Setup(s => s.Load(It.IsAny<ConfigurationInfo>(), It.IsAny<bool>())).Returns((ConfigurationInfo _, bool _) => Copy());
            service.Setup(s => s.Validate(It.IsAny<JimakuConfiguration>())).Returns(none);
            service.Setup(s => s.Validate(It.IsAny<ConfigurationInfo>(), It.IsAny<IConfiguration>())).Returns(none);
            service.Setup(s => s.Save(It.IsAny<JimakuConfiguration>())).Returns((JimakuConfiguration c) => Keep(c));
            service.Setup(s => s.Save(It.IsAny<ConfigurationInfo>(), It.IsAny<IConfiguration>())).Returns((ConfigurationInfo _, IConfiguration c) => Keep((JimakuConfiguration)c));
            return new ConfigurationProvider<JimakuConfiguration>(service.Object);
        }
    }

    private static SettingsController Controller(Store store, bool admin)
    {
        var user = new Mock<IUser>();
        user.SetupGet(u => u.IsAdmin).Returns(admin);
        var users = new Mock<IUserService>();
        users.Setup(u => u.GetUserByID(5)).Returns(user.Object);
        // The queue and the report are never reached by these requests.
        return new SettingsController(store.Provider(), users.Object, null!, null!, null!, NullLogger<SettingsController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "5")], "test")),
                },
            },
        };
    }

    [Fact]
    public void APartialSaveKeepsEverySettingItDoesNotName()
    {
        var store = new Store
        {
            Saved = new JimakuConfiguration { Enabled = true, DryRun = false, SkipIfEmbeddedJapanese = false, UseArchives = false, ApiKey = "kept" },
        };
        var body = JsonSerializer.Deserialize<JimakuSettingsUpdate>("""{ "LanguageTag": "jpn" }""")!;

        Assert.IsType<NoContentResult>(Controller(store, admin: true).Save(body));

        Assert.Equal(1, store.Saves);
        Assert.Equal("jpn", store.Saved.LanguageTag);
        Assert.True(store.Saved.Enabled);
        Assert.False(store.Saved.DryRun);
        Assert.False(store.Saved.SkipIfEmbeddedJapanese);
        Assert.False(store.Saved.UseArchives);
        Assert.Equal("kept", store.Saved.ApiKey);
    }

    [Fact]
    public void AFullSaveSetsTheSwitches()
    {
        var store = new Store();
        var body = JsonSerializer.Deserialize<JimakuSettingsUpdate>("""{ "Enabled": false, "DryRun": false, "SkipIfEmbeddedJapanese": false, "UseArchives": false }""")!;

        Assert.IsType<NoContentResult>(Controller(store, admin: true).Save(body));

        Assert.False(store.Saved.Enabled);
        Assert.False(store.Saved.DryRun);
        Assert.False(store.Saved.SkipIfEmbeddedJapanese);
        Assert.False(store.Saved.UseArchives);
    }

    [Fact]
    public void ANonAdminIsRefusedScanUndoAndSettingsSave()
    {
        var store = new Store();
        var controller = Controller(store, admin: false);

        Assert.IsType<ForbidResult>(controller.Scan().Result);
        Assert.IsType<ForbidResult>(controller.Undo().Result);
        Assert.IsType<ForbidResult>(controller.UndoSeries(100).Result);
        Assert.IsType<ForbidResult>(controller.FetchAnyway(100).Result);
        Assert.IsType<ForbidResult>(controller.RespectEmbedded(100).Result);
        Assert.IsType<ForbidResult>(controller.Repair(dryRun: false).Result);
        Assert.IsType<ForbidResult>(controller.LastRepair().Result);
        Assert.IsType<ForbidResult>(controller.Save(new JimakuSettingsUpdate { DryRun = false, ApiKey = "stolen" }));

        Assert.Equal(0, store.Saves);
    }

    [Fact]
    public void TheAlwaysFetchList_IsSaved_AndShown_AndKeptWhenNotNamed()
    {
        var store = new Store();
        var controller = Controller(store, admin: true);

        Assert.IsType<NoContentResult>(controller.Save(new JimakuSettingsUpdate { AlwaysFetchSeries = [30, 0, 10, 30] }));
        Assert.Equal([10, 30], store.Saved.AlwaysFetchSeries);
        Assert.IsType<NoContentResult>(controller.Save(new JimakuSettingsUpdate { LanguageTag = "jpn" }));
        Assert.Equal([10, 30], store.Saved.AlwaysFetchSeries);
        Assert.Equal([10, 30], controller.Get().Value!.AlwaysFetchSeries);
    }

    [Fact]
    public void ANewInstall_StartsOff_AndInDryRun()
    {
        var config = new JimakuConfiguration();

        Assert.False(config.Enabled);
        Assert.True(config.DryRun);
    }
}
