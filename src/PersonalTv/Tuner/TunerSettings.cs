using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.Tasks;
using PersonalTv.Logins;

namespace PersonalTv.Tuner;

/// <summary>
/// Keeps an entry for each login in Jellyfin's own television settings. Without one, Jellyfin thinks that there is no
/// television. No address and no password is in there.
/// </summary>
/// <param name="settings">Jellyfin's settings.</param>
/// <param name="tasks">What Jellyfin does in the background.</param>
public sealed class TunerSettings(IConfigurationManager settings, ITaskManager tasks)
{
    private const string Television = "livetv";

    /// <summary>Makes the entries match the logins.</summary>
    /// <param name="logins">All logins.</param>
    public void Match(IReadOnlyList<TvLogin> logins)
    {
        var options = settings.GetConfiguration<LiveTvOptions>(Television);
        if (Match(options, logins))
        {
            settings.SaveConfiguration(Television, options);
        }
    }

    /// <summary>Asks for the channels and the guide again.</summary>
    public void UpdateGuide() => Start("RefreshGuide");

    /// <summary>Asks for the programmes that were already on again.</summary>
    public void UpdateCatchUp() => Start("RefreshInternetChannels");

    private void Start(string key)
    {
        if (tasks.ScheduledTasks.FirstOrDefault(task => task.ScheduledTask.Key == key) is not { } update)
        {
            return;
        }

        if (update.State == TaskState.Running)
        {
            tasks.Cancel(update);
        }

        tasks.QueueScheduledTask(update.ScheduledTask, new TaskOptions());
    }

    /// <summary>Makes the entries match the logins.</summary>
    /// <returns>False if they did already.</returns>
    internal static bool Match(LiveTvOptions options, IReadOnlyList<TvLogin> logins)
    {
        var (others, ours) = Parted(options.TunerHosts, tuner => tuner.Type);
        var (otherGuides, ourGuides) = Parted(options.ListingProviders, guide => guide.Type);
        var ids = logins.Select(login => login.Id.ToString("N", CultureInfo.InvariantCulture)).ToArray();
        var isRight = ours.Select(tuner => (tuner.Id, tuner.FriendlyName, tuner.TunerCount))
                .SequenceEqual(logins.Zip(ids, (login, id) => (id, login.Name, login.Connections)))
            && ourGuides.Count == (logins.Count == 0 ? 0 : 1)
            && ourGuides.All(guide => !guide.EnableAllTuners && guide.EnabledTuners.SequenceEqual(ids));
        if (isRight)
        {
            return false;
        }

        options.TunerHosts =
        [
            .. others,
            .. logins.Zip(ids, (login, id) => new TunerHostInfo
            {
                Id = id,
                Type = ProviderTuner.Kind,
                Url = ProviderTuner.Kind + ":" + id,
                FriendlyName = login.Name,
                TunerCount = login.Connections,
            }),
        ];
        options.ListingProviders = logins.Count == 0
            ? [.. otherGuides]
            :
            [
                .. otherGuides,
                new ListingsProviderInfo
                {
                    Id = ourGuides.FirstOrDefault()?.Id ?? Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture),
                    Type = ProviderTuner.Kind,
                    ListingsId = ProviderTuner.Kind,
                    EnableAllTuners = false,
                    EnabledTuners = ids,
                },
            ];
        return true;
    }

    private static (List<T> Others, List<T> Ours) Parted<T>(IEnumerable<T> entries, Func<T, string> kind)
    {
        var parts = entries.ToLookup(entry => string.Equals(kind(entry), ProviderTuner.Kind, StringComparison.OrdinalIgnoreCase));
        return ([.. parts[false]], [.. parts[true]]);
    }
}
