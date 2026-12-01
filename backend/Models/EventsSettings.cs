namespace AltusIQ.Api.Models;

public class EventsSettings
{
    /// <summary>7500 events stay hidden from the public API unless this is on.</summary>
    public bool ExposeSensitive { get; set; } = false;

    public int InvestigateOpenAfterMinutes { get; set; } = 30;

    public int MaxEvidencePoints { get; set; } = 120;
}
