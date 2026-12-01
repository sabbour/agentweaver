using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agentweaver.Abstractions;
using Agentweaver.AgentRuntime;
using Agentweaver.Identity;
using Xunit;

namespace Agentweaver.Identity.Broker.Tests;

public sealed partial class RuntimeSessionRecoveryTests
{
    [Fact]
    public void CheckpointRecoveryRequiresCacheOrSavedTurnHistory()
    {
        var operationId = Guid.NewGuid();
        var registration = RuntimeCopilotSessionTests.Registration();
        var empty = new RuntimeSessionRecovery(
            new(registration.Binding.ProjectId, registration.Binding.RunId, registration.Binding.SessionId),
            registration.Binding.TenantId,
            null,
            Array.Empty<(string Role, string Content)>())
        {
            JournalEvidence = new(1, new string('a', 64))
        };
        var journal = empty with { Turns = [("user", "saved turn")] };
        var journalWithoutProof = empty with
        {
            Turns = [("user", "saved turn")],
            JournalEvidence = null
        };

        Assert.Equal("runtime_checkpoint_recovery_material_unavailable",
            Assert.Throws<RuntimeAuthorizationException>(() =>
                RuntimeSessionBootstrap.RequireCheckpointRecoveryMaterial(operationId, null)).Code);
        Assert.Equal("runtime_checkpoint_recovery_material_unavailable",
            Assert.Throws<RuntimeAuthorizationException>(() =>
                RuntimeSessionBootstrap.RequireCheckpointRecoveryMaterial(operationId, empty)).Code);
        Assert.Equal("runtime_checkpoint_recovery_material_unavailable",
            Assert.Throws<RuntimeAuthorizationException>(() =>
                RuntimeSessionBootstrap.RequireCheckpointRecoveryMaterial(
                    operationId, journal, RuntimeSessionRecoveryMode.Fresh)).Code);
        Assert.Equal("runtime_checkpoint_recovery_material_unavailable",
            Assert.Throws<RuntimeAuthorizationException>(() =>
                RuntimeSessionBootstrap.RequireCheckpointRecoveryMaterial(
                    operationId, empty, RuntimeSessionRecoveryMode.JournalRebuild)).Code);
        Assert.Equal("runtime_checkpoint_recovery_material_unavailable",
            Assert.Throws<RuntimeAuthorizationException>(() =>
                RuntimeSessionBootstrap.RequireCheckpointRecoveryMaterial(
                    operationId, journalWithoutProof, RuntimeSessionRecoveryMode.JournalRebuild)).Code);

        RuntimeSessionBootstrap.RequireCheckpointRecoveryMaterial(null, null);
        RuntimeSessionBootstrap.RequireCheckpointRecoveryMaterial(operationId, journal);
        RuntimeSessionBootstrap.RequireCheckpointRecoveryMaterial(
            operationId, journal, RuntimeSessionRecoveryMode.JournalRebuild);
    }

    [Fact]
    public void ReplacementCallSequenceRequiresTheCurrentHostRegistrationAndNoCalls()
    {
        var registration = RuntimeCopilotSessionTests.Registration();
        var evidence = new RuntimeHostNativeCallSequenceEvidence(
            Environment.ProcessId, Guid.NewGuid(), registration.RuntimeInstanceId, registration.Revision,
            0, 0, 0, 0);

        Assert.Equal(evidence, evidence.ValidateFor(registration, requireZero: true));
        Assert.Equal("runtime_native_call_sequence_invalid",
            Assert.Throws<RuntimeAuthorizationException>(() =>
                (evidence with { RuntimeInstanceId = Guid.NewGuid() }).ValidateFor(registration)).Code);
        Assert.Equal("runtime_native_call_sequence_invalid",
            Assert.Throws<RuntimeAuthorizationException>(() =>
                (evidence with { SendSequenceAfter = 1 }).ValidateFor(registration, requireZero: true)).Code);
        Assert.Equal("runtime_native_call_sequence_invalid",
            Assert.Throws<RuntimeAuthorizationException>(() =>
                (evidence with { ToolEffectSequenceAfter = 1 }).ValidateFor(registration, requireZero: true)).Code);
    }

    [Theory]
    [InlineData(20000, false)]
    [InlineData(8000, true)]
    public async Task ReplacementPreservesTheRecordedPromptLimitAndRejectsASmallerModelCapacity(
        long supportedAfterRestart, bool reject)
    {
        var registration = RuntimeCopilotSessionTests.Registration();
        registration = registration with
        {
            Binding = registration.Binding with
            {
                MaxPromptTokens = 20000,
                PlacementProviderId = "sandbox",
                EnvironmentLifecycleGeneration = 1,
                EnvironmentLeaseRevision = 1
            }
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        SdkSessionFacts facts;
        await using (var external = new ControlledCopilotRuntime { MaxPromptTokens = 16000 })
        await using (var session = await RuntimeCopilotSessionTests.Factory(external).CreateAsync(
            registration, registration.Binding.ModelSelectionReference!,
            RuntimeCopilotSessionTests.SdkCredential(), _ => Task.CompletedTask, timeout.Token))
            facts = session.Facts;
        Assert.Equal(16000, facts.MaxPromptTokens);
        var recovery = Recovery(registration, facts, NativeArchive("state/events.jsonl", "opaque events"));
        await using var replacement = new ControlledCopilotRuntime { MaxPromptTokens = supportedAfterRestart };
        var replacementRegistration = registration with { RuntimeInstanceId = Guid.NewGuid() };
        var create = RuntimeCopilotSessionTests.Factory(replacement).CreateAsync(
            replacementRegistration,
            registration.Binding.ModelSelectionReference!, RuntimeCopilotSessionTests.SdkCredential(),
            _ => Task.CompletedTask, timeout.Token, recovery);
        if (reject)
        {
            Assert.Equal("runtime_prompt_capacity_changed",
                (await Assert.ThrowsAsync<RuntimeAuthorizationException>(() => create)).Code);
            Assert.DoesNotContain(replacement.Requests, request => request.Method is "session.resume" or "session.create");
        }
        else
        {
            await using var resumed = await create;
            Assert.Equal(RuntimeSessionRecoveryMode.NativeCache, resumed.RecoveryMode);
            Assert.Equal(recovery.Cache?.Material, resumed.ConsumedNativeCacheAcknowledgment);
            Assert.Null(resumed.JournalEvidence);
            Assert.Equal(16000, resumed.Facts.MaxPromptTokens);
            var readinessEvidence = new RuntimeHostRecoveryReceipt(
                1,
                replacementRegistration.RuntimeInstanceId,
                replacementRegistration.Revision,
                replacementRegistration.Binding.ExecutionFence,
                RuntimeHostRecoveryMode.NativeCache,
                resumed.Facts)
            {
                NativeCacheAcknowledgment = recovery.Cache?.Material
            }.ValidateFor(replacementRegistration);
            Assert.Equal(RuntimeHostRecoveryMode.NativeCache, readinessEvidence.RecoveryMode);
            var resume = Assert.Single(replacement.Requests, request => request.Method == "session.resume");
            Assert.Equal(16000, resume.Parameters.GetProperty("modelCapabilities")
                .GetProperty("limits").GetProperty("max_prompt_tokens").GetInt32());
        }
    }

    [Theory]
    [InlineData("effort")]
    [InlineData("model-binding")]
    public async Task RecoveryRejectsAChangedReasoningOrModelBindingBeforeNativeResume(string change)
    {
        var originalBindings = new RuntimeModelBindingsResolver("model-bindings-v1",
            new Dictionary<string, RuntimeModelBinding>
            {
                ["accepted-model-reference"] = new("controlled-model", ModelSourceMode.HostedCopilot)
            });
        var registration = RuntimeCopilotSessionTests.Registration();
        registration = registration with
        {
            Binding = registration.Binding with
            {
                ReasoningEffort = "high",
                ModelBindingPin = originalBindings.Pin(
                    "accepted-model-reference", ModelSourceMode.HostedCopilot, "high")
            }
        };
        var originalRuntime = new ControlledCopilotRuntime();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        SdkSessionFacts facts;
        await using (var original = originalRuntime)
        await using (var session = await new RuntimeCopilotSessionFactory(
            original.Connection,
            Path.GetFullPath(Path.Combine("native-sdk-test", Guid.NewGuid().ToString("N"))),
            originalBindings).CreateAsync(
            registration, registration.Binding.ModelSelectionReference!,
            RuntimeCopilotSessionTests.SdkCredential(), _ => Task.CompletedTask, timeout.Token))
            facts = session.Facts;

        var recovery = Recovery(registration, facts, NativeArchive("state/events.jsonl", "opaque events"));
        var replacementBindings = change == "model-binding"
            ? new RuntimeModelBindingsResolver("model-bindings-v2",
                new Dictionary<string, RuntimeModelBinding>
                {
                    ["accepted-model-reference"] = new("controlled-model", ModelSourceMode.HostedCopilot)
                })
            : originalBindings;
        var replacementPin = replacementBindings.Pin("accepted-model-reference", ModelSourceMode.HostedCopilot,
            change == "effort" ? "low" : "high");
        var replacementRegistration = registration with
        {
            RuntimeInstanceId = Guid.NewGuid(),
            Binding = registration.Binding with
            {
                ReasoningEffort = change == "effort" ? "low" : "high",
                ModelBindingPin = replacementPin
            }
        };
        await using var replacement = new ControlledCopilotRuntime();
        var factory = new RuntimeCopilotSessionFactory(replacement.Connection,
            Path.GetFullPath(Path.Combine("native-sdk-test", Guid.NewGuid().ToString("N"))), replacementBindings);

        var failure = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() => factory.CreateAsync(
            replacementRegistration, registration.Binding.ModelSelectionReference!,
            RuntimeCopilotSessionTests.SdkCredential(), _ => Task.CompletedTask, timeout.Token, recovery));

        Assert.Equal("runtime_recovery_model_binding_mismatch", failure.Code);
        Assert.DoesNotContain(replacement.Requests, request => request.Method is "session.create" or "session.resume");
    }

    [Fact]
    public async Task UnpinnedHostedRouteRecoveryRejectsChangedServerModelMap()
    {
        var originalBindings = new RuntimeModelBindingsResolver("model-bindings-v1",
            new Dictionary<string, RuntimeModelBinding>
            {
                ["accepted-model-reference"] = new("controlled-model", ModelSourceMode.HostedCopilot)
            });
        var registration = RuntimeCopilotSessionTests.Registration() with
        {
            Binding = RuntimeCopilotSessionTests.Registration().Binding with { ReasoningEffort = "medium" }
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        SdkSessionFacts facts;
        await using (var original = new ControlledCopilotRuntime
        {
            ExpectedReasoningEffort = "medium",
            EffectiveReasoningEffort = "medium"
        })
        await using (var session = await new RuntimeCopilotSessionFactory(
            original.Connection,
            Path.GetFullPath(Path.Combine("native-sdk-test", Guid.NewGuid().ToString("N"))),
            originalBindings).CreateAsync(
            registration, registration.Binding.ModelSelectionReference!,
            RuntimeCopilotSessionTests.SdkCredential(), _ => Task.CompletedTask, timeout.Token))
            facts = session.Facts;

        Assert.Null(registration.Binding.ModelBindingPin);
        Assert.NotNull(facts.ResolvedModelBindingPin);
        var recovery = Recovery(registration, facts, NativeArchive("state/events.jsonl", "opaque events"));
        var changedBindings = new RuntimeModelBindingsResolver("model-bindings-v2",
            new Dictionary<string, RuntimeModelBinding>
            {
                ["accepted-model-reference"] = new("controlled-model", ModelSourceMode.HostedCopilot)
            });
        await using var replacement = new ControlledCopilotRuntime
        {
            ExpectedReasoningEffort = "medium",
            EffectiveReasoningEffort = "medium"
        };
        var factory = new RuntimeCopilotSessionFactory(replacement.Connection,
            Path.GetFullPath(Path.Combine("native-sdk-test", Guid.NewGuid().ToString("N"))), changedBindings);

        var failure = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() => factory.CreateAsync(
            registration with { RuntimeInstanceId = Guid.NewGuid() },
            registration.Binding.ModelSelectionReference!, RuntimeCopilotSessionTests.SdkCredential(),
            _ => Task.CompletedTask, timeout.Token, recovery));

        Assert.Equal("runtime_recovery_model_binding_mismatch", failure.Code);
        Assert.DoesNotContain(replacement.Requests, request => request.Method is "session.create" or "session.resume");
    }

    [Fact]
    public async Task JournalRebuildRejectsChangedServerModelMapWhenNativeCacheIsMissing()
    {
        var originalBindings = new RuntimeModelBindingsResolver("model-bindings-v1",
            new Dictionary<string, RuntimeModelBinding>
            {
                ["accepted-model-reference"] = new("controlled-model", ModelSourceMode.HostedCopilot)
            });
        var registration = RuntimeCopilotSessionTests.Registration();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        SdkSessionFacts facts;
        await using (var original = new ControlledCopilotRuntime
        {
            ExpectedReasoningEffort = "high",
            EffectiveReasoningEffort = "high"
        })
        await using (var session = await new RuntimeCopilotSessionFactory(
            original.Connection,
            Path.GetFullPath(Path.Combine("native-sdk-test", Guid.NewGuid().ToString("N"))),
            originalBindings).CreateAsync(
            registration, registration.Binding.ModelSelectionReference!,
            RuntimeCopilotSessionTests.SdkCredential(), _ => Task.CompletedTask, timeout.Token))
            facts = session.Facts;

        var recovery = new RuntimeSessionRecovery(
            new(registration.Binding.ProjectId, registration.Binding.RunId, registration.Binding.SessionId),
            registration.Binding.TenantId,
            null,
            [("user", "previous request"), ("assistant", "previous response")])
        {
            JournalEvidence = new(17, new string('a', 64)),
            PreviousConfigurationBinding = ConfigurationBinding(registration, facts)
        };
        var changedBindings = new RuntimeModelBindingsResolver("model-bindings-v2",
            new Dictionary<string, RuntimeModelBinding>
            {
                ["accepted-model-reference"] = new("controlled-model", ModelSourceMode.HostedCopilot)
            });
        await using var replacement = new ControlledCopilotRuntime
        {
            ExpectedReasoningEffort = "high",
            EffectiveReasoningEffort = "high"
        };
        var factory = new RuntimeCopilotSessionFactory(
            replacement.Connection,
            Path.GetFullPath(Path.Combine("native-sdk-test", Guid.NewGuid().ToString("N"))),
            changedBindings);

        var failure = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() => factory.CreateAsync(
            registration with { RuntimeInstanceId = Guid.NewGuid() },
            registration.Binding.ModelSelectionReference!, RuntimeCopilotSessionTests.SdkCredential(),
            _ => Task.CompletedTask, timeout.Token, recovery));

        Assert.Equal("runtime_recovery_model_binding_mismatch", failure.Code);
        Assert.DoesNotContain(replacement.Requests, request => request.Method is "session.create" or "session.resume");
    }

    [Fact]
    public async Task ConfiguredReasoningEffortIsPreservedByNativeSessionResume()
    {
        var models = new RuntimeModelBindingsResolver("model-bindings-v1",
            new Dictionary<string, RuntimeModelBinding>
            {
                ["accepted-model-reference"] = new("controlled-model", ModelSourceMode.HostedCopilot)
            });
        var registration = RuntimeCopilotSessionTests.Registration();
        registration = registration with
        {
            Binding = registration.Binding with
            {
                ReasoningEffort = "low",
                ModelBindingPin = models.Pin("accepted-model-reference", ModelSourceMode.HostedCopilot, "low")
            }
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        SdkSessionFacts facts;
        await using (var original = new ControlledCopilotRuntime
        {
            ExpectedReasoningEffort = "low",
            EffectiveReasoningEffort = "low"
        })
        await using (var session = await new RuntimeCopilotSessionFactory(
            original.Connection,
            Path.GetFullPath(Path.Combine("native-sdk-test", Guid.NewGuid().ToString("N"))),
            models).CreateAsync(
            registration, registration.Binding.ModelSelectionReference!,
            RuntimeCopilotSessionTests.SdkCredential(), _ => Task.CompletedTask, timeout.Token))
            facts = session.Facts;

        var recovery = Recovery(registration, facts, NativeArchive("state/events.jsonl", "opaque events"));
        await using var replacement = new ControlledCopilotRuntime
        {
            ExpectedReasoningEffort = "low",
            EffectiveReasoningEffort = "low"
        };
        var replacementRegistration = registration with { RuntimeInstanceId = Guid.NewGuid() };
        var factory = new RuntimeCopilotSessionFactory(replacement.Connection,
            Path.GetFullPath(Path.Combine("native-sdk-test", Guid.NewGuid().ToString("N"))), models);
        await using var resumed = await factory.CreateAsync(
            replacementRegistration, registration.Binding.ModelSelectionReference!,
            RuntimeCopilotSessionTests.SdkCredential(), _ => Task.CompletedTask, timeout.Token, recovery);

        Assert.Equal(RuntimeSessionRecoveryMode.NativeCache, resumed.RecoveryMode);
        Assert.Equal("low", resumed.Facts.ReasoningEffort);
        Assert.Equal("low", Assert.Single(replacement.Requests,
            request => request.Method == "session.resume")
            .Parameters.GetProperty("reasoningEffort").GetString());
        Assert.DoesNotContain(replacement.Requests, request => request.Method == "session.create");
    }

    [Fact]
    public void JournalPageDeserializesTheReadOnlyEnvelopeAndTypedTurnPayload()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
        };
        var identity = new SessionIdentity("project", "run", "session");
        var eventId = Guid.NewGuid();
        var content = new SessionObjectReference(new ObjectKey("recorded-turn"), "turn-content", 17);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            events = new[]
            {
                new
                {
                    schemaVersion = 1, eventVersion = 2, eventId, identity, position = 7,
                    occurredAt = DateTimeOffset.UtcNow, kind = SessionEventKind.Turn,
                    payload = (SessionEventPayload)new TurnSessionPayload("user", content),
                    objectReferences = Array.Empty<StoredSessionObjectReference>()
                }
            },
            nextCursor = (string?)null, hasMore = false
        }, options);

        var page = JsonSerializer.Deserialize<SessionEventPage>(bytes, options);

        Assert.NotNull(page);
        var recorded = Assert.Single(page.Events);
        Assert.Equal(identity, recorded.Identity);
        Assert.Equal(eventId, recorded.EventId);
        Assert.Equal(7, recorded.Position);
        Assert.Equal(SessionEventKind.Turn, recorded.Kind);
        Assert.Equal(new TurnSessionPayload("user", content), recorded.Payload);
        Assert.False(page.HasMore);
    }

    [Fact]
    public async Task ActualSdkFilesystemCallbacksCaptureOpaqueFilesAndResumeTheSameLogicalSession()
    {
        var registration = RuntimeCopilotSessionTests.Registration();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        byte[] bytes;
        SdkSessionFacts facts;
        await using (var external = new ControlledCopilotRuntime())
        {
            await using var session = await RuntimeCopilotSessionTests.Factory(external).CreateAsync(
                registration, registration.Binding.ModelSelectionReference!,
                RuntimeCopilotSessionTests.SdkCredential(), _ => Task.CompletedTask, timeout.Token);
            var write = await external.InvokeNativeFilesAsync(
                "sessionFs.writeFile", "state/events.jsonl", "opaque native events\n", timeout.Token);
            Assert.Equal(System.Text.Json.JsonValueKind.Null, write.ValueKind);
            facts = session.Facts;
            bytes = await session.CaptureNativeCacheAsync(timeout.Token);
            using var archive = new ZipArchive(new MemoryStream(bytes));
            using var native = new StreamReader(archive.GetEntry("state/events.jsonl")!.Open());
            Assert.Equal("opaque native events\n", await native.ReadToEndAsync(timeout.Token));
        }

        await using var replacement = new ControlledCopilotRuntime();
        await using var resumed = await RuntimeCopilotSessionTests.Factory(replacement).CreateAsync(
            registration with { RuntimeInstanceId = Guid.NewGuid() }, registration.Binding.ModelSelectionReference!,
            RuntimeCopilotSessionTests.SdkCredential(), _ => Task.CompletedTask, timeout.Token,
            Recovery(registration, facts, bytes));
        Assert.Equal(RuntimeSessionRecoveryMode.NativeCache, resumed.RecoveryMode);
        Assert.Equal(facts.SdkSessionId, resumed.Facts.SdkSessionId);
        Assert.Null(resumed.RecoveryReason);
        Assert.Contains(replacement.Requests, request => request.Method == "session.resume");
        Assert.DoesNotContain(replacement.Requests, request => request.Method == "session.create");
        var read = await replacement.InvokeNativeFilesAsync(
            "sessionFs.readFile", "state/events.jsonl", null, timeout.Token);
        Assert.Equal("opaque native events\n", read.GetProperty("content").GetString());
        Assert.Equal(bytes, await resumed.CaptureNativeCacheAsync(timeout.Token));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("sdk")]
    [InlineData("runtime")]
    [InlineData("model")]
    [InlineData("selection")]
    [InlineData("corrupt")]
    [InlineData("unsafe")]
    [InlineData("unsupported")]
    public async Task LostOrIncompatibleCacheRebuildsNativeContextWithoutReplayingATurn(string change)
    {
        var registration = RuntimeCopilotSessionTests.Registration();
        registration = registration with
        {
            Binding = registration.Binding with
            {
                PlacementProviderId = "sandbox",
                EnvironmentLifecycleGeneration = 1,
                EnvironmentLeaseRevision = 1
            }
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var external = new ControlledCopilotRuntime();
        SdkSessionFacts facts;
        await using (var first = await RuntimeCopilotSessionTests.Factory(external).CreateAsync(
            registration, registration.Binding.ModelSelectionReference!,
            RuntimeCopilotSessionTests.SdkCredential(), _ => Task.CompletedTask, timeout.Token))
            facts = first.Facts;
        var recovery = Recovery(registration, facts, NativeArchive("state/events.jsonl", "opaque events"));
        if (change == "missing")
            recovery = recovery with { Cache = null };
        else if (change == "corrupt")
            recovery = recovery with { Cache = Cache(registration, facts, [1, 2, 3]) };
        else if (change is "unsafe" or "unsupported")
            recovery = recovery with
            {
                Cache = Cache(registration, facts, change == "unsafe"
                    ? NativeArchive("state/events.jsonl", external.SdkCredential)
                    : NativeArchive("../outside", "opaque events"))
            };
        else
        {
            var material = recovery.Cache!.Material;
            var binding = material.Reference.Material!;
            binding = change switch
            {
                "sdk" => binding with { SdkVersion = "other-sdk" },
                "runtime" => binding with { RuntimeVersion = "other-runtime" },
                "model" => binding with { ModelId = "other-model" },
                "selection" => binding with { AcceptedSelectionHash = new string('b', 64) },
                _ => throw new InvalidOperationException()
            };
            recovery = recovery with
            {
                Cache = recovery.Cache with
                {
                    Material = material with { Reference = material.Reference with { Material = binding } }
                }
            };
        }
        await using var replacement = new ControlledCopilotRuntime();
        var replacementRegistration = registration with { RuntimeInstanceId = Guid.NewGuid() };
        if (change is "corrupt" or "unsafe" or "unsupported")
        {
            // Invalid or known-secret material must fail closed instead of degrading into a cache miss.
            var failure = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                RuntimeCopilotSessionTests.Factory(replacement).CreateAsync(
                    replacementRegistration, registration.Binding.ModelSelectionReference!,
                    RuntimeCopilotSessionTests.SdkCredential(), _ => Task.CompletedTask, timeout.Token, recovery));
            Assert.Equal(change == "unsafe" ? "runtime_sdk_cache_contains_credential" :
                "runtime_sdk_cache_invalid", failure.Code);
            Assert.DoesNotContain(replacement.Requests, request =>
                request.Method is "session.resume" or "session.create" or "session.send");
            return;
        }
        await using var rebuilt = await RuntimeCopilotSessionTests.Factory(replacement).CreateAsync(
            replacementRegistration, registration.Binding.ModelSelectionReference!,
            RuntimeCopilotSessionTests.SdkCredential(), _ => Task.CompletedTask, timeout.Token, recovery);
        Assert.Equal(RuntimeSessionRecoveryMode.JournalRebuild, rebuilt.RecoveryMode);
        Assert.NotNull(rebuilt.RecoveryReason);
        Assert.NotNull(rebuilt.JournalEvidence);
        var readinessEvidence = new RuntimeHostRecoveryReceipt(
            1,
            replacementRegistration.RuntimeInstanceId,
            replacementRegistration.Revision,
            replacementRegistration.Binding.ExecutionFence,
            RuntimeHostRecoveryMode.JournalRebuild,
            rebuilt.Facts)
        {
            Journal = new(rebuilt.JournalEvidence.ThroughPosition, rebuilt.JournalEvidence.JournalSha256)
        }.ValidateFor(replacementRegistration);
        Assert.Equal(RuntimeHostRecoveryMode.JournalRebuild, readinessEvidence.RecoveryMode);
        var create = Assert.Single(replacement.Requests, request => request.Method == "session.create");
        Assert.Contains("previous user request", create.Parameters.GetProperty("systemMessage").GetProperty("content").GetString());
        Assert.Contains("previous answer", create.Parameters.GetProperty("systemMessage").GetProperty("content").GetString());
        Assert.DoesNotContain(replacement.Requests, request => request.Method is "session.resume" or "session.send");
    }

    [Fact]
    public async Task NativeCredentialWriteIsRejectedBeforeEnteringTheOpaqueCache()
    {
        var registration = RuntimeCopilotSessionTests.Registration();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var external = new ControlledCopilotRuntime();
        await using var session = await RuntimeCopilotSessionTests.Factory(external).CreateAsync(
            registration, registration.Binding.ModelSelectionReference!,
            RuntimeCopilotSessionTests.SdkCredential(), _ => Task.CompletedTask, timeout.Token);
        var rejection = await external.InvokeNativeFilesAsync(
            "sessionFs.writeFile", "state/config.json", external.SdkCredential, timeout.Token);
        Assert.NotEqual(System.Text.Json.JsonValueKind.Null, rejection.ValueKind);
        Assert.DoesNotContain(external.SdkCredential, rejection.ToString());
        Assert.Equal("runtime_sdk_cache_unavailable",
            (await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                session.CaptureNativeCacheAsync(timeout.Token))).Code);
    }

    [Fact]
    public async Task FreshNativeSessionMapsOnlyItsConfiguredWorkingDirectory()
    {
        var registration = RuntimeCopilotSessionTests.Registration();
        var workingDirectory = Path.Combine(Path.GetTempPath(), "agentweaver-native-workspace",
            Guid.NewGuid().ToString("N"), "workspace");
        var nativeWorkingDirectory = workingDirectory.Replace('\\', '/').TrimStart('/');
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var external = new ControlledCopilotRuntime();
        await using var session = await RuntimeCopilotSessionTests.Factory(
                external, workingDirectory: workingDirectory).CreateAsync(
                registration, registration.Binding.ModelSelectionReference!,
                RuntimeCopilotSessionTests.SdkCredential(), _ => Task.CompletedTask, timeout.Token);

        var stat = await external.InvokeNativeFilesAsync(
            "sessionFs.stat", nativeWorkingDirectory, null, timeout.Token);

        Assert.True(stat.GetProperty("isDirectory").GetBoolean());
        var missingDirectory = await external.InvokeNativeFilesAsync(
            "sessionFs.stat", $"{nativeWorkingDirectory}/missing", null, timeout.Token);
        Assert.False(missingDirectory.GetProperty("isDirectory").GetBoolean(), missingDirectory.GetRawText());
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("/absolute")]
    [InlineData("state/../outside")]
    [InlineData("state\\outside")]
    public void NativeArchiveCannotIntroduceNonCanonicalPaths(string path)
    {
        var files = new RuntimeNativeSessionFiles("protected-credential");
        Assert.Equal("runtime_sdk_cache_invalid",
            Assert.Throws<RuntimeAuthorizationException>(() =>
                files.Restore(NativeArchive(path, "content"))).Code);
    }

    [Fact]
    public void NativeSessionFilesMapOnlyTheConfiguredWorkingDirectory()
    {
        var workingDirectory = Path.Combine(Path.GetTempPath(), "agentweaver-native-workspace", "workspace");
        var files = new RuntimeNativeSessionFiles(["protected-credential"], workingDirectory);

        Assert.Equal("workspace", files.MapWorkingDirectoryPath(workingDirectory));
        Assert.Equal("workspace/subdir/file.txt",
            files.MapWorkingDirectoryPath(Path.Combine(workingDirectory, "subdir", "file.txt")));
        Assert.Equal("tmp/unrelated/path",
            files.MapWorkingDirectoryPath("/tmp/unrelated/path"));
        Assert.Throws<IOException>(() =>
            files.MapWorkingDirectoryPath(Path.Combine(workingDirectory, "..", "outside")));
    }

    [Fact]
    public void NativeSessionFilesKeepWorkingDirectoryMappingAfterCacheRestore()
    {
        var workingDirectory = Path.Combine(Path.GetTempPath(), "agentweaver-native-workspace", "workspace");
        var files = new RuntimeNativeSessionFiles(["protected-credential"], workingDirectory);
        files.Restore(NativeArchive("workspace/state/cache.json", "opaque cache content"));

        Assert.Equal("workspace", files.MapWorkingDirectoryPath(workingDirectory));
        Assert.Equal("workspace/state/cache.json",
            files.MapWorkingDirectoryPath(Path.Combine(workingDirectory, "state", "cache.json")));
        using var archive = new ZipArchive(new MemoryStream(files.Capture()), ZipArchiveMode.Read);
        Assert.Contains(archive.Entries, entry => entry.FullName == "workspace/");
    }

    [Fact]
    public async Task RecoveryKeepsSavedMaterialAndOldReadInactiveAcrossFreshTurnWhileCheckingNewRead()
    {
        var workspaceRoot = Path.Combine(Path.GetTempPath(), "aw-2660-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspaceRoot);
        try
        {
            var interruptedFixture = Path.Combine(workspaceRoot, "interrupted.txt");
            var freshFixture = Path.Combine(workspaceRoot, "fresh.txt");
            var deniedFixture = Path.Combine(workspaceRoot, "denied.txt");
            await File.WriteAllTextAsync(interruptedFixture, "interrupted fixture content");
            await File.WriteAllTextAsync(freshFixture, "fresh fixture content");
            await File.WriteAllTextAsync(deniedFixture, "denied fixture content");

            var registration = RuntimeCopilotSessionTests.Registration();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            const string savedToolResult = "{\"toolCallId\":\"saved-view-call\",\"path\":\"saved.txt\",\"content\":\"saved fixture content\"}";
            byte[] bytes;
            SdkSessionFacts facts;
            var initialRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using (var external = new ControlledCopilotRuntime
            {
                ExpectedAvailableToolsCount = 7,
                ExpectedPermissionDecisionKind = null,
                BeforeTurnResponse = token => initialRelease.Task.WaitAsync(token)
            })
            {
                await using var session = await RuntimeCopilotSessionTests.Factory(
                    external, workingDirectory: workspaceRoot).CreateAsync(
                    registration, registration.Binding.ModelSelectionReference!,
                    RuntimeCopilotSessionTests.SdkCredential(), _ => Task.CompletedTask, timeout.Token,
                    requireActionAuthority: (_, _) => Task.CompletedTask);
                await external.InvokeNativeFilesAsync(
                    "sessionFs.writeFile", "state/events.jsonl", "saved turn history\n", timeout.Token);
                await external.InvokeNativeFilesAsync(
                    "sessionFs.writeFile", "state/saved-tool-results.json", savedToolResult, timeout.Token);

                // Seed an authorized invocation for interrupted-view-call before restart.
                var initialTurn = session.SendTurnAsync("A bounded user request.", timeout.Token, Guid.NewGuid());
                await external.TurnReceived.Task.WaitAsync(timeout.Token);
                try
                {
                    await external.EmitPermissionRequestAsync(new
                    {
                        requestId = "initial-interrupted-hook",
                        resolvedByHook = false,
                        permissionRequest = new
                        {
                            kind = "hook",
                            toolName = "view",
                            toolCallId = "interrupted-view-call",
                            toolArgs = new { path = "interrupted.txt" }
                        }
                    });
                    await external.PermissionDecisionSignal.WaitAsync(timeout.Token);
                    Assert.True(external.PermissionDecisions.TryDequeue(out var initialDecision));
                    Assert.Equal("approve-once", initialDecision.GetProperty("result").GetProperty("kind").GetString());
                }
                finally
                {
                    initialRelease.TrySetResult();
                }
                await initialTurn;
                facts = session.Facts;
                bytes = await session.CaptureNativeCacheAsync(timeout.Token);
            }

            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var authorizedCalls = new List<RuntimeActionRequest>();
            await using var replacement = new ControlledCopilotRuntime
            {
                ExpectedAvailableToolsCount = 7,
                ExpectedPrompt = "Run a fresh turn and read fresh.txt",
                ExpectedPermissionDecisionKind = null,
                BeforeTurnResponse = token => release.Task.WaitAsync(token)
            };
            var replacementRegistration = registration with { RuntimeInstanceId = Guid.NewGuid() };
            await using var resumed = await RuntimeCopilotSessionTests.Factory(
                replacement, workingDirectory: workspaceRoot).CreateAsync(
                replacementRegistration, replacementRegistration.Binding.ModelSelectionReference!,
                RuntimeCopilotSessionTests.SdkCredential(), _ => Task.CompletedTask, timeout.Token,
                Recovery(registration, facts, bytes),
                requireActionAuthority: (request, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    if (request.ToolOwner?.CallId == "denied-view-call")
                        throw new RuntimeAuthorizationException("policy_denied");
                    authorizedCalls.Add(request);
                    return Task.CompletedTask;
                });

            Assert.Equal(RuntimeSessionRecoveryMode.NativeCache, resumed.RecoveryMode);
            var resumeRequest = Assert.Single(replacement.Requests, r => r.Method == "session.resume");
            Assert.False(resumeRequest.Parameters.GetProperty("continuePendingWork").GetBoolean());

            var restoredSavedResult = await replacement.InvokeNativeFilesAsync(
                "sessionFs.readFile", "state/saved-tool-results.json", null, timeout.Token);
            Assert.Equal(savedToolResult, restoredSavedResult.GetProperty("content").GetString());

            var turn = resumed.SendTurnAsync("Run a fresh turn and read fresh.txt", timeout.Token, Guid.NewGuid());
            await replacement.TurnReceived.Task.WaitAsync(timeout.Token);
            try
            {
                // A stale secondary permission from the interrupted call cannot reuse an old approval.
                await replacement.EmitPermissionRequestAsync(new
                {
                    requestId = "stale-interrupted-read",
                    resolvedByHook = false,
                    permissionRequest = new
                    {
                        kind = "read",
                        toolCallId = "interrupted-view-call",
                        path = interruptedFixture,
                        intention = "Read the interrupted file."
                    }
                });
                await replacement.PermissionDecisionSignal.WaitAsync(timeout.Token);
                Assert.True(replacement.PermissionDecisions.TryDequeue(out var staleDecision));
                Assert.NotEqual("approve-once", staleDecision.GetProperty("result").GetProperty("kind").GetString());
                Assert.Empty(authorizedCalls);

                // A new allowed read request runs current workspace and owner checks and is approved once.
                var freshHook = await replacement.InvokeSdkCallbackAsync("hooks.invoke", new
                {
                    sessionId = resumed.Facts.SdkSessionId,
                    hookType = "preToolUse",
                    input = new
                    {
                        sessionId = resumed.Facts.SdkSessionId,
                        timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        cwd = workspaceRoot,
                        toolName = "view",
                        toolArgs = new { path = "fresh.txt" }
                    }
                }, timeout.Token);
                Assert.Equal("defer-to-hook", freshHook.GetProperty("output").GetProperty("permissionDecision").GetString());

                await replacement.EmitPermissionRequestAsync(new
                {
                    requestId = "fresh-read-hook",
                    resolvedByHook = false,
                    permissionRequest = new
                    {
                        kind = "hook",
                        toolName = "view",
                        toolCallId = "fresh-view-call",
                        toolArgs = new { path = "fresh.txt" }
                    }
                });
                await replacement.PermissionDecisionSignal.WaitAsync(timeout.Token);
                Assert.True(replacement.PermissionDecisions.TryDequeue(out var freshDecision));
                Assert.Equal("approve-once", freshDecision.GetProperty("result").GetProperty("kind").GetString());

                // A new denied read request is rejected by current authority.
                var deniedHook = await replacement.InvokeSdkCallbackAsync("hooks.invoke", new
                {
                    sessionId = resumed.Facts.SdkSessionId,
                    hookType = "preToolUse",
                    input = new
                    {
                        sessionId = resumed.Facts.SdkSessionId,
                        timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        cwd = workspaceRoot,
                        toolName = "view",
                        toolArgs = new { path = "denied.txt" }
                    }
                }, timeout.Token);
                Assert.Equal("defer-to-hook", deniedHook.GetProperty("output").GetProperty("permissionDecision").GetString());

                await replacement.EmitPermissionRequestAsync(new
                {
                    requestId = "denied-read-hook",
                    resolvedByHook = false,
                    permissionRequest = new
                    {
                        kind = "hook",
                        toolName = "view",
                        toolCallId = "denied-view-call",
                        toolArgs = new { path = "denied.txt" }
                    }
                });
                await replacement.PermissionDecisionSignal.WaitAsync(timeout.Token);
                Assert.True(replacement.PermissionDecisions.TryDequeue(out var deniedDecision));
                Assert.NotEqual("approve-once", deniedDecision.GetProperty("result").GetProperty("kind").GetString());
            }
            finally
            {
                release.TrySetResult();
            }

            Assert.Equal(replacement.AssistantResponse, await turn);
            var authorized = Assert.Single(authorizedCalls);
            Assert.Equal("tool.read", authorized.ActionId);
            Assert.Equal("fresh-view-call", authorized.ToolOwner?.CallId);

            var savedAfterTurn = await replacement.InvokeNativeFilesAsync(
                "sessionFs.readFile", "state/saved-tool-results.json", null, timeout.Token);
            Assert.Equal(savedToolResult, savedAfterTurn.GetProperty("content").GetString());
        }
        finally
        {
            if (Directory.Exists(workspaceRoot))
                Directory.Delete(workspaceRoot, recursive: true);
        }
    }

    private static RuntimeSessionRecovery Recovery(
        RuntimeRegistration registration, SdkSessionFacts facts, byte[] bytes)
    {
        var cache = Cache(registration, facts, bytes);
        return new(new(registration.Binding.ProjectId, registration.Binding.RunId, registration.Binding.SessionId),
            registration.Binding.TenantId, cache,
            [("user", "previous user request"), ("assistant", "previous answer")])
        {
            JournalEvidence = new(17, new string('a', 64)),
            PreviousModelBinding = cache.Material.Reference.Material
        };
    }

    private static SessionMaterialBinding ConfigurationBinding(
        RuntimeRegistration registration, SdkSessionFacts facts) =>
        new(1, SessionMaterialKind.RuntimeConfiguration, registration.Binding.TenantId, new string('b', 64),
            registration.RuntimeInstanceId, registration.Revision, registration.Binding.ExecutionFence,
            registration.Binding.AcceptedSelectionHash, facts.SdkVersion, facts.RuntimeVersion,
            facts.ModelSelectionReference, facts.ModelId)
        {
            MaxPromptTokens = facts.MaxPromptTokens,
            ReasoningEffort = facts.ReasoningEffort,
            ModelBindingPin = facts.ModelBindingPin,
            ResolvedModelBindingPin = facts.ResolvedModelBindingPin
        };

    private static SessionMaterialReadResult Cache(
        RuntimeRegistration registration, SdkSessionFacts facts, byte[] bytes) =>
        new(new(1, new(registration.Binding.ProjectId, registration.Binding.RunId, registration.Binding.SessionId),
            Guid.NewGuid(), 3,
            new(new ObjectKey("recorded-native-cache"), "runtime-sdk-cache", bytes.Length)
            {
                Material = new(1, SessionMaterialKind.SdkCache, registration.Binding.TenantId,
                    RuntimeContractValidation.Hash(bytes), registration.RuntimeInstanceId,
                    registration.Revision, registration.Binding.ExecutionFence,
                    registration.Binding.AcceptedSelectionHash, facts.SdkVersion, facts.RuntimeVersion,
                    facts.ModelSelectionReference, facts.ModelId)
                {
                    MaxPromptTokens = facts.MaxPromptTokens,
                    ReasoningEffort = facts.ReasoningEffort,
                    ModelBindingPin = facts.ModelBindingPin,
                    ResolvedModelBindingPin = facts.ResolvedModelBindingPin
                }
            }), bytes);

    private static byte[] NativeArchive(string path, string content)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        using (var writer = new StreamWriter(archive.CreateEntry(path, CompressionLevel.NoCompression).Open(),
                   new UTF8Encoding(false)))
            writer.Write(content);
        return buffer.ToArray();
    }
}
