using System.Text.Json;
using AltusIQ.Api.Digest;
using AltusIQ.Api.Investigation;
using AltusIQ.Api.Llm;
using AltusIQ.Api.Models;
using AltusIQ.Api.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace AltusIQ.Api.Tests.Services;

public class DigestAgentTests
{
    private static readonly DateOnly Day = new(2026, 12, 6);
    private static readonly DateTime Midnight = new(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc);
    private static readonly HashSet<string> PublicAirports = ["EGLL", "EDDM", "LBSF", "EDJA"];

    private static readonly Guid Baw = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Held = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Quiet = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private static string Trace(string? origin = null, string? destination = null, int trailPoints = 30)
    {
        var points = Enumerable.Range(0, trailPoints)
            .Select(i => new object?[] { 1796570000 + i * 120, 10.1 + i * 0.01, 48.2, 11000 - i * 10, 90, 230 })
            .ToList();

        var outputs = new Dictionary<string, string?>
        {
            [ToolNames.GetTrail] = JsonSerializer.Serialize(new { icao24 = "400abc", point_count = trailPoints, points }),
            [ToolNames.NearestAirports] = JsonSerializer.Serialize(new[]
            {
                new { icao = "EDJA", name = "Memmingen", distance_km = 81.2, bearing_deg = 197 },
                new { icao = "EDDS", name = "Stuttgart", distance_km = 97.3, bearing_deg = 271 },
                new { icao = "EDDN", name = "Nuremberg", distance_km = 98.0, bearing_deg = 23 },
                new { icao = "LOWI", name = "Innsbruck", distance_km = 150.0, bearing_deg = 160 }
            }),
            [ToolNames.GetMetar] = JsonSerializer.Serialize(new { station = "EDJA", raw = "METAR EDJA 061520Z 06005KT 6000 OVC004 M03/M04 Q1035", report_time = "2026-12-06T15:20:00.000Z" })
        };

        if (origin is not null)
            outputs[ToolNames.GetRoute] = JsonSerializer.Serialize(new
            {
                callsign = "BAW892",
                origin = new { icao = origin, name = "London Heathrow" },
                destination = new { icao = destination, name = "Sofia" }
            });

        return JsonSerializer.Serialize(new { tools_called = outputs.Keys, tool_outputs = outputs });
    }

    private static AnomalyEvent Event(Guid id, string callsign, string squawk, int hour, double holdMinutes,
        string? departure = null, string? arrival = null, string? trace = null) => new()
    {
        Id = id,
        Icao24 = callsign.ToLowerInvariant(),
        Callsign = callsign,
        Squawk = squawk,
        Kind = "emergency",
        FirstSeenAt = Midnight.AddHours(hour),
        ConfirmedAt = Midnight.AddHours(hour).AddMinutes(2),
        LastSeenAt = Midnight.AddHours(hour).AddMinutes(holdMinutes),
        FirstLatitude = 48.2,
        FirstLongitude = 10.1,
        FirstAltitude = 11000,
        LastLatitude = 48.2,
        LastLongitude = 10.4,
        LastAltitude = 10700,
        LegCheckedAt = Midnight.AddDays(1).AddHours(4),
        LegFirstSeenAt = departure is null ? null : Midnight.AddHours(hour - 1),
        LegLastSeenAt = departure is null ? null : Midnight.AddHours(hour + 1),
        LegDepartureAirport = departure,
        LegArrivalAirport = arrival,
        InvestigationTraceJson = trace ?? Trace()
    };

    private static List<AnomalyEvent> Events() =>
    [
        Event(Baw, "BAW892", "7700", 15, 4, "EGLL", "EDDM", Trace("EGLL", "LBSF")),
        Event(Held, "SAS123", "7600", 9, 31),
        Event(Quiet, "DLH4", "7700", 11, 3)
    ];

    private sealed class Harness
    {
        public FakeLlmClient Llm { get; } = new();
        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 7, 5, 0, 0, TimeSpan.Zero));
        public LlmSettings Settings { get; }
        public DigestAgent Agent { get; }

        public Harness(Action<LlmSettings>? configure = null)
        {
            Settings = new LlmSettings
            {
                MinSecondsBetweenCalls = 0,
                Providers =
                [
                    new LlmProviderSettings { Name = "groq", BaseUrl = "https://groq.test", Model = "groq-model", ApiKeyEnv = "X" },
                    new LlmProviderSettings { Name = "openrouter", BaseUrl = "https://openrouter.test", Model = "or-model", ApiKeyEnv = "Y" }
                ]
            };
            configure?.Invoke(Settings);

            Llm.Default = _ => FakeLlmClient.Brief(Reply("A quiet day."));
            Agent = new DigestAgent(Llm, Options.Create(Settings), new LlmCallBudget(Options.Create(Settings), Clock), Clock,
                NullLogger<DigestAgent>.Instance);
        }

        public Task<DigestResult> Run(IReadOnlyList<AnomalyEvent>? events = null) =>
            Agent.WriteAsync(Day, events ?? Events(), PublicAirports.Contains, CancellationToken.None);
    }

    private static string Reply(string summary, string note = "It left EGLL listed for LBSF and OpenSky estimated its arrival at EDDM.", Guid? id = null) =>
        JsonSerializer.Serialize(new
        {
            summary,
            notable = new[] { new { event_id = (id ?? Baw).ToString(), note } },
            likely_noise = "One event held the code for under five minutes."
        });

    private static string GetEvent(Guid id) => JsonSerializer.Serialize(new { event_id = id.ToString() });

    private static string LastUserMessage(LlmRequest request) => request.Messages.Last(m => m.Role == "user").Content!;

    [Fact]
    public async Task The_model_looks_up_a_candidate_and_writes_the_digest()
    {
        var h = new Harness();
        h.Llm.ThenToolCall(DigestToolNames.GetEvent, GetEvent(Baw))
             .ThenBrief(Reply("Three events on 6 December 2026; BAW892 was the one that landed away from its listed destination."));

        var result = await h.Run();

        Assert.Equal(DigestStatus.Completed, result.Status);
        Assert.Equal(("groq", "groq-model"), (result.Provider, result.Model));
        Assert.Equal(2, result.ModelCalls);
        Assert.Equal([DigestToolNames.GetEvent], result.ToolsCalled);
        Assert.Equal(Baw, Assert.Single(result.Reply.Notable).EventId);
        Assert.Equal(PromptStore.DigestVersion, result.PromptVersion);
        Assert.Null(result.Error);
    }

    [Fact]
    public async Task The_model_sees_the_day_table_and_the_digest_tool_only()
    {
        var h = new Harness();

        await h.Run();

        var request = Assert.Single(h.Llm.Requests);
        Assert.Contains("\"by_squawk\"", LastUserMessage(request));
        Assert.Contains(Baw.ToString(), LastUserMessage(request));
        Assert.DoesNotContain(Quiet.ToString(), LastUserMessage(request));
        Assert.Equal([DigestToolNames.GetEvent], request.Tools!.Select(t => t.Name));
    }

    [Fact]
    public async Task An_event_id_that_is_not_a_candidate_is_sent_back_once()
    {
        var h = new Harness();
        h.Llm.ThenBrief(Reply("A day.", id: Quiet))
             .ThenBrief(Reply("A day."));

        var result = await h.Run();

        Assert.Equal(DigestStatus.Completed, result.Status);
        Assert.Contains("is not one of the candidates", LastUserMessage(h.Llm.Requests[1]));
    }

    [Theory]
    [InlineData("BAW892 diverted to Munich.", "divert")]
    [InlineData("BAW892 made a diversion.", "diversion")]
    [InlineData("A safety-related day.", "safety")]
    public async Task A_banned_word_from_every_provider_ends_in_the_data_only_digest(string summary, string word)
    {
        var h = new Harness();
        h.Llm.Default = _ => FakeLlmClient.Brief(Reply(summary));

        var result = await h.Run();

        Assert.Equal(DigestStatus.DataOnly, result.Status);
        Assert.Contains($"\"{word}\"", result.Error);
        Assert.Equal(4, result.ModelCalls);
        Assert.Contains(summary, result.RawOutput);
        Assert.Equal(DataOnlyDigest.Build(result.Table).Summary, result.Reply.Summary);
    }

    [Fact]
    public async Task An_airport_code_from_nowhere_is_rejected()
    {
        var h = new Harness();
        h.Llm.Default = _ => FakeLlmClient.Brief(Reply("BAW892 flew near EGKK."));

        var result = await h.Run();

        Assert.Equal(DigestStatus.DataOnly, result.Status);
        Assert.Contains("EGKK", result.Error);
    }

    [Fact]
    public async Task A_code_from_a_lookup_counts_as_evidence_only_once_the_model_has_looked()
    {
        var withLookup = new Harness();
        withLookup.Llm.ThenToolCall(DigestToolNames.GetEvent, GetEvent(Baw))
                      .ThenBrief(Reply("The weather report for BAW892 came from EDJA."));

        var withoutLookup = new Harness();
        withoutLookup.Llm.Default = _ => FakeLlmClient.Brief(Reply("The weather report for BAW892 came from EDJA."));

        Assert.Equal(DigestStatus.Completed, (await withLookup.Run()).Status);
        Assert.Equal(DigestStatus.DataOnly, (await withoutLookup.Run()).Status);
    }

    [Fact]
    public async Task A_spent_budget_gives_the_data_only_digest_without_a_call()
    {
        var h = new Harness(s => s.MaxCallsPerDay = 0);

        var result = await h.Run();

        Assert.Empty(h.Llm.Requests);
        Assert.Equal(DigestStatus.DataOnly, result.Status);
        Assert.Equal(InvestigationAgent.BudgetSpentReason, result.Error);
    }

    [Fact]
    public async Task A_disabled_model_or_an_empty_day_gives_the_data_only_digest_without_a_call()
    {
        var disabled = new Harness(s => s.Enabled = false);
        var empty = new Harness();

        var off = await disabled.Run();
        var none = await empty.Run([]);

        Assert.Empty(disabled.Llm.Requests);
        Assert.Empty(empty.Llm.Requests);
        Assert.Equal(DigestStatus.DataOnly, off.Status);
        Assert.Equal("No 7600 or 7700 events were recorded on 6 December 2026.", none.Reply.Summary);
    }

    [Fact]
    public async Task A_model_without_tool_calling_gets_the_top_candidates_gathered_in()
    {
        var h = new Harness();
        h.Llm.ThenThrow(LlmFailureKind.ToolsUnsupported)
             .ThenBrief(Reply("The weather report for BAW892 came from EDJA."));

        var result = await h.Run();

        Assert.Equal(DigestStatus.Completed, result.Status);
        Assert.Null(h.Llm.Requests[1].Tools);
        Assert.Contains("Memmingen", LastUserMessage(h.Llm.Requests[1]));
    }

    [Fact]
    public void Lookups_read_what_the_event_stored_and_stop_at_the_cap()
    {
        var events = Enumerable.Range(1, 6)
            .Select(i => Event(Guid.NewGuid(), $"AC{i}", "7700", i, 20, trace: Trace("EGLL", "LBSF")))
            .ToDictionary(e => e.Id);
        var run = new DigestToolRun(events);
        var ids = events.Keys.ToList();

        string Look(Guid id) => run.Execute(new ToolCall("c", DigestToolNames.GetEvent, GetEvent(id)));

        using var first = JsonDocument.Parse(Look(ids[0]));
        var details = first.RootElement;
        Assert.Equal("LBSF", details.GetProperty("route").GetProperty("destination").GetString());
        Assert.Equal(30, details.GetProperty("trail").GetProperty("point_count").GetInt32());
        Assert.InRange(details.GetProperty("trail").GetProperty("points").GetArrayLength(), 2, DigestToolRun.TrailSamples + 1);
        Assert.Equal(3, details.GetProperty("nearest_airports").GetArrayLength());
        Assert.StartsWith("METAR EDJA", details.GetProperty("weather").GetProperty("raw").GetString());

        Assert.Equal(Look(ids[0]), Look(ids[0]));
        Look(ids[1]);
        Look(ids[2]);
        Look(ids[3]);
        Assert.Contains("lookups are used", Look(ids[4]));
        Assert.Contains("not a candidate", Look(Guid.NewGuid()));
        Assert.Equal(DigestToolRun.MaxLookups, run.Outputs.Count);
    }

    [Fact]
    public void The_data_only_digest_states_counts_and_signals_and_passes_the_digest_checks()
    {
        var table = DayTableBuilder.Build(Day, Events(), PublicAirports.Contains, DigestAgent.MaxCandidates);

        var reply = DataOnlyDigest.Build(table);

        Assert.StartsWith("3 events on 6 December 2026: 2 on 7700 and 1 on 7600.", reply.Summary);
        Assert.Contains("1 landed away from the listed destination", reply.Summary);
        var note = reply.Notable.Single(n => n.EventId == Baw).Note;
        Assert.Contains("It left EGLL listed for LBSF, and OpenSky estimated its arrival at EDDM.", note);

        var asModelJson = JsonSerializer.Serialize(reply, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });
        Assert.True(
            DigestValidator.TryParse(asModelJson, table.Candidates.Select(c => c.EventId).ToHashSet(), [DigestAgent.ToJson(table)], out _, out var error),
            error);
    }

    [Fact]
    public void A_day_without_flight_data_says_outcomes_are_not_known_yet()
    {
        var events = Events();
        events.ForEach(e => e.LegCheckedAt = null);

        var reply = DataOnlyDigest.Build(DayTableBuilder.Build(Day, events, PublicAirports.Contains, DigestAgent.MaxCandidates));

        Assert.Contains("not available, so outcomes are not known yet", reply.Summary);
    }

    [Fact]
    public void A_busy_days_table_stays_small_enough_for_one_request()
    {
        var events = Enumerable.Range(0, 140)
            .Select(i => Event(Guid.NewGuid(), $"AC{i % 120}", i % 2 == 0 ? "7700" : "7600", i % 24, 5 + i % 40, "EGLL", "EDDM", Trace("EGLL", "LBSF")))
            .ToList();

        var json = DigestAgent.ToJson(DayTableBuilder.Build(Day, events, PublicAirports.Contains, DigestAgent.MaxCandidates));

        Assert.InRange(json.Length, 1, 6000);
    }
}
