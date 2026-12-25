using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.LiveTv;
using PersonalTv.Access;
using PersonalTv.Logins;
using PersonalTv.Tuner;
using PersonalTv.Xtream;

namespace PersonalTv.Guide;

/// <summary>Tells Jellyfin what is on.</summary>
/// <param name="logins">The logins.</param>
/// <param name="channels">Their channels.</param>
/// <param name="guides">Their guides.</param>
/// <param name="tagger">Hides the programmes from others.</param>
public sealed class ProviderGuide(LoginStore logins, ChannelStore channels, GuideStore guides, GuideTagger tagger) : IListingsProvider
{
    /// <summary>
    /// Jellyfin leaves a programme alone if this mark is the same as last time, which is most of the work of an update.
    /// It only does so for marks that begin like those of its own guides. The number changes when <see cref="Info"/>
    /// makes something else of a programme.
    /// </summary>
    private const string Mark = "xmltv-sha256-v1:personal-tv-1-";

    /// <inheritdoc />
    public string Name => "Personal TV";

    /// <inheritdoc />
    public string Type => ProviderTuner.Kind;

    /// <inheritdoc />
    public async Task<IEnumerable<ProgramInfo>> GetProgramsAsync(
        ListingsProviderInfo info,
        string channelId,
        DateTime startDateUtc,
        DateTime endDateUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (ProviderTuner.Meaning(channelId) is not { } place || logins.Find(place.Login) is not { } login)
        {
            return [];
        }

        var shown = await channels.Shown(login, mayBeOld: true, cancellationToken).ConfigureAwait(false);
        if (shown.Find(place.Stream) is not { } channel)
        {
            return [];
        }

        var programmes = await guides.Get(login, channel, shown.All, cancellationToken).ConfigureAwait(false);
        tagger.Follow(channelId);
        return from programme in programmes
               where programme.End.UtcDateTime > startDateUtc && programme.Start.UtcDateTime < endDateUtc
               select Info(programme, channelId, info);
    }

    /// <inheritdoc />
    public async Task<List<ChannelInfo>> GetChannels(ListingsProviderInfo info, CancellationToken cancellationToken)
    {
        var found = new List<ChannelInfo>();
        foreach (var login in logins.All)
        {
            try
            {
                var shown = await channels.Shown(login, mayBeOld: true, cancellationToken).ConfigureAwait(false);
                found.AddRange(from channel in shown.All
                               where channel.GuideId is not null
                               select new ChannelInfo { Id = ProviderTuner.IdOf(login.Id, channel.Stream), Name = channel.Name });
            }
            catch (XtreamException)
            {
                // The tuner has written about it already.
            }
        }

        return found;
    }

    /// <inheritdoc />
    public Task Validate(ListingsProviderInfo info, bool validateLogin, bool validateListings) => Task.CompletedTask;

    /// <inheritdoc />
    public Task<List<NameIdPair>> GetLineups(ListingsProviderInfo info, string country, string location) =>
        Task.FromResult<List<NameIdPair>>([]);

    /// <summary>Puts a programme into Jellyfin's words.</summary>
    internal static ProgramInfo Info(XtreamProgramme programme, string channel, ListingsProviderInfo words)
    {
        var isEpisode = programme.Episode is not null || programme.Number is not null;
        return new ProgramInfo
        {
            // Jellyfin adds the channel.
            Id = programme.Start.UtcDateTime.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture),
            ChannelId = channel,
            Name = programme.Title,
            EpisodeTitle = programme.Episode,
            Overview = programme.Text,
            StartDate = programme.Start.UtcDateTime,
            EndDate = programme.End.UtcDateTime,
            Genres = [.. programme.Kinds],
            ImageUrl = programme.Picture,
            HasImage = programme.Picture is not null,
            SeasonNumber = programme.Season,
            EpisodeNumber = programme.Number,
            IsRepeat = programme.IsRepeat,
            IsSeries = isEpisode,
            // Recording a whole series goes by this.
            SeriesId = isEpisode ? programme.Title : null,
            IsMovie = Is(words.MovieCategories),
            IsSports = Is(words.SportsCategories),
            IsNews = Is(words.NewsCategories),
            IsKids = Is(words.KidsCategories),
            Etag = Mark + Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(programme))),
        };

        bool Is(string[] kinds) => programme.Kinds.Any(kind => kinds.Contains(kind, StringComparer.OrdinalIgnoreCase));
    }
}
