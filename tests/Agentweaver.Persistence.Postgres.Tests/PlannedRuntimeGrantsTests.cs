using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Agentweaver.Persistence.Postgres;
using Xunit;

namespace Agentweaver.Persistence.Postgres.Tests;

// Pure tests of plan validation; no database is needed.
public sealed class PlannedRuntimeGrantsTests
{
    private const string ReviewedPlanSha256 = "ac1f6f403db47277c136eb8826b775e87f914ef99adbbce39934df6f3af68194";
    private static readonly int[] CoreVersions = [.. Enumerable.Range(1, 16), .. Enumerable.Range(18, 16), 35, 36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 46, 47, 48, 49, 50, 51, 52, 53, 54];
    private static readonly int[] EventsVersions = [.. Enumerable.Range(1, 13)];
    private static readonly int[] EnvironmentVersions = [.. Enumerable.Range(1, 22)];

    [Fact]
    public void EmbeddedPlanIsTheReviewedPlan()
    {
        var bytes = PlannedRuntimeGrants.ReadEmbeddedPlan();
        Assert.Equal(ReviewedPlanSha256, CanonicalSha256(bytes));
    }

    [Fact]
    public void SelectsOrchestratorAndEventsGrantsFromTheReviewedPlan()
    {
        var core = PlannedRuntimeGrants.Load(
            "orchestrator", "orchestrator", "agentweaver-id-orchestrator", ReviewedPlanSha256, CoreVersions);
        Assert.Equal(CoreVersions, core.Versions);
        Assert.DoesNotContain(17, core.Versions);
        Assert.Contains(32, core.Versions);
        Assert.Contains(33, core.Versions);
        Assert.Contains(36, core.Versions);
        Assert.Contains(37, core.Versions);
        Assert.Contains(38, core.Versions);
        Assert.Contains(39, core.Versions);
        Assert.Contains(40, core.Versions);
        Assert.Contains(41, core.Versions);
        Assert.Contains(42, core.Versions);
        Assert.Contains(43, core.Versions);
        Assert.Contains(44, core.Versions);
        Assert.Contains(45, core.Versions);
        Assert.Contains(46, core.Versions);
        Assert.Contains(47, core.Versions);
        Assert.Contains(48, core.Versions);
        Assert.Contains(49, core.Versions);
        Assert.Contains(53, core.Versions);
        Assert.DoesNotContain(34, core.Versions);
        Assert.Contains(35, core.Versions);
        Assert.NotEmpty(core.Tables);
        var workflowGenerationJobs = Assert.Single(core.Tables, table => table.Table == "workflow_generation_jobs");
        Assert.Equal(["SELECT", "INSERT", "UPDATE"], workflowGenerationJobs.Privileges);
        Assert.Null(workflowGenerationJobs.LockColumn);
        var runStartIntents = Assert.Single(core.Tables, table => table.Table == "runtime_run_start_intents");
        Assert.Equal(["SELECT", "INSERT", "UPDATE"], runStartIntents.Privileges);
        Assert.Null(runStartIntents.LockColumn);
        var replacements = Assert.Single(core.Tables, table => table.Table == "runtime_replacement_operations");
        Assert.Equal(["SELECT", "INSERT", "UPDATE"], replacements.Privileges);
        var pullRequestRecords = Assert.Single(core.Tables, table => table.Table == "source_control_pull_requests");
        Assert.Equal(["SELECT", "INSERT", "UPDATE"], pullRequestRecords.Privileges);
        var pullRequestOperations = Assert.Single(core.Tables, table => table.Table == "source_control_pull_request_operations");
        Assert.Equal(["SELECT", "INSERT", "UPDATE"], pullRequestOperations.Privileges);
        foreach (var tableName in new[]
        {
            "maf_child_spawn_authorization_receipts",
            "maf_child_spawn_authorization_consumptions",
            "maf_runtime_evidence_receipts"
        })
        {
            var evidence = Assert.Single(core.Tables, table => table.Table == tableName);
            Assert.Equal(["SELECT", "INSERT"], evidence.Privileges);
        }
        var observationCursors = Assert.Single(
            core.Tables, table => table.Table == "runtime_observation_v2_cursors");
        Assert.Equal(["SELECT", "INSERT", "DELETE"], observationCursors.Privileges);
        var nativeApprovals = Assert.Single(
            core.Tables, table => table.Table == "runtime_native_approval_suspensions");
        Assert.Equal(["SELECT", "INSERT", "UPDATE"], nativeApprovals.Privileges);
        foreach (var (tableName, lockColumn) in new[]
        {
            ("p1_run_request_provenance", "provenance_id"),
            ("p1_invocation_bindings", "core_invocation_id")
        })
        {
            var evidence = Assert.Single(core.Tables, table => table.Table == tableName);
            Assert.Equal(["SELECT", "INSERT"], evidence.Privileges);
            Assert.Equal(lockColumn, evidence.LockColumn);
        }

        var events = PlannedRuntimeGrants.Load(
            "events-and-sessions", "events_sessions", "agentweaver-id-events-and-sessions", ReviewedPlanSha256, EventsVersions);
        Assert.Equal(EventsVersions, events.Versions);
        Assert.NotEmpty(events.Tables);
        var inventory = Assert.Single(events.Tables, table => table.Table == "session_object_inventory");
        Assert.Equal(["SELECT", "INSERT", "UPDATE"], inventory.Privileges);

        var environment = PlannedRuntimeGrants.Load(
            "environment", "environment", "agentweaver-id-environment", ReviewedPlanSha256, EnvironmentVersions);
        Assert.Equal(EnvironmentVersions, environment.Versions);
        Assert.Contains(environment.Tables, table => table.Table == "remote_mcp_connections");
        Assert.Contains(environment.Tables, table => table.Table == "remote_mcp_connection_configurations");
        var creationLinks = Assert.Single(environment.Tables, table => table.Table == "p1_creation_links");
        Assert.Equal(["SELECT", "INSERT", "UPDATE"], creationLinks.Privileges);
        var reservations = Assert.Single(
            environment.Tables, table => table.Table == "platform_policy_apply_reservations");
        Assert.Equal(["SELECT", "INSERT"], reservations.Privileges);
        foreach (var tableName in new[]
                 { "platform_policy_proof_holds", "platform_policy_proof_receipts" })
            Assert.Equal(["SELECT", "INSERT"],
                Assert.Single(environment.Tables, table => table.Table == tableName).Privileges);
        var coordination = Assert.Single(environment.Tables, table => table.Table == "platform_policy_coordination");
        Assert.Equal(["SELECT"], coordination.Privileges);
        Assert.NotNull(coordination.UpdateColumns);
        Assert.Equal(["epoch_high_water_mark", "coordination_generation", "updated_at"], coordination.UpdateColumns!);
        foreach (var tableName in new[]
                 { "platform_policy_freezes", "platform_policy_target_generations", "platform_policy_abort_handoffs" })
            Assert.Equal(["SELECT", "INSERT", "UPDATE"],
                Assert.Single(environment.Tables, table => table.Table == tableName).Privileges);
        Assert.Equal(["SELECT", "INSERT", "UPDATE", "DELETE"],
            Assert.Single(environment.Tables, table => table.Table == "platform_policy_active_claims").Privileges);
        Assert.Equal(["SELECT", "INSERT", "UPDATE"],
            Assert.Single(environment.Tables,
                table => table.Table == "sandbox_egress_ingestion_cursors").Privileges);
        foreach (var tableName in new[]
        {
            "sandbox_owner_mappings",
            "sandbox_egress_flows_attributed",
            "sandbox_egress_flows_unattributed"
        })
        {
            var auditTable = Assert.Single(environment.Tables, table => table.Table == tableName);
            Assert.Equal(["SELECT", "INSERT"], auditTable.Privileges);
        }
        var reservationGuard = Assert.Single(
            environment.Functions,
            function => function.Signature == "reject_platform_policy_apply_reservation_mutation()");
        Assert.False(reservationGuard.Execute);

        var policyWorker = PlannedRuntimeGrants.Load(
            "platform-policy-worker", "environment", "agentweaver-id-environment-platform-policy-worker", ReviewedPlanSha256, EnvironmentVersions);
        Assert.Equal(EnvironmentVersions, policyWorker.Versions);
        var workerCoord = Assert.Single(policyWorker.Tables, table => table.Table == "platform_policy_coordination");
        Assert.Equal(["SELECT"], workerCoord.Privileges);
        Assert.Equal(["epoch_high_water_mark", "coordination_generation", "updated_at"], workerCoord.UpdateColumns!);
        Assert.DoesNotContain(policyWorker.Tables, table => table.Table == "owners");

        var policyWriter = PlannedRuntimeGrants.Load(
            "platform-policy-writer", "environment", "agentweaver-id-environment-platform-policy-writer", ReviewedPlanSha256, EnvironmentVersions);
        Assert.Equal(EnvironmentVersions, policyWriter.Versions);
        Assert.All(policyWriter.Tables, table => Assert.Equal(["SELECT"], table.Privileges));
        Assert.DoesNotContain(policyWriter.Tables, table => table.Table == "owners");
    }

    [Fact]
    public void CanonicalPlanHashIgnoresWhitespaceAndRejectsContentChanges()
    {
        var bytes = PlannedRuntimeGrants.ReadEmbeddedPlan();
        var formatted = bytes.Concat(Encoding.UTF8.GetBytes(" \n")).ToArray();
        var plan = PlannedRuntimeGrants.Select(
            formatted, "orchestrator", "orchestrator", "agentweaver-id-orchestrator", ReviewedPlanSha256, CoreVersions);
        Assert.Equal("orchestrator", plan.Service);

        var changed = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes)
            .Replace("agentweaver-id-orchestrator", "agentweaver-id-attacker", StringComparison.Ordinal));
        var error = Assert.Throws<InvalidOperationException>(() => PlannedRuntimeGrants.Select(
            changed, "orchestrator", "orchestrator", "agentweaver-id-orchestrator", ReviewedPlanSha256, CoreVersions));
        Assert.Contains("hash", error.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-hash")]
    [InlineData("BBDE64D991D1D71B415C83B8A55CDF57F2382F7A7B4A95DD5BA73117549CEE3E")]
    public void RejectsMissingOrMalformedExpectedHash(string expected)
    {
        Assert.Throws<InvalidOperationException>(() => PlannedRuntimeGrants.Load(
            "orchestrator", "orchestrator", "agentweaver-id-orchestrator", expected, CoreVersions));
    }

    [Fact]
    public void RejectsAnUnplannedRuntimeRoleOrSchema()
    {
        Assert.Throws<InvalidOperationException>(() => PlannedRuntimeGrants.Load(
            "orchestrator", "orchestrator", "agentweaver-id-events-and-sessions", ReviewedPlanSha256, CoreVersions));
        Assert.Throws<InvalidOperationException>(() => PlannedRuntimeGrants.Load(
            "orchestrator", "public", "agentweaver-id-orchestrator", ReviewedPlanSha256, CoreVersions));
        Assert.Throws<InvalidOperationException>(() => PlannedRuntimeGrants.Load(
            "identity-broker", "identity", "agentweaver-id-identity-broker", ReviewedPlanSha256, CoreVersions));
    }

    [Fact]
    public void RejectsACatalogThatAddsOrDropsAMigration()
    {
        // The plan gate rejects a compiled migration catalog that omits reviewed version 032.
        int[] without032 = [.. CoreVersions.Where(version => version != 32)];
        var error = Assert.Throws<InvalidOperationException>(() => PlannedRuntimeGrants.Load(
            "orchestrator", "orchestrator", "agentweaver-id-orchestrator", ReviewedPlanSha256, without032));
        Assert.Contains("catalog", error.Message);

        Assert.Throws<InvalidOperationException>(() => PlannedRuntimeGrants.Load(
            "events-and-sessions", "events_sessions", "agentweaver-id-events-and-sessions", ReviewedPlanSha256, [.. Enumerable.Range(1, 9)]));
        Assert.Throws<InvalidOperationException>(() => PlannedRuntimeGrants.Load(
            "environment", "environment", "agentweaver-id-environment", ReviewedPlanSha256, [.. Enumerable.Range(1, 10)]));
    }

    [Fact]
    public void RejectsColumnScopedUpdatesForAMigrationJobService()
    {
        // Add a column-scoped UPDATE grant and re-hash so the plan gate is the rejection cause.
        var plan = System.Text.Json.Nodes.JsonNode.Parse(PlannedRuntimeGrants.ReadEmbeddedPlan())!;
        var orchestrator = plan["services"]!.AsArray()
            .Single(service => service!["service"]!.GetValue<string>() == "orchestrator")!;
        orchestrator["tables"]![0]!["updateColumns"] = new System.Text.Json.Nodes.JsonArray("state");
        var changed = Encoding.UTF8.GetBytes(plan.ToJsonString());
        var error = Assert.Throws<InvalidOperationException>(() => PlannedRuntimeGrants.Select(
            changed, "orchestrator", "orchestrator", "agentweaver-id-orchestrator", CanonicalSha256(changed), CoreVersions));
        Assert.Contains("column-scoped", error.Message);
    }

    [Fact]
    public void MarkerNamesServicePlanAndLedger()
    {
        var plan = PlannedRuntimeGrants.Load(
            "events-and-sessions", "events_sessions", "agentweaver-id-events-and-sessions", ReviewedPlanSha256, EventsVersions);
        var marker = PlannedRuntimeGrants.FormatMarker(plan, EventsVersions);
        Assert.StartsWith(PlannedRuntimeGrants.Marker, marker);
        Assert.Contains("events-and-sessions", marker);
        Assert.Contains(ReviewedPlanSha256, marker);
    }

    [Fact]
    public void QuotesIdentifiers() =>
        Assert.Equal("\"a\"\"b\"", PlannedRuntimeGrants.Quote("a\"b"));

    private static string CanonicalSha256(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        var canonical = JsonSerializer.SerializeToUtf8Bytes(document.RootElement, new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        return Convert.ToHexString(SHA256.HashData(canonical)).ToLowerInvariant();
    }
}
