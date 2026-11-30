using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using paprika;
using Xunit;

namespace paprika.Tests;

public sealed class ReferencePlatformTests : IDisposable
{
    private readonly ConnectorTestFixture fixture = new();

    public void Dispose() => fixture.Dispose();

    private void ReplaceResult(ReferenceResult row)
    {
        using var c = new SqliteConnection(fixture.Store.ConnectionString);
        c.Open();
        using var q = c.CreateCommand();
        q.CommandText =
            "UPDATE reference_results SET json=$row WHERE packet_id=$packet AND revision=$revision AND document_id=$document";
        q.Parameters.AddWithValue("$packet", row.PacketId);
        q.Parameters.AddWithValue("$revision", row.Revision);
        q.Parameters.AddWithValue("$document", row.DocumentId);
        q.Parameters.AddWithValue(
            "$row",
            System.Text.Json.JsonSerializer.Serialize(row, Contract.Json)
        );
        Assert.Equal(1, q.ExecuteNonQuery());
    }

    [Fact]
    public async Task ImmutableVersionsPinHashAndStaleVerificationIsRejected()
    {
        var service = fixture.References;
        var first = service.Create(
            new(
                "orders",
                "Synthetic orders",
                true,
                [new("ORDER-1", "record-1", "Synthetic record")]
            ),
            "reviewer"
        );
        var second = service.Create(
            new("orders", "Synthetic orders", true, [new("ORDER-2", "record-2", "Another record")])
        );
        Assert.Equal(1, first.Version);
        Assert.Equal(2, second.Version);
        Assert.NotEqual(first.Hash, second.Hash);
        var packet = fixture.Ready(new("local", first.Id, first.Version, first.Hash));
        packet.Documents[0].BusinessReference = "ORDER-1";
        fixture.Store.Save(packet);
        var result = (await service.LookupAsync(new(packet.Id, packet.Revision), default))[0];
        Assert.Equal("candidate", result.Status);
        Assert.True(result.Synthetic);
        Assert.Equal(first.Hash, result.DatasetHash);
        var verified = service.Verify(
            new(packet.Id, packet.Revision, result.DocumentId, result.ResultHash, "record-1"),
            "reviewer"
        );
        Assert.Equal("verified", verified.Status);
        Assert.Equal("reviewer", verified.VerifiedBy);
        packet.Revision++;
        fixture.Store.Save(packet);
        Assert.False(service.IsVerified(packet));
        Assert.Throws<InvalidOperationException>(() =>
            service.Verify(
                new(packet.Id, result.Revision, result.DocumentId, result.ResultHash, "record-1")
            )
        );
        using var c = new SqliteConnection(fixture.Store.ConnectionString);
        c.Open();
        using var tx = c.BeginTransaction();
        Assert.Null(
            ReferencePolicies.Validate(c, tx, new("local", first.Id, first.Version, first.Hash))
        );
        Assert.NotNull(
            ReferencePolicies.Validate(c, tx, new("local", first.Id, first.Version, second.Hash))
        );
    }

    [Fact]
    public async Task ReviewCarriesOnlyUnchangedVerification()
    {
        var data = fixture.References.Create(
            new("orders", "Orders", false, [new("ORDER-1", "one", "Order one")])
        );
        var packet = fixture.Ready(new("local", data.Id, data.Version, data.Hash));
        packet.Documents[0].BusinessReference = "ORDER-1";
        fixture.Store.Save(packet);
        var result = (
            await fixture.References.LookupAsync(new(packet.Id, packet.Revision), default)
        )[0];
        fixture.References.Verify(
            new(packet.Id, packet.Revision, result.DocumentId, result.ResultHash, "one")
        );
        var after = System.Text.Json.JsonSerializer.Deserialize<Packet>(
            System.Text.Json.JsonSerializer.Serialize(packet, Contract.Json),
            Contract.Json
        )!;
        after.Revision++;
        after.Status = "approved";
        using (var c = new SqliteConnection(fixture.Store.ConnectionString))
        {
            c.Open();
            using var tx = c.BeginTransaction();
            ReferenceService.OnReview(c, tx, packet, after, "approver");
            tx.Commit();
        }
        Assert.True(fixture.References.IsVerified(after));
        var edited = System.Text.Json.JsonSerializer.Deserialize<Packet>(
            System.Text.Json.JsonSerializer.Serialize(after, Contract.Json),
            Contract.Json
        )!;
        edited.Revision++;
        edited.Documents[0].Type = "invoice";
        using (var c = new SqliteConnection(fixture.Store.ConnectionString))
        {
            c.Open();
            using var tx = c.BeginTransaction();
            ReferenceService.OnReview(c, tx, after, edited, "reviewer");
            tx.Commit();
        }
        Assert.False(fixture.References.IsVerified(edited));
    }

    [Fact]
    public async Task ExtractedCandidateMatchesButSyntheticNeverAutomaticallyVerifies()
    {
        var data = fixture.References.Create(
            new("sample", "Synthetic", true, [new("ORDER-1", "one", "Synthetic")])
        );
        var packet = fixture.Ready(
            new("local", data.Id, data.Version, data.Hash, AutoVerify: true)
        );
        packet.IdentifierCandidates =
        [
            new("order", "ORDER-1", packet.Documents[0].PageIds, "synthetic text"),
        ];
        packet.Status = "processing";
        fixture.Store.Save(packet);
        await fixture.References.ProcessAsync(packet, default);
        Assert.Equal("ORDER-1", packet.Documents[0].BusinessReference);
        var result = Assert.Single(fixture.References.Results(packet.Id));
        Assert.Equal("candidate", result.Status);
        Assert.True(result.Synthetic);
        Assert.False(fixture.References.IsVerified(packet));
    }

    private Packet ShipmentPacket(string[]? policyKinds = null, bool duplicateRecords = false)
    {
        var entries = new List<ReferenceEntry>
        {
            new("000017", "order", "Order number"),
            new("000018", "shipment", "Shipment number"),
        };
        if (duplicateRecords)
            entries.Add(new("000017", "second-record", "Second match"));
        var data = fixture.References.Create(new("refs", "References", false, entries.ToArray()));
        var packet = fixture.Ready(
            new(
                "local",
                data.Id,
                data.Version,
                data.Hash,
                RequireVerified: true,
                AutoVerify: true,
                IdentifierKinds: policyKinds
            )
        );
        packet.Workflow = packet.Workflow! with
        {
            IdentifierKinds = ["order", "shipment"],
            RequiredIdentifierKinds = ["shipment"],
        };
        packet.Status = "processing";
        packet.IdentifierCandidates =
        [
            new("order", "000017", packet.Documents[0].PageIds, ""),
            new("shipment", "000017", ["other-page"], ""),
        ];
        fixture.Store.Save(packet);
        return packet;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShipmentInferenceAndChoicesUseOnlyEligibleDocumentLocalIds(bool explicitKinds)
    {
        var packet = ShipmentPacket(explicitKinds ? ["order", "shipment"] : null);
        var service = fixture.References;
        var doc = packet.Documents[0];
        await service.ProcessAsync(packet, default);
        var missing = Assert.Single(service.Results(packet.Id));
        Assert.Equal("notFound", missing.Status);
        Assert.Empty(missing.CandidateReferences!);
        Assert.Equal("", doc.BusinessReference);
        Assert.False(service.IsVerified(packet));

        packet.IdentifierCandidates.Add(new("shipment", "000018", doc.PageIds, ""));
        packet.IdentifierCandidates.Add(new("shipment", "000019", doc.PageIds, ""));
        fixture.Store.Save(packet);
        await service.ProcessAsync(packet, default);
        var ambiguous = Assert.Single(service.Results(packet.Id));
        Assert.Equal("ambiguous", ambiguous.Status);
        Assert.Equal(new[] { "000018", "000019" }, ambiguous.CandidateReferences);
        Assert.Equal("", doc.BusinessReference);

        packet.IdentifierCandidates.RemoveAt(packet.IdentifierCandidates.Count - 1);
        fixture.Store.Save(packet);
        await service.ProcessAsync(packet, default);
        Assert.Equal("000018", doc.BusinessReference);
        Assert.True(service.IsVerified(packet));
        PlatformReleaseGate.Ensure(fixture.Store, packet);
    }

    [Theory]
    [InlineData("current")]
    [InlineData("legacy empty list")]
    [InlineData("legacy absent list")]
    public async Task ExplicitPolicyRestrictsInferenceButProvenManualIdsKeepTheirSelectedRecord(
        string origin
    )
    {
        var packet = ShipmentPacket(["order"], duplicateRecords: true);
        packet.IdentifierCandidates.Add(new("shipment", "000018", packet.Documents[0].PageIds, ""));
        fixture.Store.Save(packet);
        await fixture.References.ProcessAsync(packet, default);
        Assert.Empty(Assert.Single(fixture.References.Results(packet.Id)).CandidateReferences!);
        Assert.Equal("", packet.Documents[0].BusinessReference);

        packet.Status = "review";
        fixture.Store.Save(packet);
        packet.Documents[0].BusinessReference = "000017";
        var saved = fixture.Store.Review(packet.Id, new(packet.Revision, packet.Documents, false));
        Assert.Equal(200, saved.Code);
        packet = saved.Packet!;
        var result = Assert.Single(
            await fixture.References.LookupAsync(new(packet.Id, packet.Revision), default)
        );
        Assert.Equal("ambiguous", result.Status);
        Assert.Empty(result.CandidateReferences!);
        Assert.True(result.ReviewedReference);

        void RestoreLegacyShape(ReferenceResult row)
        {
            if (origin != "current")
                ReplaceResult(
                    row with
                    {
                        ReviewedReference = false,
                        CandidateReferences = origin == "legacy absent list" ? null : [],
                    }
                );
        }

        RestoreLegacyShape(result);
        Assert.Equal(
            "ambiguous",
            Assert.Single(fixture.References.Review(packet.Id, packet.Revision).Results).Status
        );
        var verified = fixture.References.Verify(
            new(packet.Id, packet.Revision, result.DocumentId, result.ResultHash, "second-record"),
            "reviewer"
        );
        Assert.Equal("000017", verified.Reference);
        Assert.Equal("second-record", Assert.Single(verified.Matches).RecordId);
        RestoreLegacyShape(verified);
        Assert.True(fixture.References.IsVerified(packet));
        var repeated = Assert.Single(
            await fixture.References.LookupAsync(new(packet.Id, packet.Revision), default)
        );
        Assert.Equal("verified", repeated.Status);
        Assert.Equal("second-record", Assert.Single(repeated.Matches).RecordId);
        var approved = fixture.Store.Review(
            packet.Id,
            new(packet.Revision, packet.Documents, true)
        );
        Assert.Equal(200, approved.Code);
        PlatformReleaseGate.Ensure(fixture.Store, approved.Packet!);
        var carried = fixture
            .References.Results(packet.Id)
            .Single(r => r.Revision == approved.Packet!.Revision);
        Assert.True(carried.ReviewedReference);
        Assert.Equal("second-record", Assert.Single(carried.Matches).RecordId);
    }

    [Theory]
    [InlineData("single match")]
    [InlineData("multiple matches")]
    [InlineData("changed alternative")]
    [InlineData("incorrect stored selection")]
    public async Task RecheckOfVerifiedLegacyShipmentRequiresTheSameLookupAndSelection(
        string scenario
    )
    {
        var selected = new ReferenceEntry("000018", "selected", "Selected shipment");
        var alternative = new ReferenceEntry("000018", "alternative", "Another match");
        ReferenceEntry[] original =
            scenario == "single match" ? [selected] : [alternative, selected];
        var calls = 0;
        await using var server = new ConnectorHttpDouble(async context =>
        {
            ReferenceEntry[] matches = Interlocked.Increment(ref calls) switch
            {
                1 => [selected], // Initial processing can infer the shipment.
                3 when scenario == "changed alternative" =>
                [
                    alternative with
                    {
                        Label = "Changed",
                    },
                    selected,
                ],
                _ => original,
            };
            await System.Text.Json.JsonSerializer.SerializeAsync(
                context.Response.OutputStream,
                matches,
                Contract.Json
            );
        });
        fixture.SetConnector("lookup", "httpLookup", endpoint: server.Url);
        var service = new ReferenceService(fixture.Store, fixture.Catalog);
        var packet = fixture.Ready(
            new(
                "http",
                ConnectorId: "lookup",
                ConnectorBindingHash: fixture.Catalog.BindingHash("lookup"),
                RequireVerified: true
            )
        );
        packet.Workflow = packet.Workflow! with
        {
            IdentifierKinds = ["order", "shipment"],
            RequiredIdentifierKinds = ["shipment"],
        };
        var doc = packet.Documents[0];
        packet.IdentifierCandidates = [new("shipment", selected.Reference, doc.PageIds, "")];
        packet.Status = "processing";
        fixture.Store.Save(packet);
        await service.ProcessAsync(packet, default);
        Assert.Equal(selected.Reference, doc.BusinessReference);
        packet.Status = "review";
        fixture.Store.Save(packet);
        var approved = fixture.Store.Review(
            packet.Id,
            new(packet.Revision, packet.Documents, true)
        );
        Assert.Equal(200, approved.Code);
        packet = approved.Packet!;
        var request = new ReferenceLookupRequest(packet.Id, packet.Revision, doc.Id);
        var lookup = Assert.Single(await service.LookupAsync(request, default));

        // Reproduce the old producer's lookup on an already filled field, before Verify
        // replaced the full match array with the one the reviewer selected.
        var oldHash = ReferencePolicies.Hash(
            new
            {
                packetId = packet.Id,
                packet.Revision,
                documentId = doc.Id,
                reference = doc.BusinessReference,
                provenance = lookup.Provenance,
                hash = lookup.DatasetHash,
                matches = original,
                candidateReferences = Array.Empty<string>(),
                documentHash = ReferencePolicies.Hash(new { doc.Type, doc.PageIds }),
                workflowHash = packet.EffectiveWorkflow.Hash,
            }
        );
        Assert.NotEqual(lookup.ResultHash, oldHash);
        ReplaceResult(lookup with { ResultHash = oldHash, CandidateReferences = [] });
        var verified = service.Verify(
            new(packet.Id, packet.Revision, doc.Id, oldHash, selected.RecordId),
            "reviewer"
        );
        if (scenario == "incorrect stored selection")
            ReplaceResult(verified with { Matches = [selected with { Label = "Different" }] });

        var checkedAgain = Assert.Single(await service.LookupAsync(request, default));
        Assert.Equal(3, calls);
        if (scenario is "single match" or "multiple matches")
        {
            Assert.Equal("verified", checkedAgain.Status);
            Assert.Equal("reviewer", checkedAgain.VerifiedBy);
            Assert.Equal(selected, Assert.Single(checkedAgain.Matches));
            PlatformReleaseGate.Ensure(fixture.Store, packet);
        }
        else
        {
            Assert.Equal("ambiguous", checkedAgain.Status);
            Assert.Null(checkedAgain.VerifiedBy);
            Assert.Throws<WorkflowException>(() =>
                PlatformReleaseGate.Ensure(fixture.Store, packet)
            );
        }
    }

    [Theory]
    [InlineData("inferred")]
    [InlineData("repeated lookup")]
    [InlineData("missing provenance")]
    public async Task OldUnusableInferenceCannotBeVerifiedReleasedOrLaunderedByLookup(string origin)
    {
        var packet = ShipmentPacket();
        var doc = packet.Documents[0];
        var service = fixture.References;
        packet.IdentifierCandidates.Add(new("shipment", "000017", doc.PageIds, ""));
        fixture.Store.Save(packet);
        await service.ProcessAsync(packet, default);
        var row = Assert.Single(service.Results(packet.Id));
        Assert.Equal("verified", row.Status);

        // Reproduce the older row with a populated field but no document-local shipment evidence.
        packet.IdentifierCandidates.RemoveAt(packet.IdentifierCandidates.Count - 1);
        if (origin == "missing provenance")
            packet.IdentifierCandidates.Clear();
        packet.Status = "review";
        fixture.Store.Save(packet);
        ReplaceResult(
            row with
            {
                CandidateReferences = origin switch
                {
                    "inferred" => ["000017"],
                    "repeated lookup" => [],
                    _ => null,
                },
            }
        );
        Assert.False(service.IsVerified(packet));
        Assert.Throws<WorkflowException>(() => PlatformReleaseGate.Ensure(fixture.Store, packet));
        Assert.Throws<InvalidOperationException>(() =>
            service.Verify(new(packet.Id, packet.Revision, doc.Id, row.ResultHash, "order"))
        );
        var restoring = fixture.Store.Get(packet.Id)!;
        restoring.Status = "processing";
        restoring.Documents[0].BusinessReference = "";
        service.RestoreDerivedReferences(restoring);
        Assert.Equal("", restoring.Documents[0].BusinessReference);

        var approved = fixture.Store.Review(
            packet.Id,
            new(packet.Revision, packet.Documents, true)
        );
        Assert.Equal(200, approved.Code);
        packet = approved.Packet!;
        Assert.DoesNotContain(service.Results(packet.Id), r => r.Revision == packet.Revision);
        var repeated = Assert.Single(
            await service.LookupAsync(new(packet.Id, packet.Revision), default)
        );
        Assert.Equal("unavailable", repeated.Status);
        Assert.False(repeated.ReviewedReference);
        Assert.False(service.IsVerified(packet));
    }

    [Theory]
    [InlineData("missing", "notFound")]
    [InlineData("DUP", "ambiguous")]
    public async Task MissingAndDuplicateReferencesAreNotVerified(string reference, string status)
    {
        var data = fixture.References.Create(
            new("data", "Data", false, [new("DUP", "one", "One"), new("DUP", "two", "Two")])
        );
        var packet = fixture.Ready(new("local", data.Id, data.Version, data.Hash));
        packet.Documents[0].BusinessReference = reference;
        fixture.Store.Save(packet);
        Assert.Equal(
            status,
            Assert
                .Single(
                    await fixture.References.LookupAsync(new(packet.Id, packet.Revision), default)
                )
                .Status
        );
        Assert.False(fixture.References.IsVerified(packet));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task EmptyReferenceCannotBeLookedUpVerifiedOrReleased(string blank)
    {
        var calls = 0;
        await using var server = new ConnectorHttpDouble(async context =>
        {
            Interlocked.Increment(ref calls);
            using var query = await System.Text.Json.JsonDocument.ParseAsync(
                context.Request.InputStream
            );
            var reference = query.RootElement.GetProperty("reference").GetString()!;
            await System.Text.Json.JsonSerializer.SerializeAsync(
                context.Response.OutputStream,
                new[] { new ReferenceEntry(reference, "default", "Example record") },
                Contract.Json
            );
        });
        fixture.SetConnector("lookup", "httpLookup", endpoint: server.Url);
        var references = new ReferenceService(fixture.Store, fixture.Catalog);
        var packet = fixture.Ready(
            new(
                "http",
                ConnectorId: "lookup",
                ConnectorBindingHash: fixture.Catalog.BindingHash("lookup"),
                AutoVerify: true,
                RequireVerified: true
            )
        );
        packet.Documents[0].BusinessReference = blank;
        packet.IdentifierCandidates = [new("shipment", " ", packet.Documents[0].PageIds, "")];
        fixture.Store.Save(packet);
        var result = Assert.Single(
            await references.LookupAsync(new(packet.Id, packet.Revision), default)
        );
        Assert.Equal(0, calls);
        Assert.Equal("notFound", result.Status);

        // An older connector could return a default record for an empty query.
        var old = result with
        {
            Status = "verified",
            Provenance = $"http:lookup:{fixture.Catalog.BindingHash("lookup")}",
            Matches = [new(blank, "default", "Default record")],
        };
        ReplaceResult(old);
        Assert.False(references.IsVerified(packet));
        Assert.Equal(
            409,
            Assert
                .Throws<WorkflowException>(() => PlatformReleaseGate.Ensure(fixture.Store, packet))
                .Code
        );
        Assert.Throws<InvalidOperationException>(() =>
            references.Verify(
                new(packet.Id, packet.Revision, result.DocumentId, result.ResultHash, "default")
            )
        );

        packet.Status = "processing";
        packet.IdentifierCandidates = [new("shipment", "00017", packet.Documents[0].PageIds, "")];
        fixture.Store.Save(packet);
        await references.ProcessAsync(packet, default);
        Assert.Equal(1, calls);
        Assert.Equal("00017", packet.Documents[0].BusinessReference);
        Assert.True(references.IsVerified(packet));
        PlatformReleaseGate.Ensure(fixture.Store, packet);
    }

    [Fact]
    public async Task HttpLookupUsesConfiguredEndpointAndRejectsRedirectAndOversize()
    {
        var call = 0;
        await using var server = new ConnectorHttpDouble(async context =>
        {
            Interlocked.Increment(ref call);
            if (call == 1)
            {
                context.Response.ContentType = "application/json";
                await context.Response.OutputStream.WriteAsync(
                    "[{\"reference\":\"ORDER-1\",\"recordId\":\"remote-one\",\"label\":\"Remote record\"}]"u8.ToArray()
                );
            }
            else if (call == 2)
            {
                context.Response.StatusCode = 302;
                context.Response.RedirectLocation = "http://127.0.0.1:1/never";
            }
            else
            {
                context.Response.ContentLength64 = 300000;
                await context.Response.OutputStream.WriteAsync(new byte[300000]);
            }
        });
        fixture.SetConnector("lookup", "httpLookup", endpoint: server.Url);
        var packet = fixture.Ready(
            new(
                "http",
                ConnectorId: "lookup",
                ConnectorBindingHash: fixture.Catalog.BindingHash("lookup")
            )
        );
        packet.Documents[0].BusinessReference = "ORDER-1";
        fixture.Store.Save(packet);
        Assert.Equal(
            "candidate",
            Assert
                .Single(
                    await fixture.References.LookupAsync(new(packet.Id, packet.Revision), default)
                )
                .Status
        );
        Assert.Equal(
            "unavailable",
            Assert
                .Single(
                    await fixture.References.LookupAsync(new(packet.Id, packet.Revision), default)
                )
                .Status
        );
        Assert.Equal(
            "unavailable",
            Assert
                .Single(
                    await fixture.References.LookupAsync(new(packet.Id, packet.Revision), default)
                )
                .Status
        );
        Assert.Equal(3, call);
    }
}
