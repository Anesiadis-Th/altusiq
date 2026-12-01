namespace AltusIQ.Api.Models;

public class LlmSettings
{
    /// <summary>Off still writes the deterministic brief.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Per UTC day across all providers; OpenRouter's free tier allows 50.</summary>
    public int MaxCallsPerDay { get; set; } = 40;

    public int MinSecondsBetweenCalls { get; set; } = 3;
    public int TimeoutSeconds { get; set; } = 60;

    public int MaxToolSteps { get; set; } = 6;

    /// <summary>A per-minute limit never asks for more than 60 s; a longer hint skips the provider.</summary>
    public int MaxRetryWaitSeconds { get; set; } = 60;

    /// <summary>Retries per call for a rate limit that names its wait. Each one spends a call from the daily budget.</summary>
    public int MaxRateLimitRetries { get; set; } = 3;

    /// <summary>Tried in order.</summary>
    public List<LlmProviderSettings> Providers { get; set; } = [];
}

public class LlmProviderSettings
{
    public required string Name { get; set; }
    public required string BaseUrl { get; set; }
    public required string Model { get; set; }

    /// <summary>Name of the environment variable holding the key; never the key itself.</summary>
    public required string ApiKeyEnv { get; set; }
}
