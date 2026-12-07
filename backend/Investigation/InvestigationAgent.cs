using System.Diagnostics;
using System.Text.Json;
using AltusIQ.Api.Llm;
using AltusIQ.Api.Models;
using AltusIQ.Api.Models.Dtos;
using Microsoft.Extensions.Options;

namespace AltusIQ.Api.Investigation;

/// <summary>Shared by production and the eval harness; only the LLM client and tool source differ.</summary>
public sealed class InvestigationAgent
{
    public const int ToolOutputCapBytes = 8 * 1024;
    private const string TruncationMarker = "…[truncated at 8 KB]";

    private static readonly JsonSerializerOptions RecordJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = false
    };

    private readonly ILlmClient _llm;
    private readonly LlmSettings _settings;
    private readonly PromptStore _prompts;
    private readonly LlmCallBudget _budget;
    private readonly TimeProvider _clock;
    private readonly ILogger<InvestigationAgent> _logger;

    public InvestigationAgent(
        ILlmClient llm,
        IOptions<LlmSettings> settings,
        PromptStore prompts,
        LlmCallBudget budget,
        TimeProvider clock,
        ILogger<InvestigationAgent> logger)
    {
        _llm = llm;
        _settings = settings.Value;
        _prompts = prompts;
        _budget = budget;
        _clock = clock;
        _logger = logger;
    }

    public async Task<InvestigationResult> InvestigateAsync(
        AnomalyEvent evt, IInvestigationToolSource tools, CancellationToken ct)
    {
        if (evt.Sensitive)
            return InvestigationResult.Skipped(_prompts.Version);

        var run = new ToolRun(evt, tools);
        var record = EventRecordJson(evt);

        InvestigationResult? invalid = null;
        var budgetSpent = false;

        if (_settings.Enabled)
        {
            foreach (var provider in _settings.Providers)
            {
                var outcome = await RunProviderAsync(provider, evt, record, run, ct);

                if (outcome.Result is not null && outcome.Result.Status == InvestigationStatus.Completed)
                    return outcome.Result;

                if (outcome.Result is not null && outcome.Result.Status == InvestigationStatus.InvalidOutput)
                    invalid = outcome.Result;

                if (outcome.BudgetExhausted)
                {
                    budgetSpent = true;
                    _logger.LogWarning("Daily model budget spent ({Calls}); event {EventId} gets the deterministic brief",
                        _budget.CallsToday, evt.Id);
                    break;
                }
            }
        }

        if (invalid is not null)
            return invalid;

        return await DataOnlyAsync(evt, run, record, FallbackReason(budgetSpent), ct);
    }

    /// <summary>Production's per-event path since ADR-019: the tools and the data-only brief, never a model call.</summary>
    public async Task<InvestigationResult> BriefFromDataAsync(
        AnomalyEvent evt, IInvestigationToolSource tools, CancellationToken ct)
    {
        if (evt.Sensitive)
            return InvestigationResult.Skipped(_prompts.Version);

        return await DataOnlyAsync(evt, new ToolRun(evt, tools), EventRecordJson(evt), DataOnlyReason, ct);
    }

    private async Task<InvestigationResult> DataOnlyAsync(
        AnomalyEvent evt, ToolRun run, string record, string reason, CancellationToken ct)
    {
        await run.GatherAllAsync(ct);
        var brief = DeterministicBrief.Build(evt, run.Outputs);
        var grounded = GroundednessChecker.Check(brief.ToJson(), run.Outputs.Values.Append(record));

        return new InvestigationResult(
            InvestigationStatus.Uninvestigated, brief, grounded.Grounded, grounded.Unsupported,
            _prompts.Version, null, null, 0, 0, 0, run.ModelCalls, run.Calls, run.Outputs,
            reason, null);
    }

    public const string DataOnlyReason = "per-event briefs are data-only (ADR-019)";

    /// <summary>The eval harness matches on this text.</summary>
    public const string BudgetSpentReason = "model call budget spent";

    private string FallbackReason(bool budgetSpent) =>
        !_settings.Enabled ? "Llm:Enabled is false"
        : budgetSpent ? BudgetSpentReason
        : "no provider produced a brief";

    private sealed record ProviderOutcome(InvestigationResult? Result, bool BudgetExhausted);

    private async Task<ProviderOutcome> RunProviderAsync(
        LlmProviderSettings provider, AnomalyEvent evt, string record, ToolRun run, CancellationToken ct)
    {
        var messages = new List<ChatMessage>
        {
            ChatMessage.System(_prompts.SystemPrompt),
            ChatMessage.User(UserPrompt(record, run))
        };

        var toolsSupported = true;
        var toolSteps = 0;
        var transportRetries = 0;
        var rateLimitRetries = 0;
        var validationRetries = 0;
        var inputTokens = 0;
        var outputTokens = 0;
        var stopwatch = Stopwatch.StartNew();

        while (true)
        {
            var offerTools = toolsSupported && toolSteps < _settings.MaxToolSteps;

            if (toolsSupported && toolSteps >= _settings.MaxToolSteps && messages[^1].Role == "tool")
                messages.Add(ChatMessage.User("You have used all six tool rounds. Reply now with only the JSON brief."));

            if (!_budget.TryReserve(out var wait))
                return new ProviderOutcome(null, BudgetExhausted: true);

            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, _clock, ct);

            LlmResponse response;
            try
            {
                run.ModelCalls++;
                response = await _llm.CompleteAsync(
                    new LlmRequest(provider, messages, offerTools ? ToolDefinitions.All : null), ct);
            }
            catch (LlmException ex) when (ex.Kind == LlmFailureKind.ToolsUnsupported)
            {
                _logger.LogInformation("{Provider}/{Model} lacks tool calling, switching to single-shot mode",
                    provider.Name, provider.Model);
                toolsSupported = false;
                await run.GatherAllAsync(ct);
                messages =
                [
                    ChatMessage.System(_prompts.SystemPrompt),
                    ChatMessage.User(SingleShotPrompt(record, run))
                ];
                continue;
            }
            catch (LlmException ex) when (ex.IsTransient && ex.RetryAfter is { } retryAfter
                                          && WithinRetryCap(retryAfter) && rateLimitRetries < _settings.MaxRateLimitRetries)
            {
                rateLimitRetries++;
                var retryWait = PaddedRetryWait(retryAfter);
                _logger.LogWarning(ex, "{Provider} failed ({Kind}), retry {Attempt} of {Max} in {Seconds:0.#} s, {Asked:0.#} s asked",
                    provider.Name, ex.Kind, rateLimitRetries, _settings.MaxRateLimitRetries, retryWait.TotalSeconds, retryAfter.TotalSeconds);
                await Task.Delay(retryWait, _clock, ct);
                continue;
            }
            catch (LlmException ex) when (ex.IsTransient && ex.RetryAfter is null && transportRetries < 1)
            {
                transportRetries++;
                _logger.LogWarning(ex, "{Provider} failed ({Kind}), retrying once", provider.Name, ex.Kind);
                continue;
            }
            catch (LlmException ex)
            {
                _logger.LogWarning(ex, "{Provider} failed ({Kind}), moving to the next provider", provider.Name, ex.Kind);
                return new ProviderOutcome(null, false);
            }

            // Retry allowances are per call: the growing conversation can hit the token limit again.
            transportRetries = 0;
            rateLimitRetries = 0;

            inputTokens += response.InputTokens;
            outputTokens += response.OutputTokens;

            if (offerTools && response.ToolCalls.Count > 0)
            {
                toolSteps++;
                messages.Add(ChatMessage.Assistant(response.Content, response.ToolCalls));

                foreach (var call in response.ToolCalls)
                {
                    var output = await run.ExecuteAsync(call.Name, call.ArgumentsJson, ct);
                    messages.Add(ChatMessage.Tool(call.Id, output));
                }

                continue;
            }

            if (BriefValidator.TryParse(response.Content, out var brief, out var error))
            {
                var grounded = GroundednessChecker.Check(brief!.ToJson(), run.Outputs.Values.Append(record));

                if (!grounded.Grounded)
                    _logger.LogInformation("Brief for {EventId} is ungrounded: {Tokens}", evt.Id, string.Join(", ", grounded.Unsupported));

                return new ProviderOutcome(new InvestigationResult(
                    InvestigationStatus.Completed, brief, grounded.Grounded, grounded.Unsupported,
                    _prompts.Version, provider.Name, provider.Model, inputTokens, outputTokens,
                    (int)stopwatch.ElapsedMilliseconds, run.ModelCalls, run.Calls, run.Outputs, null, response.Content), false);
            }

            if (validationRetries < 1)
            {
                validationRetries++;
                messages.Add(ChatMessage.Assistant(response.Content));
                messages.Add(ChatMessage.User(
                    $"That reply was rejected: {error}. Reply again with only the JSON object in the required shape."));
                continue;
            }

            _logger.LogWarning("{Provider} produced invalid output twice for {EventId}: {Error}", provider.Name, evt.Id, error);
            return new ProviderOutcome(new InvestigationResult(
                InvestigationStatus.InvalidOutput, null, false, [], _prompts.Version, provider.Name, provider.Model,
                inputTokens, outputTokens, (int)stopwatch.ElapsedMilliseconds, run.ModelCalls, run.Calls, run.Outputs,
                error, response.Content), false);
        }
    }

    // A provider's hint can undershoot when its token estimate for the same request grows.
    internal static TimeSpan PaddedRetryWait(TimeSpan hint) => hint + hint / 10 + TimeSpan.FromSeconds(1);

    private bool WithinRetryCap(TimeSpan wait) => wait <= TimeSpan.FromSeconds(_settings.MaxRetryWaitSeconds);

    private static string UserPrompt(string record, ToolRun run) =>
        $"Event record:\n{record}\n\nGather what you need with the tools, then reply with only the JSON brief.";

    private static string SingleShotPrompt(string record, ToolRun run)
    {
        var parts = run.Outputs.Select(kvp => $"### {kvp.Key}\n{kvp.Value ?? "(nothing returned)"}");
        return $"Event record:\n{record}\n\nTool outputs, gathered for you:\n{string.Join("\n\n", parts)}\n\nReply with only the JSON brief.";
    }

    internal static string EventRecordJson(AnomalyEvent evt)
    {
        var evidence = ParseEvidence(evt.EvidenceJson);

        return JsonSerializer.Serialize(new
        {
            evt.Id,
            evt.Icao24,
            evt.Callsign,
            evt.OriginCountry,
            evt.Squawk,
            evt.Kind,
            evt.FirstSeenAt,
            evt.ConfirmedAt,
            evt.LastSeenAt,
            evt.ClosedAt,
            evt.Status,
            evt.FirstLongitude,
            evt.FirstLatitude,
            evt.FirstAltitude,
            evt.LastLongitude,
            evt.LastLatitude,
            evt.LastAltitude,
            EvidencePointsAtConfirm = evidence?.AtConfirm?.SourcePointCount ?? 0,
            EvidencePointsAtClose = evidence?.AtClose?.SourcePointCount ?? 0,
            PollIntervalSeconds = 120
        }, RecordJson);
    }

    internal static AnomalyEvidence? ParseEvidence(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            return JsonSerializer.Deserialize<AnomalyEvidence>(json, RecordJson);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string Truncate(string output)
    {
        if (output.Length <= ToolOutputCapBytes)
            return output;

        return output[..(ToolOutputCapBytes - TruncationMarker.Length)] + TruncationMarker;
    }

    private sealed class ToolRun
    {
        private readonly AnomalyEvent _evt;
        private readonly IInvestigationToolSource _tools;
        private readonly List<string> _calls = [];
        private readonly Dictionary<string, string?> _outputs = new();

        public ToolRun(AnomalyEvent evt, IInvestigationToolSource tools)
        {
            _evt = evt;
            _tools = tools;
        }

        public IReadOnlyList<string> Calls => _calls;

        public int ModelCalls { get; set; }
        public IReadOnlyDictionary<string, string?> Outputs => _outputs;

        public async Task<string> ExecuteAsync(string name, string argumentsJson, CancellationToken ct)
        {
            JsonElement args;
            try
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
                args = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                args = JsonDocument.Parse("{}").RootElement.Clone();
            }

            string? raw;
            try
            {
                raw = name switch
                {
                    ToolNames.GetTrail => await TrailAsync(Str(args, "icao24") ?? _evt.Icao24, ct),
                    ToolNames.NearestAirports => await _tools.NearestAirportsAsync(
                        Num(args, "lat") ?? Num(args, "latitude") ?? _evt.LastLatitude ?? 0,
                        Num(args, "lon") ?? Num(args, "longitude") ?? _evt.LastLongitude ?? 0,
                        (int)(Num(args, "limit") ?? 3), ct),
                    ToolNames.GetMetar => await _tools.GetMetarAsync(Str(args, "icao") ?? string.Empty, ct),
                    ToolNames.GetRoute => await _tools.GetRouteAsync(Str(args, "callsign") ?? _evt.Callsign ?? string.Empty, ct),
                    ToolNames.RecentFlights => await _tools.RecentFlightsAsync(Str(args, "icao24") ?? _evt.Icao24, ct),
                    _ => JsonSerializer.Serialize(new { error = $"unknown tool {name}" })
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                raw = JsonSerializer.Serialize(new { error = $"{name} failed: {ex.GetType().Name}" });
            }

            var output = Truncate(raw ?? JsonSerializer.Serialize(new { result = (object?)null, note = "nothing returned" }));

            _calls.Add(name);
            _outputs[name] = output;
            return output;
        }

        public async Task GatherAllAsync(CancellationToken ct)
        {
            if (!_outputs.ContainsKey(ToolNames.GetTrail))
                await ExecuteAsync(ToolNames.GetTrail, "{}", ct);

            if (!_outputs.ContainsKey(ToolNames.NearestAirports) && _evt.LastLatitude is not null && _evt.LastLongitude is not null)
                await ExecuteAsync(ToolNames.NearestAirports, "{\"limit\":3}", ct);

            if (!_outputs.ContainsKey(ToolNames.GetMetar))
            {
                var station = FirstAirport(_outputs.GetValueOrDefault(ToolNames.NearestAirports));
                if (station is not null)
                    await ExecuteAsync(ToolNames.GetMetar, JsonSerializer.Serialize(new { icao = station }), ct);
            }

            if (!_outputs.ContainsKey(ToolNames.GetRoute) && !string.IsNullOrWhiteSpace(_evt.Callsign))
                await ExecuteAsync(ToolNames.GetRoute, "{}", ct);

            if (!_outputs.ContainsKey(ToolNames.RecentFlights))
                await ExecuteAsync(ToolNames.RecentFlights, "{}", ct);
        }

        private async Task<string?> TrailAsync(string icao24, CancellationToken ct)
        {
            var live = await _tools.GetTrailAsync(icao24, ct);
            if (live is not null)
                return live;

            var evidence = ParseEvidence(_evt.EvidenceJson);
            var snapshot = evidence?.AtClose ?? evidence?.AtConfirm;
            if (snapshot is null || snapshot.TrackPoints.Count == 0)
                return null;

            return TrailJson.Compact(_evt.Icao24, _evt.Callsign, snapshot.TrackPoints, LiveToolSource.MaxTrailPoints);
        }

        private static string? FirstAirport(string? nearestJson)
        {
            if (nearestJson is null) return null;
            try
            {
                using var doc = JsonDocument.Parse(nearestJson);
                if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
                    return null;
                return doc.RootElement[0].GetProperty("icao").GetString();
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                return null;
            }
        }

        private static string? Str(JsonElement args, string name) =>
            args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : null;

        private static double? Num(JsonElement args, string name)
        {
            if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var v))
                return null;
            if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
            if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d)) return d;
            return null;
        }
    }
}

public static class ToolDefinitions
{
    public static readonly IReadOnlyList<ToolDefinition> All =
    [
        new(ToolNames.GetTrail,
            "Recent track points for the aircraft: rows of [unix_ts, lon, lat, alt_m, heading, velocity_ms].",
            """{"type":"object","properties":{"icao24":{"type":"string","description":"ICAO 24-bit hex address"}},"required":["icao24"]}"""),
        new(ToolNames.NearestAirports,
            "Airports nearest a position, with distance_km and bearing_deg, the true bearing from the position to the airport.",
            """{"type":"object","properties":{"lat":{"type":"number"},"lon":{"type":"number"},"limit":{"type":"integer","minimum":1,"maximum":10}},"required":["lat","lon"]}"""),
        new(ToolNames.GetMetar,
            "Latest METAR weather report for a four-letter ICAO airport code. raw is the report as issued, in the station's own units. visibility_sm is statute miles as aviationweather.gov decodes it (\"6+\" means 6 or more), cloud bases are feet above ground.",
            """{"type":"object","properties":{"icao":{"type":"string","description":"Four-letter ICAO station, e.g. ESSA"}},"required":["icao"]}"""),
        new(ToolNames.GetRoute,
            "Planned origin and destination for a callsign from the adsbdb database, when listed.",
            """{"type":"object","properties":{"callsign":{"type":"string"}},"required":["callsign"]}"""),
        new(ToolNames.RecentFlights,
            "Up to five earlier stored flights for the same airframe.",
            """{"type":"object","properties":{"icao24":{"type":"string"}},"required":["icao24"]}""")
    ];
}
