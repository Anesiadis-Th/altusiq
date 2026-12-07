using System.Text.Json;
using AltusIQ.Api.Investigation;
using AltusIQ.Api.Llm;
using AltusIQ.Api.Models;
using Microsoft.Extensions.Options;

namespace AltusIQ.Api.Digest;

public static class DigestStatus
{
    public const string Completed = "completed";
    public const string DataOnly = "data_only";
}

public sealed record DigestResult(
    DateOnly Day,
    string Status,
    DayTable Table,
    DigestReply Reply,
    string PromptVersion,
    string? Provider,
    string? Model,
    int InputTokens,
    int OutputTokens,
    int LatencyMs,
    int ModelCalls,
    IReadOnlyList<string> ToolsCalled,
    IReadOnlyDictionary<string, string> ToolOutputs,
    string? Error,
    string? RawOutput);

/// <summary>One digest per UTC day, after the nightly batch (ADR-019). Every day gets one; only the model is optional.</summary>
public sealed class DigestAgent
{
    public const int MaxCandidates = 8;

    private static readonly JsonSerializerOptions TableJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = false
    };

    private readonly LlmSettings _settings;
    private readonly PromptStore _prompts;
    private readonly LlmCallBudget _budget;
    private readonly ModelLoop _loop;
    private readonly ILogger<DigestAgent> _logger;

    public DigestAgent(
        ILlmClient llm,
        IOptions<LlmSettings> settings,
        LlmCallBudget budget,
        TimeProvider clock,
        ILogger<DigestAgent> logger,
        PromptStore? prompts = null)
    {
        _settings = settings.Value;
        _prompts = prompts ?? PromptStore.Digest();
        _budget = budget;
        _logger = logger;
        _loop = new ModelLoop(llm, _settings, budget, clock, logger);
    }

    public static string ToJson(DayTable table) => JsonSerializer.Serialize(table, TableJson);

    public async Task<DigestResult> WriteAsync(
        DateOnly day, IReadOnlyList<AnomalyEvent> events, Func<string, bool> isPublicAirport, CancellationToken ct)
    {
        var table = DayTableBuilder.Build(day, events, isPublicAirport, MaxCandidates);
        var tableJson = ToJson(table);
        var candidateIds = table.Candidates.Select(c => c.EventId).ToHashSet();
        var run = new DigestToolRun(events.Where(e => candidateIds.Contains(e.Id)).ToDictionary(e => e.Id));

        if (table.Events == 0)
            return DataOnly(table, run, "no events that day");

        if (!_settings.Enabled)
            return DataOnly(table, run, "Llm:Enabled is false");

        var calls = 0;
        var inputTokens = 0;
        var outputTokens = 0;
        string? lastError = null;
        string? lastRaw = null;
        var budgetSpent = false;

        foreach (var provider in _settings.Providers)
        {
            var outcome = await _loop.RunAsync(provider, new Conversation<DigestReply>
            {
                Subject = $"digest {day:yyyy-MM-dd}",
                Messages = [ChatMessage.System(_prompts.SystemPrompt), ChatMessage.User(UserPrompt(day, tableJson))],
                Tools = DigestToolRun.Definitions,
                ExecuteToolAsync = (call, _) => Task.FromResult(run.Execute(call)),
                SingleShotAsync = _ => Task.FromResult(SingleShot(day, tableJson, table, run)),
                Parse = (string? text, out DigestReply? reply, out string error) =>
                    DigestValidator.TryParse(text, candidateIds, run.Outputs.Values.Append(tableJson), out reply, out error),
                ReplyNow = "You have used all your tool rounds. Reply now with only the JSON digest."
            }, ct);

            calls += outcome.ModelCalls;
            inputTokens += outcome.InputTokens;
            outputTokens += outcome.OutputTokens;

            if (outcome.Ending == LoopEnding.Completed)
            {
                return new DigestResult(
                    day, DigestStatus.Completed, table, outcome.Value!, _prompts.Version, provider.Name, provider.Model,
                    inputTokens, outputTokens, outcome.LatencyMs, calls, run.Calls, run.Outputs, null, outcome.RawOutput);
            }

            if (outcome.Ending == LoopEnding.InvalidOutput)
            {
                lastError = $"{provider.Name}: {outcome.Error}";
                lastRaw = outcome.RawOutput;
            }

            if (outcome.Ending == LoopEnding.BudgetExhausted)
            {
                budgetSpent = true;
                _logger.LogWarning("Daily model budget spent ({Calls}); the digest for {Day} is data-only", _budget.CallsToday, day);
                break;
            }
        }

        var reason = budgetSpent ? InvestigationAgent.BudgetSpentReason : lastError ?? "no provider produced a digest";
        return DataOnly(table, run, reason) with
        {
            InputTokens = inputTokens,
            OutputTokens = outputTokens,
            ModelCalls = calls,
            RawOutput = lastRaw
        };
    }

    private DigestResult DataOnly(DayTable table, DigestToolRun run, string reason) =>
        new(table.Day, DigestStatus.DataOnly, table, DataOnlyDigest.Build(table), _prompts.Version, null, null,
            0, 0, 0, 0, run.Calls, run.Outputs, reason, null);

    private static string UserPrompt(DateOnly day, string tableJson) =>
        $"Day table for {day:yyyy-MM-dd} (UTC):\n{tableJson}\n\nLook up the candidates you will write about, then reply with only the JSON digest.";

    private IReadOnlyList<ChatMessage> SingleShot(DateOnly day, string tableJson, DayTable table, DigestToolRun run)
    {
        var details = table.Candidates
            .Take(DigestToolRun.MaxLookups)
            .Select(c => run.Execute(new ToolCall($"gather-{c.EventId}", DigestToolNames.GetEvent, JsonSerializer.Serialize(new { event_id = c.EventId }))));

        return
        [
            ChatMessage.System(_prompts.SystemPrompt),
            ChatMessage.User(
                $"Day table for {day:yyyy-MM-dd} (UTC):\n{tableJson}\n\n" +
                $"Stored details for the top candidates, gathered for you:\n{string.Join("\n\n", details)}\n\n" +
                "Reply with only the JSON digest.")
        ];
    }
}
