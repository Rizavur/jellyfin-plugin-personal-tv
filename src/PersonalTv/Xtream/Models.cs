using System;
using System.Collections.Generic;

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

    /// <summary>
    /// Gets when it begins on the provider's own clock, such as "2026-12-25 20:00:00". Its archive goes by that, and
    /// nobody says which time zone it is.
    /// </summary>
    public string? WallClock { get; init; }
}

/// <summary>What a provider has besides channels.</summary>
public enum TitleKind
{
    /// <summary>Films.</summary>
    Film,

    /// <summary>Shows, which have episodes.</summary>
    Show,
}

/// <summary>A film or a show.</summary>
/// <param name="Id">The provider's id.</param>
/// <param name="Name">What the provider calls it, often with a language and a quality around the title.</param>
/// <param name="Groups">The ids of its groups, the main one first.</param>
public sealed record XtreamTitle(int Id, string Name, IReadOnlyList<string> Groups)
{
    /// <summary>Gets what kind of file it is, such as "mkv". Null for shows.</summary>
    public string? Extension { get; init; }

    /// <summary>Gets the year it came out.</summary>
    public int? Year { get; init; }

    /// <summary>Gets its number at The Movie Database.</summary>
    public int? Tmdb { get; init; }

    /// <summary>Gets the address of its poster.</summary>
    public string? Picture { get; init; }

    /// <summary>Gets what it is about.</summary>
    public string? Text { get; init; }

    /// <summary>Gets a number that differs after a new episode. Null if the provider does not say.</summary>
    public long? Changed { get; init; }
}

/// <summary>An episode of a show.</summary>
/// <param name="Id">The provider's id.</param>
/// <param name="Season">The season. Zero for specials.</param>
/// <param name="Number">Its number in there.</param>
/// <param name="Extension">What kind of file it is, such as "mkv".</param>
public sealed record XtreamEpisode(int Id, int Season, int Number, string Extension);
