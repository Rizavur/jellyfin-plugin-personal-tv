using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;
using PersonalTv.Logins;
using PersonalTv.Xtream;

namespace PersonalTv.Library;

/// <summary>
/// Knows what the provider says about a film or show. Comes last, for those that nobody else knows. Jellyfin finds this
/// class by itself.
/// </summary>
/// <param name="logins">The logins.</param>
/// <param name="titles">Their films and shows.</param>
/// <param name="places">Where the files are.</param>
/// <param name="client">Loads the posters.</param>
public sealed class TitleFacts(LoginStore logins, TitleStore titles, ShelfPlaces places, XtreamClient client)
    : IRemoteMetadataProvider<Movie, MovieInfo>, IRemoteMetadataProvider<Series, SeriesInfo>, IRemoteImageProvider, IHasOrder
{
    /// <inheritdoc />
    public string Name => "Personal TV";

    /// <inheritdoc />
    public int Order => 1000;

    /// <inheritdoc />
    public Task<MetadataResult<Movie>> GetMetadata(MovieInfo info, CancellationToken cancellationToken) => About<Movie>(info, cancellationToken);

    /// <inheritdoc />
    public Task<MetadataResult<Series>> GetMetadata(SeriesInfo info, CancellationToken cancellationToken) => About<Series>(info, cancellationToken);

    /// <inheritdoc />
    public Task<IEnumerable<RemoteSearchResult>> GetSearchResults(MovieInfo searchInfo, CancellationToken cancellationToken) =>
        Task.FromResult<IEnumerable<RemoteSearchResult>>([]);

    /// <inheritdoc />
    public Task<IEnumerable<RemoteSearchResult>> GetSearchResults(SeriesInfo searchInfo, CancellationToken cancellationToken) =>
        Task.FromResult<IEnumerable<RemoteSearchResult>>([]);

    /// <inheritdoc />
    public bool Supports(BaseItem item) => item is Movie or Series && places.Meaning(item.Path) is not null;

    /// <inheritdoc />
    public IEnumerable<ImageType> GetSupportedImages(BaseItem item) => [ImageType.Primary];

    /// <inheritdoc />
    public async Task<IEnumerable<RemoteImageInfo>> GetImages(BaseItem item, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (await Find(item.Path, cancellationToken).ConfigureAwait(false) is not (var login, { Picture: { } picture })
            || !Uri.TryCreate(picture, UriKind.Absolute, out var address) || !address.Scheme.StartsWith("http", StringComparison.Ordinal))
        {
            return [];
        }

        // Says whose it is, because that decides where it may lead.
        return [new RemoteImageInfo { ProviderName = Name, Type = ImageType.Primary, Url = new UriBuilder(address) { Fragment = login.Id.ToString("N") }.Uri.AbsoluteUri }];
    }

    /// <inheritdoc />
    public Task<HttpResponseMessage> GetImageResponse(string url, CancellationToken cancellationToken)
    {
        var address = new Uri(url);
        var login = Guid.TryParseExact(address.Fragment.TrimStart('#'), "N", out var id) ? logins.Find(id) : null;
        return client.OpenPicture(login ?? throw new ArgumentException("Not a poster of a provider", nameof(url)), address, cancellationToken);
    }

    private async Task<MetadataResult<T>> About<T>(ItemLookupInfo info, CancellationToken cancellation)
        where T : BaseItem, new()
    {
        if (await Find(info.Path, cancellation).ConfigureAwait(false) is not (_, var title))
        {
            return new MetadataResult<T>();
        }

        var name = TitleName.Of(title);
        var item = new T { Name = name.Title, ProductionYear = name.Year, Overview = title.Text };
        return new MetadataResult<T> { HasMetadata = true, Item = item, Provider = Name };
    }

    private async Task<(TvLogin Login, XtreamTitle Title)?> Find(string? path, CancellationToken cancellation)
    {
        if (places.Meaning(path) is not var (whose, kind, name) || logins.Find(whose) is not { } login
            || !Shelf.TitlesIn(places.Of(whose, kind)).TryGetValue(name, out var id))
        {
            return null;
        }

        var all = await titles.Everything(login, kind, mayBeOld: true, cancellation).ConfigureAwait(false);
        foreach (var title in all.Titles)
        {
            if (title.Id == id)
            {
                return (login, title);
            }
        }

        return null;
    }
}
