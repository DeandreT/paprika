namespace paprika;

public sealed partial class Settings
{
    private const string DefaultOpenAiModel = "gpt-6-luna";
    private static readonly string[] OpenAiReaderModels =
    [
        DefaultOpenAiModel,
        "gpt-6.1-terra",
        "gpt-6.2-sol",
        "gpt-6.2-astra",
    ];
    private static readonly string[] OpenAiClassifierModels = [DefaultOpenAiModel];
    private const string DefaultGeminiModel = "gemini-4-hydrogen";
    private const string GeminiPrefix = "paprika:Gemini:";
    private static readonly string[] SupportedGeminiModels =
    [
        DefaultGeminiModel,
        "gemini-4-neon",
        "gemini-4-carbon",
        "gemini-4-argon",
    ];

    internal string GeminiReaderModel => config[GeminiPrefix + "ReaderModel"] ?? DefaultGeminiModel;
    internal string GeminiClassifierModel =>
        config[GeminiPrefix + "ClassifierModel"] ?? DefaultGeminiModel;
    private string GeminiKey => config[GeminiPrefix + "ApiKey"] ?? config["GEMINI_API_KEY"] ?? "";
    internal string GeminiReaderKey => config[GeminiPrefix + "ReaderApiKey"] ?? GeminiKey;
    internal string GeminiClassifierKey => config[GeminiPrefix + "ClassifierApiKey"] ?? GeminiKey;
    internal bool GeminiReaderConfigured =>
        IsValidClaudeKey(GeminiReaderKey)
        && PickerModels("gemini", reader: true) is { Length: > 0 };
    internal bool GeminiClassifierConfigured =>
        IsValidClaudeKey(GeminiClassifierKey)
        && PickerModels("gemini", reader: false) is { Length: > 0 };

    internal static bool IsModelPicker(string? provider) =>
        provider is "claude" or "openai" or "gemini" or GoogleDocumentAiProfile.Id;

    private static string[]? SupportedPickerModels(string provider, bool reader) =>
        provider switch
        {
            "claude" => SupportedClaudeModels,
            "openai" => reader ? OpenAiReaderModels : OpenAiClassifierModels,
            "gemini" => SupportedGeminiModels,
            _ => null,
        };

    internal string? PickerDefault(string provider, bool reader)
    {
        if (provider == GoogleDocumentAiProfile.Id)
            return null; // A classifier or splitter is chosen explicitly.
        var model = reader ? PageReaderModel(provider) : ClassifierModel(provider);
        return SupportedPickerModels(provider, reader)?.Contains(model) == true ? model : null;
    }

    internal string[]? PickerModels(string provider, bool reader)
    {
        if (provider == GoogleDocumentAiProfile.Id)
            return reader ? null : DocumentAiProfiles.Select(profile => profile.Binding).ToArray();
        if (SupportedPickerModels(provider, reader) is not { } supported)
            return null;
        // An explicitly unsupported default disables the stage instead of choosing another model.
        if (PickerDefault(provider, reader) is null)
            return [];

        var stage = reader ? "Reader" : "Classifier";
        var prefix = provider switch
        {
            "claude" => "Anthropic:",
            "gemini" => "Gemini:",
            _ => "OpenAi",
        };
        var section = config.GetSection($"paprika:{prefix}{stage}AllowedModels");
        var entries = section.GetChildren().ToArray();
        if (section.Value is null && entries.Length == 0)
            return [.. supported];
        if (section.Value is not null && entries.Length > 0)
            return [];
        var allowed = section.Value is { } list
            ? list.Split(',', StringSplitOptions.TrimEntries)
            : entries.Select(entry => entry.Value).ToArray();
        return allowed.All(supported.Contains) ? supported.Where(allowed.Contains).ToArray() : [];
    }

    internal bool AllowsPickerModel(string provider, bool reader, string? model) =>
        PickerModels(provider, reader)?.Contains(model) == true;

    internal IReadOnlyList<GoogleDocumentAiProfile> DocumentAiProfiles =>
        GoogleDocumentAiProfile.Configured(config);

    internal GoogleDocumentAiProfile? DocumentAiProfile(string? binding) =>
        DocumentAiProfiles.SingleOrDefault(profile => profile.Binding == binding);

    internal string? UnavailablePickerBinding(
        string? reader,
        string? readerModel,
        string? destinationHash,
        string? classifier,
        string? classifierModel
    )
    {
        if (
            reader is not null
            && IsModelPicker(reader)
            && !AllowsPickerModel(reader, true, readerModel)
        )
            return PinnedModelUnavailable(reader, "reader");
        if (PickerReaderDestinationUnavailable(reader, destinationHash))
            return PinnedReaderDestinationUnavailable(reader!);
        if (
            PickerClassifier(classifier, classifierModel) is { } provider
            && !AllowsPickerModel(provider, false, classifierModel)
        )
            return PinnedModelUnavailable(provider, "classifier");
        return null;
    }

    internal bool PickerReaderDestinationUnavailable(string? reader, string? destinationHash) =>
        reader == "openai" && !PageReaderDestinationMatches(reader, destinationHash);

    internal string? PickerClassifier(string? profile, string? model)
    {
        if (IsModelPicker(profile))
            return profile;
        if (profile is not (null or "default") || string.IsNullOrWhiteSpace(model))
            return null;
        try
        {
            return ResolveClassifierProvider(profile, model) == "openai" ? "openai" : null;
        }
        catch (WorkflowException)
        {
            // Ambiguous bindings still use the existing legacy resolution error at intake.
            return null;
        }
    }

    internal static string PinnedModelUnavailable(string provider, string stage)
    {
        if (provider == GoogleDocumentAiProfile.Id)
            return "The pinned Google Document AI processor is unavailable. Select an approved processor in a new workflow version.";
        var name = provider switch
        {
            "openai" => "OpenAI",
            "gemini" => "Gemini",
            _ => "Claude",
        };
        return $"The pinned {name} {stage} model is unavailable. Select an approved current model in a new workflow version or restore access to the pinned model if it is still supported.";
    }
}
