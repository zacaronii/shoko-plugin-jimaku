// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Plugin;
using Shoko.Abstractions.Plugin.Enums;
using Shoko.Abstractions.Plugin.Models;

namespace Shoko.Plugin.Jimaku;

/// <summary>
/// The plugin. Its identity comes from the project's <c>Plugin*</c>
/// properties; this half registers its settings and services.
/// </summary>
public partial class Plugin : IPlugin<JimakuConfiguration>, IPluginServiceRegistration
{
    private const string UserAgent = "shoko-plugin-jimaku";

    /// <summary>
    /// The settings page: Shoko 6's Web UI has no page for a plugin's
    /// configuration, so the API key and switches are set here (admins only).
    /// </summary>
    public IReadOnlyList<PluginPage> GetPages() =>
    [
        new() { Name = "Jimaku settings", Url = "/plugin/jimaku/settings", Visibility = PluginPageVisibility.Authenticated, CanEmbed = true },
    ];

    /// <inheritdoc/>
    public static void RegisterServices(IServiceCollection serviceCollection, IApplicationPaths applicationPaths)
    {
        serviceCollection
            .AddHttpClient(JimakuClient.HttpClientName, client =>
            {
                client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(UserAgent, Version));
                client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("(+https://github.com/zacaronii/shoko-plugin-jimaku)"));
                client.Timeout = TimeSpan.FromSeconds(60);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All, PooledConnectionLifetime = TimeSpan.FromMinutes(2) });

        serviceCollection
            .AddHttpClient(MappingStore.HttpClientName, client =>
            {
                client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(UserAgent, Version));
                client.Timeout = TimeSpan.FromMinutes(5);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All });

        serviceCollection.AddSingleton(provider =>
        {
            var config = provider.GetRequiredService<ConfigurationProvider<JimakuConfiguration>>();
            var factory = provider.GetRequiredService<IHttpClientFactory>();
            var gate = new RequestGate(() => config.Load().RequestsPerMinute, TimeProvider.System);
            return new JimakuClient(() => factory.CreateClient(JimakuClient.HttpClientName), () => config.Load().ApiKey, gate, TimeProvider.System);
        });

        serviceCollection.AddSingleton<IMappingSource>(provider =>
        {
            var config = provider.GetRequiredService<ConfigurationProvider<JimakuConfiguration>>();
            var paths = provider.GetRequiredService<PluginPaths<Plugin>>();
            return new MappingStore(
                provider.GetRequiredService<IHttpClientFactory>(),
                () => config.Load(),
                paths.GetCacheFile("anibridge-mappings.json"),
                TimeProvider.System,
                provider.GetRequiredService<ILogger<MappingStore>>()
            );
        });

        serviceCollection.AddSingleton(provider =>
        {
            var paths = provider.GetRequiredService<PluginPaths<Plugin>>();
            return new SidecarRecords(paths.GetDatabaseFile("written-subtitles.json"), provider.GetRequiredService<ILogger<SidecarRecords>>());
        });

        serviceCollection.AddSingleton(provider =>
        {
            var config = provider.GetRequiredService<ConfigurationProvider<JimakuConfiguration>>();
            var paths = provider.GetRequiredService<PluginPaths<Plugin>>();
            return new SubtitleService(
                provider.GetRequiredService<JimakuClient>(),
                provider.GetRequiredService<IMappingSource>(),
                provider.GetRequiredService<SidecarRecords>(),
                () => config.Load(),
                TimeProvider.System,
                provider.GetRequiredService<ILogger<SubtitleService>>(),
                // A folder beside the mapping file in the plugin's cache folder.
                new ArchiveCache(Path.Combine(Path.GetDirectoryName(paths.GetCacheFile("anibridge-mappings.json"))!, "archives"), TimeProvider.System)
            );
        });

        serviceCollection.AddSingleton(provider =>
        {
            var paths = provider.GetRequiredService<PluginPaths<Plugin>>();
            return new ReportStore(paths.GetDatabaseFile("last-scan.json"), TimeProvider.System, provider.GetRequiredService<ILogger<ReportStore>>());
        });
        serviceCollection.AddSingleton<ILibraryLookup, ShokoLibraryLookup>();
        serviceCollection.AddSingleton<ReportService>();
        serviceCollection.AddSingleton(provider =>
        {
            var paths = provider.GetRequiredService<PluginPaths<Plugin>>();
            return new WaitingStore(paths.GetDatabaseFile("waiting-videos.json"), provider.GetRequiredService<ILogger<WaitingStore>>());
        });
        serviceCollection.AddSingleton<SubtitleQueue>();
        serviceCollection.AddHostedService(provider => provider.GetRequiredService<SubtitleQueue>());
        serviceCollection.AddSingleton<SubtitleRepair>();
        serviceCollection.AddHostedService(provider => provider.GetRequiredService<SubtitleRepair>());
    }

    private static string Version => typeof(Plugin).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";
}
