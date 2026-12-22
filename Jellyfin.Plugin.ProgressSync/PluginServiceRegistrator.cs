using System;
using System.Net.Http;
using Jellyfin.Plugin.ProgressSync.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.ProgressSync;

/// <summary>
/// Registers the plugin's services with the server's dependency injection container.
/// </summary>
public sealed class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<LinkStore>();
        serviceCollection.AddSingleton<GlobalSyncSettingsStore>();
        serviceCollection.AddSingleton<ConcurrentStreamLimitStore>();
        serviceCollection.AddSingleton<MediaVisibilityStore>();
        serviceCollection.AddSingleton<MediaVisibilityService>();
        serviceCollection.AddSingleton<PersonalVisibilityAutomationService>();
        serviceCollection.AddSingleton<PushoverNotificationStore>();
        serviceCollection.AddSingleton<SeerrMusicSettingsStore>();
        serviceCollection.AddSingleton<WatchHistoryMenuStore>();
        serviceCollection.AddSingleton<WatchHistoryVisibilityStore>();
        serviceCollection.AddSingleton<PluginLogStore>();
        serviceCollection.AddHostedService<FavoriteDislikeService>();
        serviceCollection.AddSingleton<ProgressCopier>();
        serviceCollection.AddSingleton<WebInjectionStatus>();
        serviceCollection.AddHttpClient("ProgressSyncPushover", client => client.Timeout = TimeSpan.FromSeconds(10));
        serviceCollection.AddHostedService<LinkSyncService>();
        serviceCollection.AddHostedService<ConcurrentStreamLimitService>();
        serviceCollection.AddHostedService(provider => provider.GetRequiredService<MediaVisibilityService>());
        serviceCollection.AddSingleton<PushoverNotificationService>();
        serviceCollection.AddHostedService(provider => provider.GetRequiredService<PushoverNotificationService>());
        serviceCollection.AddHttpClient<SeerrMusicService>(client => client.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = true
            });
        serviceCollection.AddHostedService<WebInjectionService>();
    }
}
