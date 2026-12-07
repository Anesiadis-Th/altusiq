namespace AltusIQ.Api.Investigation;

/// <summary>The version is stored with every brief and digest, so any prompt change needs a new file.</summary>
public sealed class PromptStore
{
    public const string CurrentVersion = "investigate.v3";
    public const string DigestVersion = "digest.v1";

    private static string DefaultDirectory => Path.Combine(AppContext.BaseDirectory, "Prompts");

    private readonly Lazy<string> _text;

    public PromptStore() : this(DefaultDirectory)
    {
    }

    public PromptStore(string directory) : this(directory, CurrentVersion)
    {
    }

    public PromptStore(string directory, string version)
    {
        Version = version;
        _text = new Lazy<string>(() => File.ReadAllText(Path.Combine(directory, version + ".md")));
    }

    public static PromptStore Digest() => new(DefaultDirectory, DigestVersion);

    public string Version { get; }
    public string SystemPrompt => _text.Value;
}
