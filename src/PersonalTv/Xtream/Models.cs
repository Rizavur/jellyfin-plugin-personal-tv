using System;

namespace PersonalTv.Xtream;

/// <summary>What a provider says about a login.</summary>
/// <param name="Connections">How many streams are allowed at the same time. Zero if it does not say.</param>
/// <param name="InUse">How many are in use now, also outside of this server.</param>
/// <param name="Expires">When it runs out. Null for never, or if it does not say.</param>
/// <param name="IsTrial">Whether it is only for trying.</param>
public sealed record XtreamAccount(int Connections, int InUse, DateTimeOffset? Expires, bool IsTrial);

/// <summary>A group of channels.</summary>
/// <param name="Id">The provider's id.</param>
/// <param name="Name">Its name.</param>
public sealed record XtreamGroup(string Id, string Name);

/// <summary>A channel.</summary>
/// <param name="Stream">The provider's id.</param>
/// <param name="Name">Its name.</param>
/// <param name="Number">Its place in the provider's list. Zero if it has none.</param>
/// <param name="Group">The id of its group.</param>
/// <param name="Logo">The address of its picture.</param>
/// <param name="GuideId">What it is called in the guide. Null if it is not in there.</param>
/// <param name="ArchiveDays">For how many days past programmes can be watched. Zero for none.</param>
public sealed record XtreamChannel(
    int Stream,
    string Name,
    int Number,
    string Group,
    string? Logo,
    string? GuideId,
    int ArchiveDays);

/// <summary>A programme in the guide.</summary>
/// <param name="Start">When it begins.</param>
/// <param name="End">When it ends.</param>
/// <param name="Title">Its title.</param>
public sealed record XtreamProgramme(DateTimeOffset Start, DateTimeOffset End, string Title)
{
    /// <summary>Gets the title of the episode.</summary>
    public string? Episode { get; init; }

    /// <summary>Gets what it is about.</summary>
    public string? Text { get; init; }

    /// <summary>Gets the kinds, such as "Sports".</summary>
    public string[] Kinds { get; init; } = [];

    /// <summary>Gets the address of a picture.</summary>
    public string? Picture { get; init; }

    /// <summary>Gets the season, beginning with 1.</summary>
    public int? Season { get; init; }

    /// <summary>Gets the number of the episode, beginning with 1.</summary>
    public int? Number { get; init; }

    /// <summary>Gets a value indicating whether it was shown before.</summary>
    public bool IsRepeat { get; init; }
}
