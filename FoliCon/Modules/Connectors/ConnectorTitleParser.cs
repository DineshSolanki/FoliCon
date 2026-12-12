#nullable enable

namespace FoliCon.Modules.Connectors;

internal sealed record ConnectorTitleMatch(string Title, int? Year, string? Issue);

internal sealed class ConnectorTitleParser
{
    private const int MaxTitleLength = 512;
    private const int MaxPatterns = 8;
    private const int MaxPatternLength = 256;
    // Non-backtracking patterns still build their matching state on the first search.
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);
    private readonly Regex[] _patterns;

    // Compatibility for definitions written before titlePatterns was available.
    internal static ConnectorTitleParser LegacyVolumeYear { get; } =
        Create([@"(?<title>.+?)\s+(?:v(?<year>[0-9]{4})|\((?<year>[0-9]{4})\))"]);

    internal static ConnectorTitleParser LegacyNumberedIssue { get; } =
        Create([@"(?<title>[^#]+?)\s*#\s*(?<issue>[0-9]+(?:\.[0-9]+)?[a-zA-Z]*)(?:\s*\((?<year>[0-9]{4})\))?"]);

    public ConnectorTitleParser(Regex[] patterns) => _patterns = patterns;

    internal static ConnectorTitleParser Create(IReadOnlyList<string> patterns)
    {
        if (patterns.Count is < 1 or > MaxPatterns)
        {
            throw new InvalidDataException("A search must declare one to eight title patterns.");
        }

        return new ConnectorTitleParser([
            .. patterns.Select(Compile)
        ]);
    }

    private static Regex Compile(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern) || pattern.Length > MaxPatternLength || pattern.Any(char.IsControl))
        {
            throw new InvalidDataException("A title pattern must contain up to 256 printable characters.");
        }

        try
        {
            var regex = new Regex(@"\A(?:" + pattern + @")\z",
                RegexOptions.NonBacktracking | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase |
                RegexOptions.ExplicitCapture, MatchTimeout);
            if (regex.GroupNumberFromName("title") < 0)
            {
                throw new InvalidDataException("A title pattern requires a named title capture.");
            }

            return regex;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            throw new InvalidDataException("A title pattern must use supported non-backtracking regular expression syntax.", ex);
        }
    }

    internal ConnectorTitleMatch? Parse(string? input)
    {
        if (string.IsNullOrWhiteSpace(input) || input.Length > MaxTitleLength)
        {
            return null;
        }

        var text = input.Trim();
        foreach (var pattern in _patterns)
        {
            Match match;
            try
            {
                match = pattern.Match(text);
            }
            catch (RegexMatchTimeoutException)
            {
                continue;
            }

            if (!match.Success || match.Index != 0 || match.Length != text.Length)
            {
                continue;
            }

            var title = match.Groups["title"].Value.Trim();
            if (title.Length == 0)
            {
                continue;
            }

            if (!TryReadYear(match.Groups["year"], out var year))
            {
                continue;
            }

            var issue = match.Groups["issue"].Value.Trim();
            return new ConnectorTitleMatch(title, year, issue.Length == 0 ? null : issue);
        }

        return null;
    }

    private static bool TryReadYear(Group capture, out int? year)
    {
        year = null;
        if (!capture.Success)
        {
            return true;
        }

        if (capture.Length != 4 || !int.TryParse(capture.Value, NumberStyles.None,
                CultureInfo.InvariantCulture, out var parsedYear) || parsedYear <= 0)
        {
            return false;
        }

        year = parsedYear;
        return true;
    }

}
