using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Tasks;

namespace PersonalTv.Library;

/// <summary>Looks for new films and episodes every night. Jellyfin finds this class by itself.</summary>
/// <param name="shelves">Does it.</param>
public sealed class ShelfUpdate(ShelfKeeper shelves) : IScheduledTask
{
    /// <inheritdoc />
    public string Name => "Update films and shows";

    /// <inheritdoc />
    public string Key => "PersonalTvLibrary";

    /// <inheritdoc />
    public string Description => "Asks the TV providers for new films and episodes.";

    /// <inheritdoc />
    public string Category => "Personal TV";

    /// <inheritdoc />
    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken) => shelves.Update(progress, cancellationToken);

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() =>
    [
        new() { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(4.5).Ticks },
        // The address of the server may be another one now, and it is in every link.
        new() { Type = TaskTriggerInfoType.StartupTrigger },
    ];
}
