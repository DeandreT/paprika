using System.Text.RegularExpressions;

namespace paprika;

// Automatic grouping is always source-local. Business references are independently reviewed.
public static class WorkflowAssembly
{
    public const int MaxRuleText = 100_000;
    public static readonly TimeSpan RuleTimeout = TimeSpan.FromMilliseconds(100);

    public static Regex Rule(string pattern) =>
        new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RuleTimeout);

    public static List<Document> Assemble(Packet packet)
    {
        var workflow = packet.EffectiveWorkflow;
        var result = new List<Document>();
        Page? previous = null;
        SplitPolicy? previousPolicy = null;
        string? identifier = null;
        bool closed = false;
        bool hasFirst = false;
        Document? current = null;

        void Finish()
        {
            if (current is null || previousPolicy is null)
                return;
            if (previousPolicy.Mode == "fixed" && current.PageIds.Count != previousPolicy.PageCount)
                Reason(current, "Incomplete fixed-page group; verify the boundary.");
            if (previousPolicy.Mode == "last" && !closed)
                Reason(current, "Missing last-page marker; verify the boundary.");
            if (previousPolicy.Mode == "first" && !hasFirst)
                Reason(current, "Missing first-page marker; verify the boundary.");
        }

        foreach (var page in packet.Pages)
        {
            var type = workflow.Types.SingleOrDefault(t => t.Id == page.PredictedType);
            var policy = type?.Split ?? workflow.DefaultSplit;
            if (policy.Mode == "inherit")
                policy = workflow.DefaultSplit;
            bool sourceStart = previous is null || previous.SourceId != page.SourceId;
            bool policyChange = previousPolicy is not null && previousPolicy != policy;
            bool typeChange = previous is not null && previous.PredictedType != page.PredictedType;
            var reasons = new List<string>();
            bool marker = false;
            string? value = null;
            bool ambiguous = false;
            if (policy.Mode is "first" or "last" or "identifier")
            {
                if (page.Text.Length > MaxRuleText)
                    reasons.Add("Split rule text limit reached; verify the boundary.");
                try
                {
                    var matches = Rule(policy.Pattern)
                        .Matches(page.Text[..Math.Min(page.Text.Length, MaxRuleText)]);
                    if (policy.Mode == "identifier")
                    {
                        var values = matches
                            .SelectMany(m =>
                                m.Groups.Count > 1 && m.Groups[1].Captures.Count > 0
                                    ? m.Groups[1].Captures.Select(c => c.Value.Trim())
                                    : [""]
                            )
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToArray();
                        ambiguous = values.Length > 1 || values.Any(string.IsNullOrWhiteSpace);
                        value = !ambiguous && values.Length == 1 ? values[0] : null;
                        if (value is null)
                            reasons.Add(
                                ambiguous
                                    ? "Ambiguous captured identifier; verify the boundary."
                                    : "Missing captured identifier; verify the boundary."
                            );
                    }
                    else
                    {
                        marker = matches.Count > 0;
                        ambiguous = matches.Count > 1;
                        if (ambiguous)
                            reasons.Add("Conflicting page markers; verify the boundary.");
                    }
                }
                catch (RegexMatchTimeoutException)
                {
                    ambiguous = true;
                    reasons.Add("Split rule timed out; verify the boundary.");
                }
            }
            bool start = sourceStart || policyChange || (typeChange && policy.Mode != "classifier");
            start |= policy.Mode switch
            {
                "classifier" => page.StartProbability >= .5,
                "separate" or "manual" => true,
                "consecutive" => false,
                "fixed" => current?.PageIds.Count >= policy.PageCount,
                "first" => marker || ambiguous,
                "last" => closed || ambiguous,
                "identifier" => ambiguous
                    || (
                        value is not null
                            ? !string.Equals(value, identifier, StringComparison.OrdinalIgnoreCase)
                            : page.StartProbability >= .5
                    ),
                _ => true,
            };
            if (start || current is null)
            {
                Finish();
                current = new Document
                {
                    Type = type?.Id ?? "unknown",
                    ReviewReasons = ["Manual approval required."],
                };
                result.Add(current);
                identifier = null;
                hasFirst = false;
            }
            if (policy.Mode == "manual")
                reasons.Add("Manual document-boundary review required.");
            if (type is null || page.PredictedType == "unknown")
                reasons.Add("Document type is unknown.");
            if (typeChange && !start)
                reasons.Add("Page predictions differ within this document.");
            current.PageIds.Add(page.Id);
            foreach (var reason in reasons)
            {
                Reason(current, reason);
                if (!page.ReviewReasons.Contains(reason))
                    page.ReviewReasons.Add(reason);
            }
            identifier = value ?? identifier;
            hasFirst |= marker && policy.Mode == "first";
            closed = marker && policy.Mode == "last";
            previous = page;
            previousPolicy = policy;
        }
        Finish();
        return result;
    }

    internal static void ApplyGoogleDocumentAiCheckpoints(Packet packet, bool flagOverlayConflict)
    {
        foreach (var source in packet.Sources)
        {
            var pages = packet
                .Pages.Where(page => page.SourceId == source.Id)
                .OrderBy(page => page.PageNumber)
                .ToArray();
            var groups = source.GoogleDocumentAiGroups;
            if (
                groups is null
                || pages.Length != source.PageCount
                || !pages
                    .Select(page => page.PageNumber)
                    .SequenceEqual(Enumerable.Range(1, source.PageCount))
            )
                throw new GoogleDocumentAiException(
                    "Google Document AI needs a complete source and page checkpoint."
                );

            int next = 1;
            foreach (var group in groups)
            {
                if (
                    group.FirstPage != next
                    || group.LastPage < next
                    || group.LastPage > pages.Length
                )
                    throw new GoogleDocumentAiException(
                        "Google Document AI grouping checkpoint is incomplete."
                    );
                for (int number = next; number <= group.LastPage; number++)
                {
                    var page = pages[number - 1];
                    double start = number == group.FirstPage ? 1 : 0;
                    if (
                        flagOverlayConflict
                        && (page.PredictedType != group.Type || page.StartProbability != start)
                    )
                        AddPageReason(
                            page,
                            "Another configured prediction differs from Google Document AI; verify the type and boundary."
                        );
                    page.PredictedType = group.Type;
                    page.Confidence = group.Confidence;
                    page.StartProbability = start;
                    if (group.ReviewReason is { } reason)
                        AddPageReason(page, reason);
                }
                next = group.LastPage + 1;
            }
            if (next != pages.Length + 1)
                throw new GoogleDocumentAiException(
                    "Google Document AI grouping checkpoint is incomplete."
                );
        }
    }

    internal static void FlagGoogleDocumentAiBoundaryConflicts(Packet packet)
    {
        foreach (var source in packet.Sources)
        {
            var pages = packet
                .Pages.Where(page => page.SourceId == source.Id)
                .OrderBy(page => page.PageNumber)
                .ToArray();
            var pageIds = pages.Select(page => page.Id).ToHashSet();
            var documents = packet
                .Documents.Where(doc => doc.PageIds.Any(pageIds.Contains))
                .ToArray();
            var groups = source.GoogleDocumentAiGroups!;
            bool conflict =
                documents.Length != groups.Length
                || documents
                    .Zip(groups)
                    .Any(pair =>
                        !pair.First.PageIds.SequenceEqual(
                            pages[(pair.Second.FirstPage - 1)..pair.Second.LastPage]
                                .Select(page => page.Id)
                        )
                    );
            foreach (var document in documents)
            {
                if (conflict)
                    Reason(
                        document,
                        "A workflow split rule differs from the Google Document AI grouping; review the original boundaries."
                    );
                foreach (
                    var reason in pages
                        .Where(page => document.PageIds.Contains(page.Id))
                        .SelectMany(page => page.ReviewReasons)
                )
                    Reason(document, reason);
            }
        }
    }

    private static void AddPageReason(Page page, string reason)
    {
        if (!page.ReviewReasons.Contains(reason))
            page.ReviewReasons.Add(reason);
    }

    public static void RequiredIdentifiers(Packet packet)
    {
        foreach (var doc in packet.Documents)
        foreach (var kind in packet.EffectiveWorkflow.RequiredIdentifierKinds)
        {
            if (
                !packet.IdentifierCandidates.Any(c =>
                    c.Kind == kind && c.PageIds.Any(doc.PageIds.Contains)
                )
            )
                Reason(
                    doc,
                    $"Required {kind} identifier is missing; review the business reference."
                );
        }
    }

    private static void Reason(Document document, string reason)
    {
        if (!document.ReviewReasons.Contains(reason))
            document.ReviewReasons.Add(reason);
    }
}
