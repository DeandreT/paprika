using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace paprika;

public sealed class ReferenceService
{
    private readonly Store store;
    private readonly ConnectorCatalog connectors;
    private readonly OperationsPlatformStore? operations;

    public ReferenceService(
        Store store,
        ConnectorCatalog connectors,
        OperationsPlatformStore? operations = null
    )
    {
        this.store = store;
        this.connectors = connectors;
        this.operations = operations;
        using var c = store.Open();
        using var q = c.CreateCommand();
        q.CommandText =
            "CREATE TABLE IF NOT EXISTS reference_datasets(id TEXT NOT NULL,version INTEGER NOT NULL,json TEXT NOT NULL,PRIMARY KEY(id,version)); CREATE TABLE IF NOT EXISTS reference_results(packet_id TEXT NOT NULL,revision INTEGER NOT NULL,document_id TEXT NOT NULL,json TEXT NOT NULL,PRIMARY KEY(packet_id,revision,document_id));";
        q.ExecuteNonQuery();
        ReferencePolicies.Initialize(c);
        using var tx = c.BeginTransaction();
        using var reset = c.CreateCommand();
        reset.Transaction = tx;
        reset.CommandText = "DELETE FROM reference_connector_bindings";
        reset.ExecuteNonQuery();
        foreach (var connector in connectors.All().Where(item => item.Kind == "httpLookup"))
        {
            // Validate the endpoint without sending anything. Persist only its public binding hash.
            var pair = connectors.Request(connector.Id, "httpLookup", HttpMethod.Post);
            pair.Client.Dispose();
            pair.Request.Dispose();
            using var insert = c.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO reference_connector_bindings VALUES($id,$hash)";
            insert.Parameters.AddWithValue("$id", connector.Id);
            insert.Parameters.AddWithValue("$hash", connectors.BindingHash(connector.Id));
            insert.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public ReferenceDataset[] Datasets()
    {
        using var c = store.Open();
        using var q = c.CreateCommand();
        q.CommandText = "SELECT json FROM reference_datasets ORDER BY id,version DESC";
        using var r = q.ExecuteReader();
        var result = new List<ReferenceDataset>();
        while (r.Read())
            result.Add(
                JsonSerializer.Deserialize<ReferenceDataset>(r.GetString(0), Contract.Json)!
            );
        return result.ToArray();
    }

    public ReferenceDataset Create(ReferenceDatasetRequest request, string? actor = null)
    {
        if (
            !System.Text.RegularExpressions.Regex.IsMatch(request.Id ?? "", "^[a-zA-Z0-9_-]{1,80}$")
            || string.IsNullOrWhiteSpace(request.Name)
            || request.Name.Length > 200
            || request.Entries is not { Length: > 0 and <= 10000 }
            || request.Entries.Any(e =>
                e is null
                || string.IsNullOrWhiteSpace(e.Reference)
                || e.Reference.Length > 500
                || string.IsNullOrWhiteSpace(e.RecordId)
                || e.RecordId.Length > 200
                || e.Label is null
                || e.Label.Length > 500
            )
        )
            throw new InvalidDataException(
                "Dataset requires an ID, name and 1–10000 bounded records."
            );
        using var c = store.Open();
        using var tx = c.BeginTransaction();
        using var q = c.CreateCommand();
        q.Transaction = tx;
        q.CommandText = "SELECT COALESCE(MAX(version),0)+1 FROM reference_datasets WHERE id=$id";
        q.Parameters.AddWithValue("$id", request.Id!);
        var version = Convert.ToInt32(q.ExecuteScalar());
        var entries = request.Entries.Select(e => e with { }).ToArray();
        var dataset = new ReferenceDataset(
            request.Id!,
            version,
            request.Name,
            request.Synthetic,
            ReferencePolicies.Hash(
                new
                {
                    request.Id,
                    version,
                    request.Name,
                    request.Synthetic,
                    entries,
                }
            ),
            DateTimeOffset.UtcNow,
            entries,
            actor
        );
        q.CommandText = "INSERT INTO reference_datasets VALUES($id,$version,$json)";
        q.Parameters.AddWithValue("$version", version);
        q.Parameters.AddWithValue("$json", JsonSerializer.Serialize(dataset, Contract.Json));
        q.ExecuteNonQuery();
        tx.Commit();
        return dataset;
    }

    public ReferenceResult[] Results(string packetId) => Results(packetId, null);

    private ReferenceResult[] Results(string packetId, int? revision)
    {
        using var c = store.Open();
        using var q = c.CreateCommand();
        q.CommandText =
            "SELECT json FROM reference_results WHERE packet_id=$id"
            + (revision is null ? "" : " AND revision=$revision")
            + " ORDER BY revision DESC,document_id";
        q.Parameters.AddWithValue("$id", packetId);
        if (revision is not null)
            q.Parameters.AddWithValue("$revision", revision.Value);
        using var r = q.ExecuteReader();
        var rows = new List<ReferenceResult>();
        while (r.Read())
            rows.Add(JsonSerializer.Deserialize<ReferenceResult>(r.GetString(0), Contract.Json)!);
        return rows.ToArray();
    }

    public async Task ProcessAsync(Packet packet, CancellationToken ct)
    {
        if (packet.EffectiveWorkflow.Capabilities?.Reference is null)
            return;
        await LookupAsync(new(packet.Id, packet.Revision), ct, packet);
    }

    internal static string[] EligibleCandidateReferences(
        Packet packet,
        Document document,
        ReferencePolicy policy
    )
    {
        var shipmentRequired = packet.EffectiveWorkflow.RequiredIdentifierKinds.Contains(
            "shipment"
        );
        return packet
            .IdentifierCandidates.Where(candidate =>
                candidate.PageIds.Any(document.PageIds.Contains)
                && (!shipmentRequired || candidate.Kind == "shipment")
                && (
                    policy.IdentifierKinds is null
                    || policy.IdentifierKinds.Contains(candidate.Kind)
                )
                && !string.IsNullOrWhiteSpace(candidate.Value)
                && candidate.Value.Length <= 500
            )
            .Select(candidate => candidate.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .ToArray();
    }

    private static bool IsSoleCandidate(string[] candidates, string reference) =>
        candidates is [var value]
        && string.Equals(value, reference, StringComparison.OrdinalIgnoreCase);

    internal static bool IsEligibleReference(Packet packet, Document document, ReferenceResult row)
    {
        if (!packet.EffectiveWorkflow.RequiredIdentifierKinds.Contains("shipment"))
            return true;
        if (row.ReviewedReference)
            return row.CandidateReferences is [];
        // An older lookup of an already-filled field recorded no candidates, even when
        // processing had inferred the field. Reconstruct that inference from document evidence.
        return packet.EffectiveWorkflow.Capabilities?.Reference is { } policy
            && IsSoleCandidate(EligibleCandidateReferences(packet, document, policy), row.Reference)
            && (
                row.CandidateReferences is null or []
                || IsSoleCandidate(row.CandidateReferences, row.Reference)
            );
    }

    internal static ReferenceResult WithReviewedReferenceEvidence(
        SqliteConnection c,
        SqliteTransaction tx,
        Packet packet,
        Document document,
        ReferenceResult row
    )
    {
        if (
            row.ReviewedReference
            || row.CandidateReferences is { Length: > 0 }
            || !packet.EffectiveWorkflow.RequiredIdentifierKinds.Contains("shipment")
            || string.IsNullOrWhiteSpace(document.BusinessReference)
            || row.Reference != document.BusinessReference
            || !WasReferenceReviewed(c, tx, packet, document)
        )
            return row;
        return row with { ReviewedReference = true, CandidateReferences = [] };
    }

    private static bool WasReferenceReviewed(
        SqliteConnection c,
        SqliteTransaction? tx,
        Packet packet,
        Document document
    )
    {
        if (packet.Revision <= 1)
            return false;
        // Reviews snapshot the previous document values before saving the next revision.
        // An unchanged draft/approval is not evidence that a reviewer entered the value.
        using var q = c.CreateCommand();
        q.Transaction = tx;
        q.CommandText = """
            SELECT revision,json FROM revisions
            WHERE packet_id=$packet AND revision<$revision ORDER BY revision DESC
            """;
        q.Parameters.AddWithValue("$packet", packet.Id);
        q.Parameters.AddWithValue("$revision", packet.Revision);
        using var reader = q.ExecuteReader();
        return HasEarlierEdit(
            reader,
            packet.Id,
            ReferencePolicies.Hash(packet.EffectiveWorkflow),
            document.Id,
            document.BusinessReference
        );
    }

    // Unlike Packet/Document's API constructors, this projection never invents IDs, an
    // empty document list or revision 1 for a missing property in old evidence.
    private sealed record ArchivedDocument(
        string Id,
        string Type,
        string BusinessReference,
        List<string> PageIds
    );

    private sealed record ArchivedPacket(
        string Id,
        int Revision,
        string Status,
        WorkflowSnapshot Workflow,
        List<IdentifierCandidate> IdentifierCandidates,
        List<ArchivedDocument> Documents
    );

    private static readonly JsonSerializerOptions EvidenceJson = new(Contract.Json)
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
    };

    private static T? DecodeEvidence<T>(string json)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, EvidenceJson);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ArchivedPacket? ReadSnapshot(
        SqliteDataReader reader,
        string packetId,
        string workflowDigest
    )
    {
        if (reader.IsDBNull(1))
            return null;
        var snapshot = DecodeEvidence<ArchivedPacket>(reader.GetString(1));
        if (
            snapshot is null
            || snapshot.Id != packetId
            || snapshot.Revision != reader.GetInt32(0)
            || snapshot.Revision < 1
            || snapshot.Status is not ("review" or "approved")
            || snapshot.Workflow?.Capabilities?.Reference is not { } policy
            || snapshot.Workflow.RequiredIdentifierKinds is null
            || snapshot.Workflow.RequiredIdentifierKinds.Any(string.IsNullOrWhiteSpace)
            || ReferencePolicies.Validate(policy) is not null
            || snapshot.Documents is not { Count: > 0 }
            || snapshot.Documents.Any(d =>
                d is null
                || string.IsNullOrWhiteSpace(d.Id)
                || string.IsNullOrWhiteSpace(d.Type)
                || d.BusinessReference is null
                || d.PageIds is not { Count: > 0 }
                || d.PageIds.Any(string.IsNullOrWhiteSpace)
            )
            || snapshot.Documents.Select(d => d.Id).Distinct().Count() != snapshot.Documents.Count
            || snapshot.IdentifierCandidates is null
            || snapshot.IdentifierCandidates.Any(i =>
                i is null
                || string.IsNullOrWhiteSpace(i.Kind)
                || i.Value is null
                || i.PageIds is null
                || i.PageIds.Any(string.IsNullOrWhiteSpace)
            )
        )
            return null;
        try
        {
            // Web JSON can read values (such as a quoted nonfinite double) that
            // the producer cannot write. Such a snapshot cannot prove a carry.
            return ReferencePolicies.Hash(snapshot.Workflow) == workflowDigest ? snapshot : null;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return null;
        }
    }

    private static bool HasEarlierEdit(
        SqliteDataReader reader,
        string packetId,
        string workflowDigest,
        string documentId,
        string reference
    )
    {
        while (reader.Read())
        {
            var snapshot = ReadSnapshot(reader, packetId, workflowDigest);
            if (
                snapshot is not null
                && snapshot.Documents.Find(d => d.Id == documentId)?.BusinessReference != reference
            )
                return true;
        }
        return false;
    }

    public async Task<ReferenceResult[]> LookupAsync(
        ReferenceLookupRequest request,
        CancellationToken ct,
        Packet? processingPacket = null,
        string? actor = null
    )
    {
        var packet = processingPacket
            ?? store.Get(request.PacketId)
            ?? throw new KeyNotFoundException("Packet not found.");
        if (packet.Revision != request.Revision)
            throw new InvalidOperationException("Revision changed.");
        var policy = packet.EffectiveWorkflow.Capabilities?.Reference;
        if (policy is null || ReferencePolicies.Validate(policy) is not null)
            throw new InvalidDataException("Packet has no valid pinned reference policy.");
        var rows = new List<ReferenceResult>();
        var inferredReferences = new Dictionary<string, string>();
        var unreviewedInputs = new HashSet<string>();
        foreach (
            var doc in packet.Documents.Where(d =>
                request.DocumentId is null || d.Id == request.DocumentId
            )
        )
        {
            var reference = doc.BusinessReference;
            string[] candidateReferences = [];
            var reviewedReference = false;
            var unsupportedReference = false;
            if (string.IsNullOrWhiteSpace(reference))
            {
                candidateReferences = EligibleCandidateReferences(packet, doc, policy);
                if (candidateReferences.Length == 1)
                    reference = candidateReferences[0];
            }
            else if (packet.EffectiveWorkflow.RequiredIdentifierKinds.Contains("shipment"))
            {
                using var history = store.Open();
                reviewedReference = WasReferenceReviewed(history, null, packet, doc);
                if (!reviewedReference)
                {
                    unreviewedInputs.Add(doc.Id);
                    candidateReferences = EligibleCandidateReferences(packet, doc, policy);
                    unsupportedReference = !IsSoleCandidate(candidateReferences, reference);
                }
            }
            ReferenceEntry[] matches = [];
            string provenance = "unavailable",
                hash = policy.DatasetHash ?? "",
                status = "unavailable";
            bool synthetic = false;
            try
            {
                if (unsupportedReference)
                    status = "unavailable";
                else if (candidateReferences.Length > 1)
                {
                    provenance = "identifier-candidates";
                    status = "ambiguous";
                }
                else if (policy.Mode == "http" && string.IsNullOrWhiteSpace(reference))
                    status = "notFound";
                else
                {
                    if (policy.Mode == "local")
                    {
                        var data = Datasets()
                            .SingleOrDefault(d =>
                                d.Id == policy.DatasetId
                                && d.Version == policy.DatasetVersion
                                && d.Hash == policy.DatasetHash
                            );
                        if (data is null || ReferencePolicies.DatasetHash(data) != data.Hash)
                            throw new InvalidDataException();
                        matches = data
                            .Entries.Where(e =>
                                string.Equals(
                                    e.Reference,
                                    reference,
                                    StringComparison.OrdinalIgnoreCase
                                )
                            )
                            .ToArray();
                        provenance = $"local:{data.Id}:{data.Version}";
                        hash = data.Hash;
                        synthetic = data.Synthetic;
                    }
                    else
                    {
                        if (
                            policy.ConnectorBindingHash is null
                            || policy.ConnectorBindingHash
                                != connectors.BindingHash(policy.ConnectorId!)
                        )
                            throw new InvalidDataException(
                                "Pinned HTTP reference destination changed."
                            );
                        matches = await connectors.LookupAsync(policy.ConnectorId!, reference, ct);
                        provenance =
                            "http:"
                            + policy.ConnectorId
                            + ":"
                            + connectors.BindingHash(policy.ConnectorId!);
                        hash = ReferencePolicies.Hash(matches);
                    }
                    status = matches.Length switch
                    {
                        0 => "notFound",
                        1 => "candidate",
                        _ => "ambiguous",
                    };
                    if (
                        matches.Length == 1
                        && processingPacket is not null
                        && packet.Status is "queued" or "processing"
                        && string.IsNullOrWhiteSpace(doc.BusinessReference)
                    )
                    {
                        doc.BusinessReference = reference;
                        inferredReferences.Add(doc.Id, reference);
                    }
                    if (
                        matches.Length == 1
                        && policy.AutoVerify
                        && !synthetic
                        && doc.BusinessReference == reference
                    )
                        status = "verified";
                }
            }
            catch (Exception ex)
                when (ex
                        is HttpRequestException
                            or InvalidDataException
                            or TaskCanceledException
                            or JsonException
                ) { }
            var lookup = new ReferenceResult(
                packet.Id,
                packet.Revision,
                doc.Id,
                reference,
                status,
                matches,
                provenance,
                hash,
                synthetic,
                "",
                DateTimeOffset.UtcNow,
                packet.EffectiveWorkflow.Hash,
                status == "verified" ? "reference-policy:auto" : null,
                candidateReferences,
                ReferencePolicies.Hash(new { doc.Type, doc.PageIds }),
                reviewedReference
            );
            rows.Add(lookup with { ResultHash = LookupResultHash(lookup, candidateReferences) });
        }
        using var c = store.Open();
        using var tx = c.BeginTransaction();
        var current = Store.Read(c, tx, packet.Id);
        if (
            current is null
            || current.Revision != request.Revision
            || current.EffectiveWorkflow.Hash != packet.EffectiveWorkflow.Hash
            || current.Status == "cancelled"
        )
            throw new InvalidOperationException("Revision changed during lookup.");
        if (
            actor is not null
            && operations?.ValidateReview(c, tx, current, actor) is string claimError
        )
            throw new InvalidOperationException(claimError);
        if (inferredReferences.Count > 0)
        {
            if (current.Status is not ("queued" or "processing"))
                throw new InvalidOperationException("Packet is no longer processing.");
            foreach (var pair in inferredReferences)
            {
                var assembled = packet.Documents.Single(doc => doc.Id == pair.Key);
                var persisted = current.Documents.SingleOrDefault(doc => doc.Id == pair.Key);
                if (
                    persisted is null
                    || persisted.Type != assembled.Type
                    || !persisted.PageIds.SequenceEqual(assembled.PageIds)
                    || !string.IsNullOrWhiteSpace(persisted.BusinessReference)
                        && persisted.BusinessReference != pair.Value
                )
                    throw new InvalidOperationException("Document assembly changed during lookup.");
                persisted.BusinessReference = pair.Value;
            }
            Store.Write(c, tx, current);
        }
        var verified = CurrentResults(
                c,
                tx,
                current,
                connectors,
                request.DocumentId,
                unreviewedInputs
            )
            .Where(row => row.Status == "verified")
            .ToDictionary(row => row.DocumentId);
        foreach (var row in rows)
        {
            if (verified.TryGetValue(row.DocumentId, out var previous))
            {
                var document = current.Documents.Single(d => d.Id == row.DocumentId);
                if (
                    IsCurrentLookup(current, document, row, policy)
                    && SameVerifiedLookup(c, tx, current, previous, row)
                )
                    continue;
            }
            using var q = c.CreateCommand();
            q.Transaction = tx;
            q.CommandText = """
                INSERT INTO reference_results VALUES($id,$revision,$document,$json)
                ON CONFLICT(packet_id,revision,document_id) DO UPDATE SET json=excluded.json
                """;
            q.Parameters.AddWithValue("$id", row.PacketId);
            q.Parameters.AddWithValue("$revision", row.Revision);
            q.Parameters.AddWithValue("$document", row.DocumentId);
            q.Parameters.AddWithValue("$json", JsonSerializer.Serialize(row, Contract.Json));
            q.ExecuteNonQuery();
        }
        tx.Commit();
        return Results(packet.Id, packet.Revision);
    }

    // Keep this JSON shape and field order compatible with persisted lookup hashes.
    private static string LookupResultHash(ReferenceResult lookup, string[] candidateReferences) =>
        ReferencePolicies.Hash(
            new
            {
                lookup.PacketId,
                lookup.Revision,
                lookup.DocumentId,
                lookup.Reference,
                lookup.Provenance,
                hash = lookup.DatasetHash,
                lookup.Matches,
                candidateReferences,
                lookup.DocumentHash,
                lookup.WorkflowHash,
            }
        );

    private static bool SameVerifiedLookup(
        SqliteConnection c,
        SqliteTransaction tx,
        Packet packet,
        ReferenceResult previous,
        ReferenceResult lookup
    )
    {
        var selected = previous.Matches.Single(); // CurrentResults validated the verified row.
        if (
            previous.DatasetHash != lookup.DatasetHash
            || previous.Synthetic != lookup.Synthetic
            || !lookup.Matches.Where(m => m.RecordId == selected.RecordId).SequenceEqual([selected])
        )
            return false;
        if (previous.ResultHash == lookup.ResultHash)
            return true;

        // Verify leaves the full lookup hash intact when it narrows Matches to the selected
        // record. Review carries have a different hash that binds only the selection. Follow
        // each unchanged revision back to a lookup that actually saw the complete match set.
        if (previous.ResultHash == LookupResultHash(lookup, previous.CandidateReferences ?? []))
            return true;
        if (previous.Revision <= 1 || previous.ResultHash != CarriedResultHash(previous))
            return false;
        var workflowDigest = ReferencePolicies.Hash(packet.EffectiveWorkflow);
        using var q = c.CreateCommand();
        q.Transaction = tx;
        q.CommandText = """
            SELECT s.revision,s.json,r.json FROM revisions s
            LEFT JOIN reference_results r ON r.packet_id=s.packet_id AND r.revision=s.revision AND r.document_id=$document
            WHERE s.packet_id=$id AND s.revision<$revision ORDER BY s.revision DESC
            """;
        q.Parameters.AddWithValue("$id", packet.Id);
        q.Parameters.AddWithValue("$revision", previous.Revision);
        q.Parameters.AddWithValue("$document", previous.DocumentId);
        using var reader = q.ExecuteReader();
        var expectedRevision = previous.Revision - 1;
        var needsEarlierEdit = false;
        while (reader.Read())
        {
            var snapshot = ReadSnapshot(reader, packet.Id, workflowDigest);
            if (
                snapshot is null
                || snapshot.Revision != expectedRevision
                || reader.IsDBNull(2)
                || snapshot.Documents.Find(d => d.Id == lookup.DocumentId) is not { } document
                || DecodeEvidence<ReferenceResult>(reader.GetString(2))
                    is not { Status: "verified" } parent
            )
                return false;
            // A legacy manual value may have no bit. All links through the anchor have
            // the same document value, so a single earlier edit must precede the anchor.
            if (
                previous.ReviewedReference
                && !parent.ReviewedReference
                && parent.CandidateReferences is null or []
            )
            {
                parent = parent with { ReviewedReference = true, CandidateReferences = [] };
                needsEarlierEdit = true;
            }
            var historical = new Packet
            {
                Id = snapshot.Id,
                Revision = snapshot.Revision,
                Workflow = snapshot.Workflow,
                IdentifierCandidates = snapshot.IdentifierCandidates,
            };
            var historicalDocument = new Document
            {
                Id = document.Id,
                Type = document.Type,
                BusinessReference = document.BusinessReference,
                PageIds = document.PageIds,
            };
            if (
                !IsCurrentLookup(
                    historical,
                    historicalDocument,
                    parent,
                    snapshot.Workflow.Capabilities!.Reference!
                )
                || parent.Reference != previous.Reference
                || parent.DocumentHash != previous.DocumentHash
                || parent.WorkflowHash != previous.WorkflowHash
                || parent.Provenance != previous.Provenance
                || parent.DatasetHash != previous.DatasetHash
                || parent.Synthetic != previous.Synthetic
                || parent.VerifiedBy != previous.VerifiedBy
                || parent.ReviewedReference != previous.ReviewedReference
                || !(parent.CandidateReferences ?? []).SequenceEqual(
                    previous.CandidateReferences ?? []
                )
                || !parent.Matches.SequenceEqual(previous.Matches)
            )
                return false;
            var atSourceRevision = lookup with { Revision = expectedRevision };
            if (
                parent.ResultHash
                == LookupResultHash(atSourceRevision, parent.CandidateReferences ?? [])
            )
                return !needsEarlierEdit
                    || HasEarlierEdit(
                        reader,
                        packet.Id,
                        workflowDigest,
                        document.Id,
                        lookup.Reference
                    );
            if (parent.ResultHash != CarriedResultHash(parent))
                return false;
            expectedRevision--;
        }
        return false;
    }

    private static string CarriedResultHash(ReferenceResult row) =>
        ReferencePolicies.Hash(
            new
            {
                row.PacketId,
                row.Revision,
                row.DocumentId,
                businessReference = row.Reference,
                row.Provenance,
                row.DatasetHash,
                row.Matches,
                row.WorkflowHash,
            }
        );

    public ReferenceResult Verify(ReferenceVerifyRequest request, string? actor = null)
    {
        using var c = store.Open();
        using var tx = c.BeginTransaction();
        var packet = Store.Read(c, tx, request.PacketId)
            ?? throw new KeyNotFoundException("Packet not found.");
        if (packet.Revision != request.Revision)
            throw new InvalidOperationException("Revision changed.");
        if (
            actor is not null
            && operations?.ValidateReview(c, tx, packet, actor) is string claimError
        )
            throw new InvalidOperationException(claimError);
        using var q = c.CreateCommand();
        q.Transaction = tx;
        q.CommandText =
            "SELECT json FROM reference_results WHERE packet_id=$id AND revision=$revision AND document_id=$document";
        q.Parameters.AddWithValue("$id", packet.Id);
        q.Parameters.AddWithValue("$revision", request.Revision);
        q.Parameters.AddWithValue("$document", request.DocumentId);
        if (q.ExecuteScalar() is not string json)
            throw new InvalidOperationException("Lookup first.");
        var row = JsonSerializer.Deserialize<ReferenceResult>(json, Contract.Json)!;
        var doc = packet.Documents.SingleOrDefault(d => d.Id == request.DocumentId);
        var policy = packet.EffectiveWorkflow.Capabilities?.Reference;
        if (doc is not null)
            row = WithReviewedReferenceEvidence(c, tx, packet, doc, row);
        if (policy is not null && !ReferencePolicies.IsCurrentBinding(c, tx, policy, connectors))
            throw new InvalidOperationException(
                "Lookup destination configuration changed. Run lookup again."
            );
        if (
            doc is null
            || string.IsNullOrWhiteSpace(doc.BusinessReference)
            || policy is null
            || ReferencePolicies.Validate(policy) is not null
            || !IsCurrentLookup(packet, doc, row, policy)
            || row.ResultHash != request.ResultHash
            || row.Matches.Count(m => m.RecordId == request.RecordId) != 1
            || row.Status == "unavailable"
        )
            throw new InvalidOperationException("Lookup is stale or selected record is invalid.");
        row = row with
        {
            Status = "verified",
            Matches = row.Matches.Where(m => m.RecordId == request.RecordId).ToArray(),
            VerifiedBy = actor,
        };
        q.CommandText =
            "UPDATE reference_results SET json=$json WHERE packet_id=$id AND revision=$revision AND document_id=$document";
        q.Parameters.AddWithValue("$json", JsonSerializer.Serialize(row, Contract.Json));
        q.ExecuteNonQuery();
        tx.Commit();
        return row;
    }

    public bool IsVerified(Packet packet, bool allowSynthetic = true)
    {
        using var c = store.Open();
        using var tx = c.BeginTransaction(deferred: true);
        return IsVerified(c, tx, packet, allowSynthetic, connectors);
    }

    public bool IsPolicyCurrent(Packet packet)
    {
        using var c = store.Open();
        using var tx = c.BeginTransaction(deferred: true);
        return ReferencePolicies.IsCurrentBinding(
            c,
            tx,
            packet.EffectiveWorkflow.Capabilities?.Reference,
            connectors
        );
    }

    public static bool IsVerified(
        SqliteConnection c,
        SqliteTransaction tx,
        Packet packet,
        bool allowSynthetic = false,
        ConnectorCatalog? config = null
    ) => AllVerified(packet, CurrentResults(c, tx, packet, config), allowSynthetic);

    public ReferenceReview Review(string packetId, int revision)
    {
        using var c = store.Open();
        using var tx = c.BeginTransaction(deferred: true);
        var packet = Store.Read(c, tx, packetId)
            ?? throw new KeyNotFoundException("Packet not found.");
        if (packet.Revision != revision)
            throw new InvalidOperationException("Revision changed.");

        var results = CurrentResults(c, tx, packet, connectors);
        var verified = AllVerified(packet, results, allowSynthetic: true);
        var blocker =
            packet.Clarification is { Resolution: null } ? "clarification"
            : packet.Status == "approved"
                ? PlatformReleaseGate.Blocker(c, tx, packet, connectors, verified)?.Kind
            : "approval";
        using var q = c.CreateCommand();
        q.Transaction = tx;
        q.CommandText =
            "SELECT DISTINCT document_id FROM reference_results WHERE packet_id=$id AND revision<=$revision AND CASE WHEN json_valid(json) THEN json_extract(json,'$.status') END='verified' ORDER BY document_id";
        q.Parameters.AddWithValue("$id", packetId);
        q.Parameters.AddWithValue("$revision", revision);
        using var reader = q.ExecuteReader();
        var documents = packet.Documents.Select(d => d.Id).ToHashSet();
        var previouslyVerified = new List<string>();
        while (reader.Read())
            if (documents.Contains(reader.GetString(0)))
                previouslyVerified.Add(reader.GetString(0));
        return new(
            packetId,
            revision,
            blocker is null,
            verified,
            blocker,
            previouslyVerified.ToArray(),
            results
        );
    }

    // CurrentResults yields at most one row per current document, using the database key,
    // not the serialized document ID, to identify its owner.
    private static bool AllVerified(
        Packet packet,
        ReferenceResult[] results,
        bool allowSynthetic
    ) =>
        results.Length > 0
        && results.Length == packet.Documents.Count
        && results.All(r => r.Status == "verified" && (allowSynthetic || !r.Synthetic));

    private static ReferenceResult[] CurrentResults(
        SqliteConnection c,
        SqliteTransaction tx,
        Packet packet,
        ConnectorCatalog? config,
        string? documentId = null,
        IReadOnlySet<string>? unreviewedInputs = null
    )
    {
        var policy = packet.EffectiveWorkflow.Capabilities?.Reference;
        if (policy is null || packet.Documents.Count == 0)
            return [];
        var currentBinding =
            ReferencePolicies.Validate(policy) is null
            && ReferencePolicies.IsCurrentBinding(c, tx, policy, config);
        var documents = packet.Documents.ToDictionary(d => d.Id);
        using var q = c.CreateCommand();
        q.Transaction = tx;
        q.CommandText =
            "SELECT document_id,json FROM reference_results WHERE packet_id=$id AND revision=$revision"
            + (documentId is null ? "" : " AND document_id=$document")
            + " ORDER BY document_id";
        q.Parameters.AddWithValue("$id", packet.Id);
        q.Parameters.AddWithValue("$revision", packet.Revision);
        if (documentId is not null)
            q.Parameters.AddWithValue("$document", documentId);
        var stored = new List<(Document Document, ReferenceResult Row)>();
        using (var reader = q.ExecuteReader())
        {
            while (reader.Read())
                if (
                    documents.TryGetValue(reader.GetString(0), out var document)
                    && JsonSerializer.Deserialize<ReferenceResult>(
                        reader.GetString(1),
                        Contract.Json
                    )
                        is { } row
                )
                    stored.Add((document, row));
        }
        return stored
            .Select(item =>
            {
                if (currentBinding)
                {
                    // Lookup already checked these inputs for this revision. A negative
                    // answer grants no manual override; the local candidate must still qualify.
                    var row =
                        unreviewedInputs?.Contains(item.Document.Id) == true
                            ? item.Row
                            : WithReviewedReferenceEvidence(c, tx, packet, item.Document, item.Row);
                    if (IsCurrentLookup(packet, item.Document, row, policy))
                        return row;
                }
                return new ReferenceResult(
                    packet.Id,
                    packet.Revision,
                    item.Document.Id,
                    item.Document.BusinessReference,
                    "stale",
                    [],
                    "",
                    "",
                    false,
                    "",
                    item.Row.At,
                    CandidateReferences: []
                );
            })
            .ToArray();
    }

    private static bool IsCurrentLookup(
        Packet packet,
        Document document,
        ReferenceResult row,
        ReferencePolicy policy
    )
    {
        if (
            row.PacketId != packet.Id
            || row.Revision != packet.Revision
            || row.DocumentId != document.Id
            || row.DocumentHash != ReferencePolicies.Hash(new { document.Type, document.PageIds })
            || string.IsNullOrWhiteSpace(row.WorkflowHash)
            || row.WorkflowHash != packet.EffectiveWorkflow.Hash
            || string.IsNullOrWhiteSpace(row.ResultHash)
            || row.Matches is null
        )
            return false;

        var blankDocument = string.IsNullOrWhiteSpace(document.BusinessReference);
        var choices = row.CandidateReferences ?? [];
        // A lookup may suggest a single extracted value for an empty field without saving it.
        // Such a suggestion can be shown, but never counts as a verified document.
        if (
            row.Reference != document.BusinessReference
            && !(
                blankDocument && row.Status != "verified" && IsSoleCandidate(choices, row.Reference)
            )
        )
            return false;
        var blank = string.IsNullOrWhiteSpace(row.Reference);
        if (!blank && !IsEligibleReference(packet, document, row))
            return false;
        if (choices.Length > 0 || blankDocument)
        {
            var eligible = EligibleCandidateReferences(packet, document, policy);
            if (!choices.SequenceEqual(eligible, StringComparer.Ordinal))
                return false;
        }
        if (row.Provenance == "identifier-candidates")
            return blank
                && row.Status == "ambiguous"
                && choices.Length > 1
                && row.Matches.Length == 0;
        if (row.Provenance == "unavailable")
            return row.Matches.Length == 0
                && (
                    row.Status == "unavailable"
                    || (blank && policy.Mode == "http" && row.Status == "notFound")
                );

        var provenance =
            policy.Mode == "http"
                ? $"http:{policy.ConnectorId}:{policy.ConnectorBindingHash}"
                : $"local:{policy.DatasetId}:{policy.DatasetVersion}";
        if (
            row.Provenance != provenance
            || (policy.Mode == "local" && row.DatasetHash != policy.DatasetHash)
        )
            return false;
        if (row.Status == "notFound")
            return row.Matches.Length == 0;
        if (
            blank
            || row.Matches.Any(m =>
                m is null
                || string.IsNullOrWhiteSpace(m.RecordId)
                || !string.Equals(m.Reference, row.Reference, StringComparison.OrdinalIgnoreCase)
            )
        )
            return false;
        return row.Status switch
        {
            "verified" or "candidate" => row.Matches.Length == 1,
            "ambiguous" => row.Matches.Length > 1,
            _ => false,
        };
    }

    public static void OnReview(
        SqliteConnection c,
        SqliteTransaction tx,
        Packet before,
        Packet after,
        string actor
    )
    {
        if (
            before.EffectiveWorkflow.Hash != after.EffectiveWorkflow.Hash
            || before.Id != after.Id
            || before.Revision == after.Revision
            || before.EffectiveWorkflow.Capabilities?.Reference is not { } policy
        )
            return;
        ReferencePolicies.Initialize(c, tx);
        using var read = c.CreateCommand();
        read.Transaction = tx;
        read.CommandText =
            "SELECT json FROM reference_results WHERE packet_id=$id AND revision=$revision";
        read.Parameters.AddWithValue("$id", before.Id);
        read.Parameters.AddWithValue("$revision", before.Revision);
        using var reader = read.ExecuteReader();
        var rows = new List<ReferenceResult>();
        while (reader.Read())
            rows.Add(
                JsonSerializer.Deserialize<ReferenceResult>(reader.GetString(0), Contract.Json)!
            );
        reader.Close();
        foreach (
            var stored in rows.Where(row =>
                row.Status == "verified" && row.WorkflowHash == before.EffectiveWorkflow.Hash
            )
        )
        {
            var original = before.Documents.SingleOrDefault(doc => doc.Id == stored.DocumentId);
            var updated = after.Documents.SingleOrDefault(doc => doc.Id == stored.DocumentId);
            if (original is null || updated is null)
                continue;
            var row = WithReviewedReferenceEvidence(c, tx, before, original, stored);
            if (
                string.IsNullOrWhiteSpace(updated.BusinessReference)
                || !IsCurrentLookup(before, original, row, policy)
                || original.Type != updated.Type
                || original.BusinessReference != updated.BusinessReference
                || row.Reference != updated.BusinessReference
                || !original.PageIds.SequenceEqual(updated.PageIds)
            )
                continue;
            var carried = row with { Revision = after.Revision, At = DateTimeOffset.UtcNow };
            using var write = c.CreateCommand();
            write.Transaction = tx;
            write.CommandText =
                "INSERT OR IGNORE INTO reference_results VALUES($id,$revision,$document,$json)";
            write.Parameters.AddWithValue("$id", after.Id);
            write.Parameters.AddWithValue("$revision", after.Revision);
            write.Parameters.AddWithValue("$document", updated.Id);
            write.Parameters.AddWithValue(
                "$json",
                JsonSerializer.Serialize(
                    carried with
                    {
                        ResultHash = CarriedResultHash(carried),
                    },
                    Contract.Json
                )
            );
            write.ExecuteNonQuery();
        }
    }

    public void RestoreDerivedReferences(Packet packet)
    {
        if (packet.Status is not ("queued" or "processing"))
            return;
        var policy = packet.EffectiveWorkflow.Capabilities?.Reference;
        if (policy is null || !IsPolicyCurrent(packet))
            return;
        var rows = Results(packet.Id)
            .Where(row =>
                row.Revision == packet.Revision
                && row.WorkflowHash == packet.EffectiveWorkflow.Hash
                && row.Status is "candidate" or "verified"
                && !string.IsNullOrWhiteSpace(row.Reference)
                && row.Matches.Length == 1
                && (policy.Mode != "local" || row.DatasetHash == policy.DatasetHash)
            )
            .ToArray();
        foreach (
            var document in packet.Documents.Where(doc =>
                string.IsNullOrWhiteSpace(doc.BusinessReference)
            )
        )
        {
            var hash = ReferencePolicies.Hash(new { document.Type, document.PageIds });
            var row = rows.SingleOrDefault(row =>
                row.DocumentId == document.Id && row.DocumentHash == hash
            );
            if (
                row is not null
                && IsEligibleReference(packet, document, row)
                && string.Equals(
                    row.Reference,
                    row.Matches[0].Reference,
                    StringComparison.OrdinalIgnoreCase
                )
            )
                document.BusinessReference = row.Reference;
        }
    }
}
