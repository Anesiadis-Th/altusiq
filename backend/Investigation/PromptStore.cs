namespace AltusIQ.Api.Investigation;

/// <summary>The version is stored on every event, so any prompt change needs a new file.</summary>
public sealed class PromptStore
{
    public const string CurrentVersion = "investigate.v3";

    private readonly Lazy<string> _text;

    public PromptStore() : this(Path.Combine(AppContext.BaseDirectory, "Prompts"))
    {
    }

    public PromptStore(string directory)
    {
        _text = new Lazy<string>(() => File.ReadAllText(Path.Combine(directory, CurrentVersion + ".md")));
    }

    public string Version => CurrentVersion;
    public string SystemPrompt => _text.Value;
}
