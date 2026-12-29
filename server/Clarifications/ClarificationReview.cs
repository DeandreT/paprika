using System.Text.Json.Serialization;

namespace paprika;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ClarificationChange(string Action, string Reason);

public sealed record ClarificationDecision(
    int Revision,
    string Reason,
    string Actor,
    DateTimeOffset At
);

public sealed record Clarification(
    ClarificationDecision Hold,
    ClarificationDecision? Resolution = null
);

internal static class ClarificationReview
{
    // Called inside the review transaction, after claim, revision and page validation.
    // Ordinary corrections retain the hold. A decision always concerns the entire saved
    // packet, even when a correction has replaced one of its original documents.
    internal static (int Code, string Error)? Apply(
        Packet packet,
        ReviewRequest request,
        string actor
    )
    {
        var pending = packet.Clarification is { Resolution: null };
        if (pending && request.Approve)
            return (409, "Resolve the clarification before approving this packet.");
        if (request.Clarification is not { } change)
            return null;
        if (packet.EffectiveWorkflow.Capabilities?.Clarifications != true)
            return (409, "This workflow version does not enable clarifications.");
        if (change.Action is not ("hold" or "resolve"))
            return (400, "Choose hold or resolve.");
        var reason = change.Reason;
        if (
            string.IsNullOrWhiteSpace(reason)
            || reason.Length > 500
            || reason.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029')
        )
            return (400, "Enter a single-line reason of up to 500 characters.");
        if (pending != (change.Action == "resolve"))
            return (
                409,
                pending ? "A clarification is already pending." : "No pending clarification."
            );
        if (request.Approve || !packet.Documents.SequenceEqualByContent(request.Documents!))
            return (400, "Save corrections, clarification decisions and approval separately.");

        var decision = new ClarificationDecision(
            packet.Revision + 1,
            reason.Trim(),
            actor,
            DateTimeOffset.UtcNow
        );
        packet.Clarification = pending
            ? packet.Clarification! with
            {
                Resolution = decision,
            }
            : new Clarification(decision);
        packet.Audit.Add(
            new(
                decision.At,
                pending ? "clarification resolved" : "clarification requested",
                decision.Revision,
                actor
            )
        );
        return null;
    }

    private static bool SequenceEqualByContent(
        this List<Document> saved,
        List<Document> proposed
    ) =>
        saved.Count == proposed.Count
        && saved
            .Zip(proposed)
            .All(pair =>
                pair.First.Id == pair.Second.Id
                && pair.First.Type == pair.Second.Type
                && pair.First.BusinessReference == pair.Second.BusinessReference
                && pair.First.PageIds.SequenceEqual(pair.Second.PageIds)
            );
}
