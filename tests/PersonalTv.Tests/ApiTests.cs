using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PersonalTv.Api;
using PersonalTv.Xtream;
using Xunit;

namespace PersonalTv.Tests;

/// <summary>Asks like an app does, with a pretend server around the plugin.</summary>
public sealed class ApiTests
{
    [Fact]
    public async Task NobodyGetsInWithoutAnAccount()
    {
        await using var place = await Place.Start("Admin");

        Assert.Equal(HttpStatusCode.Unauthorized, (await place.Ask(null, HttpMethod.Get, "Logins")).StatusCode);
    }

    [Fact]
    public async Task AnAdministratorChoosesWhoMayWatch()
    {
        await using var provider = await PretendProvider.Start();
        await using var place = await Place.Start("Admin", "Ben", "Guest");
        var ben = place.House.Person("Ben");

        var added = await place.Add("Admin", provider, viewers: [ben.Id, Guid.NewGuid()]);

        Assert.Equal([ben.Id], added.Viewers);
        Assert.False(added.CanWatch);
        Assert.Equal(2, added.Connections);
        var seen = Assert.Single(await place.Logins("Ben"));
        Assert.True(seen.CanWatch);
        Assert.False(seen.CanEdit);
        Assert.Null(seen.Address);
        Assert.Null(seen.UserName);
        Assert.Null(seen.Viewers);
        Assert.Empty(await place.Logins("Guest"));
    }

    [Fact]
    public async Task PeopleHaveNoSayInTheLoginsOfOthers()
    {
        await using var provider = await PretendProvider.Start();
        await using var place = await Place.Start("Admin", "Ben");
        var login = await place.Add("Admin", provider, viewers: [place.House.Person("Ben").Id]);
        var way = $"Logins/{login.Id}";

        Assert.Equal(HttpStatusCode.NotFound, (await place.Ask("Ben", HttpMethod.Put, way, new LoginDraft { Name = "Mine" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await place.Ask("Ben", HttpMethod.Delete, way)).StatusCode);
        foreach (var part in new[] { "Account", "Groups", "Groups/Channels?group=1", "Channels", "Choice", "Titles/Film/Groups", "Titles/Show?group=8" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await place.Ask("Ben", HttpMethod.Get, $"{way}/{part}")).StatusCode);
        }

        Assert.Single(place.House.Logins.All);
    }

    [Fact]
    public async Task NobodyIsToldAPassword()
    {
        await using var provider = await PretendProvider.Start();
        await using var place = await Place.Start("Admin");
        var login = await place.Add("Admin", provider);

        foreach (var part in new[] { "Logins", $"Logins/{login.Id}/Account", $"Logins/{login.Id}/Groups", $"Logins/{login.Id}/Choice" })
        {
            var answer = await place.Ask("Admin", HttpMethod.Get, part);
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            Assert.DoesNotContain(PretendProvider.Password, WebUtility.HtmlDecode(await answer.Content.ReadAsStringAsync()));
        }
    }

    /// <summary>Otherwise the password that is kept could be sent to a server of one's own.</summary>
    [Fact]
    public async Task ANewAddressNeedsThePasswordAgain()
    {
        await using var provider = await PretendProvider.Start();
        await using var other = await PretendProvider.Start();
        await using var place = await Place.Start("Admin");
        var login = await place.Add("Admin", provider);

        var answer = await place.Ask("Admin", HttpMethod.Put, $"Logins/{login.Id}", new LoginDraft { Address = other.Address.ToString() });

        Assert.Equal("MissingLogin", await Place.Problem(answer));
        Assert.Empty(other.Questions);
    }

    [Fact]
    public async Task SaysWhyALoginIsRefused()
    {
        await using var provider = await PretendProvider.Start();
        await using var place = await Place.Start("Admin");

        Assert.Equal("WrongLogin", await Place.Problem(await place.Ask("Admin", HttpMethod.Post, "Logins", Draft(provider) with { Password = "no" })));
        Assert.Equal("InvalidAddress", await Place.Problem(await place.Ask("Admin", HttpMethod.Post, "Logins", Draft(provider) with { Address = "not one" })));
        Assert.Equal("MissingLogin", await Place.Problem(await place.Ask("Admin", HttpMethod.Post, "Logins", Draft(provider) with { UserName = " " })));
    }

    [Fact]
    public async Task PeopleEnterTheirOwnButNotIntoTheHomeNetwork()
    {
        await using var provider = await PretendProvider.Start();
        await using var place = await Place.Start("Admin", "Ben", "Child");
        place.House.Person("Child").SetPermission(PermissionKind.EnableLiveTvAccess, false);

        // The pretend provider is on this computer, which only an administrator may use.
        Assert.Equal("NotAllowed", await Place.Problem(await place.Ask("Ben", HttpMethod.Post, "Logins", Draft(provider))));
        Assert.True((await place.Read<LoginsMessage>("Ben", "Logins")).MayAdd);
        Assert.False((await place.Read<LoginsMessage>("Child", "Logins")).MayAdd);
        Assert.Equal(HttpStatusCode.Forbidden, (await place.Ask("Child", HttpMethod.Post, "Logins", Draft(provider))).StatusCode);
        place.Settings.AllowsOwnLogins = false;
        Assert.Equal(HttpStatusCode.Forbidden, (await place.Ask("Ben", HttpMethod.Post, "Logins", Draft(provider))).StatusCode);
        Assert.Empty(provider.Questions);
    }

    [Fact]
    public async Task ChoosesChannels()
    {
        await using var provider = await PretendProvider.Start();
        await using var place = await Place.Start("Admin");
        var login = await place.Add("Admin", provider);
        // Nothing is shown until somebody chooses it.
        Assert.Empty(await place.House.Tuner.GetChannels(true, default));

        var groups = await place.Read<List<GroupMessage>>("Admin", $"Logins/{login.Id}/Groups");
        Assert.Equal([new GroupMessage("1", "UK", 2), new GroupMessage("2", "Kids", 1)], groups);
        var channels = await place.Read<List<ChannelMessage>>("Admin", $"Logins/{login.Id}/Groups/Channels?group=1");
        Assert.Equal(["UK: News", "UK: Sports"], channels.Select(channel => channel.Name));

        var answer = await place.Ask("Admin", HttpMethod.Put, $"Logins/{login.Id}/Choice", new
        {
            Groups = new Dictionary<string, int[]> { ["1"] = [11] },
            Changes = new Dictionary<string, object> { ["11"] = new { Name = "News" }, ["12"] = new { Name = " " } },
        });

        Assert.Equal(1, (await answer.Content.ReadFromJsonAsync<LoginMessage>(Place.Format))!.Channels);
        Assert.Equal("News", Assert.Single(await place.House.Tuner.GetChannels(true, default)).Name);
        Assert.Single(place.House.Logins.All[0].Choice.Changes);
        // Whoever changes the name wants to see the one of the provider.
        Assert.Equal("UK: News", Assert.Single(await place.Read<List<ChannelMessage>>("Admin", $"Logins/{login.Id}/Channels")).Name);
    }

    [Fact]
    public async Task FilmsAndShowsAreChosenByGroup()
    {
        await using var provider = await PretendProvider.Start();
        await using var place = await Place.Start("Admin");
        var login = await place.Add("Admin", provider);
        var updates = place.House.ShelfUpdates;

        Assert.Equal(
            [new TitleGroupMessage("5", "New", 2), new TitleGroupMessage("6", "Old", 2)],
            await place.Read<List<TitleGroupMessage>>("Admin", $"Logins/{login.Id}/Titles/Film/Groups"));
        Assert.Equal(
            ["The Lake (2020)", "Nobody Home"],
            (await place.Read<List<TitleMessage>>("Admin", $"Logins/{login.Id}/Titles/Show?group=8")).Select(show => show.Name));

        await place.Ask("Admin", HttpMethod.Put, $"Logins/{login.Id}/Choice", new
        {
            Groups = new Dictionary<string, int[]> { ["1"] = [] },
            Changes = new Dictionary<string, object>(),
            Films = new { IsOn = true, Groups = new Dictionary<string, int[]> { ["6"] = [503] } },
            CatchUp = true,
        });

        var saved = place.House.Logins.All[0];
        Assert.True(saved.Films.Has(new XtreamTitle(503, "A Quiet House", ["6"])));
        Assert.False(saved.Films.Has(new XtreamTitle(502, "Dune", ["5", "6"])));
        Assert.False(saved.Shows.IsOn);
        Assert.True(saved.ShowsCatchUp);
        Assert.Equal(updates + 1, place.House.ShelfUpdates);
    }

    /// <summary>Apps from before there were films say nothing about them. That must not turn them off.</summary>
    [Fact]
    public async Task WhatAnAppDoesNotKnowStaysAsItIs()
    {
        await using var provider = await PretendProvider.Start();
        await using var place = await Place.Start("Admin");
        var login = await place.Add("Admin", provider);
        var way = $"Logins/{login.Id}/Choice";
        await place.Ask("Admin", HttpMethod.Put, way, new { Films = new { IsOn = true, Groups = new Dictionary<string, int[]> { ["5"] = [] } }, CatchUp = true });
        var (shelves, guides) = (place.House.ShelfUpdates, place.House.GuideUpdates);

        await place.Ask("Admin", HttpMethod.Put, way, new { Groups = new Dictionary<string, int[]> { ["2"] = [] }, Changes = new Dictionary<string, object>() });

        var choice = await place.Read<ChoiceMessage>("Admin", way);
        Assert.True(choice.Films!.IsOn);
        Assert.True(choice.CatchUp);
        Assert.Equal(["2"], choice.Groups.Keys);
        Assert.Equal((shelves, guides + 1), (place.House.ShelfUpdates, place.House.GuideUpdates));
    }

    /// <summary>The links in the library have no account in them, so the seal has to be right.</summary>
    [Fact]
    public async Task AFilmPlaysOnlyWithTheRightLink()
    {
        await using var provider = await PretendProvider.Start();
        await using var place = await Place.Start("Admin");
        var login = await place.Add("Admin", provider);
        var link = new Uri(place.House.Links.To("http://x", login.Id, "movie", "501.mkv")).PathAndQuery["/PersonalTv/".Length..];

        Assert.Equal(provider.Film.Length, (await (await place.Ask(null, HttpMethod.Get, link)).Content.ReadAsByteArrayAsync()).Length);
        Assert.Equal(HttpStatusCode.NotFound, (await place.Ask(null, HttpMethod.Get, link.Replace("501", "502", StringComparison.Ordinal))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await place.Ask(null, HttpMethod.Get, link.Split('?')[0])).StatusCode);
    }

    [Fact]
    public async Task RemovesALogin()
    {
        await using var provider = await PretendProvider.Start();
        await using var place = await Place.Start("Admin");
        var login = await place.Add("Admin", provider);

        Assert.Equal(HttpStatusCode.NoContent, (await place.Ask("Admin", HttpMethod.Delete, $"Logins/{login.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await place.Ask("Admin", HttpMethod.Delete, $"Logins/{login.Id}")).StatusCode);
        Assert.Empty(await place.House.Tuner.GetChannels(true, default));
    }

    private static LoginDraft Draft(PretendProvider provider) => new()
    {
        Name = "TV",
        Address = provider.Address.ToString(),
        UserName = PretendProvider.UserName,
        Password = PretendProvider.Password,
    };

    private sealed class Place : IAsyncDisposable
    {
        /// <summary>The way Jellyfin writes, with capital letters.</summary>
        public static readonly JsonSerializerOptions Format = new();

        private readonly WebApplication _app;
        private readonly HttpClient _http;

        private Place(WebApplication app, House house, PluginConfiguration settings)
        {
            _app = app;
            House = house;
            Settings = settings;
            _http = new HttpClient { BaseAddress = new Uri(app.Urls.First() + "/PersonalTv/") };
        }

        public House House { get; }

        public PluginConfiguration Settings { get; }

        /// <summary>Whoever is called Admin is one.</summary>
        public static async Task<Place> Start(params string[] names)
        {
            var house = new House(names);
            var (paths, aboutPaths) = Pretend<IApplicationPaths>.New();
            aboutPaths.On("get_PluginsPath", _ => house.Folder).On("get_PluginConfigurationsPath", _ => house.Folder);
            var (files, aboutFiles) = Pretend<IXmlSerializer>.New();
            aboutFiles.On("SerializeToFile", _ => null);
            var plugin = new Plugin(paths, files);
            var (plugins, aboutPlugins) = Pretend<IPluginManager>.New();
            aboutPlugins.On("GetPlugin", _ => new LocalPlugin(house.Folder, true, new PluginManifest { Id = Plugin.Key }) { Instance = plugin });

            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddSingleton(house.Logins).AddSingleton(house.Keeper).AddSingleton(house.Channels)
                .AddSingleton(house.Client).AddSingleton(house.Titles).AddSingleton(house.Links).AddSingleton(house.Relay).AddSingleton(house.Users).AddSingleton(plugins).AddSingleton(house);
            builder.Services.AddControllers().AddApplicationPart(typeof(LoginsController).Assembly)
                .AddJsonOptions(options => options.JsonSerializerOptions.PropertyNamingPolicy = null);
            builder.Services.AddAuthentication("Pretend").AddScheme<AuthenticationSchemeOptions, Door>("Pretend", null);
            builder.Services.AddAuthorization();
            var app = builder.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapControllers();
            await app.StartAsync();
            return new Place(app, house, plugin.Configuration);
        }

        public static async Task<string?> Problem(HttpResponseMessage answer)
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, answer.StatusCode);
            return (await answer.Content.ReadFromJsonAsync<ProblemMessage>(Format))?.Problem;
        }

        public async Task<HttpResponseMessage> Ask(string? who, HttpMethod method, string way, object? body = null)
        {
            using var request = new HttpRequestMessage(method, way);
            if (who is not null)
            {
                request.Headers.Add("Who", who);
            }

            request.Content = body is null ? null : JsonContent.Create(body, body.GetType(), options: Format);
            return await _http.SendAsync(request);
        }

        public async Task<T> Read<T>(string who, string way) =>
            (await (await Ask(who, HttpMethod.Get, way)).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<T>(Format))!;

        public async Task<IReadOnlyList<LoginMessage>> Logins(string who) => (await Read<LoginsMessage>(who, "Logins")).Logins;

        public async Task<LoginMessage> Add(string who, PretendProvider provider, IReadOnlyList<Guid>? viewers = null) =>
            (await (await Ask(who, HttpMethod.Post, "Logins", Draft(provider) with { Viewers = viewers }))
                .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<LoginMessage>(Format))!;

        public async ValueTask DisposeAsync()
        {
            _http.Dispose();
            await _app.DisposeAsync();
        }
    }

    private sealed class Door(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, House house)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (Request.Headers["Who"].FirstOrDefault() is not { } name)
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            User user = house.Person(name);
            var identity = new ClaimsIdentity(
                [new Claim("Jellyfin-UserId", user.Id.ToString("N")), new Claim(ClaimTypes.Role, name == "Admin" ? "Administrator" : "User")],
                Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
