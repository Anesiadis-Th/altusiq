namespace AltusIQ.Api.Models;

public class EnrichmentSettings
{
    public int RunAtHourUtc { get; set; } = 4;
    public int MaxAttempts { get; set; } = 1;
    public int MaxLookbackDays { get; set; } = 2;
    public int WindowHours { get; set; } = 2;
    public int WindowStepMinutes { get; set; } = 30;
    public int FetchRetries { get; set; } = 3;
    public int FetchRetryDelaySeconds { get; set; } = 30;
    public int RunRetries { get; set; } = 3;
    public int RunRetryDelayMinutes { get; set; } = 60;
}
