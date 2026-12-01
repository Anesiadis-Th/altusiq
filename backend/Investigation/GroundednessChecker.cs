using System.Text.RegularExpressions;

namespace AltusIQ.Api.Investigation;

/// <summary>Every four-letter code and every integer of 100 or more in the brief must appear in the evidence.</summary>
public static partial class GroundednessChecker
{
    public sealed record Result(bool Grounded, IReadOnlyList<string> Unsupported);

    // Four-letter abbreviations that are not airport codes.
    private static readonly HashSet<string> Allowlist = new(StringComparer.Ordinal)
    {
        "ICAO", "IATA", "ADSB", "GNSS", "ATIS", "RVSM", "TCAS", "ACAS", "JSON", "METAR"
    };

    public static Result Check(string briefText, IEnumerable<string?> evidenceTexts)
    {
        var corpus = new HashSet<string>(StringComparer.Ordinal);
        foreach (var text in evidenceTexts)
        {
            if (text is null) continue;
            foreach (var token in Tokens(text))
                corpus.Add(token);
        }

        var unsupported = Tokens(briefText, brief: true)
            .Where(t => !corpus.Contains(t))
            .Distinct()
            .OrderBy(t => t, StringComparer.Ordinal)
            .ToList();

        return new Result(unsupported.Count == 0, unsupported);
    }

    internal static IEnumerable<string> Tokens(string text, bool brief = false)
    {
        text = Normalize(text);

        // Commas group digits in prose; in evidence they separate JSON values.
        if (brief)
            text = CommaGroupSeparator().Replace(text, "");

        foreach (Match m in IcaoCode().Matches(text))
        {
            if (!Allowlist.Contains(m.Value))
                yield return m.Value;
        }

        foreach (Match m in Integer().Matches(text))
        {
            if (long.TryParse(m.Value, out var n) && n >= 100)
                yield return n.ToString();
        }
    }

    /// <summary>Decodes JSON unicode escapes, then joins digit groups split by typographic spaces. A plain space still separates two figures.</summary>
    private static string Normalize(string text)
    {
        var decoded = UnicodeEscape().Replace(text, m => ((char)Convert.ToUInt16(m.Groups[1].Value, 16)).ToString());
        return GroupSeparator().Replace(decoded, "");
    }

    [GeneratedRegex(@"\\u([0-9A-Fa-f]{4})")]
    private static partial Regex UnicodeEscape();

    // No-break, thin or narrow no-break space before exactly three digits.
    [GeneratedRegex(@"(?<=\d)[   ](?=\d{3}(?!\d))")]
    private static partial Regex GroupSeparator();

    [GeneratedRegex(@"(?<=\d),(?=\d{3}(?!\d))")]
    private static partial Regex CommaGroupSeparator();

    [GeneratedRegex(@"\b[A-Z]{4}\b")]
    private static partial Regex IcaoCode();

    [GeneratedRegex(@"(?<![\d.])\d{3,}(?![\d])")]
    private static partial Regex Integer();
}
