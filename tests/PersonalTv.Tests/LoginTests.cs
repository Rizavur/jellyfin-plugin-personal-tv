using MediaBrowser.Model.LiveTv;
using PersonalTv.Logins;
using PersonalTv.Tuner;
using PersonalTv.Xtream;
using Xunit;

namespace PersonalTv.Tests;

public sealed class LoginTests
{
    [Fact]
    public async Task StaysAfterARestart()
    {
        await using var provider = await PretendProvider.Start();
        using var house = new House("Mia");
        var login = provider.Login(house.Person("Mia").Id) with
        {
            Choice = new ChannelChoice
            {
                Groups = new Dictionary<string, IReadOnlyList<int>> { ["1"] = [], ["2"] = [21] },
                Changes = new Dictionary<int, ChannelChange> { [11] = new("News", 101) },
            },
        };
        await house.Keeper.Save(login, default);

        var again = Assert.Single(new LoginStore(house.Folder).All);

        Assert.Equal((login.Id, login.Name, login.Address, login.Password), (again.Id, again.Name, again.Address, again.Password));
        Assert.Equal(login.Viewers, again.Viewers);
        Assert.Equal(2, again.Connections);
        Assert.Equal(new ChannelChange("News", 101), again.Choice.Changes[11]);
        Assert.True(again.Choice.Shows("1", 12));
        Assert.True(again.Choice.Shows("2", 21));
        Assert.False(again.Choice.Shows("2", 22));
        Assert.False(again.Choice.Shows("3", 31));
    }

    [Fact]
    public async Task OnlyTheServerCanReadTheFile()
    {
        await using var provider = await PretendProvider.Start();
        using var house = new House("Mia");
        await house.Keeper.Save(provider.Login(), default);

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(house.Folder, "logins.json")));
        }
    }

    [Fact]
    public void DoesNotOverwriteAFileThatItCannotRead()
    {
        using var house = new House();
        Directory.CreateDirectory(house.Folder);
        File.WriteAllText(Path.Combine(house.Folder, "logins.json"), "half a fi");

        Assert.Throws<System.Text.Json.JsonException>(() => { _ = new LoginStore(house.Folder); });
    }

    [Fact]
    public async Task AWrongLoginChangesNothing()
    {
        await using var provider = await PretendProvider.Start();
        using var house = new House("Mia", "Ben");

        await Assert.ThrowsAsync<XtreamException>(() =>
            house.Keeper.Save(provider.Login(house.Person("Mia").Id) with { Password = "wrong" }, default));

        Assert.Empty(house.Logins.All);
        Assert.Empty(house.Television.TunerHosts);
        Assert.Empty(House.HiddenFrom(house.Person("Ben")));
        Assert.Equal(0, house.GuideUpdates);
    }

    [Fact]
    public async Task JellyfinLearnsOfItWithoutThePassword()
    {
        await using var provider = await PretendProvider.Start();
        using var house = new House("Mia");
        house.Television.TunerHosts = [new TunerHostInfo { Id = "other", Type = "m3u" }];
        house.Television.ListingProviders = [new ListingsProviderInfo { Id = "guide", Type = "xmltv" }];

        var login = await house.Keeper.Save(provider.Login(), default);

        Assert.Equal(["other", login.Id.ToString("N")], house.Television.TunerHosts.Select(tuner => tuner.Id));
        Assert.Equal(2, house.Television.TunerHosts[1].TunerCount);
        Assert.Equal(["xmltv", ProviderTuner.Kind], house.Television.ListingProviders.Select(guide => guide.Type));
        Assert.Equal([login.Id.ToString("N")], house.Television.ListingProviders[1].EnabledTuners);
        Assert.False(house.Television.ListingProviders[1].EnableAllTuners);
        var written = System.Text.Json.JsonSerializer.Serialize(house.Television);
        Assert.DoesNotContain(PretendProvider.Password, written);
        Assert.DoesNotContain(provider.Address.Host, written);
        Assert.Equal(1, house.GuideUpdates);

        await house.Keeper.Remove(login.Id, default);

        Assert.Equal(["other"], house.Television.TunerHosts.Select(tuner => tuner.Id));
        Assert.Equal(["xmltv"], house.Television.ListingProviders.Select(guide => guide.Type));
    }

    [Fact]
    public async Task WritesTheSettingsOnlyWhenSomethingChanged()
    {
        await using var provider = await PretendProvider.Start();
        using var house = new House("Mia");
        await house.Keeper.Save(provider.Login(), default);

        Assert.False(TunerSettings.Match(house.Television, house.Logins.All));
        Assert.True(TunerSettings.Match(house.Television, [house.Logins.All[0] with { Name = "Other" }]));
    }
}
