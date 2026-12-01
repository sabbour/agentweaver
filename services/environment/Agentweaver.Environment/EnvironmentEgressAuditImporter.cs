using System.Globalization;
using System.Text.Json;
using Agentweaver.Abstractions;
using Azure.Core;
using Azure.Monitor.Query.Logs;
using Azure.Monitor.Query.Logs.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Agentweaver.Environment;

public sealed record EnvironmentEgressIngestionOptions(
    bool Enabled,
    string? ClusterResourceId)
{
    public static readonly TimeSpan ReplayWindow = TimeSpan.FromHours(24);
    public static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(30);

    public ResourceIdentifier? ClusterId => ClusterResourceId is null
        ? null
        : new ResourceIdentifier(ClusterResourceId);

    public static EnvironmentEgressIngestionOptions Read(IConfiguration configuration)
    {
        var section = configuration.GetSection("Environment:EgressAudit:ContainerNetworkLogs");
        var enabled = section.GetValue("Enabled", false);
        var resourceId = section["ClusterResourceId"];
        if (enabled && (string.IsNullOrWhiteSpace(resourceId) || !ResourceIdentifier.TryParse(
                resourceId, out var identifier) ||
            identifier is null ||
            identifier.ResourceType != "Microsoft.ContainerService/managedClusters"))
            throw new InvalidOperationException(
                "Environment:EgressAudit:ContainerNetworkLogs:ClusterResourceId must name an AKS cluster when egress audit is enabled.");
        return new(enabled, resourceId);
    }
}

public sealed record EnvironmentEgressIngestionCursor
{
    public EnvironmentEgressIngestionCursor(DateTimeOffset timeGenerated, string recordId)
    {
        var utc = timeGenerated.ToUniversalTime();
        TimeGenerated = new DateTimeOffset(utc.Ticks - utc.Ticks % TimeSpan.TicksPerMicrosecond, TimeSpan.Zero);
        RecordId = recordId;
    }

    public DateTimeOffset TimeGenerated { get; init; }
    public string RecordId { get; init; }
}

public sealed record ContainerNetworkLogFlow(
    EnvironmentEgressIngestionCursor Cursor,
    EgressFlowObservation Flow);

public sealed record ContainerNetworkLogBatch(
    EnvironmentEgressIngestionCursor Cursor,
    IReadOnlyList<ContainerNetworkLogFlow> Flows);

public interface IContainerNetworkLogSource
{
    Task<ContainerNetworkLogBatch?> ReadAsync(
        EnvironmentEgressIngestionCursor? cursor,
        CancellationToken cancellationToken);
}

public sealed class AzureContainerNetworkLogSource : IContainerNetworkLogSource
{
    internal const string Query = """
        ContainerNetworkLogs
        | where SourceNamespace == "agentweaver"
        | where TrafficDirection == "EGRESS"
        | where Verdict in ("FORWARDED", "DROPPED")
        | where isnotempty(UUID)
        | project TimeGenerated, UUID, Verdict, EgressFlowCount, IP, Layer4, AdditionalFlowData
        | order by TimeGenerated asc, UUID asc
        """;

    private readonly LogsQueryClient _client;
    private readonly EnvironmentEgressIngestionOptions _options;
    private readonly TimeProvider _time;

    public AzureContainerNetworkLogSource(
        TokenCredential credential,
        EnvironmentEgressIngestionOptions options,
        TimeProvider time)
    {
        _client = new LogsQueryClient(credential);
        _options = options;
        _time = time;
    }

    public async Task<ContainerNetworkLogBatch?> ReadAsync(
        EnvironmentEgressIngestionCursor? cursor,
        CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
            return null;
        var now = _time.GetUtcNow();
        var start = cursor?.TimeGenerated.Subtract(EnvironmentEgressIngestionOptions.ReplayWindow)
            ?? now.Subtract(EnvironmentEgressIngestionOptions.ReplayWindow);
        if (start > now.Subtract(EnvironmentEgressIngestionOptions.ReplayWindow))
            start = now.Subtract(EnvironmentEgressIngestionOptions.ReplayWindow);
        var response = await _client.QueryResourceAsync(
            _options.ClusterId!,
            Query,
            new LogsQueryTimeRange(start, now),
            new LogsQueryOptions
            {
                ServerTimeout = EnvironmentEgressIngestionOptions.QueryTimeout,
                AllowPartialErrors = false
            },
            cancellationToken).ConfigureAwait(false);
        if (response.Value.Status != LogsQueryResultStatus.Success)
            throw new InvalidOperationException($"The ContainerNetworkLogs query failed: {response.Value.Error?.Message}");

        var rows = response.Value.Table.Rows;
        if (rows.Count == 0)
            return null;

        var flows = new List<ContainerNetworkLogFlow>(rows.Count);
        ContainerNetworkLogPosition? latest = cursor is null
            ? null
            : new(cursor.TimeGenerated, cursor.RecordId);
        foreach (var row in rows)
        {
            if (!IsAgentHostRow(row))
                continue;
            var position = new ContainerNetworkLogPosition(
                row.GetDateTimeOffset("TimeGenerated")
                    ?? throw InvalidRow("TimeGenerated is missing."),
                RequireText(row.GetString("UUID"), "UUID"));
            var flow = Parse(row);
            flows.Add(new(new(position.TimeGenerated, position.RecordId), flow));
            if (latest is null || position.CompareTo(latest) > 0)
                latest = position;
        }

        if (flows.Count == 0 || latest is null)
            return null;
        return new ContainerNetworkLogBatch(
            new(latest.TimeGenerated, latest.RecordId),
            flows);
    }

    internal static EgressFlowObservation Parse(LogsTableRow row)
    {
        var verdict = row.GetString("Verdict") switch
        {
            "FORWARDED" => EgressFlowVerdict.Allowed,
            "DROPPED" => EgressFlowVerdict.Denied,
            var other => throw InvalidRow($"Verdict '{other}' is not supported.")
        };
        var count = row.GetInt64("EgressFlowCount")
            ?? throw InvalidRow("EgressFlowCount is missing.");
        var time = row.GetDateTimeOffset("TimeGenerated")
            ?? throw InvalidRow("TimeGenerated is missing.");
        using var ip = JsonDocument.Parse(row.GetDynamic("IP").ToMemory());
        using var layer4 = JsonDocument.Parse(row.GetDynamic("Layer4").ToMemory());
        using var additional = JsonDocument.Parse(row.GetDynamic("AdditionalFlowData").ToMemory());

        var address = GetStringValue(ip.RootElement, "Destination") ??
            GetStringValue(ip.RootElement, "destination");
        var port = GetDestinationPort(layer4.RootElement);
        var host = GetFirstString(additional.RootElement, "destination_names");
        var owner = GetSourceOwner(additional.RootElement);
        if (count < 1)
            throw InvalidRow("EgressFlowCount must be positive.");
        if (port is null)
            throw InvalidRow("The destination port is missing.");
        if (address is null && host is null)
            throw InvalidRow("The destination address and host are both missing.");
        return new EgressFlowObservation(
            host,
            address,
            port.Value,
            verdict,
            time,
            time,
            count,
            owner);
    }

    private static string? GetSourceOwner(JsonElement additional)
    {
        return FindOwner(GetSourceLabels(additional));
    }

    internal static bool IsAgentHostRow(LogsTableRow row)
    {
        using var additional = JsonDocument.Parse(
            row.GetDynamic("AdditionalFlowData").ToMemory());
        return HasLabel(
            GetSourceLabels(additional.RootElement),
            "agentweaver.io/workload",
            "agenthost");
    }

    private static JsonElement GetSourceLabels(JsonElement additional)
    {
        var labels = GetProperty(additional, "source.labels");
        if (labels.ValueKind != JsonValueKind.Undefined)
            return labels;
        var source = GetProperty(additional, "source");
        return source.ValueKind == JsonValueKind.Object
            ? GetProperty(source, "labels")
            : default;
    }

    private static bool HasLabel(JsonElement labels, string key, string expected)
    {
        switch (labels.ValueKind)
        {
            case JsonValueKind.String:
                var value = labels.GetString();
                return value is not null &&
                    string.Equals(ReadLabelValue(value, key), expected, StringComparison.Ordinal);
            case JsonValueKind.Array:
                return labels.EnumerateArray().Any(item => HasLabel(item, key, expected));
            case JsonValueKind.Object:
                foreach (var property in labels.EnumerateObject())
                {
                    if (string.Equals(property.Name, key, StringComparison.Ordinal))
                        return string.Equals(property.Value.ToString(), expected, StringComparison.Ordinal);
                    if (HasLabel(property.Value, key, expected))
                        return true;
                }
                return false;
            default:
                return false;
        }
    }

    private static string? FindOwner(JsonElement value)
    {
        const string prefix = "agentweaver.dev/sandbox-owner";
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                var text = value.GetString();
                if (string.IsNullOrWhiteSpace(text))
                    return null;
                return ReadLabelValue(text, prefix);
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                {
                    var found = FindOwner(item);
                    if (found is not null)
                        return found;
                }
                return null;
            case JsonValueKind.Object:
                foreach (var property in value.EnumerateObject())
                {
                    if (string.Equals(property.Name, prefix, StringComparison.Ordinal))
                    {
                        var found = property.Value.ValueKind == JsonValueKind.String
                            ? property.Value.GetString()
                            : property.Value.ToString();
                        return string.IsNullOrWhiteSpace(found) ? null : found;
                    }
                    var nested = FindOwner(property.Value);
                    if (nested is not null)
                        return nested;
                }
                return null;
            default:
                return null;
        }
    }

    private static string? ReadLabelValue(string label, string key)
    {
        var value = label.Trim();
        if (value.StartsWith("k8s:", StringComparison.Ordinal))
            value = value[4..];
        var separator = value.IndexOf('=');
        if (separator < 0 ||
            !string.Equals(value[..separator], key, StringComparison.Ordinal))
            return null;
        var result = value[(separator + 1)..].Trim();
        return string.IsNullOrWhiteSpace(result) ? null : result;
    }

    private static int? GetDestinationPort(JsonElement layer4)
    {
        foreach (var protocol in new[] { "TCP", "UDP" })
        {
            var protocolValue = GetProperty(layer4, protocol);
            if (protocolValue.ValueKind != JsonValueKind.Object)
                continue;
            var port = GetProperty(protocolValue, "destination_port");
            if (TryGetInt32(port, out var parsed))
                return parsed;
        }
        return TryGetInt32(GetProperty(layer4, "destination_port"), out var direct) ? direct : null;
    }

    private static string? GetFirstString(JsonElement root, string propertyName)
    {
        var value = GetProperty(root, propertyName);
        if (value.ValueKind == JsonValueKind.String)
            return value.GetString();
        if (value.ValueKind != JsonValueKind.Array)
            return null;
        return value.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString())
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Order(StringComparer.Ordinal)
            .FirstOrDefault();
    }

    private static string? GetStringValue(JsonElement root, string name)
    {
        var value = GetProperty(root, name);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static JsonElement GetProperty(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return default;
        foreach (var property in root.EnumerateObject())
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return property.Value;
        return default;
    }

    private static bool TryGetInt32(JsonElement value, out int result)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out result))
            return true;
        return int.TryParse(value.ValueKind == JsonValueKind.String ? value.GetString() : null,
            NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
    }

    private static string RequireText(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw InvalidRow($"{name} is missing.");
        return value;
    }

    private static InvalidOperationException InvalidRow(string message) =>
        new($"The ContainerNetworkLogs row is invalid: {message}");

    private sealed record ContainerNetworkLogPosition(DateTimeOffset TimeGenerated, string RecordId)
        : IComparable<ContainerNetworkLogPosition>
    {
        public int CompareTo(ContainerNetworkLogPosition? other)
        {
            if (other is null)
                return 1;
            var time = TimeGenerated.CompareTo(other.TimeGenerated);
            return time != 0 ? time : string.CompareOrdinal(RecordId, other.RecordId);
        }
    }
}

public sealed class EnvironmentEgressAuditImporter(
    IContainerNetworkLogSource source,
    IServiceScopeFactory scopeFactory,
    EnvironmentEgressIngestionOptions options,
    TimeProvider time,
    ILogger<EnvironmentEgressAuditImporter> logger) : BackgroundService
{
    internal static string SourceId(string clusterResourceId) =>
        "aks-container-network-logs:" + clusterResourceId.Trim().ToLowerInvariant();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
            return;
        var sourceId = SourceId(options.ClusterResourceId!);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var store = scope.ServiceProvider.GetRequiredService<IEnvironmentEgressAuditImporterStore>();
                var cursor = await store.ReadIngestionCursorAsync(sourceId, stoppingToken).ConfigureAwait(false);
                var batch = await source.ReadAsync(cursor, stoppingToken).ConfigureAwait(false);
                if (batch is not null)
                    await store.ImportBatchAsync(sourceId, cursor, batch, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                logger.LogError(exception, "ContainerNetworkLogs ingestion failed. The saved cursor is unchanged.");
            }

            await Task.Delay(
                EnvironmentEgressIngestionOptions.PollInterval,
                time,
                stoppingToken).ConfigureAwait(false);
        }
    }
}
