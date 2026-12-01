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
    string? ClusterResourceId,
    string? WorkspaceId)
{
    public static readonly TimeSpan ReplayWindow = TimeSpan.FromHours(24);
    public static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(30);

    public static EnvironmentEgressIngestionOptions Read(IConfiguration configuration)
    {
        var section = configuration.GetSection("Environment:EgressAudit:ContainerNetworkLogs");
        var enabled = section.GetValue("Enabled", false);
        var resourceId = section["ClusterResourceId"];
        var workspaceId = section["WorkspaceId"];
        if (enabled && (string.IsNullOrWhiteSpace(resourceId) || !ResourceIdentifier.TryParse(
                resourceId, out var identifier) ||
            identifier is null ||
            identifier.ResourceType != "Microsoft.ContainerService/managedClusters"))
            throw new InvalidOperationException(
                "Environment:EgressAudit:ContainerNetworkLogs:ClusterResourceId must name an AKS cluster when egress audit is enabled.");
        if (enabled && !Guid.TryParseExact(workspaceId, "D", out _))
            throw new InvalidOperationException(
                "Environment:EgressAudit:ContainerNetworkLogs:WorkspaceId must be a Log Analytics workspace customer ID when egress audit is enabled.");
        return new(enabled, resourceId, workspaceId);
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
    IReadOnlyList<ContainerNetworkLogFlow> Flows,
    bool IsFinalPage);

public sealed record EnvironmentEgressIngestionState
{
    public EnvironmentEgressIngestionState(
        DateTimeOffset initialBoundary,
        DateTimeOffset scanStart,
        DateTimeOffset scanEnd,
        EnvironmentEgressIngestionCursor? pageCursor,
        bool scanActive)
    {
        InitialBoundary = Normalize(initialBoundary);
        ScanStart = Normalize(scanStart);
        ScanEnd = Normalize(scanEnd);
        PageCursor = pageCursor;
        ScanActive = scanActive;
    }

    public DateTimeOffset InitialBoundary { get; init; }
    public DateTimeOffset ScanStart { get; init; }
    public DateTimeOffset ScanEnd { get; init; }
    public EnvironmentEgressIngestionCursor? PageCursor { get; init; }
    public bool ScanActive { get; init; }

    private static DateTimeOffset Normalize(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        return new(utc.Ticks - utc.Ticks % TimeSpan.TicksPerMicrosecond, TimeSpan.Zero);
    }
}

public interface IContainerNetworkLogSource
{
    Task<ContainerNetworkLogBatch?> ReadAsync(
        EnvironmentEgressIngestionState state,
        CancellationToken cancellationToken);
}

public interface IContainerNetworkLogQuery
{
    Task<IReadOnlyList<LogsTableRow>> QueryAsync(
        string workspaceId,
        string query,
        LogsQueryTimeRange timeRange,
        CancellationToken cancellationToken);
}

public sealed class AzureContainerNetworkLogQuery(TokenCredential credential) : IContainerNetworkLogQuery
{
    private readonly LogsQueryClient _client = new(credential);

    public async Task<IReadOnlyList<LogsTableRow>> QueryAsync(
        string workspaceId,
        string query,
        LogsQueryTimeRange timeRange,
        CancellationToken cancellationToken)
    {
        var response = await _client.QueryWorkspaceAsync(
            workspaceId,
            query,
            timeRange,
            new LogsQueryOptions
            {
                ServerTimeout = EnvironmentEgressIngestionOptions.QueryTimeout,
                AllowPartialErrors = false
            },
            cancellationToken).ConfigureAwait(false);
        if (response.Value.Status != LogsQueryResultStatus.Success)
            throw new InvalidOperationException(
                $"The ContainerNetworkLogs query failed: {response.Value.Error?.Message}");
        return response.Value.Table.Rows;
    }
}

public sealed class AzureContainerNetworkLogSource : IContainerNetworkLogSource
{
    internal const string QueryPrefix = """
        ContainerNetworkLogs
        | where _ResourceId =~ "{resourceId}"
        | where SourceNamespace == "agentweaver"
        | where TrafficDirection == "EGRESS"
        | where Verdict in ("FORWARDED", "DROPPED")
        | where isnotempty(UUID)
        | project TimeGenerated, UUID, Verdict, EgressFlowCount, IP, Layer4, AdditionalFlowData
        """;
    internal const int BatchSize = 100;

    private readonly IContainerNetworkLogQuery _query;
    private readonly EnvironmentEgressIngestionOptions _options;

    public AzureContainerNetworkLogSource(
        IContainerNetworkLogQuery query,
        EnvironmentEgressIngestionOptions options)
    {
        _query = query;
        _options = options;
    }

    public async Task<ContainerNetworkLogBatch?> ReadAsync(
        EnvironmentEgressIngestionState state,
        CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
            return null;
        var rows = await _query.QueryAsync(
            _options.WorkspaceId!,
            BuildQuery(_options.ClusterResourceId!, state.PageCursor),
            new LogsQueryTimeRange(state.ScanStart, state.ScanEnd),
            cancellationToken).ConfigureAwait(false);
        if (rows.Count == 0)
            return null;

        var sourceRows = rows.Take(BatchSize).ToArray();
        var flows = new List<ContainerNetworkLogFlow>(sourceRows.Length);
        ContainerNetworkLogPosition? latest = null;
        foreach (var row in sourceRows)
        {
            var position = new ContainerNetworkLogPosition(
                row.GetDateTimeOffset("TimeGenerated")
                    ?? throw InvalidRow("TimeGenerated is missing."),
                RequireText(row.GetString("UUID"), "UUID"));
            if (latest is null || position.CompareTo(latest) > 0)
                latest = position;
            if (!IsAgentHostRow(row))
                continue;
            var flow = Parse(row);
            flows.Add(new(new(position.TimeGenerated, position.RecordId), flow));
        }

        if (latest is null)
            return null;
        return new ContainerNetworkLogBatch(
            new(latest.TimeGenerated, latest.RecordId),
            flows,
            rows.Count <= BatchSize);
    }

    internal static string BuildQuery(
        string clusterResourceId,
        EnvironmentEgressIngestionCursor? cursor)
    {
        var resourceId = clusterResourceId.Replace("\"", "\"\"", StringComparison.Ordinal);
        var query = QueryPrefix.Replace("{resourceId}", resourceId, StringComparison.Ordinal);
        if (cursor is not null)
        {
            var time = cursor.TimeGenerated.ToUniversalTime().ToString(
                "O", CultureInfo.InvariantCulture);
            var recordId = cursor.RecordId.Replace("\"", "\"\"", StringComparison.Ordinal);
            query += $"""

                | where TimeGenerated > datetime("{time}") or
                    (TimeGenerated == datetime("{time}") and UUID > "{recordId}")
                """;
        }
        return query + $"""

            | order by TimeGenerated asc, UUID asc
            | take {BatchSize + 1}
            """;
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
        var bytes = ReadDynamic(row, "AdditionalFlowData");
        if (bytes is null)
            return false;
        var text = System.Text.Encoding.UTF8.GetString(bytes.Value.Span);
        if (string.IsNullOrWhiteSpace(text) ||
            string.Equals(text.Trim(), "null", StringComparison.OrdinalIgnoreCase))
            return false;
        using var additional = JsonDocument.Parse(bytes.Value);
        return HasLabel(
            GetSourceLabels(additional.RootElement),
            "agentweaver.io/workload",
            "agenthost");
    }

    private static ReadOnlyMemory<byte>? ReadDynamic(LogsTableRow row, string name)
    {
        var value = row[name];
        var bytes = value switch
        {
            null => null,
            BinaryData data => data.ToMemory(),
            string text => System.Text.Encoding.UTF8.GetBytes(text),
            JsonElement element => System.Text.Encoding.UTF8.GetBytes(element.GetRawText()),
            _ => null
        };
        return bytes is { IsEmpty: false } ? bytes : null;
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
                var state = await store.GetOrBeginIngestionScanAsync(
                    sourceId, time.GetUtcNow(), stoppingToken).ConfigureAwait(false);
                var batch = await source.ReadAsync(state, stoppingToken).ConfigureAwait(false);
                if (batch is null)
                {
                    await store.CompleteIngestionScanAsync(sourceId, state, stoppingToken).ConfigureAwait(false);
                    await Task.Delay(EnvironmentEgressIngestionOptions.PollInterval, time, stoppingToken)
                        .ConfigureAwait(false);
                    continue;
                }
                await store.ImportBatchAsync(sourceId, state, batch, stoppingToken).ConfigureAwait(false);
                if (!batch.IsFinalPage)
                    continue;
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
