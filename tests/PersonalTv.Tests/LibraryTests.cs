using PersonalTv.Library;
using PersonalTv.Logins;
using PersonalTv.Xtream;
using Xunit;

namespace PersonalTv.Tests;

public sealed class LibraryTests
{
    [Theory]
    [InlineData("EN - Dune (2021) [4K]", "Dune", 2021, "EN 4K")]
    [InlineData("|EN| Dune - 2021", "Dune", 2021, "EN")]
    [InlineData("[MULTI] Dune 4K", "Dune", null, "MULTI 4K")]
    [InlineData("DE | Das Boot", "Das Boot", null, "DE")]
    [InlineData("1917 (2019)", "1917", 2019, "")]
    [InlineData("1917", "1917", null, "")]
    [InlineData("Blade Runner 2049", "Blade Runner 2049", null, "")]
    [InlineData("Se7en", "Se7en", null, "")]
    [InlineData("IT", "IT", null, "")]
    [InlineData("Mission: Impossible - Fallout (2018)", "Mission: Impossible - Fallout", 2018, "")]
    [InlineData("X-Men", "X-Men", null, "")]
    [InlineData("The Office (US)", "The Office", null, "US")]
    [InlineData("Alien (Director's Cut)", "Alien (Director's Cut)", null, "")]
    [InlineData("WALL-E", "WALL-E", null, "")]
    [InlineData("  Up  ", "Up", null, "")]
    [InlineData("UP", "UP", null, "")]
    [InlineData("4K", "4K", null, "")]
    public void FindsTheTitleInWhatAProviderCallsIt(string name, string title, int? year, string label) =>
        Assert.Equal(new TitleName(title, year, label), TitleName.Of(Film(1, name)));

    [Fact]
    public void TheSameFilmTwiceIsOneFilmWithTwoVersions()
    {
        var shelf = Shelf.OfFilms([Film(501, "EN - Dune (2021) [4K]") with { Tmdb = 438631 }, Film(502, "Dune (2021)"), Film(503, "Up")], film => $"link {film.Id}");

        Assert.Equal(
            new Dictionary<string, string>
            {
                [Path.Combine("Dune (2021) [tmdbid-438631]", "Dune (2021) [tmdbid-438631] - EN 4K.strm")] = "link 501",
                [Path.Combine("Dune (2021) [tmdbid-438631]", "Dune (2021) [tmdbid-438631] - 502.strm")] = "link 502",
                [Path.Combine("Up", "Up.strm")] = "link 503",
            },
            shelf.Files);
    }

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("..")]
    [InlineData("C:\\Windows")]
    [InlineData("a/../../b")]
    [InlineData("\0\n")]
    [InlineData("What? \"Yes\" <No> | *")]
    public void ANameNeverLeadsOutOfTheFolder(string name)
    {
        using var place = new Place();

        Shelf.OfFilms([Film(1, name)], _ => "link").Write(place.Path);

        var film = Assert.Single(Directory.GetFiles(place.Path, "*.strm", SearchOption.AllDirectories));
        Assert.Equal(3, Path.GetRelativePath(Path.GetDirectoryName(place.Path)!, film).Split(Path.DirectorySeparatorChar).Length);
    }

    [Fact]
    public void ChangesOnlyWhatIsDifferent()
    {
        using var place = new Place();
        Assert.True(Shelf.OfFilms([Film(1, "Up"), Film(2, "Down")], film => $"link {film.Id}").Write(place.Path));
        var up = Path.Combine(place.Path, "Up", "Up.strm");
        File.SetLastWriteTimeUtc(up, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.False(Shelf.OfFilms([Film(1, "Up"), Film(2, "Down")], film => $"link {film.Id}").Write(place.Path));
        Assert.True(Shelf.OfFilms([Film(1, "Up"), Film(3, "Left")], film => $"link {film.Id}").Write(place.Path));

        Assert.Equal(2020, File.GetLastWriteTimeUtc(up).Year);
        Assert.Equal(["Left", "Up"], Directory.GetDirectories(place.Path).Select(Path.GetFileName).Order());
        Assert.Equal(3, Shelf.TitlesIn(place.Path)["Left"]);
    }

    /// <summary>Otherwise a provider that is busy for a moment takes a show away, and where everybody was in it.</summary>
    [Fact]
    public void KeepsTheEpisodesOfAShowThatNobodyKnowsRightNow()
    {
        using var place = new Place();
        Shelf.OfShows([(Film(70, "The Lake"), [new(900, 1, 1, "mkv"), new(901, 1, 2, "mkv")])], episode => $"link {episode.Id}").Write(place.Path);
        Assert.Equal("link 901", File.ReadAllText(Path.Combine(place.Path, "The Lake", "Season 01", "The Lake S01E02.strm")));

        Assert.False(Shelf.OfShows([(Film(70, "The Lake"), null)], episode => $"link {episode.Id}").Write(place.Path));

        Assert.Equal(2, Directory.GetFiles(place.Path, "*.strm", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public async Task KnowsWhatAProviderHas()
    {
        await using var provider = await PretendProvider.Start();
        using var house = new House("Mia");
        var login = provider.Login();

        var films = await house.Titles.Everything(login, TitleKind.Film, false, default);
        var shows = await house.Titles.Everything(login, TitleKind.Show, false, default);
        var episodes = await house.Titles.Episodes(login, shows.Titles[0], default);

        Assert.Equal([501, 502, 503], films.Titles.Select(film => film.Id));
        Assert.Equal(438631, films.Titles[0].Tmdb);
        Assert.Equal(["5", "6"], films.Titles[1].Groups);
        Assert.Equal("A lake.", shows.Titles[0].Text);
        Assert.Equal([(1, 1), (1, 2), (2, 1)], episodes!.Select(episode => (episode.Season, episode.Number)));
    }

    [Fact]
    public async Task KeepsEverythingWhenTheProviderDoesNotAnswer()
    {
        await using var provider = await PretendProvider.Start();
        using var house = new House("Mia");
        var login = provider.Login();
        await house.Titles.Everything(login, TitleKind.Film, false, default);

        provider.IsDown = true;
        Assert.Equal(3, (await house.Titles.Everything(login, TitleKind.Film, false, default)).Titles.Count);
        provider.IsDown = false;
        provider.Films = "[]";
        Assert.Equal(3, (await house.Titles.Everything(login, TitleKind.Film, false, default)).Titles.Count);
    }

    /// <summary>A provider with thousands of shows must not be asked for each of them every night.</summary>
    [Fact]
    public async Task AsksForEpisodesOnlyWhenAShowHasChanged()
    {
        await using var provider = await PretendProvider.Start();
        using var house = new House("Mia");
        var login = provider.Login();
        var show = (await house.Titles.Everything(login, TitleKind.Show, false, default)).Titles[0];

        await house.Titles.Episodes(login, show, default);
        await house.Titles.Episodes(login, show, default);
        Assert.Single(provider.Questions, question => question == "get_series_info");

        await house.Titles.Episodes(login, show with { Changed = show.Changed + 1 }, default);
        Assert.Equal(2, provider.Questions.Count(question => question == "get_series_info"));
    }

    [Fact]
    public void KnowsWhoseAFileIs()
    {
        using var place = new Place();
        var places = new ShelfPlaces(place.Path);
        var login = Guid.NewGuid();

        var file = Path.Combine(places.Of(login, TitleKind.Show), "The Lake", "Season 01", "x.strm");

        Assert.Equal((login, TitleKind.Show, "The Lake"), places.Meaning(file));
        Assert.Null(places.Meaning("/media/films/Up/Up.mkv"));
        Assert.Null(places.Meaning(null));
    }

    private static XtreamTitle Film(int id, string name) => new(id, name, ["1"]) { Extension = "mkv" };

    private sealed class Place : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("personal-tv-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
