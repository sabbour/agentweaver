using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Agentweaver.Abstractions;
using Azure;
using Azure.Core;
using Azure.Monitor.Query.Logs;
using Azure.Monitor.Query.Logs.Models;

namespace Agentweaver.Environment;

internal enum ActivationEgressProtocol
{
    Tcp,
    Udp
}

internal sealed record ExpectedCiliumPolicy(
    string Name,
    string? Namespace,
    string Kind)
{
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Any(char.IsWhiteSpace))
            throw new ActivationEgressEvidenceException(
                "invalid_request",
                "ExpectedPolicy.Name must be a non-empty Kubernetes policy name.");

        if (Kind is not ("CiliumNetworkPolicy" or "CiliumClusterwideNetworkPolicy" or "NetworkPolicy"))
            throw new ActivationEgressEvidenceException(
                "invalid_request",
                $"ExpectedPolicy.Kind '{Kind}' is not supported.");

        if (Kind == "CiliumClusterwideNetworkPolicy")
        {
            if (!string.IsNullOrWhiteSpace(Namespace))
                throw new ActivationEgressEvidenceException(
                    "invalid_request",
                    "ExpectedPolicy.Namespace must be empty for CiliumClusterwideNetworkPolicy.");
            return;
        }

        if (string.IsNullOrWhiteSpace(Namespace) || Namespace.Any(char.IsWhiteSpace))
            throw new ActivationEgressEvidenceException(
                "invalid_request",
                $"ExpectedPolicy.Namespace is required for {Kind}.");
    }
}

internal sealed record ActivationEgressEvidenceRequest(
    string ClusterResourceId,
    string WorkspaceId,
    string Namespace,
    string PodName,
    string NodeName,
    string SourceIp,
    int SourcePort,
    int SourceIdentity,
    string AttemptId,
    DateTimeOffset WindowStart,
    DateTimeOffset WindowEnd,
    string DestinationAddress,
    int DestinationPort,
    ActivationEgressProtocol Protocol,
    EgressFlowVerdict ExpectedVerdict,
    ExpectedCiliumPolicy ExpectedPolicy);

/// <summary>
/// Verified evidence for one probe tuple and attempt. One result does not prove a whole
/// multi-case window; callers must require one consistent <see cref="CiliumRevision"/>
/// across all required probe cases or aggregate them in one check.
/// </summary>
internal sealed record ActivationEgressEvidenceResult(
    long CiliumRevision,
    int MatchedFlowCount,
    DateTimeOffset FirstSeen,
    DateTimeOffset LastSeen);

internal sealed class ActivationEgressEvidenceException(string code, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public string Code { get; } = code;
}

internal sealed class AzureContainerNetworkLogActivationEvidenceReader(IContainerNetworkLogQuery query)
{
    internal const int MaxRows = 100;
    internal const int PolicyVerdictEventType = 5;
    internal const string AttemptLabelKey = "agentweaver.dev/probe-attempt";
    internal static readonly TimeSpan MaxWindowDuration = TimeSpan.FromMinutes(15);

    private const string QueryTemplate = """
        ContainerNetworkLogs
        | where _ResourceId =~ "{resourceId}"
        | where TimeGenerated >= datetime("{windowStart}") and TimeGenerated <= datetime("{windowEnd}")
        | where SourceNamespace == "{namespace}"
        | where SourcePodName == "{podName}"
        | where NodeName == "{nodeName}"
        | where SourceIdentity == {sourceIdentity}
        | where TrafficDirection == "EGRESS"
        | where isnull(Reply) or Reply == false
        | where toint(EventType.type) == 5
        | where Verdict in ("FORWARDED", "DROPPED")
        | where isnotempty(UUID)
        | project TimeGenerated, UUID, _ResourceId, NodeName, SourceNamespace, SourcePodName, SourceIdentity, TrafficDirection, EventType, Verdict, DropReason, Reply, IP, Layer4, Policies, AdditionalFlowData
        | order by TimeGenerated asc, UUID asc
        | take 101
        """;

    public async Task<ActivationEgressEvidenceResult> ReadAndVerifyAsync(
        ActivationEgressEvidenceRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var validated = ValidateRequest(request);

        var kql = BuildQuery(validated.Request);
        var timeRange = new LogsQueryTimeRange(validated.WindowStartUtc, validated.WindowEndUtc);

        IReadOnlyList<LogsTableRow> rows;
        try
        {
            rows = await query.QueryAsync(
                validated.Request.WorkspaceId,
                kql,
                timeRange,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ActivationEgressEvidenceException)
        {
            throw;
        }
        catch (Exception exception) when (exception is InvalidOperationException or RequestFailedException)
        {
            throw new ActivationEgressEvidenceException(
                "query_failed",
                $"The ContainerNetworkLogs activation evidence query failed: {exception.Message}",
                exception);
        }

        if (rows is null)
            throw new ActivationEgressEvidenceException(
                "query_failed",
                "The ContainerNetworkLogs query returned no table.");

        if (rows.Count > MaxRows)
            throw new ActivationEgressEvidenceException(
                "saturated_results",
                $"The ContainerNetworkLogs query returned more than {MaxRows} rows for the probe window.");

        return MatchRows(rows, validated);
    }

    internal static string BuildQuery(ActivationEgressEvidenceRequest request)
    {
        var windowStart = request.WindowStart.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        var windowEnd = request.WindowEnd.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        return QueryTemplate
            .Replace("{resourceId}", EscapeKqlString(request.ClusterResourceId), StringComparison.Ordinal)
            .Replace("{windowStart}", windowStart, StringComparison.Ordinal)
            .Replace("{windowEnd}", windowEnd, StringComparison.Ordinal)
            .Replace("{namespace}", EscapeKqlString(request.Namespace), StringComparison.Ordinal)
            .Replace("{podName}", EscapeKqlString(request.PodName), StringComparison.Ordinal)
            .Replace("{nodeName}", EscapeKqlString(request.NodeName), StringComparison.Ordinal)
            .Replace("{sourceIdentity}", request.SourceIdentity.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    private static ActivationEgressEvidenceResult MatchRows(
        IReadOnlyList<LogsTableRow> rows,
        ValidatedRequest validated)
    {
        var request = validated.Request;
        long? realizedRevision = null;
        var matchedCount = 0;
        DateTimeOffset? firstSeen = null;
        DateTimeOffset? lastSeen = null;

        foreach (var row in rows)
        {
            var time = (row.GetDateTimeOffset("TimeGenerated")
                ?? throw Malformed("TimeGenerated is missing.")).ToUniversalTime();
            if (time < validated.WindowStartUtc || time > validated.WindowEndUtc)
                throw new ActivationEgressEvidenceException(
                    "stale_record",
                    $"The ContainerNetworkLogs row at {time:O} falls outside the observation window.");

            _ = RequireText(row.GetString("UUID"), "UUID");

            var resourceId = RequireText(row.GetString("_ResourceId"), "_ResourceId");
            if (!string.Equals(resourceId.Trim(), request.ClusterResourceId.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new ActivationEgressEvidenceException(
                    "binding_mismatch",
                    "The ContainerNetworkLogs row belongs to a different cluster resource ID.");

            var sourceNamespace = RequireText(row.GetString("SourceNamespace"), "SourceNamespace");
            if (!string.Equals(sourceNamespace, request.Namespace, StringComparison.Ordinal))
                throw new ActivationEgressEvidenceException(
                    "binding_mismatch",
                    "The ContainerNetworkLogs row belongs to a different source namespace.");

            var sourcePodName = RequireText(row.GetString("SourcePodName"), "SourcePodName");
            if (!string.Equals(sourcePodName, request.PodName, StringComparison.Ordinal))
                throw new ActivationEgressEvidenceException(
                    "binding_mismatch",
                    "The ContainerNetworkLogs row belongs to a different probe Pod.");

            var nodeName = RequireText(row.GetString("NodeName"), "NodeName");
            if (!string.Equals(nodeName, request.NodeName, StringComparison.Ordinal))
                throw new ActivationEgressEvidenceException(
                    "binding_mismatch",
                    "The ContainerNetworkLogs row belongs to a different node.");

            var sourceIdentity = ReadRequiredInt64(row, "SourceIdentity");
            if (sourceIdentity != request.SourceIdentity)
                throw new ActivationEgressEvidenceException(
                    "binding_mismatch",
                    "The ContainerNetworkLogs row has a mismatched Cilium source identity.");

            var direction = RequireText(row.GetString("TrafficDirection"), "TrafficDirection");
            if (!string.Equals(direction, "EGRESS", StringComparison.Ordinal))
                throw new ActivationEgressEvidenceException(
                    "binding_mismatch",
                    "The ContainerNetworkLogs row is not an EGRESS flow.");

            VerifyPolicyVerdictEventType(row);

            var reply = ReadNullableReplyFlag(row);
            if (reply == true)
                throw new ActivationEgressEvidenceException(
                    "binding_mismatch",
                    "Reply flow records cannot prove an outbound activation probe.");

            var verdict = ParseVerdict(row.GetString("Verdict"));
            var (sourceIp, destinationIp) = ParseIpAddresses(row);
            if (!sourceIp.Equals(validated.SourceIp))
                throw new ActivationEgressEvidenceException(
                    "binding_mismatch",
                    "The ContainerNetworkLogs row has a mismatched source IP address.");

            var (protocol, sourcePort, destinationPort) = ParseLayer4(row);
            if (!destinationIp.Equals(validated.DestinationIp) ||
                destinationPort != request.DestinationPort ||
                protocol != request.Protocol)
            {
                continue;
            }

            if (sourcePort != request.SourcePort)
                throw new ActivationEgressEvidenceException(
                    "binding_mismatch",
                    $"The ContainerNetworkLogs row reported source port {sourcePort}, expected {request.SourcePort}.");

            VerifyAttemptIdentity(row, request.AttemptId);

            if (verdict != request.ExpectedVerdict)
                throw new ActivationEgressEvidenceException(
                    "conflicting_flow",
                    $"Expected verdict {request.ExpectedVerdict}, but observed {verdict} for the probe tuple.");

            var dropReason = row.GetString("DropReason");
            if (verdict == EgressFlowVerdict.Allowed)
            {
                if (reply is null)
                    throw Malformed("Forwarded policy verdict must report Reply = false.");
                if (!string.IsNullOrWhiteSpace(dropReason))
                    throw Malformed($"Forwarded flow cannot report DropReason '{dropReason}'.");
            }
            else if (!string.Equals(dropReason, "POLICY_DENY", StringComparison.Ordinal))
            {
                throw new ActivationEgressEvidenceException(
                    "generic_drop",
                    $"Dropped flow must report POLICY_DENY, not '{dropReason ?? "<missing>"}'.");
            }

            var rowRevision = VerifyPolicyAttribution(row, verdict, request.ExpectedPolicy);
            if (realizedRevision is null)
            {
                realizedRevision = rowRevision;
            }
            else if (realizedRevision.Value != rowRevision)
            {
                throw new ActivationEgressEvidenceException(
                    "invalid_revision",
                    $"Observed mixed Cilium policy revisions ({realizedRevision.Value} and {rowRevision}) across the probe.");
            }

            matchedCount++;
            firstSeen = firstSeen is null || time < firstSeen.Value ? time : firstSeen;
            lastSeen = lastSeen is null || time > lastSeen.Value ? time : lastSeen;
        }

        if (matchedCount == 0 || realizedRevision is null || firstSeen is null || lastSeen is null)
            throw new ActivationEgressEvidenceException(
                "missing_evidence",
                "No ContainerNetworkLogs flow matched the expected probe destination and protocol.");

        return new ActivationEgressEvidenceResult(
            realizedRevision.Value,
            matchedCount,
            firstSeen.Value,
            lastSeen.Value);
    }

    private static long VerifyPolicyAttribution(
        LogsTableRow row,
        EgressFlowVerdict verdict,
        ExpectedCiliumPolicy expectedPolicy)
    {
        using var policiesDoc = ParseRequiredJsonObject(row, "Policies");
        var root = policiesDoc.RootElement;
        EnsureUniqueProperties(root, "Policies");

        var allowed = ReadPolicyArray(root, "egress_allowed_by");
        var denied = ReadPolicyArray(root, "egress_denied_by");

        if (verdict == EgressFlowVerdict.Allowed)
        {
            if (denied is { Count: > 0 })
                throw new ActivationEgressEvidenceException(
                    "policy_mismatch",
                    "An allowed flow cannot also report egress_denied_by policies.");
            if (allowed is null || allowed.Count == 0)
                throw new ActivationEgressEvidenceException(
                    "missing_policy_attribution",
                    "The forwarded flow lacks egress_allowed_by policy attribution.");
            return VerifyPolicyEntries(allowed, expectedPolicy);
        }

        if (allowed is { Count: > 0 })
            throw new ActivationEgressEvidenceException(
                "policy_mismatch",
                "A denied flow cannot also report egress_allowed_by policies.");

        // Default-deny drops lack egress_denied_by attribution and fail closed until an exact window fence exists.
        if (denied is null || denied.Count == 0)
            throw new ActivationEgressEvidenceException(
                "missing_policy_attribution",
                "The dropped flow lacks explicit egress_denied_by policy attribution.");

        return VerifyPolicyEntries(denied, expectedPolicy);
    }

    private static long VerifyPolicyEntries(
        IReadOnlyList<JsonElement> entries,
        ExpectedCiliumPolicy expectedPolicy)
    {
        long? revision = null;
        foreach (var entry in entries)
        {
            if (entry.ValueKind != JsonValueKind.Object)
                throw Malformed("Each Policies entry must be a JSON object.");
            EnsureUniqueProperties(entry, "Policies entry");

            var name = GetStringProperty(entry, "name");
            var kind = GetStringProperty(entry, "kind");
            var @namespace = GetStringProperty(entry, "namespace");

            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(kind))
                throw Malformed("Each Policies entry must include non-empty name and kind.");

            if (!string.Equals(name, expectedPolicy.Name, StringComparison.Ordinal) ||
                !string.Equals(kind, expectedPolicy.Kind, StringComparison.Ordinal))
            {
                throw new ActivationEgressEvidenceException(
                    "policy_mismatch",
                    $"Observed policy '{kind}/{name}' does not match expected '{expectedPolicy.Kind}/{expectedPolicy.Name}'.");
            }

            if (expectedPolicy.Kind == "CiliumClusterwideNetworkPolicy")
            {
                if (!string.IsNullOrWhiteSpace(@namespace))
                    throw new ActivationEgressEvidenceException(
                        "policy_mismatch",
                        "CiliumClusterwideNetworkPolicy attribution must not carry a namespace.");
            }
            else if (!string.Equals(@namespace, expectedPolicy.Namespace, StringComparison.Ordinal))
            {
                throw new ActivationEgressEvidenceException(
                    "policy_mismatch",
                    $"Observed policy namespace '{@namespace ?? "<missing>"}' does not match expected '{expectedPolicy.Namespace}'.");
            }

            var entryRevision = ParseCiliumRevision(GetProperty(entry, "revision"));

            if (revision is null)
                revision = entryRevision;
            else if (revision.Value != entryRevision)
                throw new ActivationEgressEvidenceException(
                    "invalid_revision",
                    $"Observed mixed Cilium policy revisions ({revision.Value} and {entryRevision}) in one flow.");
        }

        return revision!.Value;
    }

    private static long ParseCiliumRevision(JsonElement revisionElement)
    {
        if (revisionElement.ValueKind == JsonValueKind.Number &&
            revisionElement.TryGetInt64(out var numericRevision) &&
            numericRevision > 0)
        {
            return numericRevision;
        }

        // Proto3 JSON encodes uint64 fields (such as Cilium flow.Policy.revision) as decimal strings.
        if (revisionElement.ValueKind == JsonValueKind.String)
        {
            var text = revisionElement.GetString();
            if (!string.IsNullOrEmpty(text) &&
                text.All(char.IsAsciiDigit) &&
                ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) &&
                parsed > 0 &&
                parsed <= long.MaxValue)
            {
                return (long)parsed;
            }
        }

        throw new ActivationEgressEvidenceException(
            "invalid_revision",
            "Each matching Cilium policy verdict must report a positive integer Cilium revision.");
    }

    private static IReadOnlyList<JsonElement>? ReadPolicyArray(JsonElement root, string propertyName)
    {
        var element = GetProperty(root, propertyName);
        if (element.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return null;
        if (element.ValueKind != JsonValueKind.Array)
            throw Malformed($"Policies.{propertyName} must be an array.");
        return [.. element.EnumerateArray()];
    }

    private static void VerifyAttemptIdentity(LogsTableRow row, string expectedAttemptId)
    {
        using var additionalDoc = ParseRequiredJsonObject(row, "AdditionalFlowData");
        var root = additionalDoc.RootElement;
        EnsureUniqueProperties(root, "AdditionalFlowData");

        var dottedLabels = GetProperty(root, "source.labels");
        var sourceObject = GetProperty(root, "source");
        JsonElement nestedLabels = default;
        if (sourceObject.ValueKind == JsonValueKind.Object)
        {
            EnsureUniqueProperties(sourceObject, "AdditionalFlowData.source");
            nestedLabels = GetProperty(sourceObject, "labels");
        }
        else if (sourceObject.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            throw Malformed("AdditionalFlowData.source must be a JSON object.");
        }

        if (dottedLabels.ValueKind != JsonValueKind.Undefined &&
            nestedLabels.ValueKind != JsonValueKind.Undefined)
        {
            throw Malformed("AdditionalFlowData contains duplicate source.labels fields.");
        }

        var labels = dottedLabels.ValueKind != JsonValueKind.Undefined ? dottedLabels : nestedLabels;
        if (labels.ValueKind != JsonValueKind.Array)
            throw Malformed("AdditionalFlowData source.labels must be an array of strings.");

        string? observedAttempt = null;
        foreach (var item in labels.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                throw Malformed("Each AdditionalFlowData source.labels entry must be a string.");

            var rawLabel = item.GetString();
            if (string.IsNullOrWhiteSpace(rawLabel))
                throw Malformed("AdditionalFlowData source.labels cannot contain empty entries.");

            var parsed = ReadLabelValue(rawLabel, AttemptLabelKey);
            if (parsed is null)
                continue;

            if (observedAttempt is not null)
                throw Malformed($"AdditionalFlowData contains duplicate '{AttemptLabelKey}' labels.");

            observedAttempt = parsed;
        }

        if (!string.Equals(observedAttempt, expectedAttemptId, StringComparison.Ordinal))
            throw new ActivationEgressEvidenceException(
                "binding_mismatch",
                "The ContainerNetworkLogs row lacks the expected probe attempt identity.");
    }

    private static (IPAddress Source, IPAddress Destination) ParseIpAddresses(LogsTableRow row)
    {
        using var ipDoc = ParseRequiredJsonObject(row, "IP");
        var root = ipDoc.RootElement;
        EnsureUniqueProperties(root, "IP");
        var sourceText = GetStringProperty(root, "Source");
        var destinationText = GetStringProperty(root, "Destination");
        if (!IPAddress.TryParse(sourceText, out var sourceIp) ||
            !IPAddress.TryParse(destinationText, out var destinationIp))
        {
            throw Malformed("IP must contain valid Source and Destination addresses.");
        }
        return (sourceIp, destinationIp);
    }

    private static (ActivationEgressProtocol Protocol, int SourcePort, int DestinationPort) ParseLayer4(LogsTableRow row)
    {
        using var layer4Doc = ParseRequiredJsonObject(row, "Layer4");
        var root = layer4Doc.RootElement;
        EnsureUniqueProperties(root, "Layer4");
        var tcp = GetProperty(root, "TCP");
        var udp = GetProperty(root, "UDP");
        var hasTcp = tcp.ValueKind == JsonValueKind.Object;
        var hasUdp = udp.ValueKind == JsonValueKind.Object;
        if (hasTcp == hasUdp)
            throw Malformed("Layer4 must contain exactly one of TCP or UDP.");

        var protocol = hasTcp ? ActivationEgressProtocol.Tcp : ActivationEgressProtocol.Udp;
        var section = hasTcp ? tcp : udp;
        EnsureUniqueProperties(section, $"Layer4.{protocol}");

        var sourcePort = ReadRequiredPort(section, "source_port");
        var destinationPort = ReadRequiredPort(section, "destination_port");
        return (protocol, sourcePort, destinationPort);
    }

    private static int ReadRequiredPort(JsonElement section, string propertyName)
    {
        var portElement = GetProperty(section, propertyName);
        if (portElement.ValueKind != JsonValueKind.Number ||
            !portElement.TryGetInt32(out var port) ||
            port is < 1 or > 65535)
        {
            throw Malformed($"Layer4 {propertyName} must be an integer between 1 and 65535.");
        }
        return port;
    }

    private static EgressFlowVerdict ParseVerdict(string? verdict) =>
        verdict switch
        {
            "FORWARDED" => EgressFlowVerdict.Allowed,
            "DROPPED" => EgressFlowVerdict.Denied,
            _ => throw Malformed($"Verdict '{verdict ?? "<missing>"}' is not supported.")
        };

    private static void VerifyPolicyVerdictEventType(LogsTableRow row)
    {
        using var eventTypeDoc = ParseRequiredJsonObject(row, "EventType");
        var root = eventTypeDoc.RootElement;
        EnsureUniqueProperties(root, "EventType");

        var typeElement = GetProperty(root, "type");
        if (typeElement.ValueKind != JsonValueKind.Number || !typeElement.TryGetInt32(out var eventType))
            throw Malformed("EventType.type must be an integer.");

        if (eventType != PolicyVerdictEventType)
            throw new ActivationEgressEvidenceException(
                "binding_mismatch",
                $"Expected policy verdict EventType.type {PolicyVerdictEventType}, but observed {eventType}.");
    }

    private static bool? ReadNullableReplyFlag(LogsTableRow row)
    {
        var value = row["Reply"];
        return value switch
        {
            null => null,
            bool flag => flag,
            _ => throw Malformed("Reply must be a boolean or null.")
        };
    }

    private static long ReadRequiredInt64(LogsTableRow row, string columnName)
    {
        var value = row[columnName];
        return value switch
        {
            int intValue => intValue,
            long longValue => longValue,
            _ => throw Malformed($"{columnName} is missing or not an integer.")
        };
    }

    private static JsonDocument ParseRequiredJsonObject(LogsTableRow row, string columnName)
    {
        var raw = row[columnName];
        var bytes = raw switch
        {
            BinaryData data => data.ToMemory(),
            string text => Encoding.UTF8.GetBytes(text),
            JsonElement element => Encoding.UTF8.GetBytes(element.GetRawText()),
            _ => ReadOnlyMemory<byte>.Empty
        };
        if (bytes.IsEmpty)
            throw Malformed($"{columnName} is missing.");

        try
        {
            var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                document.Dispose();
                throw Malformed($"{columnName} must be a JSON object.");
            }
            return document;
        }
        catch (JsonException exception)
        {
            throw new ActivationEgressEvidenceException(
                "malformed_row",
                $"The ContainerNetworkLogs column {columnName} contains invalid JSON.",
                exception);
        }
    }

    private static void EnsureUniqueProperties(JsonElement obj, string context)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in obj.EnumerateObject())
        {
            if (!seen.Add(property.Name))
                throw Malformed($"Duplicate or ambiguous field '{property.Name}' in {context}.");
        }
    }

    private static string? ReadLabelValue(string label, string key)
    {
        if (label.Any(char.IsWhiteSpace))
            throw Malformed("AdditionalFlowData source.labels entries cannot contain whitespace.");

        var value = label;
        if (value.StartsWith("k8s:", StringComparison.Ordinal))
            value = value[4..];
        var separator = value.IndexOf('=');
        if (separator < 0)
            return null;

        var labelKey = value[..separator];
        if (!string.Equals(labelKey, key, StringComparison.Ordinal))
            return null;

        var result = value[(separator + 1)..];
        if (string.IsNullOrEmpty(result))
            throw Malformed($"AdditionalFlowData label '{key}' has an empty value.");
        return result;
    }

    private static string? GetStringProperty(JsonElement root, string name)
    {
        var element = GetProperty(root, name);
        return element.ValueKind == JsonValueKind.String ? element.GetString() : null;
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

    private static string RequireText(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw Malformed($"{name} is missing.");
        return value;
    }

    private static ActivationEgressEvidenceException Malformed(string message) =>
        new("malformed_row", $"The ContainerNetworkLogs row is invalid: {message}");

    private static string EscapeKqlString(string value) =>
        value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);

    private static ValidatedRequest ValidateRequest(ActivationEgressEvidenceRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ClusterResourceId) ||
            request.ClusterResourceId.Any(c => c is '"' or '\\' || char.IsControl(c)) ||
            !ResourceIdentifier.TryParse(request.ClusterResourceId, out var clusterId) ||
            clusterId is null ||
            clusterId.ResourceType != "Microsoft.ContainerService/managedClusters")
        {
            throw new ActivationEgressEvidenceException(
                "invalid_request",
                "ClusterResourceId must name an AKS managed cluster without quotes or control characters.");
        }

        if (!Guid.TryParseExact(request.WorkspaceId, "D", out _))
            throw new ActivationEgressEvidenceException(
                "invalid_request",
                "WorkspaceId must be a Log Analytics workspace customer ID.");

        if (!IsDnsLabel(request.Namespace))
            throw new ActivationEgressEvidenceException(
                "invalid_request",
                "Namespace must be a valid Kubernetes namespace.");

        if (!IsPodName(request.PodName))
            throw new ActivationEgressEvidenceException(
                "invalid_request",
                "PodName must be a valid Kubernetes Pod name.");

        if (!IsPodName(request.NodeName))
            throw new ActivationEgressEvidenceException(
                "invalid_request",
                "NodeName must be a valid Kubernetes node name.");

        if (!IPAddress.TryParse(request.SourceIp, out var sourceIp))
            throw new ActivationEgressEvidenceException(
                "invalid_request",
                "SourceIp must be a valid IP address.");

        if (request.SourcePort is < 1 or > 65535)
            throw new ActivationEgressEvidenceException(
                "invalid_request",
                "SourcePort must be between 1 and 65535.");

        if (request.SourceIdentity <= 0)
            throw new ActivationEgressEvidenceException(
                "invalid_request",
                "SourceIdentity must be a positive Cilium security identity.");

        if (string.IsNullOrWhiteSpace(request.AttemptId) ||
            request.AttemptId.Length > 63 ||
            request.AttemptId.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '='))
        {
            throw new ActivationEgressEvidenceException(
                "invalid_request",
                "AttemptId is required and must be a single non-empty label value without whitespace or '='.");
        }

        var windowStartUtc = request.WindowStart.ToUniversalTime();
        var windowEndUtc = request.WindowEnd.ToUniversalTime();
        if (windowEndUtc <= windowStartUtc || windowEndUtc - windowStartUtc > MaxWindowDuration)
            throw new ActivationEgressEvidenceException(
                "invalid_request",
                $"The observation window must be positive and at most {MaxWindowDuration.TotalMinutes:0} minutes.");

        if (!IPAddress.TryParse(request.DestinationAddress, out var destinationIp))
            throw new ActivationEgressEvidenceException(
                "invalid_request",
                "DestinationAddress must be a valid IP address.");

        if (request.DestinationPort is < 1 or > 65535)
            throw new ActivationEgressEvidenceException(
                "invalid_request",
                "DestinationPort must be between 1 and 65535.");

        if (!Enum.IsDefined(request.Protocol))
            throw new ActivationEgressEvidenceException(
                "invalid_request",
                "Protocol must be Tcp or Udp.");

        if (!Enum.IsDefined(request.ExpectedVerdict))
            throw new ActivationEgressEvidenceException(
                "invalid_request",
                "ExpectedVerdict must be Allowed or Denied.");

        ArgumentNullException.ThrowIfNull(request.ExpectedPolicy);
        request.ExpectedPolicy.Validate();

        return new ValidatedRequest(request, sourceIp, destinationIp, windowStartUtc, windowEndUtc);
    }

    private static bool IsDnsLabel(string value) =>
        !string.IsNullOrWhiteSpace(value) &&
        value.Length <= 63 &&
        value[0] is >= 'a' and <= 'z' or >= '0' and <= '9' &&
        value[^1] is >= 'a' and <= 'z' or >= '0' and <= '9' &&
        value.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    private static bool IsPodName(string value) =>
        !string.IsNullOrWhiteSpace(value) &&
        value.Length <= 253 &&
        value[0] is >= 'a' and <= 'z' or >= '0' and <= '9' &&
        value[^1] is >= 'a' and <= 'z' or >= '0' and <= '9' &&
        value.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '.');

    private sealed record ValidatedRequest(
        ActivationEgressEvidenceRequest Request,
        IPAddress SourceIp,
        IPAddress DestinationIp,
        DateTimeOffset WindowStartUtc,
        DateTimeOffset WindowEndUtc);
}
