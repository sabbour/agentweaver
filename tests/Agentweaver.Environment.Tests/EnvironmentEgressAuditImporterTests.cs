using Agentweaver.Abstractions;
using Agentweaver.Environment;
using Azure.Monitor.Query.Logs.Models;

namespace Agentweaver.Environment.Tests;

public sealed class EnvironmentEgressAuditImporterTests
{
    [Fact]
    public void ContainerNetworkLogParsesConfirmedColumnsAndOwnerLabel()
    {
        var owner = "0123456789abcdef0123456789abcdef01234567";
        var row = Row(
            verdict: "FORWARDED",
            count: 4,
            ip: """{"Source":"10.0.0.2","Destination":"203.0.113.10"}""",
            layer4: """{"TCP":{"source_port":12345,"destination_port":443}}""",
            additional: $$"""
                {
                  "source.labels": [
                    "k8s:agentweaver.io/workload=agenthost",
                    "k8s:agentweaver.dev/sandbox-owner={{owner}}"
                  ],
                  "destination_names": ["z.example", "a.example"]
                }
                """);

        Assert.True(AzureContainerNetworkLogSource.IsAgentHostRow(row));
        var flow = AzureContainerNetworkLogSource.Parse(row);

        Assert.Equal("a.example", flow.Host);
        Assert.Equal("203.0.113.10", flow.Address);
        Assert.Equal(443, flow.Port);
        Assert.Equal(EgressFlowVerdict.Allowed, flow.Verdict);
        Assert.Equal(4, flow.Count);
        Assert.Equal(owner, flow.WorkloadRef);
    }

    [Fact]
    public void ContainerNetworkLogKeepsAddressOnlyKataFlowUnattributed()
    {
        var row = Row(
            verdict: "DROPPED",
            count: 1,
            ip: """{"Destination":"198.51.100.8"}""",
            layer4: """{"UDP":{"destination_port":53}}""",
            additional: """{"source":{"labels":["k8s:agentweaver.io/workload=agenthost"]}}""");

        Assert.True(AzureContainerNetworkLogSource.IsAgentHostRow(row));
        var flow = AzureContainerNetworkLogSource.Parse(row);

        Assert.Null(flow.Host);
        Assert.Equal("198.51.100.8", flow.Address);
        Assert.Equal(53, flow.Port);
        Assert.Equal(EgressFlowVerdict.Denied, flow.Verdict);
        Assert.Null(flow.WorkloadRef);
    }

    [Fact]
    public void ContainerNetworkLogExcludesRowsFromOtherWorkloads()
    {
        var row = Row(
            "FORWARDED",
            1,
            """{"Destination":"203.0.113.10"}""",
            """{"TCP":{"destination_port":443}}""",
            """{"source.labels":["k8s:app=another-workload"]}""");

        Assert.False(AzureContainerNetworkLogSource.IsAgentHostRow(row));
    }

    [Theory]
    [InlineData("ACCEPTED")]
    [InlineData("")]
    public void ContainerNetworkLogRejectsUnconfirmedVerdict(string verdict)
    {
        var row = Row(
            verdict,
            1,
            """{"Destination":"203.0.113.10"}""",
            """{"TCP":{"destination_port":443}}""",
            "{}");

        var error = Assert.Throws<InvalidOperationException>(
            () => AzureContainerNetworkLogSource.Parse(row));
        Assert.Contains("Verdict", error.Message, StringComparison.Ordinal);
    }

    private static LogsTableRow Row(
        string verdict,
        long count,
        string ip,
        string layer4,
        string additional)
    {
        var columns = new[]
        {
            LogsQueryModelFactory.LogsTableColumn("TimeGenerated", LogsColumnType.Datetime),
            LogsQueryModelFactory.LogsTableColumn("UUID", LogsColumnType.String),
            LogsQueryModelFactory.LogsTableColumn("Verdict", LogsColumnType.String),
            LogsQueryModelFactory.LogsTableColumn("EgressFlowCount", LogsColumnType.Long),
            LogsQueryModelFactory.LogsTableColumn("IP", LogsColumnType.Dynamic),
            LogsQueryModelFactory.LogsTableColumn("Layer4", LogsColumnType.Dynamic),
            LogsQueryModelFactory.LogsTableColumn("AdditionalFlowData", LogsColumnType.Dynamic),
        };
        var values = new object?[]
        {
            DateTimeOffset.Parse("2026-12-01T10:00:00Z"),
            Guid.Parse("11111111-1111-1111-1111-111111111111").ToString(),
            verdict,
            count,
            ip,
            layer4,
            additional,
        };
        return LogsQueryModelFactory.LogsTableRow(columns, values!);
    }
}
