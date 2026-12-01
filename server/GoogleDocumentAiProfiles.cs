namespace paprika;

public sealed class GoogleDocumentAiProfile
{
    public const string Id = "google-document-ai";
    private const string ConfigurationPrefix = "paprika:GoogleDocumentAi:";

    private GoogleDocumentAiProfile(string resource, string region, string version, bool splitter)
    {
        IsSplitter = splitter;
        Binding = $"{(splitter ? "splitter" : "classifier")}:{resource}";
        Label = $"{(splitter ? "Custom Splitter" : "Custom Classifier")} ({version}, {region})";
        Endpoint = new($"https://{region}-documentai.googleapis.com/v1/{resource}:process");
    }

    public string Binding { get; }
    public string Label { get; }
    public bool IsSplitter { get; }
    internal Uri Endpoint { get; }

    public static GoogleDocumentAiProfile[] Configured(IConfiguration configuration)
    {
        var classifier = Parse(
            configuration[ConfigurationPrefix + "ClassifierProcessorVersion"],
            false
        );
        var splitter = Parse(configuration[ConfigurationPrefix + "SplitterProcessorVersion"], true);
        // The same processor version cannot serve both declared functions.
        if (classifier is not null && classifier.Endpoint == splitter?.Endpoint)
            return [];
        return new[] { classifier, splitter }.OfType<GoogleDocumentAiProfile>().ToArray();
    }

    private static GoogleDocumentAiProfile? Parse(string? resource, bool splitter)
    {
        if (resource is null || resource.Length > 500)
            return null;
        var parts = resource.Split('/');
        if (
            parts.Length != 8
            || parts[0] != "projects"
            || !SafeId(parts[1], allowDot: false)
            || parts[2] != "locations"
            || parts[3]
                is not (
                    "us"
                    or "eu"
                    or "asia-south1"
                    or "asia-southeast1"
                    or "australia-southeast1"
                    or "europe-west2"
                    or "europe-west3"
                    or "northamerica-northeast1"
                )
            || parts[4] != "processors"
            || !SafeId(parts[5], allowDot: false)
            || parts[6] != "processorVersions"
            || !SafeId(parts[7], allowDot: true)
            || parts[7].ToLowerInvariant() is "stable" or "rc" or "default" or "latest"
        )
            return null;
        return new(resource, parts[3], parts[7], splitter);
    }

    private static bool SafeId(string value, bool allowDot) =>
        value.Length > 0
        && char.IsAsciiLetterOrDigit(value[0])
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' || allowDot && c == '.');
}
