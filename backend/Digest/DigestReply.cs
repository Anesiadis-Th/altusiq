using System.Text.Json;
using AltusIQ.Api.Investigation;

namespace AltusIQ.Api.Digest;

public sealed record DigestNote(Guid EventId, string Note);

/// <summary>The prose of a digest, from the model or from code.</summary>
public sealed record DigestReply(string Summary, IReadOnlyList<DigestNote> Notable, string LikelyNoise)
{
    public IEnumerable<(string Field, string Text)> ProseFields()
    {
        yield return ("summary", Summary);
        for (var i = 0; i < Notable.Count; i++)
            yield return ($"notable[{i}].note", Notable[i].Note);
        yield return ("likely_noise", LikelyNoise);
    }
}

public static class DigestValidator
{
    public const int MaxNotable = 5;

    /// <summary>The brief's words, plus the two that would turn an "elsewhere" label into a claim.</summary>
    public static readonly IReadOnlyList<string> BannedWords = [.. BriefValidator.BannedWords, "divert", "diversion"];

    private static readonly string[] ForbiddenKeys = ["cause", "confidence"];

    /// <summary>
    /// Shape, event ids from the candidates, banned words, then groundedness: every airport code and
    /// integer of 100 or more in the prose must appear in the evidence the model was given.
    /// </summary>
    public static bool TryParse(
        string? text,
        IReadOnlySet<Guid> candidateIds,
        IEnumerable<string?> evidence,
        out DigestReply? reply,
        out string error)
    {
        reply = null;

        var json = BriefValidator.ExtractJsonObject(text);
        if (json is null)
        {
            error = "no JSON object found in the reply";
            return false;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            error = $"malformed JSON: {ex.Message}";
            return false;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "top level is not an object";
                return false;
            }

            foreach (var key in ForbiddenKeys)
            {
                if (BriefValidator.ContainsKey(root, key))
                {
                    error = $"the key \"{key}\" is not allowed anywhere in the digest";
                    return false;
                }
            }

            if (!BriefValidator.RequireString(root, "summary", out var summary, out error)) return false;
            if (!BriefValidator.RequireString(root, "likely_noise", out var likelyNoise, out error)) return false;

            if (!root.TryGetProperty("notable", out var notableEl) || notableEl.ValueKind != JsonValueKind.Array)
            {
                error = "\"notable\" must be an array";
                return false;
            }

            if (notableEl.GetArrayLength() > MaxNotable)
            {
                error = $"\"notable\" holds at most {MaxNotable} events";
                return false;
            }

            var notable = new List<DigestNote>();
            var index = 0;
            foreach (var item in notableEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    error = $"notable[{index}] is not an object";
                    return false;
                }

                if (!BriefValidator.RequireString(item, "event_id", out var idText, out error)) return false;
                if (!Guid.TryParse(idText, out var id) || !candidateIds.Contains(id))
                {
                    error = $"notable[{index}].event_id \"{idText}\" is not one of the candidates' event_id values";
                    return false;
                }

                if (notable.Any(n => n.EventId == id))
                {
                    error = $"notable[{index}] repeats event_id {id}";
                    return false;
                }

                if (!BriefValidator.RequireString(item, "note", out var note, out error)) return false;

                notable.Add(new DigestNote(id, note));
                index++;
            }

            var parsed = new DigestReply(summary, notable, likelyNoise);

            foreach (var (field, prose) in parsed.ProseFields())
            {
                if (BannedWords.FirstOrDefault(w => BriefValidator.UsesWord(prose, w)) is { } word)
                {
                    error = $"the word \"{word}\" is not allowed in any form, and {field} uses it; rephrase that field without it";
                    return false;
                }
            }

            var grounded = GroundednessChecker.Check(string.Join("\n", parsed.ProseFields().Select(f => f.Text)), evidence);
            if (!grounded.Grounded)
            {
                error = $"these codes or figures appear in no table row or tool output: {string.Join(", ", grounded.Unsupported)}; use only values given to you";
                return false;
            }

            reply = parsed;
            error = string.Empty;
            return true;
        }
    }
}
