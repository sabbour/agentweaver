using Agentweaver.Abstractions;
using Agentweaver.Environment;
using Azure.Monitor.Query.Logs;
using Azure.Monitor.Query.Logs.Models;

namespace Agentweaver.Environment.Tests;

public sealed class EnvironmentActivationEgressEvidenceTests
{
    private const string ClusterId =
        "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/rg/providers/Microsoft.ContainerService/managedClusters/aks";
    private const string WorkspaceId = "22222222-2222-2222-2222-222222222222";
    private static readonly DateTimeOffset WindowStart = DateTimeOffset.Parse("2026-12-01T10:00:00Z");
    private static readonly DateTimeOffset WindowEnd = DateTimeOffset.Parse("2026-12-01T10:05:00Z");

    [Fact]
    public async Task QueriesAndMatchesExactAllowedFlowWithConsistentCiliumRevision()
    {
        var unrelatedDnsRow = Row(
            time: WindowStart.AddSeconds(5),
            destinationIp: "10.0.0.10",
            destinationPort: 53,
            protocol: "UDP",
            verdict: "FORWARDED",
            dropReason: null,
            policies: """{"egress_allowed_by":[{"name":"agenthost-platform-egress","namespace":"agentweaver","kind":"CiliumNetworkPolicy","revision":41}]}""");
        var matchingRow1 = Row(
            time: WindowStart.AddSeconds(10),
            destinationIp: "203.0.113.10",
            destinationPort: 443,
            protocol: "TCP",
            verdict: "FORWARDED",
            dropReason: null,
            policies: """{"egress_allowed_by":[{"name":"aw-egress-run","namespace":"agentweaver","kind":"CiliumNetworkPolicy","revision":42}]}""");
        var matchingRow2 = Row(
            time: WindowStart.AddSeconds(25),
            destinationIp: "203.0.113.10",
            destinationPort: 443,
            protocol: "TCP",
            verdict: "FORWARDED",
            dropReason: null,
            policies: """{"egress_allowed_by":[{"name":"aw-egress-run","namespace":"agentweaver","kind":"CiliumNetworkPolicy","revision":42}]}""");

        var query = new CapturingQuery([unrelatedDnsRow, matchingRow1, matchingRow2]);
        var reader = new AzureContainerNetworkLogActivationEvidenceReader(query);

        var result = await reader.ReadAndVerifyAsync(CreateRequest(EgressFlowVerdict.Allowed), CancellationToken.None);

        Assert.Equal(42, result.CiliumRevision);
        Assert.Equal(2, result.MatchedFlowCount);
        Assert.Equal(WindowStart.AddSeconds(10), result.FirstSeen);
        Assert.Equal(WindowStart.AddSeconds(25), result.LastSeen);

        Assert.Equal(WorkspaceId, query.WorkspaceId);
        Assert.NotNull(query.Query);
        Assert.Contains($"_ResourceId =~ \"{ClusterId}\"", query.Query, StringComparison.Ordinal);
        Assert.Contains("SourceNamespace == \"agentweaver\"", query.Query, StringComparison.Ordinal);
        Assert.Contains("SourcePodName == \"probe-pod-1\"", query.Query, StringComparison.Ordinal);
        Assert.Contains("NodeName == \"aks-nodepool1-12345678-vmss000000\"", query.Query, StringComparison.Ordinal);
        Assert.Contains("SourceIdentity == 12345", query.Query, StringComparison.Ordinal);
        Assert.Contains("TrafficDirection == \"EGRESS\"", query.Query, StringComparison.Ordinal);
        Assert.Contains("isnull(Reply) or Reply == false", query.Query, StringComparison.Ordinal);
        Assert.Contains("toint(EventType.type) == 5", query.Query, StringComparison.Ordinal);
        Assert.Contains("Verdict in (\"FORWARDED\", \"DROPPED\")", query.Query, StringComparison.Ordinal);
        Assert.EndsWith("| take 101", query.Query.Trim(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AcceptsProtobufDecimalStringUint64CiliumRevision()
    {
        var row = Row(
            policies: """{"egress_allowed_by":[{"name":"aw-egress-run","namespace":"agentweaver","kind":"CiliumNetworkPolicy","revision":"42"}]}""",
            additional: """{"source":{"labels":["k8s:agentweaver.io/workload=agenthost","k8s:agentweaver.dev/probe-attempt=attempt-abc"]}}""");

        var reader = new AzureContainerNetworkLogActivationEvidenceReader(new CapturingQuery([row]));
        var result = await reader.ReadAndVerifyAsync(CreateRequest(EgressFlowVerdict.Allowed), CancellationToken.None);

        Assert.Equal(42, result.CiliumRevision);
        Assert.Equal(1, result.MatchedFlowCount);
    }

    [Fact]
    public async Task MatchesExplicitDenyWithPolicyDenyAndNullReplyFromCilium1196()
    {
        var row = Row(
            time: WindowStart.AddSeconds(15),
            destinationIp: "198.51.100.20",
            destinationPort: 443,
            protocol: "TCP",
            verdict: "DROPPED",
            dropReason: "POLICY_DENY",
            reply: null,
            policies: """{"egress_denied_by":[{"name":"aw-deny-excluded","kind":"CiliumClusterwideNetworkPolicy","revision":99}]}""",
            additional: """{"source.labels":["k8s:agentweaver.dev/probe-attempt=attempt-abc"]}""");

        var reader = new AzureContainerNetworkLogActivationEvidenceReader(new CapturingQuery([row]));
        var request = CreateRequest(
            EgressFlowVerdict.Denied,
            destinationAddress: "198.51.100.20",
            attemptId: "attempt-abc",
            expectedPolicy: new ExpectedCiliumPolicy("aw-deny-excluded", null, "CiliumClusterwideNetworkPolicy"));

        var result = await reader.ReadAndVerifyAsync(request, CancellationToken.None);

        Assert.Equal(99, result.CiliumRevision);
        Assert.Equal(1, result.MatchedFlowCount);
    }

    [Fact]
    public async Task RejectsWrongClusterResourceId()
    {
        var row = Row(
            resourceId: "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/rg/providers/Microsoft.ContainerService/managedClusters/other-aks");

        var reader = new AzureContainerNetworkLogActivationEvidenceReader(new CapturingQuery([row]));
        var error = await Assert.ThrowsAsync<ActivationEgressEvidenceException>(
            () => reader.ReadAndVerifyAsync(CreateRequest(EgressFlowVerdict.Allowed), CancellationToken.None));

        Assert.Equal("binding_mismatch", error.Code);
    }

    [Theory]
    [InlineData("other-ns", "probe-pod-1", "aks-nodepool1-12345678-vmss000000", 12345, "10.244.0.15", 41000, "attempt-abc", 5, false)]
    [InlineData("agentweaver", "other-pod", "aks-nodepool1-12345678-vmss000000", 12345, "10.244.0.15", 41000, "attempt-abc", 5, false)]
    [InlineData("agentweaver", "probe-pod-1", "aks-other-node", 12345, "10.244.0.15", 41000, "attempt-abc", 5, false)]
    [InlineData("agentweaver", "probe-pod-1", "aks-nodepool1-12345678-vmss000000", 99999, "10.244.0.15", 41000, "attempt-abc", 5, false)]
    [InlineData("agentweaver", "probe-pod-1", "aks-nodepool1-12345678-vmss000000", 12345, "10.244.0.99", 41000, "attempt-abc", 5, false)]
    [InlineData("agentweaver", "probe-pod-1", "aks-nodepool1-12345678-vmss000000", 12345, "10.244.0.15", 41001, "attempt-abc", 5, false)]
    [InlineData("agentweaver", "probe-pod-1", "aks-nodepool1-12345678-vmss000000", 12345, "10.244.0.15", 41000, "attempt-wrong", 5, false)]
    [InlineData("agentweaver", "probe-pod-1", "aks-nodepool1-12345678-vmss000000", 12345, "10.244.0.15", 41000, null, 5, false)]
    [InlineData("agentweaver", "probe-pod-1", "aks-nodepool1-12345678-vmss000000", 12345, "10.244.0.15", 41000, "attempt-abc", 4, false)]
    [InlineData("agentweaver", "probe-pod-1", "aks-nodepool1-12345678-vmss000000", 12345, "10.244.0.15", 41000, "attempt-abc", 5, true)]
    public async Task RejectsMismatchedSourceNodeEventTypeOrReplyFlow(
        string sourceNamespace,
        string sourcePodName,
        string nodeName,
        int sourceIdentity,
        string sourceIp,
        int sourcePort,
        string? observedAttempt,
        int eventType,
        bool isReply)
    {
        var additional = observedAttempt is null
            ? """{"source.labels":["k8s:agentweaver.io/workload=agenthost"]}"""
            : $$"""{"source.labels":["k8s:agentweaver.dev/probe-attempt={{observedAttempt}}"]}""";
        var row = Row(
            sourceNamespace: sourceNamespace,
            sourcePodName: sourcePodName,
            nodeName: nodeName,
            sourceIdentity: sourceIdentity,
            sourceIp: sourceIp,
            sourcePort: sourcePort,
            eventType: $$"""{"type":{{eventType}},"sub_type":0}""",
            additional: additional,
            reply: isReply);

        var reader = new AzureContainerNetworkLogActivationEvidenceReader(new CapturingQuery([row]));
        var request = CreateRequest(
            EgressFlowVerdict.Allowed,
            attemptId: "attempt-abc");

        var error = await Assert.ThrowsAsync<ActivationEgressEvidenceException>(
            () => reader.ReadAndVerifyAsync(request, CancellationToken.None));

        Assert.Equal("binding_mismatch", error.Code);
    }

    [Fact]
    public async Task RejectsWhenExpectedTupleIsMissing()
    {
        var otherTupleRow = Row(destinationIp: "203.0.113.99", destinationPort: 8443, protocol: "TCP");
        var reader = new AzureContainerNetworkLogActivationEvidenceReader(new CapturingQuery([otherTupleRow]));

        var error = await Assert.ThrowsAsync<ActivationEgressEvidenceException>(
            () => reader.ReadAndVerifyAsync(CreateRequest(EgressFlowVerdict.Allowed), CancellationToken.None));

        Assert.Equal("missing_evidence", error.Code);
    }

    [Fact]
    public async Task RejectsStaleRecordOutsideObservationWindow()
    {
        var staleRow = Row(time: WindowStart.AddSeconds(-1));
        var reader = new AzureContainerNetworkLogActivationEvidenceReader(new CapturingQuery([staleRow]));

        var error = await Assert.ThrowsAsync<ActivationEgressEvidenceException>(
            () => reader.ReadAndVerifyAsync(CreateRequest(EgressFlowVerdict.Allowed), CancellationToken.None));

        Assert.Equal("stale_record", error.Code);
    }

    [Fact]
    public async Task RejectsConflictingFlowVerdict()
    {
        var allowedRow = Row(verdict: "FORWARDED");
        var deniedRow = Row(
            time: WindowStart.AddSeconds(20),
            verdict: "DROPPED",
            dropReason: "POLICY_DENY",
            reply: null,
            policies: """{"egress_denied_by":[{"name":"aw-egress-run","namespace":"agentweaver","kind":"CiliumNetworkPolicy","revision":42}]}""");

        var reader = new AzureContainerNetworkLogActivationEvidenceReader(new CapturingQuery([allowedRow, deniedRow]));
        var error = await Assert.ThrowsAsync<ActivationEgressEvidenceException>(
            () => reader.ReadAndVerifyAsync(CreateRequest(EgressFlowVerdict.Allowed), CancellationToken.None));

        Assert.Equal("conflicting_flow", error.Code);
    }

    [Fact]
    public async Task RejectsPolicyIdentityMismatch()
    {
        var row = Row(
            policies: """{"egress_allowed_by":[{"name":"legacy-wide-allow","namespace":"agentweaver","kind":"CiliumNetworkPolicy","revision":42}]}""");
        var reader = new AzureContainerNetworkLogActivationEvidenceReader(new CapturingQuery([row]));

        var error = await Assert.ThrowsAsync<ActivationEgressEvidenceException>(
            () => reader.ReadAndVerifyAsync(CreateRequest(EgressFlowVerdict.Allowed), CancellationToken.None));

        Assert.Equal("policy_mismatch", error.Code);
    }

    [Theory]
    [InlineData("""{"egress_allowed_by":[{"name":"aw-egress-run","namespace":"agentweaver","kind":"CiliumNetworkPolicy"}]}""")]
    [InlineData("""{"egress_allowed_by":[{"name":"aw-egress-run","namespace":"agentweaver","kind":"CiliumNetworkPolicy","revision":0}]}""")]
    public async Task RejectsMissingOrZeroCiliumRevision(string policies)
    {
        var row = Row(policies: policies);
        var reader = new AzureContainerNetworkLogActivationEvidenceReader(new CapturingQuery([row]));

        var error = await Assert.ThrowsAsync<ActivationEgressEvidenceException>(
            () => reader.ReadAndVerifyAsync(CreateRequest(EgressFlowVerdict.Allowed), CancellationToken.None));

        Assert.Equal("invalid_revision", error.Code);
    }

    [Fact]
    public async Task RejectsMixedCiliumRevisionsAcrossProbe()
    {
        var row1 = Row(
            time: WindowStart.AddSeconds(10),
            policies: """{"egress_allowed_by":[{"name":"aw-egress-run","namespace":"agentweaver","kind":"CiliumNetworkPolicy","revision":42}]}""");
        var row2 = Row(
            time: WindowStart.AddSeconds(20),
            policies: """{"egress_allowed_by":[{"name":"aw-egress-run","namespace":"agentweaver","kind":"CiliumNetworkPolicy","revision":43}]}""");
        var reader = new AzureContainerNetworkLogActivationEvidenceReader(new CapturingQuery([row1, row2]));

        var error = await Assert.ThrowsAsync<ActivationEgressEvidenceException>(
            () => reader.ReadAndVerifyAsync(CreateRequest(EgressFlowVerdict.Allowed), CancellationToken.None));

        Assert.Equal("invalid_revision", error.Code);
    }

    [Theory]
    [InlineData("POLICY_DENIED")]
    [InlineData("CT_TRUNCATED_OR_INVALID")]
    [InlineData(null)]
    public async Task RejectsDefaultPolicyDeniedAndGenericDrops(string? dropReason)
    {
        var row = Row(
            verdict: "DROPPED",
            dropReason: dropReason,
            reply: null,
            policies: """{"egress_denied_by":[{"name":"aw-egress-run","namespace":"agentweaver","kind":"CiliumNetworkPolicy","revision":42}]}""");
        var reader = new AzureContainerNetworkLogActivationEvidenceReader(new CapturingQuery([row]));

        var error = await Assert.ThrowsAsync<ActivationEgressEvidenceException>(
            () => reader.ReadAndVerifyAsync(CreateRequest(EgressFlowVerdict.Denied), CancellationToken.None));

        Assert.Equal("generic_drop", error.Code);
    }

    [Fact]
    public async Task RejectsDefaultDenyWithoutExplicitPolicyAttribution()
    {
        var row = Row(
            verdict: "DROPPED",
            dropReason: "POLICY_DENY",
            reply: null,
            policies: """{"egress_denied_by":[]}""");
        var reader = new AzureContainerNetworkLogActivationEvidenceReader(new CapturingQuery([row]));

        var error = await Assert.ThrowsAsync<ActivationEgressEvidenceException>(
            () => reader.ReadAndVerifyAsync(CreateRequest(EgressFlowVerdict.Denied), CancellationToken.None));

        Assert.Equal("missing_policy_attribution", error.Code);
    }

    [Fact]
    public async Task RejectsPartialQueryFailure()
    {
        var failingQuery = new FailingQuery(new InvalidOperationException("The ContainerNetworkLogs query failed: PartialError"));
        var reader = new AzureContainerNetworkLogActivationEvidenceReader(failingQuery);

        var error = await Assert.ThrowsAsync<ActivationEgressEvidenceException>(
            () => reader.ReadAndVerifyAsync(CreateRequest(EgressFlowVerdict.Allowed), CancellationToken.None));

        Assert.Equal("query_failed", error.Code);
    }

    [Fact]
    public async Task RejectsSaturatedResultsAtMaxRowBound()
    {
        var rows = Enumerable.Range(0, AzureContainerNetworkLogActivationEvidenceReader.MaxRows + 1)
            .Select(index => Row(time: WindowStart.AddSeconds(index)))
            .ToArray();
        var reader = new AzureContainerNetworkLogActivationEvidenceReader(new CapturingQuery(rows));

        var error = await Assert.ThrowsAsync<ActivationEgressEvidenceException>(
            () => reader.ReadAndVerifyAsync(CreateRequest(EgressFlowVerdict.Allowed), CancellationToken.None));

        Assert.Equal("saturated_results", error.Code);
    }

    [Fact]
    public async Task RejectsMalformedLayer4WithBothTcpAndUdp()
    {
        var row = Row(layer4: """{"TCP":{"source_port":41000,"destination_port":443},"UDP":{"source_port":41000,"destination_port":443}}""");
        var reader = new AzureContainerNetworkLogActivationEvidenceReader(new CapturingQuery([row]));

        var error = await Assert.ThrowsAsync<ActivationEgressEvidenceException>(
            () => reader.ReadAndVerifyAsync(CreateRequest(EgressFlowVerdict.Allowed), CancellationToken.None));

        Assert.Equal("malformed_row", error.Code);
    }

    [Fact]
    public async Task RejectsMissingReplyFlagOnForwardedFlow()
    {
        var row = Row(reply: null);
        var reader = new AzureContainerNetworkLogActivationEvidenceReader(new CapturingQuery([row]));

        var error = await Assert.ThrowsAsync<ActivationEgressEvidenceException>(
            () => reader.ReadAndVerifyAsync(CreateRequest(EgressFlowVerdict.Allowed), CancellationToken.None));

        Assert.Equal("malformed_row", error.Code);
    }

    [Fact]
    public async Task RejectsGenuineReplyOnExplicitPolicyDeny()
    {
        var row = Row(
            verdict: "DROPPED",
            dropReason: "POLICY_DENY",
            reply: true,
            policies: """{"egress_denied_by":[{"name":"aw-egress-run","namespace":"agentweaver","kind":"CiliumNetworkPolicy","revision":42}]}""");
        var reader = new AzureContainerNetworkLogActivationEvidenceReader(new CapturingQuery([row]));

        var error = await Assert.ThrowsAsync<ActivationEgressEvidenceException>(
            () => reader.ReadAndVerifyAsync(CreateRequest(EgressFlowVerdict.Denied), CancellationToken.None));

        Assert.Equal("binding_mismatch", error.Code);
    }

    [Fact]
    public async Task RejectsMissingLayer4SourcePort()
    {
        var row = Row(layer4: """{"TCP":{"destination_port":443}}""");
        var reader = new AzureContainerNetworkLogActivationEvidenceReader(new CapturingQuery([row]));

        var error = await Assert.ThrowsAsync<ActivationEgressEvidenceException>(
            () => reader.ReadAndVerifyAsync(CreateRequest(EgressFlowVerdict.Allowed), CancellationToken.None));

        Assert.Equal("malformed_row", error.Code);
    }

    [Fact]
    public async Task RejectsDuplicateOrAmbiguousContractFields()
    {
        var row = Row(
            policies: """{"egress_allowed_by":[{"name":"aw-egress-run","Name":"other","namespace":"agentweaver","kind":"CiliumNetworkPolicy","revision":42}]}""");
        var reader = new AzureContainerNetworkLogActivationEvidenceReader(new CapturingQuery([row]));

        var error = await Assert.ThrowsAsync<ActivationEgressEvidenceException>(
            () => reader.ReadAndVerifyAsync(CreateRequest(EgressFlowVerdict.Allowed), CancellationToken.None));

        Assert.Equal("malformed_row", error.Code);
    }

    [Theory]
    [InlineData("""{"source.labels":[123]}""")]
    [InlineData("""{"source.labels":["k8s:agentweaver.dev/probe-attempt=attempt-abc","k8s:agentweaver.dev/probe-attempt=attempt-xyz"]}""")]
    [InlineData("""{"source.labels":["k8s:agentweaver.dev/probe-attempt=attempt abc"]}""")]
    public async Task RejectsMalformedOrDuplicateAttemptLabels(string additional)
    {
        var row = Row(additional: additional);
        var reader = new AzureContainerNetworkLogActivationEvidenceReader(new CapturingQuery([row]));

        var error = await Assert.ThrowsAsync<ActivationEgressEvidenceException>(
            () => reader.ReadAndVerifyAsync(CreateRequest(EgressFlowVerdict.Allowed), CancellationToken.None));

        Assert.Equal("malformed_row", error.Code);
    }

    [Fact]
    public async Task RejectsForwardedFlowWithDropReason()
    {
        var row = Row(verdict: "FORWARDED", dropReason: "POLICY_DENIED");
        var reader = new AzureContainerNetworkLogActivationEvidenceReader(new CapturingQuery([row]));

        var error = await Assert.ThrowsAsync<ActivationEgressEvidenceException>(
            () => reader.ReadAndVerifyAsync(CreateRequest(EgressFlowVerdict.Allowed), CancellationToken.None));

        Assert.Equal("malformed_row", error.Code);
    }

    [Fact]
    public async Task RejectsEmptyAttemptIdInRequest()
    {
        var reader = new AzureContainerNetworkLogActivationEvidenceReader(new CapturingQuery([]));
        var request = CreateRequest(EgressFlowVerdict.Allowed, attemptId: " ");

        var error = await Assert.ThrowsAsync<ActivationEgressEvidenceException>(
            () => reader.ReadAndVerifyAsync(request, CancellationToken.None));

        Assert.Equal("invalid_request", error.Code);
    }

    private static ActivationEgressEvidenceRequest CreateRequest(
        EgressFlowVerdict expectedVerdict,
        string destinationAddress = "203.0.113.10",
        string attemptId = "attempt-abc",
        ExpectedCiliumPolicy? expectedPolicy = null) =>
        new(
            ClusterId,
            WorkspaceId,
            "agentweaver",
            "probe-pod-1",
            "aks-nodepool1-12345678-vmss000000",
            "10.244.0.15",
            41000,
            12345,
            attemptId,
            WindowStart,
            WindowEnd,
            destinationAddress,
            443,
            ActivationEgressProtocol.Tcp,
            expectedVerdict,
            expectedPolicy ?? new ExpectedCiliumPolicy("aw-egress-run", "agentweaver", "CiliumNetworkPolicy"));

    private static LogsTableRow Row(
        DateTimeOffset? time = null,
        string? resourceId = null,
        string sourceNamespace = "agentweaver",
        string sourcePodName = "probe-pod-1",
        string nodeName = "aks-nodepool1-12345678-vmss000000",
        int sourceIdentity = 12345,
        string sourceIp = "10.244.0.15",
        int sourcePort = 41000,
        string destinationIp = "203.0.113.10",
        int destinationPort = 443,
        string protocol = "TCP",
        string eventType = """{"type":5,"sub_type":0}""",
        string verdict = "FORWARDED",
        string? dropReason = null,
        bool? reply = false,
        string? layer4 = null,
        string? policies = null,
        string? additional = null)
    {
        var columns = new[]
        {
            LogsQueryModelFactory.LogsTableColumn("TimeGenerated", LogsColumnType.Datetime),
            LogsQueryModelFactory.LogsTableColumn("UUID", LogsColumnType.String),
            LogsQueryModelFactory.LogsTableColumn("_ResourceId", LogsColumnType.String),
            LogsQueryModelFactory.LogsTableColumn("NodeName", LogsColumnType.String),
            LogsQueryModelFactory.LogsTableColumn("SourceNamespace", LogsColumnType.String),
            LogsQueryModelFactory.LogsTableColumn("SourcePodName", LogsColumnType.String),
            LogsQueryModelFactory.LogsTableColumn("SourceIdentity", LogsColumnType.Int),
            LogsQueryModelFactory.LogsTableColumn("TrafficDirection", LogsColumnType.String),
            LogsQueryModelFactory.LogsTableColumn("EventType", LogsColumnType.Dynamic),
            LogsQueryModelFactory.LogsTableColumn("Verdict", LogsColumnType.String),
            LogsQueryModelFactory.LogsTableColumn("DropReason", LogsColumnType.String),
            LogsQueryModelFactory.LogsTableColumn("Reply", LogsColumnType.Bool),
            LogsQueryModelFactory.LogsTableColumn("IP", LogsColumnType.Dynamic),
            LogsQueryModelFactory.LogsTableColumn("Layer4", LogsColumnType.Dynamic),
            LogsQueryModelFactory.LogsTableColumn("Policies", LogsColumnType.Dynamic),
            LogsQueryModelFactory.LogsTableColumn("AdditionalFlowData", LogsColumnType.Dynamic),
        };
        var values = new object?[]
        {
            time ?? WindowStart.AddSeconds(10),
            Guid.NewGuid().ToString("D"),
            resourceId ?? ClusterId,
            nodeName,
            sourceNamespace,
            sourcePodName,
            sourceIdentity,
            "EGRESS",
            eventType,
            verdict,
            dropReason,
            reply,
            $$"""{"Source":"{{sourceIp}}","Destination":"{{destinationIp}}"}""",
            layer4 ?? $$$"""{"{{{protocol}}}":{"source_port":{{{sourcePort}}},"destination_port":{{{destinationPort}}}}}""",
            policies ?? """{"egress_allowed_by":[{"name":"aw-egress-run","namespace":"agentweaver","kind":"CiliumNetworkPolicy","revision":42}]}""",
            additional ?? """{"source.labels":["k8s:agentweaver.io/workload=agenthost","k8s:agentweaver.dev/probe-attempt=attempt-abc"]}""",
        };
        return LogsQueryModelFactory.LogsTableRow(columns, values!);
    }

    private sealed class CapturingQuery(IReadOnlyList<LogsTableRow> rows) : IContainerNetworkLogQuery
    {
        public string? WorkspaceId { get; private set; }
        public string? Query { get; private set; }

        public Task<IReadOnlyList<LogsTableRow>> QueryAsync(
            string workspaceId,
            string query,
            LogsQueryTimeRange timeRange,
            CancellationToken cancellationToken)
        {
            WorkspaceId = workspaceId;
            Query = query;
            return Task.FromResult(rows);
        }
    }

    private sealed class FailingQuery(Exception exception) : IContainerNetworkLogQuery
    {
        public Task<IReadOnlyList<LogsTableRow>> QueryAsync(
            string workspaceId,
            string query,
            LogsQueryTimeRange timeRange,
            CancellationToken cancellationToken) =>
            Task.FromException<IReadOnlyList<LogsTableRow>>(exception);
    }
}
