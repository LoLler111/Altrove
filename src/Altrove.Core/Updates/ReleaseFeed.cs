using System.Text.RegularExpressions;

namespace Altrove.Core.Updates;

/// <summary>
/// Versions listed in GitHub's public feed of a repository's releases (<c>github.com/owner/repo/releases.atom</c>, the
/// latest 10, drafts excluded). Unlike the REST API (api.github.com) it has no limit of 60 requests an hour per IP address.
/// </summary>
public static class ReleaseFeed
{
    // <link rel="alternate" type="text/html" href="https://github.com/LoLler111/Altrove/releases/tag/v0.7.3"/>
    private static readonly Regex TagLink = new(@"/releases/tag/v?(\d+(?:\.\d+){1,3})""", RegexOptions.CultureInvariant);

    /// <summary>The versions of the releases in the feed (tags like v1.2.3), without repeats.</summary>
    public static IReadOnlyList<Version> Versions(string atom) =>
        TagLink.Matches(atom).Select(m => Normalize(m.Groups[1].Value)).OfType<Version>().Distinct().ToList();

    /// <summary>The newest release in the feed older than <paramref name="version"/>, or null.</summary>
    public static Version? Previous(string atom, Version version) => Versions(atom).Where(v => v < version).Max();

    /// <summary>"1.2.3", "v1.2" or "1.2.3-beta+abc" as major.minor.patch (1.2.0 equals 1.2); null when unreadable.</summary>
    public static Version? Normalize(string text)
    {
        var plain = text.Trim().TrimStart('v', 'V');
        var end = plain.IndexOfAny(['-', '+']);
        if (end >= 0)
            plain = plain[..end];
        return Version.TryParse(plain, out var v) ? new Version(v.Major, v.Minor, Math.Max(v.Build, 0)) : null;
    }
}
