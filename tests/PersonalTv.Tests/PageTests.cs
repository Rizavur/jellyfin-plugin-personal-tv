using Xunit;

namespace PersonalTv.Tests;

/// <summary>Two things that work in every browser, but not inside Jellyfin's web page. The rest is in real-server/page.py.</summary>
public sealed class PageTests
{
    [Theory]
    [InlineData("${")] // Jellyfin takes it for a text to translate, and puts something else there.
    [InlineData("{ is:")] // Its way to make elements wants a text there, and fails.
    public void ThePageAvoidsWhatJellyfinBreaks(string text)
    {
        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream("PersonalTv.Pages.logins.html");
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream);

        Assert.DoesNotContain(text, reader.ReadToEnd(), StringComparison.Ordinal);
    }
}
