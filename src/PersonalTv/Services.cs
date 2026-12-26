using System;
using System.IO;
using Jellyfin.Data.Events.Users;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using PersonalTv.Access;
using PersonalTv.CatchUp;
using PersonalTv.Files;
using PersonalTv.Guide;
using PersonalTv.Library;
using PersonalTv.Logins;
using PersonalTv.Tuner;
using PersonalTv.Xtream;

namespace PersonalTv;

/// <summary>Adds everything to the server.</summary>
public sealed class Services : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton(services =>
            new LoginStore(Path.Combine(services.GetRequiredService<IApplicationPaths>().DataPath, Plugin.Folder)));
        serviceCollection.AddSingleton<XtreamClient>(_ => new XtreamClient());
        serviceCollection.AddSingleton(services => new ChannelStore(
            services.GetRequiredService<XtreamClient>(),
            Path.Combine(services.GetRequiredService<IApplicationPaths>().CachePath, Plugin.Folder),
            services.GetRequiredService<ILogger<ChannelStore>>()));
        serviceCollection.AddSingleton(services => new GuideStore(
            services.GetRequiredService<XtreamClient>(),
            TimeProvider.System,
            services.GetRequiredService<ILogger<GuideStore>>()));
        serviceCollection.AddSingleton(services => new TitleStore(
            services.GetRequiredService<XtreamClient>(),
            Path.Combine(services.GetRequiredService<IApplicationPaths>().CachePath, Plugin.Folder, "titles"),
            TimeProvider.System,
            services.GetRequiredService<ILogger<TitleStore>>()));
        serviceCollection.AddSingleton(services =>
            new ShelfPlaces(Path.Combine(services.GetRequiredService<IApplicationPaths>().DataPath, Plugin.Folder, "library")));
        serviceCollection.AddSingleton(services =>
            new FileLinks(Path.Combine(services.GetRequiredService<IApplicationPaths>().DataPath, Plugin.Folder)));
        serviceCollection.AddSingleton<Lines>();
        serviceCollection.AddSingleton<FileRelay>();
        serviceCollection.AddSingleton<ShelfKeeper>();
        serviceCollection.TryAddSingleton(TimeProvider.System);
        serviceCollection.Configure<MvcOptions>(options => options.Filters.Add(new SourceFilter()));
        serviceCollection.AddSingleton<IChannel, CatchUpChannel>();
        serviceCollection.AddSingleton<TunerSettings>();
        serviceCollection.AddSingleton(services => new GuideTagger(
            services.GetRequiredService<ILibraryManager>(),
            TimeProvider.System,
            services.GetRequiredService<ILogger<GuideTagger>>()));
        serviceCollection.AddSingleton<TitleGuard>();
        serviceCollection.AddSingleton<ITunerHost, ProviderTuner>();
        serviceCollection.AddSingleton<IListingsProvider, ProviderGuide>();
        serviceCollection.AddSingleton<AccessKeeper>();
        serviceCollection.AddSingleton<LoginKeeper>();
        serviceCollection.AddScoped<IEventConsumer<UserCreatedEventArgs>, NewAccounts>();
        // In this order, so that everything is hidden before there is something to see.
        serviceCollection.AddHostedService(services => services.GetRequiredService<AccessKeeper>());
        serviceCollection.AddHostedService(services => services.GetRequiredService<GuideTagger>());
        serviceCollection.AddHostedService(services => services.GetRequiredService<TitleGuard>());
        serviceCollection.AddHostedService(services => services.GetRequiredService<LoginKeeper>());
    }
}
