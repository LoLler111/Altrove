using Altrove.Core.Updates;

namespace Altrove.Core.Tests;

public class ReleaseFeedTests
{
    // Shape of github.com/<owner>/<repo>/releases.atom: newest first, one alternate link per release.
    private static string Atom(params string[] tags) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<feed xmlns=\"http://www.w3.org/2005/Atom\" xmlns:media=\"http://search.yahoo.com/mrss/\" xml:lang=\"en-US\">\n" +
        "  <link type=\"text/html\" rel=\"alternate\" href=\"https://github.com/LoLler111/Altrove/releases\"/>\n" +
        string.Concat(tags.Select(t =>
            $"  <entry>\n    <id>tag:github.com,2008:Repository/1/{t}</id>\n" +
            $"    <link rel=\"alternate\" type=\"text/html\" href=\"https://github.com/LoLler111/Altrove/releases/tag/{t}\"/>\n" +
            $"    <title>Altrove {t.TrimStart('v')}</title>\n    <content type=\"html\">&lt;p&gt;Novità&lt;/p&gt;</content>\n  </entry>\n")) +
        "</feed>";

    [Fact]
    public void Reads_the_versions_of_the_tags()
    {
        Assert.Equal(new[] { new Version(0, 7, 3), new Version(0, 7, 2), new Version(0, 10, 0) },
            ReleaseFeed.Versions(Atom("v0.7.3", "v0.7.2", "v0.10.0")));
        Assert.Empty(ReleaseFeed.Versions(Atom()));
    }

    [Fact]
    public void Previous_is_the_newest_release_before_the_given_one()
    {
        var atom = Atom("v0.7.3", "v0.7.2", "v0.7.0", "v0.6.9");
        Assert.Equal(new Version(0, 7, 2), ReleaseFeed.Previous(atom, new Version(0, 7, 3)));
        Assert.Equal(new Version(0, 7, 0), ReleaseFeed.Previous(atom, new Version(0, 7, 1)));
        Assert.Null(ReleaseFeed.Previous(atom, new Version(0, 6, 9)));
    }

    [Fact]
    public void Versions_are_normalized()
    {
        Assert.Equal(new Version(1, 2, 0), ReleaseFeed.Normalize("v1.2"));
        Assert.Equal(new Version(1, 2, 3), ReleaseFeed.Normalize("1.2.3-beta+abc"));
        Assert.Null(ReleaseFeed.Normalize("latest"));
    }
}
