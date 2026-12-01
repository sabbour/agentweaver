using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using GitHub.Copilot;
using Xunit;

namespace Agentweaver.Identity.Broker.Tests;

// Controls only the external SDK transport, catalog and native events.
internal sealed class ControlledCopilotRuntime : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop;
    private readonly Task _server;
    private readonly string _connectionToken = Guid.NewGuid().ToString("N");
    private readonly SemaphoreSlim _writes = new(1, 1);
    private TcpClient? _socket;
    private NetworkStream? _stream;
    private string? _sessionId;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _nativeFileRequests = [];
    private Task? _turnOutput;
    private Task? _abortOutput;
    private CancellationTokenSource? _turnStop;
    private readonly List<JsonElement> _durableEvents = [];
    private readonly object _eventsLock = new();

    public ControlledCopilotRuntime(TimeSpan? lifetime = null)
    {
        _stop = new CancellationTokenSource(lifetime ?? TimeSpan.FromMinutes(2));
        _listener.Start();
        _server = ServeAsync();
    }

    public ConcurrentQueue<(string Method, JsonElement Parameters)> Requests { get; } = [];
    public Action<string>? RequestObserved { get; set; }
    public Action<string, TimeSpan>? RequestCompleted { get; set; }
    public string ModelId { get; set; } = "controlled-model";
    public string RuntimeVersion { get; set; } = "controlled-runtime-v1";
    public string SdkCredential { get; set; } = "ghu_external-sdk-credential";
    public string AssistantResponse { get; set; } = "controlled response";
    public string ExpectedPrompt { get; set; } = "A bounded user request.";
    public string? EffectiveModelId { get; set; }
    public long? MaxPromptTokens { get; set; } = 200000;
    public bool SupportsReasoningEffort { get; set; } = true;
    public string[] SupportedReasoningEfforts { get; set; } = ["low", "medium", "high", "xhigh"];
    public string ExpectedReasoningEffort { get; set; } = "high";
    public string? EffectiveReasoningEffort { get; set; }
    public Func<CancellationToken, Task>? BeforeModelCatalogResponse { get; set; }
    public bool IncompleteNativeEventRange { get; set; }
    public bool AdvanceNativeEventCursorOnRead { get; set; }
    public string? NativeEventCursorStatusOverride { get; set; }
    public Action? BeforeEffectiveModelResponse { get; set; }
    public Func<CancellationToken, Task>? BeforeStatusResponse { get; set; }
    public bool EmitUsageAfterCreate { get; set; } = true;
    public bool Byok { get; set; }
    public int ExpectedAvailableToolsCount { get; set; }
    public Func<CancellationToken, Task>? BeforeTurnResponse { get; set; }
    public Func<CancellationToken, Task>? AfterNativeCompletionReceipt { get; set; }
    public Func<CancellationToken, Task>? BeforeAbortIdle { get; set; }
    public bool AbortSucceeds { get; set; } = true;
    public string? LateAbortAssistantContent { get; set; }
    public bool PersistNativeSessionState { get; set; }
    public bool EmitNativeCompletionReceipt { get; set; }
    public bool EmitUsageWithTurn { get; set; }
    public Guid NativeUsageEventId { get; private set; }
    public Guid NativeMessageId { get; private set; }
    public Guid NativeTurnEndEventId { get; private set; }
    public Guid NativeCompletionReceiptEventId { get; private set; }
    public string CurrentNativeEventCursor
    {
        get
        {
            lock (_eventsLock)
                return $"controlled-cursor-{_durableEvents.Count}";
        }
    }
    public Func<Task>? BeforeNativeFileResponse { get; set; }
    public Action? NativeFileResponseHandled { get; set; }
    public TaskCompletionSource TurnReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource AbortAcknowledged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<JsonElement> PermissionResponded { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource PermissionDecisionHandled { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string? ExpectedPermissionDecisionKind { get; set; } = "approve-once";
    public ConcurrentQueue<JsonElement> PermissionDecisions { get; } = [];
    public SemaphoreSlim PermissionDecisionSignal { get; } = new(0);
    public Guid UsageEventId { get; } = Guid.NewGuid();
    public DateTimeOffset UsageTimestamp { get; } = DateTimeOffset.UtcNow;
    public RuntimeConnection Connection => RuntimeConnection.ForUri(
        $"127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}", _connectionToken);

    public async Task<JsonElement> InvokeNativeFilesAsync(
        string method, string path, string? content, CancellationToken cancellationToken)
        => await InvokeSdkCallbackAsync(method, new { sessionId = _sessionId, path, content }, cancellationToken);

    public async Task<JsonElement> InvokeSdkCallbackAsync(
        string method, object parameters, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var id = "native-files-" + Guid.NewGuid().ToString("N");
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(_nativeFileRequests.TryAdd(id, completion));
        using var registration = cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
        var sent = false;
        try
        {
            await WriteAsync(new
            {
                jsonrpc = "2.0",
                id,
                method,
                @params = parameters
            });
            sent = true;
            return await completion.Task;
        }
        finally
        {
            // Keep sent IDs registered until a late peer response is consumed.
            if (!sent)
                _nativeFileRequests.TryRemove(id, out _);
        }
    }

    public async Task EmitUsageAsync(
        object data, string? agentId = null, Guid? eventId = null, DateTimeOffset? timestamp = null)
    {
        await WriteAsync(new
        {
            jsonrpc = "2.0",
            method = "session.event",
            @params = new
            {
                sessionId = _sessionId ?? throw new InvalidOperationException("No native session exists."),
                @event = new
                {
                    type = "assistant.usage",
                    id = eventId ?? UsageEventId,
                    timestamp = timestamp ?? UsageTimestamp,
                    parentId = (Guid?)null,
                    agentId,
                    data
                }
            }
        });
    }

    public Task EmitUsageCheckpointAsync(Guid eventId, int sequence) =>
        EmitNativeEventAsync("session.usage_checkpoint", eventId, new
        {
            totalNanoAiu = (double)sequence,
            usageAccountingWatermarks = new Dictionary<string, int>
            {
                ["controlled-native-session"] = sequence
            }
        });

    public async Task<JsonElement> RequestReadPermissionAsync(CancellationToken cancellationToken)
    {
        await WriteAsync(new
        {
            jsonrpc = "2.0",
            method = "session.event",
            @params = new
            {
                sessionId = _sessionId,
                @event = new
                {
                    type = "permission.requested",
                    id = Guid.NewGuid(),
                    timestamp = DateTimeOffset.UtcNow,
                    parentId = (Guid?)null,
                    agentId = (string?)null,
                    data = new
                    {
                        requestId = "read-permission",
                        permissionRequest = new
                        {
                            kind = "read",
                            intention = "Read the workspace file.",
                            path = "/workspace/readme.txt"
                        }
                    }
                }
            }
        });
        return await PermissionResponded.Task.WaitAsync(cancellationToken);
    }

    public async Task EmitPermissionRequestAsync(object data)
    {
        await WriteAsync(new
        {
            jsonrpc = "2.0",
            method = "session.event",
            @params = new
            {
                sessionId = _sessionId ?? throw new InvalidOperationException("No native session exists."),
                @event = new
                {
                    type = "permission.requested",
                    id = Guid.NewGuid(),
                    timestamp = DateTimeOffset.UtcNow,
                    parentId = (Guid?)null,
                    agentId = (string?)null,
                    data
                }
            }
        });
    }

    private async Task EmitAssistantAsync(string content)
    {
        var sessionId = _sessionId ?? throw new InvalidOperationException("No native session exists.");
        await WriteAsync(new
        {
            jsonrpc = "2.0",
            method = "session.event",
            @params = new
            {
                sessionId,
                @event = new
                {
                    type = "assistant.message",
                    id = Guid.NewGuid(),
                    timestamp = DateTimeOffset.UtcNow,
                    parentId = (Guid?)null,
                    agentId = (string?)null,
                    data = new { messageId = Guid.NewGuid(), content }
                }
            }
        });
    }

    private async Task EmitIdleAsync()
    {
        await WriteAsync(new
        {
            jsonrpc = "2.0",
            method = "session.event",
            @params = new
            {
                sessionId = _sessionId,
                @event = new
                {
                    type = "session.idle",
                    id = Guid.NewGuid(),
                    timestamp = DateTimeOffset.UtcNow,
                    parentId = (Guid?)null,
                    agentId = (string?)null,
                    data = new { }
                }
            }
        });
    }

    public object UsageData(string? model = null, string? initiator = null) => new
    {
        model = model ?? ModelId,
        initiator,
        inputTokens = 17,
        outputTokens = 11,
        cacheReadTokens = 7,
        cacheWriteTokens = 5,
        reasoningTokens = 3,
        duration = 12.5,
        copilotUsage = Byok ? null : new { totalNanoAiu = 1234567.25 }
    };

    private async Task ServeAsync()
    {
        try
        {
            _socket = await _listener.AcceptTcpClientAsync(_stop.Token);
            _stream = _socket.GetStream();
            while (await ReadAsync(_stream, _stop.Token) is { } message)
            {
                using (message)
                {
                    var root = message.RootElement;
                    if (!root.TryGetProperty("id", out var id))
                        continue;
                    if (!root.TryGetProperty("method", out var methodName))
                    {
                        if (BeforeNativeFileResponse is not null)
                            await BeforeNativeFileResponse();
                        Assert.True(_nativeFileRequests.TryRemove(id.GetString()!, out var completion));
                        if (root.TryGetProperty("error", out var failure))
                            completion.TrySetException(new InvalidOperationException(failure.ToString()));
                        else
                            completion.TrySetResult(root.GetProperty("result").Clone());
                        NativeFileResponseHandled?.Invoke();
                        continue;
                    }
                    var method = methodName.GetString()!;
                    var requestElapsed = System.Diagnostics.Stopwatch.StartNew();
                    var parameters = root.TryGetProperty("params", out var supplied)
                        ? supplied : JsonSerializer.SerializeToElement(new { });
                    if (parameters.ValueKind == JsonValueKind.Array && parameters.GetArrayLength() > 0)
                        parameters = parameters[0];
                    Requests.Enqueue((method, parameters.Clone()));
                    RequestObserved?.Invoke(method);
                    Console.WriteLine($"Controlled native SDK {DateTimeOffset.UtcNow:O}: {method} received.");
                    object result;
                    switch (method)
                    {
                        case "connect":
                            Assert.Equal(_connectionToken, parameters.GetProperty("token").GetString());
                            result = new { ok = true, protocolVersion = 3, version = RuntimeVersion };
                            break;
                        case "sessionFs.setProvider":
                            Assert.Equal("state", parameters.GetProperty("sessionStatePath").GetString());
                            Assert.Equal("posix", parameters.GetProperty("conventions").GetString());
                            Assert.False(parameters.GetProperty("capabilities").GetProperty("sqlite").GetBoolean());
                            result = new { success = true };
                            break;
                        case "models.list":
                            Assert.False(Byok);
                            Assert.Equal(SdkCredential, parameters.GetProperty("gitHubToken").GetString());
                            if (BeforeModelCatalogResponse is not null)
                                await BeforeModelCatalogResponse(_stop.Token);
                            result = new
                            {
                                models = new[]
                                {
                                    new
                                    {
                                        id = ModelId, name = "Controlled catalog model",
                                        capabilities = new
                                        {
                                            limits = new { max_prompt_tokens = MaxPromptTokens },
                                            supports = new { reasoningEffort = SupportsReasoningEffort }
                                        },
                                        supportedReasoningEfforts = SupportedReasoningEfforts,
                                        policy = new { state = "enabled" },
                                        billing = new { multiplier = 2.5 }
                                    }
                                }
                            };
                            break;
                        case "status.get":
                            if (BeforeStatusResponse is not null)
                                await BeforeStatusResponse(_stop.Token);
                            result = new { version = RuntimeVersion, protocolVersion = 3 };
                            break;
                        case "session.create":
                        case "session.resume":
                            _sessionId = parameters.GetProperty("sessionId").GetString();
                            Assert.Equal(ModelId, parameters.GetProperty("model").GetString());
                            Assert.Equal(ExpectedReasoningEffort,
                                parameters.GetProperty("reasoningEffort").GetString());
                            if (Byok)
                            {
                                Assert.False(parameters.TryGetProperty("gitHubToken", out var githubToken) &&
                                    githubToken.ValueKind != JsonValueKind.Null);
                                Assert.Equal(SdkCredential,
                                    parameters.GetProperty("provider").GetProperty("apiKey").GetString());
                            }
                            else
                            {
                                Assert.Equal(SdkCredential, parameters.GetProperty("gitHubToken").GetString());
                                Assert.False(parameters.TryGetProperty("provider", out var provider) &&
                                    provider.ValueKind != JsonValueKind.Null);
                            }
                            Assert.False(parameters.GetProperty("enableConfigDiscovery").GetBoolean());
                            Assert.False(parameters.GetProperty("enableSessionStore").GetBoolean());
                            Assert.Equal("off", parameters.GetProperty("remoteSession").GetString());
                            Assert.Equal(ExpectedAvailableToolsCount, parameters.GetProperty("availableTools").GetArrayLength());
                            if (method == "session.resume")
                                Assert.False(parameters.GetProperty("continuePendingWork").GetBoolean());
                            result = new { sessionId = _sessionId };
                            break;
                        case "session.model.getCurrent":
                            BeforeEffectiveModelResponse?.Invoke();
                            result = new
                            {
                                modelId = EffectiveModelId ?? ModelId,
                                reasoningEffort = EffectiveReasoningEffort ?? ExpectedReasoningEffort
                            };
                            break;
                        case "session.send":
                            Assert.Equal(ExpectedPrompt, parameters.GetProperty("prompt").GetString());
                            _turnStop?.Dispose();
                            _turnStop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                            NativeMessageId = Guid.NewGuid();
                            TurnReceived.TrySetResult();
                            result = new { messageId = NativeMessageId.ToString("D") };
                            break;
                        case "session.eventLog.tail":
                            lock (_eventsLock)
                                result = new { cursor = $"controlled-cursor-{_durableEvents.Count}" };
                            break;
                        case "session.eventLog.read":
                            Assert.False(parameters.GetProperty("includeEphemeral").GetBoolean());
                            Assert.Equal("all", parameters.GetProperty("agentScope").GetString());
                            var cursor = parameters.GetProperty("cursor").GetString()!;
                            var offset = int.Parse(cursor["controlled-cursor-".Length..], CultureInfo.InvariantCulture);
                            var maximum = parameters.GetProperty("max").GetInt32();
                            lock (_eventsLock)
                            {
                                var page = _durableEvents.Skip(offset).Take(maximum).ToArray();
                                result = new
                                {
                                    cursor = $"controlled-cursor-{offset + page.Length + (AdvanceNativeEventCursorOnRead ? 1 : 0)}",
                                    cursorStatus = NativeEventCursorStatusOverride ?? "ok",
                                    events = page,
                                    hasMore = IncompleteNativeEventRange ||
                                        offset + page.Length < _durableEvents.Count
                                };
                            }
                            break;
                        case "session.abort":
                            if (AbortSucceeds)
                            {
                                await _turnStop!.CancelAsync();
                                if (_turnOutput is not null)
                                    await _turnOutput;
                            }
                            result = new { success = AbortSucceeds };
                            break;
                        case "session.permissions.handlePendingPermissionRequest":
                            Assert.Equal(_sessionId, parameters.GetProperty("sessionId").GetString());
                            Assert.False(string.IsNullOrWhiteSpace(parameters.GetProperty("requestId").GetString()));
                            if (ExpectedPermissionDecisionKind is not null)
                                Assert.Equal(ExpectedPermissionDecisionKind,
                                    parameters.GetProperty("result").GetProperty("kind").GetString());
                            PermissionDecisions.Enqueue(parameters.Clone());
                            if (parameters.GetProperty("requestId").GetString() == "read-permission")
                                PermissionResponded.TrySetResult(parameters.Clone());
                            result = new { success = true, applied = true };
                            break;
                        case "session.options.update":
                            Assert.True(parameters.GetProperty("skipCustomInstructions").GetBoolean());
                            Assert.True(parameters.GetProperty("customAgentsLocalOnly").GetBoolean());
                            Assert.False(parameters.GetProperty("coauthorEnabled").GetBoolean());
                            Assert.False(parameters.GetProperty("manageScheduleEnabled").GetBoolean());
                            Assert.Equal(0, parameters.GetProperty("installedPlugins").GetArrayLength());
                            result = new { };
                            break;
                        case "session.destroy":
                            if (_turnStop is not null)
                                await _turnStop.CancelAsync();
                            result = new { success = true };
                            break;
                        case "session.detach":
                            Assert.Equal(_sessionId, parameters.GetProperty("sessionId").GetString());
                            result = new { success = true };
                            break;
                        default:
                            throw new InvalidOperationException(
                                $"Unexpected actual SDK method: {method}; params: {parameters.GetRawText()}");
                    }
                    await WriteAsync(new { jsonrpc = "2.0", id = id.Clone(), result });
                    RequestCompleted?.Invoke(method, requestElapsed.Elapsed);
                    Console.WriteLine($"Controlled native SDK {DateTimeOffset.UtcNow:O}: {method} response completed.");
                    if (method == "session.permissions.handlePendingPermissionRequest")
                    {
                        PermissionDecisionHandled.TrySetResult();
                        PermissionDecisionSignal.Release();
                    }
                    if (method == "session.create" && EmitUsageAfterCreate)
                        await EmitUsageAsync(UsageData());
                    if (method == "session.send")
                        _turnOutput = CompleteTurnAsync(AssistantResponse, _turnStop!.Token);
                    if (method == "session.abort" && AbortSucceeds)
                    {
                        AbortAcknowledged.TrySetResult();
                        _abortOutput = CompleteAbortAsync();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
        finally
        {
            _socket?.Dispose();
            Console.WriteLine($"Controlled native SDK {DateTimeOffset.UtcNow:O}: transport server stopped.");
        }
    }

    private async Task CompleteTurnAsync(string answer, CancellationToken cancellationToken)
    {
        try
        {
            if (EmitNativeCompletionReceipt)
            {
                await EmitNativeEventAsync("user.message", NativeMessageId, new { content = ExpectedPrompt });
                await EmitNativeEventAsync("assistant.turn_start", Guid.NewGuid(),
                    new { turnId = "controlled-native-turn", model = ModelId });
            }
            if (BeforeTurnResponse is not null)
                await BeforeTurnResponse(cancellationToken);
            if (PersistNativeSessionState)
            {
                var result = await InvokeNativeFilesAsync("sessionFs.writeFile", "state/events.jsonl",
                    JsonSerializer.Serialize(new { sessionId = _sessionId, nativeAssistantContent = answer }),
                    cancellationToken);
                Assert.Equal(JsonValueKind.Null, result.ValueKind);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (EmitUsageWithTurn)
            {
                NativeUsageEventId = Guid.NewGuid();
                await EmitNativeEventAsync("assistant.usage", NativeUsageEventId, UsageData());
            }
            await EmitAssistantAsync(answer);
            if (EmitNativeCompletionReceipt)
            {
                NativeTurnEndEventId = Guid.NewGuid();
                NativeCompletionReceiptEventId = Guid.NewGuid();
                await EmitNativeEventAsync("assistant.turn_end", NativeTurnEndEventId,
                    new { turnId = "controlled-native-turn", model = ModelId });
                await EmitNativeEventAsync("session.completion_receipt", NativeCompletionReceiptEventId, new
                {
                    schemaVersion = 1,
                    attempt = 1,
                    sourceEventId = NativeTurnEndEventId.ToString("D"),
                    eventRange = new
                    {
                        startEventId = NativeMessageId.ToString("D"),
                        endEventId = NativeTurnEndEventId.ToString("D")
                    },
                    stopReason = "natural",
                    successfulToolCount = 0,
                    failedToolCount = 0
                });
                if (AfterNativeCompletionReceipt is not null)
                    await AfterNativeCompletionReceipt(cancellationToken);
            }
            await EmitIdleAsync();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task CompleteAbortAsync()
    {
        if (BeforeAbortIdle is not null)
            await BeforeAbortIdle(_stop.Token);
        if (LateAbortAssistantContent is not null)
            await EmitAssistantAsync(LateAbortAssistantContent);
        await EmitIdleAsync();
    }

    private Task EmitNativeEventAsync(string type, Guid id, object data) =>
        WriteAsync(new
        {
            jsonrpc = "2.0",
            method = "session.event",
            @params = new
            {
                sessionId = _sessionId,
                @event = new
                {
                    type,
                    id,
                    timestamp = DateTimeOffset.UtcNow,
                    parentId = (Guid?)null,
                    agentId = (string?)null,
                    data
                }
            }
        });

    private async Task WriteAsync(object message)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(message);
        using (var document = JsonDocument.Parse(payload))
        {
            var root = document.RootElement;
            if (root.TryGetProperty("method", out var method) && method.GetString() == "session.event")
            {
                lock (_eventsLock)
                    _durableEvents.Add(root.GetProperty("params").GetProperty("event").Clone());
            }
        }
        var header = Encoding.ASCII.GetBytes($"Content-Length: {payload.Length}\r\n\r\n");
        await _writes.WaitAsync(_stop.Token);
        try
        {
            var stream = _stream ?? throw new InvalidOperationException("No native connection exists.");
            await stream.WriteAsync(header, _stop.Token);
            await stream.WriteAsync(payload, _stop.Token);
            await stream.FlushAsync(_stop.Token);
        }
        finally
        {
            _writes.Release();
        }
    }

    private static async Task<JsonDocument?> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new StringBuilder();
        var single = new byte[1];
        while (header.Length < 128 && !header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (await stream.ReadAsync(single, cancellationToken) == 0)
                return null;
            header.Append((char)single[0]);
        }
        var text = header.ToString();
        if (!text.StartsWith("Content-Length: ", StringComparison.Ordinal) ||
            !text.EndsWith("\r\n\r\n", StringComparison.Ordinal))
            throw new InvalidOperationException("Malformed actual SDK frame.");
        var length = int.Parse(text[16..^4], CultureInfo.InvariantCulture);
        if (length <= 0 || length > 65536)
            throw new InvalidOperationException("Unbounded actual SDK frame.");
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken);
        return JsonDocument.Parse(payload);
    }

    public async ValueTask DisposeAsync()
    {
        Console.WriteLine($"Controlled native SDK {DateTimeOffset.UtcNow:O}: transport disposal begin.");
        await _stop.CancelAsync();
        _listener.Stop();
        try
        {
            await _server;
            if (_turnOutput is not null)
            {
                try
                {
                    await _turnOutput;
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                }
            }
            if (_abortOutput is not null)
            {
                try
                {
                    await _abortOutput;
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                }
            }
            foreach (var request in _nativeFileRequests.Values)
                request.TrySetCanceled(_stop.Token);
            _nativeFileRequests.Clear();
        }
        finally
        {
            _socket?.Dispose();
            _turnStop?.Dispose();
            _writes.Dispose();
            _stop.Dispose();
            Console.WriteLine($"Controlled native SDK {DateTimeOffset.UtcNow:O}: transport disposal completed.");
        }
    }
}
