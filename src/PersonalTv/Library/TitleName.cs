using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using PersonalTv.Xtream;

namespace PersonalTv.Library;

/// <summary>
/// Finds the title in what a provider calls a film, such as "EN - Dune (2021) [4K]". Without this, nobody else knows
/// the film, and there would be no description and no poster.
/// </summary>
/// <param name="Title">The title itself, such as "Dune".</param>
/// <param name="Year">When it came out.</param>
/// <param name="Label">What was around it, such as "EN 4K". Empty if there was nothing.</param>
internal sealed partial record TitleName(string Title, int? Year, string Label)
{
    /// <summary>Besides any two capital letters, which stand for a language or a country.</summary>
    private static readonly HashSet<string> _marks = new(
        ["4K", "8K", "UHD", "FHD", "HD", "SD", "HDR", "HDR10", "DV", "HEVC", "H265", "X265", "1080P", "2160P", "720P",
         "ENG", "MULTI", "SUB", "SUBS", "DUB", "VIP", "NF", "AMZ", "DSNP", "HBO", "ATV"],
        StringComparer.OrdinalIgnoreCase);

    public static TitleName Of(XtreamTitle title)
    {
        var text = Spaces().Replace(title.Name, " ").Trim();
        var (front, back) = (new List<string>(), new List<string>());
        var year = title.Year;
        // One mark after the other, from the front and from the back, as long as something is left.
        for (var isChanged = true; isChanged;)
        {
            isChanged = Take(Before(), 0) || Take(After(), 1);
        }

        return new TitleName(text, year, string.Join(' ', front.Concat(back).Distinct(StringComparer.OrdinalIgnoreCase)));

        bool Take(Regex pattern, int side)
        {
            var match = pattern.Match(text);
            var mark = match.Groups["mark"].Value.Trim();
            var rest = side == 0 ? text[match.Length..] : text[..match.Index];
            if (!match.Success || !rest.Any(char.IsLetterOrDigit))
            {
                return false;
            }

            var isYear = side == 1 && int.TryParse(mark, NumberStyles.None, CultureInfo.InvariantCulture, out var found) && found is > 1870 and < 2200;
            if (isYear)
            {
                year ??= int.Parse(mark, CultureInfo.InvariantCulture);
            }
            else if (mark.Split([' ', '-', '/'], StringSplitOptions.RemoveEmptyEntries).All(IsMark))
            {
                (side == 0 ? front : back).Insert(side == 0 ? front.Count : 0, mark);
            }
            else
            {
                return false;
            }

            text = rest.Trim();
            return true;
        }
    }

    private static bool IsMark(string word) => _marks.Contains(word) || (word.Length == 2 && word.All(char.IsAsciiLetterUpper));

    /// <summary>Such as "EN - ", "|EN| " and "[4K] ". Not "IT: ", because that can be a title.</summary>
    [GeneratedRegex(@"^(?:\|\s*(?<mark>[^|\[\]()]{2,12})\s*\||\[(?<mark>[^\[\]]{2,12})\]|\((?<mark>[^()]{2,12})\)|(?<mark>[A-Z0-9][A-Z0-9 ]{1,7})\s*(?:\||\s-\s))\s*")]
    private static partial Regex Before();

    /// <summary>Such as " (2021)", " [4K]", " - 2021" and " 4K".</summary>
    [GeneratedRegex(@"\s*(?:\((?<mark>[^()]{2,12})\)|\[(?<mark>[^\[\]]{2,12})\]|\s-\s(?<mark>[^\s]{2,8})|\s(?<mark>(?!\d{4}$)(?=.*[A-Z0-9])[A-Z0-9]{3,8}|4K|8K|HD|SD|DV))\s*$", RegexOptions.RightToLeft)]
    private static partial Regex After();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
