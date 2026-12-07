using System.Diagnostics;
using AltusIQ.Api.Llm;
using AltusIQ.Api.Models;

namespace AltusIQ.Api.Investigation;

public delegate bool ReplyParser<T>(string? text, out T? value, out string error) where T : class;

public enum LoopEnding
{
    Completed,
    InvalidOutput,
    ProviderFailed,
    BudgetExhausted
}

public sealed record LoopOutcome<T>(
    LoopEnding Ending,
    T? Value,
    string? Error,
    string? RawOutput,
    int InputTokens,
    int OutputTokens,
    int LatencyMs,
    int ModelCalls) where T : class;

public sealed class Conversation<T> where T : class
{
    public required string Subject { get; init; }
    public required IReadOnlyList<ChatMessage> Messages { get; init; }
    public required IReadOnlyList<ToolDefinition> Tools { get; init; }
    public required Func<ToolCall, CancellationToken, Task<string>> ExecuteToolAsync { get; init; }

    /// <summary>For a model without tool calling: the opening messages with the tool outputs gathered in.</summary>
    public required Func<CancellationToken, Task<IReadOnlyList<ChatMessage>>> SingleShotAsync { get; init; }

    public required ReplyParser<T> Parse { get; init; }
    public required string ReplyNow { get; init; }
}

/// <summary>One provider's conversation: the call budget, retries, tool rounds and one validation retry. Shared by the per-event agent and the digest.</summary>
public sealed class ModelLoop
{
    private readonly ILlmClient _llm;
    private readonly LlmSettings _settings;
    private readonly LlmCallBudget _budget;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;

    public ModelLoop(ILlmClient llm, LlmSettings settings, LlmCallBudget budget, TimeProvider clock, ILogger logger)
    {
        _llm = llm;
        _settings = settings;
        _budget = budget;
        _clock = clock;
        _logger = logger;
    }

    public async Task<LoopOutcome<T>> RunAsync<T>(
        LlmProviderSettings provider, Conversation<T> conversation, CancellationToken ct) where T : class
    {
        var messages = conversation.Messages.ToList();

        var toolsSupported = true;
        var toolSteps = 0;
        var transportRetries = 0;
        var rateLimitRetries = 0;
        var validationRetries = 0;
        var inputTokens = 0;
        var outputTokens = 0;
        var modelCalls = 0;
        var stopwatch = Stopwatch.StartNew();

        LoopOutcome<T> End(LoopEnding ending, T? value = null, string? error = null, string? raw = null) =>
            new(ending, value, error, raw, inputTokens, outputTokens, (int)stopwatch.ElapsedMilliseconds, modelCalls);

        while (true)
        {
            var offerTools = toolsSupported && toolSteps < _settings.MaxToolSteps;

            if (toolsSupported && toolSteps >= _settings.MaxToolSteps && messages[^1].Role == "tool")
                messages.Add(ChatMessage.User(conversation.ReplyNow));

            if (!_budget.TryReserve(out var wait))
                return End(LoopEnding.BudgetExhausted);

            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, _clock, ct);

            LlmResponse response;
            try
            {
                modelCalls++;
                response = await _llm.CompleteAsync(
                    new LlmRequest(provider, messages, offerTools ? conversation.Tools : null), ct);
            }
            catch (LlmException ex) when (ex.Kind == LlmFailureKind.ToolsUnsupported)
            {
                _logger.LogInformation("{Provider}/{Model} lacks tool calling, switching to single-shot mode",
                    provider.Name, provider.Model);
                toolsSupported = false;
                messages = (await conversation.SingleShotAsync(ct)).ToList();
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
                return End(LoopEnding.ProviderFailed);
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
                    messages.Add(ChatMessage.Tool(call.Id, await conversation.ExecuteToolAsync(call, ct)));

                continue;
            }

            if (conversation.Parse(response.Content, out var value, out var error))
                return End(LoopEnding.Completed, value, raw: response.Content);

            if (validationRetries < 1)
            {
                validationRetries++;
                messages.Add(ChatMessage.Assistant(response.Content));
                messages.Add(ChatMessage.User(
                    $"That reply was rejected: {error}. Reply again with only the JSON object in the required shape."));
                continue;
            }

            _logger.LogWarning("{Provider} produced invalid output twice for {Subject}: {Error}", provider.Name, conversation.Subject, error);
            return End(LoopEnding.InvalidOutput, error: error, raw: response.Content);
        }
    }

    // A provider's hint can undershoot when its token estimate for the same request grows.
    internal static TimeSpan PaddedRetryWait(TimeSpan hint) => hint + hint / 10 + TimeSpan.FromSeconds(1);

    private bool WithinRetryCap(TimeSpan wait) => wait <= TimeSpan.FromSeconds(_settings.MaxRetryWaitSeconds);
}
