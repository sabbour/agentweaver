using System.Collections.Immutable;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agentweaver.Abstractions;
using Agentweaver.EventsAndSessions;
using Agentweaver.Identity;
using Agentweaver.Providers;
using Agentweaver.Telemetry;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using NpgsqlTypes;
using OpenIddict.Abstractions;
using OpenIddict.Validation.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;
using Xunit;

namespace Agentweaver.EventsAndSessions.Tests;

[Collection("Sessions PostgreSQL")]
public sealed class SessionsJournalPostgresTests : IAsyncLifetime
{
    private readonly SessionsPostgresFixture _fixture;
    private readonly string _schema = "sessions_" + Guid.NewGuid().ToString("N");
    private readonly ClaimsPrincipal _owner = Principal("project-1", "run-1");
    private PostgresSessionsProviderOptions _options = null!;
    private NativePostgresMessagingProviderOptions _messagingOptions = null!;
    private PostgresSessionsJournal _journal = null!;
    private SessionsProviderBindingService _bindingService = null!;
    private ProviderCatalog _catalog = null!;
    private ProviderResolver _resolver = null!;
    private NativePostgresMessagingProvider _messagingProvider = null!;
    private PostgresAddressedMessageStore _messages = null!;
    private SessionProviderBinding _binding = null!;

    public SessionsJournalPostgresTests(SessionsPostgresFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        _options = new PostgresSessionsProviderOptions(
            "resource-1", _fixture.DatabaseName, 4, _schema, "options-v1", PollIntervalMilliseconds: 50);
        _messagingOptions = new NativePostgresMessagingProviderOptions("messaging-options-v1");
        await EventsAndSessionsMigrator.MigrateAsync(_fixture.DataSource, _schema);
        _journal = new PostgresSessionsJournal(_fixture.DataSource, _options);
        var provider = new NativePostgresSessionsProvider();
        var registration = provider.CreateRegistration(_options);
        _messagingProvider = new NativePostgresMessagingProvider();
        var messagingRegistration = _messagingProvider.CreateRegistration(_messagingOptions);
        _catalog = Assert.IsType<ProviderCatalog>(ProviderCatalog.Create(
            [registration, messagingRegistration],
            [
                new ProviderSelection(ProviderSeam.Sessions, NativePostgresSessionsProvider.ProviderId),
                new ProviderSelection(ProviderSeam.Messaging, NativePostgresMessagingProvider.ProviderId)
            ],
            []).Value);
        _resolver = new ProviderResolver(_catalog);
        _bindingService = new SessionsProviderBindingService(
            provider, _catalog, _resolver, _options, _fixture.DataSource, _journal);
        _binding = await _bindingService.ResolveAndPinAsync(_owner);
        await _journal.CreateSessionAsync(_owner, "session-1", _binding);
        _messages = NewMessageStore();
    }

    public async Task DisposeAsync()
    {
        await using var connection = await _fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{_schema}\" CASCADE", connection);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task ProducedRunCaptureUsesTypedJournalProvenanceAndIdempotentReplay()
    {
        var principal = CaptureOwnerPrincipal();
        var payload = CapturePayload();
        var persistCount = 0;
        var validationCount = 0;
        Task Persist(CancellationToken _) { persistCount++; return Task.CompletedTask; }
        Task Validate(CancellationToken _) { validationCount++; return Task.CompletedTask; }

        var first = await _journal.AppendProducedRunCaptureAsync(
            principal, "session-1", payload, Persist, Validate, CancellationToken.None);
        Assert.False(first.IsDuplicate);
        Assert.Equal(1, first.Entry.Position);
        Assert.Equal(1, persistCount);
        Assert.Equal(1, validationCount);

        var restartedJournal = new PostgresSessionsJournal(_fixture.DataSource, _options);
        var replay = await restartedJournal.AppendProducedRunCaptureAsync(
            principal, "session-1", payload, Persist, Validate, CancellationToken.None);
        Assert.True(replay.IsDuplicate);
        Assert.Equal(first.Entry, replay.Entry);
        Assert.Equal(2, persistCount);
        Assert.Equal(2, validationCount);

        var recorded = await restartedJournal.ReadProducedRunCaptureEventAsync(
            principal, "session-1", payload.Capture.EventId, CancellationToken.None);
        Assert.Equal(first.Entry, recorded);

        await Assert.ThrowsAsync<SessionAccessDeniedException>(() =>
            restartedJournal.AppendAsync(principal, "session-1",
                new AppendSessionEvent(
                    payload.Capture.EventId,
                    SessionsContractVersions.CurrentSchemaVersion,
                    SessionsContractVersions.CurrentEventVersion,
                    payload),
                CancellationToken.None));
    }

    [Fact]
    public async Task ProducedRunCaptureStoresCreateOnlyBytesAndRechecksReadAuthority()
    {
        var principal = CaptureOwnerPrincipal();
        var context = new DefaultHttpContext { User = principal };
        var payload = CapturePayload();
        var packageBytes = CapturePackageBytes();
        var projects = new CaptureProjectsAuthorizationContextClient(
            CaptureReadAuthority("33333333-3333-3333-3333-333333333333"));
        var owner = new CaptureCoordinationOwnerClient(payload.Capture);
        var objects = new CaptureObjectStore();
        var service = new ProducedRunCaptureApplicationService(projects, owner, _journal, objects);

        var first = await service.WriteAsync(
            context, "session-1", payload.Capture.CaptureId, packageBytes, CancellationToken.None);
        Assert.False(first.IsDuplicate);
        Assert.Equal(1, objects.Count);
        Assert.DoesNotContain(typeof(SessionObjectReference), typeof(ProducedRunCaptureJournalEntry)
            .GetProperties().Select(property => property.PropertyType));

        var duplicate = await service.WriteAsync(
            context, "session-1", payload.Capture.CaptureId, packageBytes, CancellationToken.None);
        Assert.True(duplicate.IsDuplicate);
        Assert.Equal(first.Entry, duplicate.Entry);
        Assert.Equal(1, objects.Count);

        var read = await service.ReadAsync(
            context, "session-1", payload.Capture.EventId, CancellationToken.None);
        Assert.Equal(first.Entry, read.Entry);
        Assert.Equal(packageBytes, read.PackageBytes);

        var revokedProjects = new CaptureProjectsAuthorizationContextClient(
            CaptureReadAuthority("33333333-3333-3333-3333-333333333333"),
            CaptureReadAuthority("33333333-3333-3333-3333-333333333333") with
            {
                EffectiveAuthority = []
            });
        var revokedService = new ProducedRunCaptureApplicationService(
            revokedProjects, owner, _journal, objects);
        await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            revokedService.ReadAsync(context, "session-1", payload.Capture.EventId, CancellationToken.None));
        Assert.Equal(2, revokedProjects.CallCount);
    }

    [Fact]
    public async Task ProducedRunCaptureReadReturnsNotFoundWhenProofIsWithheldDuringDownload()
    {
        var principal = CaptureOwnerPrincipal();
        var context = new DefaultHttpContext { User = principal };
        var payload = CapturePayload();
        var packageBytes = CapturePackageBytes();
        var projects = new CaptureProjectsAuthorizationContextClient(
            CaptureReadAuthority("33333333-3333-3333-3333-333333333333"));
        var owner = new CaptureCoordinationOwnerClient(payload.Capture);
        var downloadStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var finishDownload = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var objects = new CaptureObjectStore(async cancellationToken =>
        {
            downloadStarted.TrySetResult(true);
            await finishDownload.Task.WaitAsync(cancellationToken);
        });
        var package = ProducedRunCaptureContractValidation.CreatePackageReference(payload.Capture);
        await objects.WriteAsync(
            package.Key,
            new MemoryStream(packageBytes, writable: false),
            CancellationToken.None);
        await _journal.AppendProducedRunCaptureAsync(
            principal,
            "session-1",
            payload,
            static _ => Task.CompletedTask,
            static _ => Task.CompletedTask,
            CancellationToken.None);
        var service = new ProducedRunCaptureApplicationService(projects, owner, _journal, objects);

        var readTask = service.ReadAsync(
            context, "session-1", payload.Capture.EventId, CancellationToken.None);
        await downloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        owner.Withhold();
        finishDownload.TrySetResult(true);
        var unavailable = await Assert.ThrowsAsync<CoordinationOwnerClientException>(() => readTask);

        Assert.Equal(StatusCodes.Status404NotFound, unavailable.StatusCode);
        Assert.True(owner.LastNotFoundIsMissing);
        Assert.Equal(2, owner.ProofReadCount);
    }

    [Fact]
    public async Task RestrictedRuntimeRoleAddressedMessageIsIdempotentAndCommitsWithJournalAndOutbox()
    {
        await _journal.CreateSessionAsync(_owner, "session-2", _binding);
        var role = $"messaging_runtime_{Guid.NewGuid():N}";
        var password = Guid.NewGuid().ToString("N");
        await using (var adminConnection = await _fixture.DataSource.OpenConnectionAsync())
        await using (var createRole = new NpgsqlCommand($"""
            CREATE ROLE "{role}" LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE
                NOREPLICATION NOINHERIT;
            GRANT USAGE ON SCHEMA "{_schema}" TO "{role}";
            GRANT SELECT ON "{_schema}".sessions_schema_migrations, "{_schema}".outbox_schema_migrations TO "{role}";
            GRANT SELECT, INSERT ON "{_schema}".sessions, "{_schema}".session_provider_bindings,
                "{_schema}".messaging_provider_bindings, "{_schema}".session_events,
                "{_schema}".consumer_inbox_receipts TO "{role}";
            GRANT SELECT, INSERT, UPDATE ON "{_schema}".session_run_streams,
                "{_schema}".addressed_messages, "{_schema}".outbox_streams, "{_schema}".outbox_events TO "{role}";
            GRANT SELECT, INSERT, UPDATE, DELETE ON "{_schema}".addressed_message_threads TO "{role}";
            GRANT UPDATE ("run_id") ON "{_schema}".messaging_provider_bindings TO "{role}";
            """, adminConnection))
            await createRole.ExecuteNonQueryAsync();
        var runtimeConnection = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString)
        {
            Username = role,
            Password = password
        };
        var runtimeDataSource = NpgsqlDataSource.Create(runtimeConnection.ConnectionString);
        try
        {
            var messages = NewMessageStore(runtimeDataSource);
            var draft = Message("first-message", AddressedMessageDeliveryMode.Immediate) with
            {
                Purpose = AddressedMessagePurpose.Handoff,
                UserQuote = "Please verify the exact output.",
                CoordinatorInstructions = "Report evidence without changing scope."
            };

            var sent = await messages.SendAsync(_owner, draft);
            var replay = await NewMessageStore(runtimeDataSource).SendAsync(_owner, draft);
            Assert.False(sent.IsDuplicate);
            Assert.True(replay.IsDuplicate);
            Assert.Equal(sent.Message.MessageId, replay.Message.MessageId);
            Assert.Equal(1, sent.Message.ThreadSequence);
            Assert.Equal("Please verify the exact output.", replay.Message.UserQuote);
            Assert.Equal("Report evidence without changing scope.", replay.Message.CoordinatorInstructions);
            Assert.Equal(24, sent.Message.Provider.ResourceIdHash.Length);
            Assert.DoesNotContain(_options.ResourceId, JsonSerializer.Serialize(sent.Message), StringComparison.Ordinal);

            var history = await _journal.ReplayAsync(_owner, new SessionEventPageRequest("session-1"));
            var messageReference = Assert.IsType<AddressedMessageSessionPayload>(
                Assert.Single(history.Events).Payload);
            Assert.Equal(sent.Message.MessageId, messageReference.MessageId);
            Assert.Equal(AddressedMessagePurpose.Handoff, messageReference.Purpose);

            await Assert.ThrowsAsync<AddressedMessageException>(() =>
                messages.SendAsync(_owner, draft with { Payload = Payload("""{"text":"changed"}""") }));
            await using var connection = await _fixture.DataSource.OpenConnectionAsync();
            await using var verify = new NpgsqlCommand($"""
                SELECT
                    (SELECT count(*) FROM "{_schema}".addressed_messages),
                    (SELECT count(*) FROM "{_schema}".addressed_message_threads),
                    (SELECT count(*) FROM "{_schema}".session_events),
                    (SELECT count(*) FROM "{_schema}".consumer_inbox_receipts),
                    (SELECT count(*) FROM "{_schema}".outbox_events
                        WHERE event_type = 'sessions.addressed_message'),
                    (SELECT payload ->> 'purpose' FROM "{_schema}".outbox_events
                        WHERE event_type = 'sessions.addressed_message'),
                    (SELECT payload ->> 'deliveryMode' FROM "{_schema}".outbox_events
                        WHERE event_type = 'sessions.addressed_message'),
                    (SELECT count(*) FROM "{_schema}".messaging_provider_bindings)
                """, connection);
            await using var reader = await verify.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(1, reader.GetInt64(0));
            Assert.Equal(1, reader.GetInt64(1));
            Assert.Equal(1, reader.GetInt64(2));
            Assert.Equal(1, reader.GetInt64(3));
            Assert.Equal(1, reader.GetInt64(4));
            Assert.Equal("handoff", reader.GetString(5));
            Assert.Equal("immediate", reader.GetString(6));
            Assert.Equal(1, reader.GetInt64(7));
        }
        finally
        {
            await runtimeDataSource.DisposeAsync();
            await using var cleanupConnection = await _fixture.DataSource.OpenConnectionAsync();
            await using var cleanupRole = new NpgsqlCommand($"""
                DROP OWNED BY "{role}";
                DROP ROLE "{role}";
                """, cleanupConnection);
            await cleanupRole.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task AddressedMessageIdempotencyIsScopedToTheSenderSession()
    {
        await _journal.CreateSessionAsync(_owner, "session-2", _binding);

        var first = await _messages.SendAsync(
            _owner, Message("same-key", AddressedMessageDeliveryMode.Immediate));
        var second = await _messages.SendAsync(
            _owner,
            Message("same-key", AddressedMessageDeliveryMode.Immediate,
                senderSession: "session-2", recipientSession: "session-1"));

        Assert.False(first.IsDuplicate);
        Assert.False(second.IsDuplicate);
        Assert.NotEqual(first.Message.MessageId, second.Message.MessageId);
    }

    [Fact]
    public async Task ProgressMessagesAreStoredButNotPresentedAsRecipientInput()
    {
        await _journal.CreateSessionAsync(_owner, "session-2", _binding);
        var recipient = new SessionIdentity("project-1", "run-1", "session-2");
        var progress = await _messages.SendAsync(
            _owner, Message("progress", AddressedMessageDeliveryMode.Immediate));
        var input = await _messages.SendAsync(
            _owner,
            Message("input", AddressedMessageDeliveryMode.Immediate) with
            {
                Purpose = AddressedMessagePurpose.Handoff,
                ThreadId = progress.Message.ThreadId
            });

        var claim = await NewMessageStore().ClaimNextAtTurnBoundaryAsync(
            recipient, currentFence: 4, owner: "recipient-worker");

        Assert.Equal(input.Message.MessageId, Assert.IsType<AddressedMessageClaim>(claim).Message.MessageId);
        Assert.Equal(AddressedMessageStatus.Accepted,
            (await NewMessageStore().GetAsync("project-1", progress.Message.MessageId))!.Status);
        var history = await _journal.ReplayAsync(_owner, new SessionEventPageRequest("session-1"));
        Assert.Equal(2, history.Events.Length);
    }

    [Fact]
    public async Task AddressedMessageJournalAndOutboxFailureRollsBackMessageAndThread()
    {
        await _journal.CreateSessionAsync(_owner, "session-2", _binding);
        await using (var connection = await _fixture.DataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
            $"""
            CREATE FUNCTION "{_schema}".reject_test_outbox_insert()
            RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                RAISE EXCEPTION 'injected outbox insert failure';
            END;
            $$;
            CREATE TRIGGER reject_test_outbox_insert
                BEFORE INSERT ON "{_schema}".outbox_events
                FOR EACH ROW EXECUTE FUNCTION "{_schema}".reject_test_outbox_insert();
            """, connection))
            await command.ExecuteNonQueryAsync();

        await Assert.ThrowsAsync<PostgresException>(() =>
            _messages.SendAsync(_owner, Message("rollback", AddressedMessageDeliveryMode.Immediate)));

        await using var verify = await _fixture.DataSource.OpenConnectionAsync();
        await using var query = new NpgsqlCommand($"""
            SELECT
                (SELECT count(*) FROM "{_schema}".addressed_messages),
                (SELECT count(*) FROM "{_schema}".addressed_message_threads),
                (SELECT count(*) FROM "{_schema}".messaging_provider_bindings),
                (SELECT last_position FROM "{_schema}".session_run_streams
                    WHERE project_id = 'project-1' AND run_id = 'run-1'),
                (SELECT count(*) FROM "{_schema}".session_events),
                (SELECT count(*) FROM "{_schema}".consumer_inbox_receipts)
            """, verify);
        await using var reader = await query.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(0, reader.GetInt64(0));
        Assert.Equal(0, reader.GetInt64(1));
        Assert.Equal(0, reader.GetInt64(2));
        Assert.Equal(0, reader.GetInt64(3));
        Assert.Equal(0, reader.GetInt64(4));
        Assert.Equal(0, reader.GetInt64(5));
    }

    [Fact]
    public async Task AddressedMessageBoundaryClaimPrioritizesImmediateAndRecoversFencedClaims()
    {
        await _journal.CreateSessionAsync(_owner, "session-2", _binding);
        var recipient = new SessionIdentity("project-1", "run-1", "session-2");
        var queued = await _messages.SendAsync(
            _owner, Message("queued-first", AddressedMessageDeliveryMode.Enqueue) with
            {
                Purpose = AddressedMessagePurpose.Handoff
            });
        var laterImmediateSameThread = await _messages.SendAsync(
            _owner, Message("immediate-same-thread", AddressedMessageDeliveryMode.Immediate) with
            {
                Purpose = AddressedMessagePurpose.Handoff,
                ThreadId = queued.Message.ThreadId
            });
        var immediateOtherThread = await _messages.SendAsync(
            _owner, Message("immediate-other-thread", AddressedMessageDeliveryMode.Immediate) with
            {
                Purpose = AddressedMessagePurpose.Handoff
            });

        var first = (await NewMessageStore().ClaimNextAtTurnBoundaryAsync(
            recipient, currentFence: 4, owner: "worker-1"))!;
        Assert.Equal(immediateOtherThread.Message.MessageId, first.Message.MessageId);
        var firstPresented = await NewMessageStore().PresentAsync(first);
        Assert.Equal(AddressedMessageStatus.Delivered, firstPresented.Status);
        var firstAcknowledged = await NewMessageStore().AcknowledgeAsync(
            recipient, first.Message.MessageId, first.Owner, first.Message.ClaimFence);
        Assert.Equal(AddressedMessageStatus.Acknowledged, firstAcknowledged.Status);
        var repeatedAcknowledgment = await NewMessageStore().AcknowledgeAsync(
            recipient, first.Message.MessageId, first.Owner, first.Message.ClaimFence);
        Assert.Equal(firstAcknowledged.AcknowledgedAt, repeatedAcknowledgment.AcknowledgedAt);

        var second = (await NewMessageStore().ClaimNextAtTurnBoundaryAsync(
            recipient, currentFence: 4, owner: "worker-1"))!;
        Assert.Equal(queued.Message.MessageId, second.Message.MessageId);
        await using (var connection = await _fixture.DataSource.OpenConnectionAsync())
        await using (var expireLease = new NpgsqlCommand($"""
            UPDATE "{_schema}".addressed_messages
            SET claimed_until = clock_timestamp() - interval '1 second'
            WHERE project_id = 'project-1' AND message_id = @message
            """, connection))
        {
            expireLease.Parameters.AddWithValue("message", NpgsqlDbType.Uuid, second.Message.MessageId);
            Assert.Equal(1, await expireLease.ExecuteNonQueryAsync());
        }

        var recovered = (await NewMessageStore().ClaimNextAtTurnBoundaryAsync(
            recipient, currentFence: 4, owner: "worker-2"))!;
        Assert.Equal(second.Message.MessageId, recovered.Message.MessageId);
        Assert.Equal(second.Message.ClaimFence + 1, recovered.Message.ClaimFence);
        await Assert.ThrowsAsync<AddressedMessageException>(() =>
            NewMessageStore().PresentAsync(second));
        var delivered = await NewMessageStore().PresentAsync(recovered);
        Assert.NotNull(delivered.PresentedAt);
        await Assert.ThrowsAsync<AddressedMessageException>(() =>
            NewMessageStore().AcknowledgeAsync(
                recipient, delivered.MessageId, second.Owner, second.Message.ClaimFence));
        var acknowledged = await NewMessageStore().AcknowledgeAsync(
            recipient, delivered.MessageId, recovered.Owner, recovered.Message.ClaimFence);
        Assert.Equal(AddressedMessageStatus.Acknowledged, acknowledged.Status);

        var third = (await NewMessageStore().ClaimNextAtTurnBoundaryAsync(
            recipient, currentFence: 4, owner: "worker-3"))!;
        Assert.Equal(laterImmediateSameThread.Message.MessageId, third.Message.MessageId);

        await using var verifyConnection = await _fixture.DataSource.OpenConnectionAsync();
        await using var verify = new NpgsqlCommand($"""
            SELECT count(*) FROM "{_schema}".outbox_events
            WHERE event_type = 'sessions.addressed_message'
            """, verifyConnection);
        Assert.Equal(3L, await verify.ExecuteScalarAsync());
    }

    [Fact]
    public async Task AddressedMessageBoundaryRetryReturnsTheSameActiveClaimUntilAcknowledged()
    {
        await _journal.CreateSessionAsync(_owner, "session-2", _binding);
        var recipient = new SessionIdentity("project-1", "run-1", "session-2");
        var sent = await _messages.SendAsync(
            _owner, Message("boundary-retry", AddressedMessageDeliveryMode.Immediate) with
            {
                Purpose = AddressedMessagePurpose.Handoff
            });

        var first = (await _messages.ClaimNextAtTurnBoundaryAsync(
            recipient, currentFence: 4, owner: "same-owner"))!;
        var retry = (await NewMessageStore().ClaimNextAtTurnBoundaryAsync(
            recipient, currentFence: 4, owner: "same-owner"))!;
        Assert.Equal(sent.Message.MessageId, first.Message.MessageId);
        Assert.Equal(first.Message.ClaimFence, retry.Message.ClaimFence);

        await _messages.PresentAsync(first);
        var presentedRetry = (await NewMessageStore().ClaimNextAtTurnBoundaryAsync(
            recipient, currentFence: 4, owner: "same-owner"))!;
        Assert.Equal(AddressedMessageStatus.Delivered, presentedRetry.Message.Status);
        Assert.Equal(first.Message.ClaimFence, presentedRetry.Message.ClaimFence);
        await _messages.AcknowledgeAsync(
            recipient, first.Message.MessageId, first.Owner, first.Message.ClaimFence);
        Assert.Null(await NewMessageStore().ClaimNextAtTurnBoundaryAsync(
            recipient, currentFence: 4, owner: "same-owner"));
    }

    [Fact]
    public async Task AddressedMessageRepliesRequireAcknowledgedReverseParticipantAndCorrelation()
    {
        await _journal.CreateSessionAsync(_owner, "session-2", _binding);
        var original = await _messages.SendAsync(
            _owner, Message("question", AddressedMessageDeliveryMode.Enqueue) with
            {
                Purpose = AddressedMessagePurpose.NeedsInput,
                Kind = AddressedMessageKind.Question,
                RequestId = "gate-42"
            });
        var reverse = Message(
            "reply", AddressedMessageDeliveryMode.Enqueue,
            senderSession: "session-2",
            recipientSession: "session-1") with
        {
            ReplyToId = original.Message.MessageId,
            ReplyCorrelationId = "gate-42"
        };
        var premature = await Assert.ThrowsAsync<AddressedMessageException>(() =>
            _messages.SendAsync(_owner, reverse));
        Assert.Equal("reply_unavailable", premature.Code);

        var recipient = new SessionIdentity("project-1", "run-1", "session-2");
        var claim = (await _messages.ClaimNextAtTurnBoundaryAsync(
            recipient, currentFence: 4, owner: "question-worker"))!;
        await _messages.PresentAsync(claim);
        await _messages.AcknowledgeAsync(
            recipient, claim.Message.MessageId, claim.Owner, claim.Message.ClaimFence);

        var reply = await NewMessageStore().SendAsync(_owner, reverse with
        {
            UserQuote = "The operator's exact question.",
            CoordinatorInstructions = "Only answer that question."
        });
        Assert.False(reply.IsDuplicate);
        Assert.Equal(original.Message.ThreadId, reply.Message.ThreadId);
        Assert.Equal(2, reply.Message.ThreadSequence);
        Assert.Equal(original.Message.MessageId, reply.Message.ReplyToId);
        Assert.Equal("gate-42", reply.Message.ReplyCorrelationId);
        Assert.Equal("The operator's exact question.", reply.Message.UserQuote);
        Assert.Equal("Only answer that question.", reply.Message.CoordinatorInstructions);
        Assert.Null(reply.Message.AcknowledgedAt);
    }

    [Fact]
    public async Task AddressedMessageExpiryStaleFenceAndUndeliverableNeverForgeAcknowledgment()
    {
        await _journal.CreateSessionAsync(_owner, "session-2", _binding);
        var recipient = new SessionIdentity("project-1", "run-1", "session-2");
        var stale = await _messages.SendAsync(
            _owner, Message("stale-fence", AddressedMessageDeliveryMode.Immediate));
        var noClaim = await NewMessageStore().ClaimNextAtTurnBoundaryAsync(
            recipient, currentFence: 5, owner: "new-generation");
        Assert.Null(noClaim);
        var staleStored = (await _messages.GetAsync("project-1", stale.Message.MessageId))!;
        Assert.Equal(AddressedMessageStatus.Undeliverable, staleStored.Status);
        Assert.Equal(AddressedMessageFailureReason.StaleFence, staleStored.FailureReason);
        Assert.Null(staleStored.AcknowledgedAt);

        var expiring = await _messages.SendAsync(
            _owner, Message("expires", AddressedMessageDeliveryMode.Enqueue) with
            {
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10)
            });
        await using (var connection = await _fixture.DataSource.OpenConnectionAsync())
        await using (var expire = new NpgsqlCommand($"""
            UPDATE "{_schema}".addressed_messages
            SET expires_at = clock_timestamp() - interval '1 second'
            WHERE project_id = 'project-1' AND message_id = @message
            """, connection))
        {
            expire.Parameters.AddWithValue("message", NpgsqlDbType.Uuid, expiring.Message.MessageId);
            Assert.Equal(1, await expire.ExecuteNonQueryAsync());
        }
        Assert.Equal(1, await NewMessageStore().ExpireDueAsync());
        var expired = (await _messages.GetAsync("project-1", expiring.Message.MessageId))!;
        Assert.Equal(AddressedMessageStatus.Expired, expired.Status);
        Assert.Null(expired.AcknowledgedAt);

        var pending = await _messages.SendAsync(
            _owner, Message("undeliverable", AddressedMessageDeliveryMode.Enqueue));
        var failed = await NewMessageStore().MarkUndeliverableAsync(
            recipient, pending.Message.MessageId, AddressedMessageFailureReason.TargetCancelled);
        Assert.Equal(AddressedMessageStatus.Undeliverable, failed.Status);
        Assert.Equal(AddressedMessageFailureReason.TargetCancelled, failed.FailureReason);
        Assert.Null(failed.AcknowledgedAt);
    }

    [Fact]
    public async Task ConcurrentAddressedMessagesKeepContiguousThreadSequence()
    {
        await _journal.CreateSessionAsync(_owner, "session-2", _binding);
        var first = await _messages.SendAsync(
            _owner, Message("concurrent-base", AddressedMessageDeliveryMode.Enqueue));
        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(index =>
            NewMessageStore().SendAsync(
                _owner,
                Message(
                    $"concurrent-{index}",
                    index % 2 == 0 ? AddressedMessageDeliveryMode.Immediate : AddressedMessageDeliveryMode.Enqueue)
                with { ThreadId = first.Message.ThreadId })));

        Assert.Equal(Enumerable.Range(2, 16).Select(value => (long)value),
            results.Select(result => result.Message.ThreadSequence).Order());
        var replay = await _journal.ReplayRunAsync(
            _owner, new SessionRunEventPageRequest("project-1", "run-1", Limit: 100));
        Assert.Equal(17, replay.Events.Length);
        Assert.Equal(Enumerable.Range(1, 17).Select(value => (long)value),
            replay.Events.Select(item => item.Position));
    }

    [Fact]
    public async Task AppendDedupeConflictAndOrderedPagingSurviveReconstruction()
    {
        var firstInput = Turn(Guid.NewGuid(), "turns/one");
        var first = await _journal.AppendAsync(_owner, "session-1", firstInput);
        Assert.Equal(1, first.Event.Position);
        Assert.False(first.IsDuplicate);
        Assert.Single(first.Event.ObjectReferences);
        Assert.Equal(64, first.Event.ObjectReferences[0].Retention.OwnerId.Length);

        var duplicate = await NewJournal().AppendAsync(_owner, "session-1", firstInput);
        Assert.True(duplicate.IsDuplicate);
        Assert.Equal(first.Event.Position, duplicate.Event.Position);
        Assert.Equal(first.Event.OccurredAt, duplicate.Event.OccurredAt);

        await Assert.ThrowsAsync<SessionEventConflictException>(() =>
            _journal.AppendAsync(_owner, "session-1",
                firstInput with { Payload = new TurnSessionPayload("assistant", Ref("turns/one")) }));
        var second = await _journal.AppendAsync(_owner, "session-1", Turn(Guid.NewGuid(), "turns/two"));
        var page1 = await NewJournal().ReplayAsync(_owner, new SessionEventPageRequest("session-1", Limit: 1));
        Assert.Single(page1.Events);
        Assert.Equal(1, page1.Events[0].Position);
        Assert.True(page1.HasMore);

        var page2 = await NewJournal().ReplayAsync(_owner,
            new SessionEventPageRequest("session-1", page1.NextCursor, 10));
        Assert.Single(page2.Events);
        Assert.Equal(second.Event.EventId, page2.Events[0].EventId);
        Assert.False(page2.HasMore);
    }

    [Fact]
    public async Task ExplicitForkPreservesCommittedPrefixAndObjectRetentionAcrossRetries()
    {
        var owner = Principal("project-1", "fork-run");
        const string sourceSessionId = "fork-source";
        var forkBinding = new SessionProviderBinding(
            "project-1",
            "fork-run",
            _binding.ProviderId,
            _binding.AdapterVersion,
            _binding.OptionsSchemaVersion,
            _binding.OptionsRevision,
            _binding.ResourceId,
            _binding.ResourceGeneration,
            SessionsCapabilities.All);
        await _journal.CreateSessionAsync(owner, sourceSessionId, forkBinding);

        var first = await _journal.AppendAsync(owner, sourceSessionId, Turn(Guid.NewGuid(), "turns/fork-first"));
        var second = await _journal.AppendAsync(owner, sourceSessionId, Turn(Guid.NewGuid(), "turns/fork-second"));
        string originalRetainUntil;
        await using (var connection = await _fixture.DataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand($"""
            SELECT retain_until::text
            FROM "{_schema}".session_object_references
            WHERE event_id = @event
            """, connection))
        {
            command.Parameters.AddWithValue("event", NpgsqlDbType.Uuid, first.Event.EventId);
            originalRetainUntil = (string)(await command.ExecuteScalarAsync() ??
                throw new InvalidOperationException("Expected the source event object reference."));
        }
        var firstPage = await _journal.ReplayAsync(
            owner, new SessionEventPageRequest(sourceSessionId, Limit: 1));
        Assert.True(firstPage.HasMore);
        Assert.Equal(first.Event.EventId, firstPage.Events.Single().EventId);

        var request = new SessionForkRequest(
            "fork-target",
            first.Event.EventId,
            firstPage.NextCursor!,
            "fork-prefix-1");
        var concurrentResults = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
            new PostgresSessionsJournal(_fixture.DataSource, _options).ForkFromExplicitEventAsync(
                owner, sourceSessionId, request, static _ => Task.CompletedTask)));
        Assert.Single(concurrentResults, result => !result.IsDuplicate);
        Assert.All(concurrentResults, result =>
        {
            Assert.Equal("fork-target", result.Target.Identity.SessionId);
            Assert.Equal(sourceSessionId, result.Lineage.Source.SessionId);
            Assert.Equal(first.Event.EventId, result.Lineage.SourceEventId);
            Assert.Equal(first.Event.Position, result.Lineage.SourceSequence);
            Assert.Equal(1, result.Lineage.CursorVersion);
            Assert.Equal(first.Event.SchemaVersion, result.Lineage.SourceSchemaVersion);
            Assert.Equal(first.Event.EventVersion, result.Lineage.SourceEventVersion);
            Assert.Equal(64, result.Lineage.ProviderBindingHash.Length);
            Assert.Equal(firstPage.NextCursor, result.Lineage.SourceCursor);
        });

        var secondPage = await _journal.ReplayAsync(
            owner, new SessionEventPageRequest(sourceSessionId, firstPage.NextCursor, Limit: 1));
        Assert.Equal(second.Event.EventId, secondPage.Events.Single().EventId);
        var mismatchedCursor = await Assert.ThrowsAsync<SessionEventConflictException>(() =>
            _journal.ForkFromExplicitEventAsync(
                owner,
                sourceSessionId,
                request with { SourceEventId = second.Event.EventId },
                static _ => Task.CompletedTask,
                CancellationToken.None));
        Assert.Contains("cursor", mismatchedCursor.Message, StringComparison.OrdinalIgnoreCase);

        var conflictingReplay = await Assert.ThrowsAsync<SessionEventConflictException>(() =>
            _journal.ForkFromExplicitEventAsync(
                owner,
                sourceSessionId,
                request with
                {
                    SourceEventId = second.Event.EventId,
                    SourceCursor = secondPage.NextCursor!
                },
                static _ => Task.CompletedTask,
                CancellationToken.None));
        Assert.Contains("idempotency", conflictingReplay.Message, StringComparison.OrdinalIgnoreCase);

        var legacyCursor = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(
            """{"projectId":"project-1","runId":"fork-run","sessionId":"fork-source","position":1}"""))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var legacyPage = await _journal.ReplayAsync(
            owner, new SessionEventPageRequest(sourceSessionId, legacyCursor, Limit: 1));
        Assert.Equal(second.Event.EventId, legacyPage.Events.Single().EventId);

        await _journal.AppendAsync(owner, sourceSessionId, Turn(Guid.NewGuid(), "turns/fork-later"));
        var forkedHistory = await new PostgresSessionsJournal(_fixture.DataSource, _options).ReplayAsync(
            owner, new SessionEventPageRequest("fork-target"));
        Assert.Single(forkedHistory.Events);
        Assert.Equal(first.Event.EventId, forkedHistory.Events.Single().EventId);

        await using (var connection = await _fixture.DataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand($"""
            SELECT retain_until::text = @retainUntil
            FROM "{_schema}".session_object_references
            WHERE event_id = @event
            """, connection))
        {
            command.Parameters.AddWithValue("event", NpgsqlDbType.Uuid, first.Event.EventId);
            command.Parameters.AddWithValue("retainUntil", NpgsqlDbType.Text, originalRetainUntil);
            Assert.True((bool)(await command.ExecuteScalarAsync() ??
                throw new InvalidOperationException("Expected the forked event reference to be retained.")),
                "Forking must preserve the original bounded object-reference retention deadline.");
        }

        var targetEvent = await _journal.AppendAsync(
            owner, "fork-target", Turn(Guid.NewGuid(), "turns/fork-target"));
        var targetHistory = await _journal.ReplayAsync(
            owner, new SessionEventPageRequest("fork-target"));
        Assert.Equal(
            [first.Event.EventId, targetEvent.Event.EventId],
            targetHistory.Events.Select(item => item.EventId));
        Assert.DoesNotContain(second.Event.EventId, targetHistory.Events.Select(item => item.EventId));

        await using (var connection = await _fixture.DataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand($"""
            DELETE FROM "{_schema}".session_events WHERE event_id = @event
            """, connection))
        {
            command.Parameters.AddWithValue("event", NpgsqlDbType.Uuid, first.Event.EventId);
            var retentionConstraint = await Assert.ThrowsAsync<PostgresException>(
                () => command.ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, retentionConstraint.SqlState);
        }

        var otherRunCursor = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(
            """{"projectId":"project-1","runId":"another-run","sessionId":"fork-source","position":1}"""))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        await Assert.ThrowsAsync<SessionNotFoundException>(() =>
            _journal.ForkFromExplicitEventAsync(
                Principal("project-1", "another-run"),
                sourceSessionId,
                request with { SourceCursor = otherRunCursor },
                static _ => Task.CompletedTask,
                CancellationToken.None));
    }

    [Fact]
    public async Task AnotherAuthorizedProjectMemberCanReadRunActivityWithoutRunBinding()
    {
        using var rsa = RSA.Create(2048);
        var signingKey = new RsaSecurityKey(rsa);
        var issuer = new Uri("https://identity.test");
        const string audience = "https://events.test";
        const string projectsAudience = "agentweaver.projects";
        const string runId = "project-history-run";
        const string sessionId = "project-history-root";
        const string readerId = "44444444-4444-4444-4444-444444444444";
        var owner = Principal("project-1", runId);
        var binding = await _bindingService.ResolveAndPinAsync(owner);
        await _journal.CreateSessionAsync(owner, sessionId, binding);
        var appended = await _journal.AppendAsync(owner, sessionId, Turn(Guid.NewGuid(), "turns/history"));

        var projectsHandler = new ProjectAuthorizationHandler(new ProjectsAuthorizationContextResponse(
            1,
            issuer.AbsoluteUri,
            readerId,
            "tenant-1",
            4,
            null,
            null,
            [new("project", "project-1", [new("readProjects", 1)])]));
        var projects = new ProjectsAuthorizationContextClient(
            new HttpClient(projectsHandler),
            new("https://projects.internal/", projectsAudience, issuer.AbsoluteUri));
        var token = CreateProjectReadToken(
            rsa, issuer.AbsoluteUri, [audience, projectsAudience], readerId);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration["Identity:Audience"] = audience;
        builder.Services.AddAuthentication(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
        builder.Services.AddOpenIddict().AddValidation(validation =>
        {
            validation.SetIssuer(issuer);
            validation.AddAudiences(audience, projectsAudience);
            validation.Configure(configuration => configuration.Configuration = new OpenIddictConfiguration
            {
                Issuer = issuer,
                SigningKeys = { signingKey }
            });
            validation.UseAspNetCore();
        });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<ISessionsJournal>(_journal);
        builder.Services.AddSingleton(_journal);
        builder.Services.AddSingleton<ISessionsProviderBinder>(_bindingService);
        builder.Services.AddSingleton(_bindingService);
        builder.Services.AddSingleton<IProjectsAuthorizationContextClient>(projects);
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapEventsAndSessionsEndpoints();
        await app.StartAsync();

        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Add("X-Agentweaver-Tenant", "tenant-1");
        using var response = await client.GetAsync(
            $"/internal/projects/project-1/runs/{runId}/project-history/events?limit=10");

        var responseBody = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, responseBody);
        Assert.True(response.Headers.CacheControl?.NoStore == true);
        Assert.Equal(2, projectsHandler.Calls);
        var page = JsonSerializer.Deserialize<SessionEventPage>(
            responseBody, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(page);
        Assert.Equal(appended.Event.EventId, Assert.Single(page.Events).EventId);
        Assert.Equal(readerId, projectsHandler.Authorization.ActorId);
        Assert.NotEqual("33333333-3333-3333-3333-333333333333", readerId);
    }

    [Fact]
    public async Task TenantAdminCannotReadRunActivityFromAnotherTenant()
    {
        using var rsa = RSA.Create(2048);
        var signingKey = new RsaSecurityKey(rsa);
        var issuer = new Uri("https://identity.test");
        const string audience = "https://events.test";
        const string projectsAudience = "agentweaver.projects";
        const string runId = "tenant-b-run";
        const string sessionId = "tenant-b-root";
        const string readerId = "44444444-4444-4444-4444-444444444444";
        var projectId = Guid.NewGuid().ToString("N");
        var owner = Principal(projectId, runId);
        var binding = await _bindingService.ResolveAndPinAsync(owner);
        await _journal.CreateSessionAsync(owner, sessionId, binding);
        var appended = await _journal.AppendAsync(owner, sessionId, Turn(Guid.NewGuid(), "turns/tenant-b"));

        var projectsHandler = new ProjectAuthorizationHandler(
            new ProjectsAuthorizationContextResponse(
                1,
                issuer.AbsoluteUri,
                readerId,
                "tenant-1",
                4,
                null,
                null,
                [new("tenant", "tenant-1", [new("readProjects", 1)])]),
            projectId);
        var projects = new ProjectsAuthorizationContextClient(
            new HttpClient(projectsHandler),
            new("https://projects.internal/", projectsAudience, issuer.AbsoluteUri));
        var token = CreateProjectReadToken(
            rsa, issuer.AbsoluteUri, [audience, projectsAudience], readerId);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration["Identity:Audience"] = audience;
        builder.Services.AddAuthentication(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
        builder.Services.AddOpenIddict().AddValidation(validation =>
        {
            validation.SetIssuer(issuer);
            validation.AddAudiences(audience, projectsAudience);
            validation.Configure(configuration => configuration.Configuration = new OpenIddictConfiguration
            {
                Issuer = issuer,
                SigningKeys = { signingKey }
            });
            validation.UseAspNetCore();
        });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<ISessionsJournal>(_journal);
        builder.Services.AddSingleton(_journal);
        builder.Services.AddSingleton<ISessionsProviderBinder>(_bindingService);
        builder.Services.AddSingleton(_bindingService);
        builder.Services.AddSingleton<IProjectsAuthorizationContextClient>(projects);
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapEventsAndSessionsEndpoints();
        await app.StartAsync();

        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Add("X-Agentweaver-Tenant", "tenant-1");
        using var response = await client.GetAsync(
            $"/internal/projects/{projectId}/runs/{runId}/project-history/events?limit=10");

        var responseBody = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("project_read_permission_denied", responseBody, StringComparison.Ordinal);
        Assert.DoesNotContain(appended.Event.EventId.ToString("D"), responseBody, StringComparison.Ordinal);
        Assert.Equal(2, projectsHandler.Calls);
    }

    [Fact]
    public async Task AuthenticatedEventsRouteForksOnlyTheRequestedCommittedPrefix()
    {
        using var rsa = RSA.Create(2048);
        var signingKey = new RsaSecurityKey(rsa);
        var issuer = new Uri("https://identity.test");
        const string audience = "https://events.test";
        const string runId = "fork-http-run";
        var token = CreateRunToken(rsa, issuer.ToString(), audience, runId);
        var owner = Principal("project-1", runId);
        var forkBinding = new SessionProviderBinding(
            "project-1",
            runId,
            _binding.ProviderId,
            _binding.AdapterVersion,
            _binding.OptionsSchemaVersion,
            _binding.OptionsRevision,
            _binding.ResourceId,
            _binding.ResourceGeneration,
            SessionsCapabilities.All);
        await _journal.CreateSessionAsync(owner, "fork-http-source", forkBinding);
        var first = await _journal.AppendAsync(owner, "fork-http-source", Turn(Guid.NewGuid(), "turns/http-first"));
        await _journal.AppendAsync(owner, "fork-http-source", Turn(Guid.NewGuid(), "turns/http-second"));
        var firstPage = await _journal.ReplayAsync(
            owner, new SessionEventPageRequest("fork-http-source", Limit: 1));
        var request = new SessionForkRequest(
            "fork-http-target", first.Event.EventId, firstPage.NextCursor!, "fork-http-once");

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
        builder.Services.AddOpenIddict().AddValidation(validation =>
        {
            validation.SetIssuer(issuer);
            validation.AddAudiences(audience);
            validation.Configure(configuration => configuration.Configuration = new OpenIddictConfiguration
            {
                Issuer = issuer,
                SigningKeys = { signingKey }
            });
            validation.UseAspNetCore();
        });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<ISessionsJournal>(_journal);
        builder.Services.AddSingleton<ISessionsProviderBinder>(
            new FixedSessionsProviderBinder(forkBinding));
        var forkAdmissionOwner = new AllowForkAdmissionClient();
        builder.Services.AddSingleton<ICoordinationOwnerClient>(forkAdmissionOwner);
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapEventsAndSessionsEndpoints();
        await app.StartAsync();

        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.PostAsJsonAsync(
            "/internal/sessions/fork-http-source/fork", request);
        Assert.Equal(System.Net.HttpStatusCode.Created, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore == true);
        var created = await response.Content.ReadFromJsonAsync<SessionForkResult>(
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(created);
        Assert.False(created.IsDuplicate);
        Assert.Equal("fork-http-target", created.Target.Identity.SessionId);
        Assert.Equal(first.Event.EventId, created.Lineage.SourceEventId);

        using var replayResponse = await client.PostAsJsonAsync(
            "/internal/sessions/fork-http-source/fork", request);
        Assert.Equal(System.Net.HttpStatusCode.OK, replayResponse.StatusCode);
        Assert.True(replayResponse.Headers.CacheControl?.NoStore == true);
        var replayedCommand = await replayResponse.Content.ReadFromJsonAsync<SessionForkResult>(
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(replayedCommand);
        Assert.True(replayedCommand.IsDuplicate);
        Assert.Equal(4, forkAdmissionOwner.Admissions.Count);
        Assert.All(forkAdmissionOwner.Admissions, admission =>
        {
            Assert.Equal(new SessionIdentity("project-1", runId, "fork-http-source"), admission.Source);
            Assert.Equal(request, admission.Request);
        });

        using var mismatchResponse = await client.PostAsJsonAsync(
            "/internal/sessions/fork-http-source/fork",
            request with { SourceEventId = Guid.NewGuid() });
        Assert.Equal(System.Net.HttpStatusCode.Conflict, mismatchResponse.StatusCode);

        await _journal.AppendAsync(owner, "fork-http-source", Turn(Guid.NewGuid(), "turns/http-later"));
        var targetHistory = await NewJournal().ReplayAsync(
            owner, new SessionEventPageRequest("fork-http-target"));
        Assert.Equal(first.Event.EventId, targetHistory.Events.Single().EventId);
    }

    [Fact]
    public async Task PolicyEvaluationCannotBeAppendedByAGenericRunScopedCaller()
    {
        var payload = PolicyEvaluation(
            PolicyEvaluationOutcome.Deny,
            PolicyEvaluationReasonCode.ProjectRuleNarrowed);
        var input = PolicyEvaluationEvent(Guid.NewGuid(), payload);
        await Assert.ThrowsAsync<SessionAccessDeniedException>(() =>
            _journal.AppendAsync(_owner, "session-1", input));

        var replay = await NewJournal().ReplayRunAsync(
            _owner, new SessionRunEventPageRequest("project-1", "run-1"));
        Assert.Empty(replay.Events);

        await using var connection = await _fixture.DataSource.OpenConnectionAsync();
        await using var query = new NpgsqlCommand($"""
            SELECT
                (SELECT last_position FROM "{_schema}".session_run_streams
                    WHERE project_id = 'project-1' AND run_id = 'run-1'),
                (SELECT count(*) FROM "{_schema}".consumer_inbox_receipts),
                (SELECT count(*) FROM "{_schema}".outbox_events)
            """, connection);
        await using var reader = await query.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(0, reader.GetInt64(0));
        Assert.Equal(0, reader.GetInt64(1));
        Assert.Equal(0, reader.GetInt64(2));
    }

    [Fact]
    public async Task AuthenticatedRunTokenCannotAppendReservedPolicyOutcomesThroughHttpRoute()
    {
        using var rsa = RSA.Create(2048);
        var signingKey = new RsaSecurityKey(rsa);
        var issuer = new Uri("https://identity.test");
        const string audience = "https://events.test";
        var token = CreateRunToken(rsa, issuer.ToString(), audience);
        string[] validatedBindingIssuers = [];

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
        builder.Services.AddOpenIddict().AddValidation(validation =>
        {
            validation.SetIssuer(issuer);
            validation.AddAudiences(audience);
            validation.Configure(configuration => configuration.Configuration = new OpenIddictConfiguration
            {
                Issuer = issuer,
                SigningKeys = { signingKey }
            });
            validation.UseAspNetCore();
        });
        builder.Services.AddAuthorization();
        builder.Services.ConfigureHttpJsonOptions(json =>
        {
            json.SerializerOptions.UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow;
            json.SerializerOptions.MaxDepth = 16;
            json.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        });
        builder.Services.AddSingleton<ISessionsJournal>(_journal);
        builder.Services.AddSingleton<ISessionsProviderBinder>(_bindingService);
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.Use(async (context, next) =>
        {
            if (context.Request.Path == "/internal/sessions/session-1/events")
            {
                validatedBindingIssuers = context.User.Identities
                    .Where(identity => identity.IsAuthenticated)
                    .SelectMany(identity => identity.Claims)
                    .Where(claim => claim.Type is "sub" or "project_id" or "run_id")
                    .Select(claim => claim.Issuer)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
            }
            await next();
        });
        app.MapEventsAndSessionsEndpoints();
        await app.StartAsync();

        using var client = app.GetTestClient();
        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        jsonOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        foreach (var (outcome, reason) in new[]
        {
            (PolicyEvaluationOutcome.Allow, PolicyEvaluationReasonCode.Allowed),
            (PolicyEvaluationOutcome.Deny, PolicyEvaluationReasonCode.NoEffectiveGrant),
            (PolicyEvaluationOutcome.Error, PolicyEvaluationReasonCode.ProviderUnavailable)
        })
        {
            await AssertRejectedAsync(
                PolicyEvaluationEvent(Guid.NewGuid(), PolicyEvaluation(outcome, reason)));
        }
        var authenticatedIssuer = Assert.Single(validatedBindingIssuers);
        Assert.Equal(issuer.AbsoluteUri, new Uri(authenticatedIssuer).AbsoluteUri);

        var duplicateInput = PolicyEvaluationEvent(
            Guid.NewGuid(),
            PolicyEvaluation(PolicyEvaluationOutcome.Deny, PolicyEvaluationReasonCode.NoEffectiveGrant));
        await AssertRejectedAsync(duplicateInput);
        await AssertRejectedAsync(duplicateInput);

        var replay = await _journal.ReplayRunAsync(
            _owner, new SessionRunEventPageRequest("project-1", "run-1"));
        Assert.Empty(replay.Events);

        using (var ordinaryRequest = new HttpRequestMessage(
                   HttpMethod.Post, "/internal/sessions/session-1/events")
               {
                   Content = JsonContent.Create(Turn(Guid.NewGuid(), "turns/ordinary"), options: jsonOptions)
               })
        {
            ordinaryRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var ordinaryResponse = await client.SendAsync(ordinaryRequest);
            Assert.Equal(HttpStatusCode.Created, ordinaryResponse.StatusCode);
        }

        var afterOrdinaryAppend = await _journal.ReplayRunAsync(
            _owner, new SessionRunEventPageRequest("project-1", "run-1"));
        Assert.Single(afterOrdinaryAppend.Events);
        Assert.Equal(1, afterOrdinaryAppend.Events[0].Position);
        Assert.Equal(SessionEventKind.Turn, afterOrdinaryAppend.Events[0].Kind);

        await using var connection = await _fixture.DataSource.OpenConnectionAsync();
        await using var query = new NpgsqlCommand($"""
            SELECT
                (SELECT last_position FROM "{_schema}".session_run_streams
                    WHERE project_id = 'project-1' AND run_id = 'run-1'),
                (SELECT count(*) FROM "{_schema}".consumer_inbox_receipts),
                (SELECT count(*) FROM "{_schema}".outbox_events)
            """, connection);
        await using var reader = await query.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(1, reader.GetInt64(0));
        Assert.Equal(1, reader.GetInt64(1));
        Assert.Equal(1, reader.GetInt64(2));

        async Task AssertRejectedAsync(AppendSessionEvent input)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/internal/sessions/session-1/events")
            {
                Content = JsonContent.Create(input, options: jsonOptions)
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var response = await client.SendAsync(request);
            var responseBody = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden,
                $"Expected forbidden but received {(int)response.StatusCode}: {responseBody}");
            Assert.Contains("session_access_denied", responseBody, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task PolicyEvaluationWithMismatchedActorIsNotAppendableByGenericCaller()
    {
        var forgedActor = PolicyEvaluationEvent(
            Guid.NewGuid(),
            PolicyEvaluation(PolicyEvaluationOutcome.Allow, PolicyEvaluationReasonCode.Allowed)
                with { ActorId = "44444444-4444-4444-4444-444444444444" });

        await Assert.ThrowsAsync<SessionAccessDeniedException>(() =>
            _journal.AppendAsync(_owner, "session-1", forgedActor));

        var replay = await _journal.ReplayRunAsync(
            _owner, new SessionRunEventPageRequest("project-1", "run-1"));
        Assert.Empty(replay.Events);
    }

    [Fact]
    public async Task PolicyEvaluationsRequireEventVersionTwoAndExistingEventsStillAcceptVersionOne()
    {
        var legacy = Turn(Guid.NewGuid(), "turns/legacy") with { EventVersion = SessionsContractVersions.InitialEventVersion };
        var accepted = await _journal.AppendAsync(_owner, "session-1", legacy);
        Assert.Equal(SessionsContractVersions.InitialEventVersion, accepted.Event.EventVersion);

        var unsupportedPolicy = PolicyEvaluationEvent(
            Guid.NewGuid(),
            PolicyEvaluation(PolicyEvaluationOutcome.Allow, PolicyEvaluationReasonCode.Allowed))
            with { EventVersion = SessionsContractVersions.InitialEventVersion };
        await Assert.ThrowsAsync<SessionContractVersionException>(() =>
            _journal.AppendAsync(_owner, "session-1", unsupportedPolicy));

        var replay = await _journal.ReplayRunAsync(
            _owner, new SessionRunEventPageRequest("project-1", "run-1"));
        Assert.Equal(SessionsContractVersions.InitialEventVersion, Assert.Single(replay.Events).EventVersion);
    }

    [Fact]
    public async Task ConcurrentAppendsFromIndependentInstancesReceiveContiguousPositions()
    {
        await _journal.CreateSessionAsync(_owner, "session-2", _binding);
        var journals = new[] { _journal, NewJournal() };
        var appendTasks = Enumerable.Range(0, 30)
            .Select(index => journals[index % 2].AppendAsync(
                _owner, index % 2 == 0 ? "session-1" : "session-2",
                Turn(Guid.NewGuid(), $"turns/{index}")))
            .ToArray();

        var results = await Task.WhenAll(appendTasks);
        Assert.Equal(Enumerable.Range(1, 30).Select(value => (long)value),
            results.Select(result => result.Event.Position).Order());

        var replay = await NewJournal().ReplayRunAsync(
            _owner, new SessionRunEventPageRequest("project-1", "run-1", Limit: 100));
        Assert.Equal(Enumerable.Range(1, 30).Select(value => (long)value),
            replay.Events.Select(item => item.Position));
        Assert.Equal(15, replay.Events.Count(item => item.Identity.SessionId == "session-1"));
        Assert.Equal(15, replay.Events.Count(item => item.Identity.SessionId == "session-2"));
    }

    [Fact]
    public async Task RunJournalOrdersSessionsAndReconnectsFromDeliveredCursor()
    {
        await _journal.CreateSessionAsync(_owner, "session-2", _binding);
        var first = await _journal.AppendAsync(_owner, "session-1", Turn(Guid.NewGuid(), "turns/one"));
        var initial = await _journal.ReplayRunAsync(
            _owner, new SessionRunEventPageRequest("project-1", "run-1", Limit: 1));
        Assert.Equal(first.Event.EventId, Assert.Single(initial.Events).EventId);
        Assert.NotNull(initial.NextCursor);

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var subscription = NewJournal().SubscribeRunAsync(_owner,
            new SessionRunSubscriptionRequest(
                "project-1", "run-1", initial.NextCursor, MaximumEvents: 1, MaximumDurationSeconds: 5),
            cancellation.Token).GetAsyncEnumerator(cancellation.Token);
        var second = Turn(Guid.NewGuid(), "turns/two");
        await NewJournal().AppendAsync(_owner, "session-2", second);

        Assert.True(await subscription.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(second.EventId, subscription.Current.Event.EventId);
        Assert.Equal("session-2", subscription.Current.Event.Identity.SessionId);
        Assert.Equal(2, subscription.Current.Event.Position);
        Assert.False(string.IsNullOrWhiteSpace(subscription.Current.NextCursor));

        using var reconnectCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var reconnected = NewJournal().SubscribeRunAsync(_owner,
            new SessionRunSubscriptionRequest(
                "project-1", "run-1", subscription.Current.NextCursor,
                MaximumEvents: 1, MaximumDurationSeconds: 5),
            reconnectCancellation.Token).GetAsyncEnumerator(reconnectCancellation.Token);
        var third = Turn(Guid.NewGuid(), "turns/three");
        await NewJournal().AppendAsync(_owner, "session-1", third);

        Assert.True(await reconnected.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(third.EventId, reconnected.Current.Event.EventId);
        Assert.Equal(3, reconnected.Current.Event.Position);
        Assert.Equal("session-1", reconnected.Current.Event.Identity.SessionId);
    }

    [Fact]
    public async Task EqualSessionAndEventIdsAreIsolatedAcrossProjectAndRunScopes()
    {
        var otherProject = Principal("project-2", "run-1");
        var otherRun = Principal("project-1", "run-2");
        var otherProjectBinding = await _bindingService.ResolveAndPinAsync(otherProject);
        var otherRunBinding = await _bindingService.ResolveAndPinAsync(otherRun);
        await _journal.CreateSessionAsync(otherProject, "session-1", otherProjectBinding);
        await _journal.CreateSessionAsync(otherRun, "session-1", otherRunBinding);

        var sharedEventId = Guid.NewGuid();
        var ownerEvent = await _journal.AppendAsync(_owner, "session-1",
            Turn(sharedEventId, "turns/owner"));
        var projectEvent = await _journal.AppendAsync(otherProject, "session-1",
            Turn(sharedEventId, "turns/project"));
        var runEvent = await _journal.AppendAsync(otherRun, "session-1",
            Turn(sharedEventId, "turns/run"));

        Assert.Equal(1, ownerEvent.Event.Position);
        Assert.Equal(1, projectEvent.Event.Position);
        Assert.Equal(1, runEvent.Event.Position);
        Assert.NotEqual(ownerEvent.Event.ObjectReferences[0].Retention.OwnerId,
            projectEvent.Event.ObjectReferences[0].Retention.OwnerId);
        Assert.NotEqual(ownerEvent.Event.ObjectReferences[0].Retention.OwnerId,
            runEvent.Event.ObjectReferences[0].Retention.OwnerId);

        var ownerReplay = await _journal.ReplayRunAsync(
            _owner, new SessionRunEventPageRequest("project-1", "run-1"));
        var projectReplay = await _journal.ReplayRunAsync(
            otherProject, new SessionRunEventPageRequest("project-2", "run-1"));
        var runReplay = await _journal.ReplayRunAsync(
            otherRun, new SessionRunEventPageRequest("project-1", "run-2"));
        Assert.Equal(ownerEvent.Event.EventId, Assert.Single(ownerReplay.Events).EventId);
        Assert.Equal(projectEvent.Event.EventId, Assert.Single(projectReplay.Events).EventId);
        Assert.Equal(runEvent.Event.EventId, Assert.Single(runReplay.Events).EventId);
        Assert.Equal("project-1", ownerReplay.Events[0].Identity.ProjectId);
        Assert.Equal("project-2", projectReplay.Events[0].Identity.ProjectId);
        Assert.Equal("run-2", runReplay.Events[0].Identity.RunId);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _journal.ReplayRunAsync(otherProject,
                new SessionRunEventPageRequest("project-2", "run-1", ownerReplay.NextCursor)));
    }

    [Fact]
    public async Task DuplicateObjectReferencePairsAreRejectedBeforePersistence()
    {
        var input = new AppendSessionEvent(
            Guid.NewGuid(),
            SessionsContractVersions.CurrentSchemaVersion,
            SessionsContractVersions.CurrentEventVersion,
            new ToolCallSessionPayload(
                "call-duplicate", "search", "completed",
                Ref("calls/shared"), Ref("calls/shared")));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            _journal.AppendAsync(_owner, "session-1", input));
        var replay = await _journal.ReplayRunAsync(
            _owner, new SessionRunEventPageRequest("project-1", "run-1"));
        Assert.Empty(replay.Events);

        await using var connection = await _fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"""
            SELECT
                (SELECT count(*) FROM "{_schema}".consumer_inbox_receipts),
                (SELECT count(*) FROM "{_schema}".outbox_events)
            """, connection);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(0, reader.GetInt64(0));
        Assert.Equal(0, reader.GetInt64(1));
    }

    [Fact]
    public async Task LiveSubscriptionPollsDatabaseAcrossInstancesAndRestart()
    {
        var earlier = await _journal.AppendAsync(_owner, "session-1", Turn(Guid.NewGuid(), "turns/before"));
        var replay = await NewJournal().ReplayAsync(_owner, new SessionEventPageRequest("session-1"));
        Assert.Equal(earlier.Event.EventId, replay.Events.Single().EventId);

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var subscription = NewJournal().SubscribeAsync(_owner,
            new SessionSubscriptionRequest("session-1", replay.NextCursor, MaximumEvents: 1, MaximumDurationSeconds: 5),
            cancellation.Token).GetAsyncEnumerator(cancellation.Token);
        var nextEvent = Turn(Guid.NewGuid(), "turns/after");
        await NewJournal().AppendAsync(_owner, "session-1", nextEvent);

        Assert.True(await subscription.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(nextEvent.EventId, subscription.Current.Event.EventId);
        Assert.Equal(2, subscription.Current.Event.Position);
        Assert.False(string.IsNullOrWhiteSpace(subscription.Current.NextCursor));

        using var reconnectCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var reconnected = NewJournal().SubscribeAsync(_owner,
            new SessionSubscriptionRequest(
                "session-1", subscription.Current.NextCursor, MaximumEvents: 1, MaximumDurationSeconds: 5),
            reconnectCancellation.Token).GetAsyncEnumerator(reconnectCancellation.Token);
        var afterReconnect = Turn(Guid.NewGuid(), "turns/after-reconnect");
        await NewJournal().AppendAsync(_owner, "session-1", afterReconnect);

        Assert.True(await reconnected.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(afterReconnect.EventId, reconnected.Current.Event.EventId);
        Assert.Equal(3, reconnected.Current.Event.Position);
    }

    [Fact]
    public async Task ClaimsAndSessionOwnershipBlockCrossProjectAndCrossRunAccess()
    {
        var otherProject = Principal("project-2", "run-1");
        var otherRun = Principal("project-1", "run-2");
        await Assert.ThrowsAsync<SessionNotFoundException>(() =>
            _journal.AppendAsync(otherProject, "session-1", Turn(Guid.NewGuid(), "turns/foreign")));
        await Assert.ThrowsAsync<SessionNotFoundException>(() =>
            _journal.ReplayAsync(otherRun, new SessionEventPageRequest("session-1")));
        await Assert.ThrowsAsync<SessionAccessDeniedException>(() =>
            _journal.ReplayRunAsync(_owner, new SessionRunEventPageRequest("project-2", "run-1")));
        await Assert.ThrowsAsync<SessionAuthenticationException>(() =>
            _journal.CreateSessionAsync(Principal("project-1", null), "session-2", _binding));
        await Assert.ThrowsAsync<SessionAuthenticationException>(() =>
            _journal.ReplayAsync(Principal("project-1", "run-1", "run-2"),
                new SessionEventPageRequest("session-1")));

        var cursor = await _journal.ReplayAsync(_owner, new SessionEventPageRequest("session-1"));
        await Assert.ThrowsAsync<SessionNotFoundException>(() =>
            _journal.ReplayAsync(otherProject,
                new SessionEventPageRequest("session-1", cursor.NextCursor)));
    }

    [Fact]
    public async Task IdentityBrokerPrincipalCanAccessOnlyItsCoreGrantedProjectRun()
    {
        var existing = await _journal.AppendAsync(_owner, "session-1", Turn(Guid.NewGuid(), "turns/owned"));
        var owned = await _journal.ReplayRunAsync(
            _owner, new SessionRunEventPageRequest("project-1", "run-1"));
        Assert.Equal(existing.Event.EventId, Assert.Single(owned.Events).EventId);
        Assert.DoesNotContain(_owner.Claims, claim =>
            claim.Type is "tenant_id" or Claims.Role ||
            claim.Value is "platform_admin" or "orchestrator");

        var missingOwner = IdentityBrokerPrincipal(projectId: null, runId: null);
        await Assert.ThrowsAsync<SessionAuthenticationException>(() =>
            _journal.ReplayRunAsync(missingOwner,
                new SessionRunEventPageRequest("project-1", "run-1")));

        var foreignOwner = IdentityBrokerPrincipal(projectId: "project-2", runId: "run-1");
        await Assert.ThrowsAsync<SessionAccessDeniedException>(() =>
            _journal.ReplayRunAsync(foreignOwner,
                new SessionRunEventPageRequest("project-1", "run-1")));
        await Assert.ThrowsAsync<SessionNotFoundException>(() =>
            _journal.ReplayRunAsync(foreignOwner,
                new SessionRunEventPageRequest("project-2", "run-1")));
    }

    [Fact]
    public async Task RunBindingIsDurableImmutableAndComparedOnRepeatedCreate()
    {
        var stored = await _journal.GetProviderBindingAsync(_owner, "session-1");
        Assert.True(_binding.Matches(stored));
        Assert.Equal(NativePostgresSessionsProvider.ProviderId, stored.ProviderId);
        Assert.Equal("options-v1", stored.OptionsRevision);
        Assert.Equal("resource-1", stored.ResourceId);
        Assert.Equal(4, stored.ResourceGeneration);
        Assert.Equal(SessionsCapabilities.All, stored.NegotiatedCapabilities);

        var changed = new SessionProviderBinding(
            stored.ProjectId, stored.RunId, stored.ProviderId, stored.AdapterVersion,
            stored.OptionsSchemaVersion, stored.OptionsRevision, stored.ResourceId,
            stored.ResourceGeneration + 1, stored.NegotiatedCapabilities);
        await Assert.ThrowsAsync<SessionProviderBindingConflictException>(() =>
            _journal.CreateSessionAsync(_owner, "session-1", changed));
        await Assert.ThrowsAsync<SessionProviderBindingConflictException>(() =>
            _journal.CreateSessionAsync(_owner, "session-3", changed));

        await _journal.CreateSessionAsync(_owner, "session-2", stored);
        Assert.True(stored.Matches(await _journal.GetProviderBindingAsync(_owner, "session-2")));
        Assert.True(stored.Matches(await _journal.GetProviderBindingAsync(_owner, "session-1")));
    }

    [Fact]
    public async Task UpgradedProviderPreservesLegacyRunCapabilitiesAndPinsExpandedCapabilitiesForNewRuns()
    {
        var legacyRun = Principal("project-1", "legacy-run");
        var legacyCapabilities = SessionsCapabilities.All
            .Remove(SessionsCapabilities.PolicyEvaluations)
            .Remove(SessionsCapabilities.Fork);
        var legacyBinding = new SessionProviderBinding(
            "project-1",
            "legacy-run",
            NativePostgresSessionsProvider.ProviderId,
            NativePostgresSessionsProvider.AdapterVersion,
            NativePostgresSessionsProvider.OptionsSchemaVersion,
            _options.OptionsRevision,
            _options.ResourceId,
            _options.ResourceGeneration,
            legacyCapabilities);
        await _journal.CreateSessionAsync(legacyRun, "legacy-root", legacyBinding);

        var restartedJournal = new PostgresSessionsJournal(_fixture.DataSource, _options);
        var provider = new NativePostgresSessionsProvider();
        var upgradedBindingService = new SessionsProviderBindingService(
            provider, _catalog, _resolver, _options, _fixture.DataSource, restartedJournal);

        var pinned = await restartedJournal.GetRunProviderBindingAsync(
            legacyRun, "project-1", "legacy-run");
        await upgradedBindingService.VerifyPinnedAsync(legacyRun, pinned);
        Assert.Equal(legacyCapabilities, pinned.NegotiatedCapabilities);

        Assert.DoesNotContain(SessionsCapabilities.PolicyEvaluations, pinned.NegotiatedCapabilities);
        Assert.DoesNotContain(SessionsCapabilities.Fork, pinned.NegotiatedCapabilities);
        var beforePolicyAppend = await ReadRunEventStateAsync();
        Assert.Equal(0, beforePolicyAppend.Position);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<PostgresSessionsJournal>(restartedJournal);
        builder.Services.AddSingleton<ISessionsJournal>(restartedJournal);
        builder.Services.AddSingleton<ISessionsProviderBinder>(upgradedBindingService);
        builder.Services.AddSingleton<ICoordinationOwnerClient>(new UnusedCoordinationOwnerClient());
        await using (var app = builder.Build())
        {
            app.Use(async (context, next) =>
            {
                context.User = legacyRun;
                await next();
            });
            app.UseAuthorization();
            app.MapEventsAndSessionsEndpoints();
            await app.StartAsync();

            using var client = app.GetTestClient();
            using var response = await client.PostAsJsonAsync(
                "/internal/sessions/legacy-root/policy-evaluations",
                new PolicyEvaluationReceiptReferenceRequest(Guid.NewGuid()));
            var responseBody = await response.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Contains("sessions_provider_binding_conflict", responseBody, StringComparison.Ordinal);
        }
        Assert.Equal(beforePolicyAppend, await ReadRunEventStateAsync());

        var first = await restartedJournal.AppendAsync(
            legacyRun, "legacy-root", Turn(Guid.NewGuid(), "turns/legacy-root"));
        Assert.Equal(1, first.Event.Position);
        var replay = await restartedJournal.ReplayAsync(
            legacyRun, new SessionEventPageRequest("legacy-root"));
        Assert.Equal(first.Event.EventId, Assert.Single(replay.Events).EventId);

        var beforeFork = await ReadRunEventStateAsync();
        var forkRequest = new SessionForkRequest(
            "legacy-fork-target",
            first.Event.EventId,
            replay.NextCursor!,
            "legacy-fork-once");
        await Assert.ThrowsAsync<SessionForkUnsupportedException>(() =>
            restartedJournal.ForkFromExplicitEventAsync(
                legacyRun,
                "legacy-root",
                forkRequest,
                static _ => Task.CompletedTask));
        Assert.Equal(beforeFork, await ReadRunEventStateAsync());
        await using (var verifyTarget = await _fixture.DataSource.OpenConnectionAsync())
        await using (var targetCount = new NpgsqlCommand($"""
            SELECT count(*) FROM "{_schema}".sessions
            WHERE project_id = @project AND run_id = @run AND session_id = @target
            """, verifyTarget))
        {
            targetCount.Parameters.AddWithValue("project", NpgsqlDbType.Varchar, legacyBinding.ProjectId);
            targetCount.Parameters.AddWithValue("run", NpgsqlDbType.Varchar, legacyBinding.RunId);
            targetCount.Parameters.AddWithValue("target", NpgsqlDbType.Varchar, forkRequest.TargetSessionId);
            Assert.Equal(0L, await targetCount.ExecuteScalarAsync());
        }

        await using (var subscription = restartedJournal.SubscribeAsync(
            legacyRun, new SessionSubscriptionRequest("legacy-root", MaximumEvents: 1))
            .GetAsyncEnumerator())
        {
            Assert.True(await subscription.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(first.Event.EventId, subscription.Current.Event.EventId);
        }

        var additionalSessionBinding = await upgradedBindingService.ResolveAndPinAsync(legacyRun);
        Assert.Equal(legacyCapabilities, additionalSessionBinding.NegotiatedCapabilities);
        await restartedJournal.CreateSessionAsync(legacyRun, "legacy-child", additionalSessionBinding);
        Assert.True(additionalSessionBinding.Matches(
            await restartedJournal.GetProviderBindingAsync(legacyRun, "legacy-child")));

        var newRun = Principal("project-1", "new-run");
        var newRunBinding = await upgradedBindingService.ResolveAndPinAsync(newRun);
        Assert.Equal(SessionsCapabilities.All, newRunBinding.NegotiatedCapabilities);
        Assert.Contains(SessionsCapabilities.PolicyEvaluations, newRunBinding.NegotiatedCapabilities);

        async Task<(long Position, long Events, long Inbox, long Outbox)> ReadRunEventStateAsync()
        {
            await using var connection = await _fixture.DataSource.OpenConnectionAsync();
            await using var command = new NpgsqlCommand($"""
                SELECT
                    COALESCE((SELECT last_position FROM "{_schema}".session_run_streams
                        WHERE project_id = 'project-1' AND run_id = 'legacy-run'), 0),
                    (SELECT count(*) FROM "{_schema}".session_events),
                    (SELECT count(*) FROM "{_schema}".consumer_inbox_receipts),
                    (SELECT count(*) FROM "{_schema}".outbox_events)
                """, connection);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
        }
    }

    [Fact]
    public async Task LaterOperationsRejectChangedOrMissingPinnedProviderBinding()
    {
        var changedOptions = _options with { OptionsRevision = "options-v2", ResourceGeneration = 5 };
        var provider = new NativePostgresSessionsProvider();
        var registration = provider.CreateRegistration(_options);
        var changedCatalog = Assert.IsType<ProviderCatalog>(ProviderCatalog.Create(
            [provider.CreateRegistration(changedOptions)],
            [new ProviderSelection(ProviderSeam.Sessions, NativePostgresSessionsProvider.ProviderId)],
            []).Value);
        var changedBindingService = new SessionsProviderBindingService(
            provider, changedCatalog, new ProviderResolver(changedCatalog), changedOptions,
            _fixture.DataSource, _journal);
        var stored = await _journal.GetProviderBindingAsync(_owner, "session-1");
        await Assert.ThrowsAsync<SessionPinnedProviderUnavailableException>(() =>
            changedBindingService.VerifyPinnedAsync(_owner, stored));

        var missingCatalog = Assert.IsType<ProviderCatalog>(ProviderCatalog.Create([], [], []).Value);
        var missingBindingService = new SessionsProviderBindingService(
            provider, missingCatalog, new ProviderResolver(missingCatalog), _options,
            _fixture.DataSource, _journal);
        await Assert.ThrowsAsync<SessionPinnedProviderUnavailableException>(() =>
            missingBindingService.VerifyPinnedAsync(_owner, stored));

        var unsupportedCapabilities = stored.NegotiatedCapabilities.Add("sessions.unsupported");
        var tampered = new SessionProviderBinding(
            stored.ProjectId, stored.RunId, stored.ProviderId, stored.AdapterVersion,
            stored.OptionsSchemaVersion, stored.OptionsRevision, stored.ResourceId,
            stored.ResourceGeneration, unsupportedCapabilities);
        await Assert.ThrowsAsync<SessionPinnedProviderUnavailableException>(() =>
            _bindingService.VerifyPinnedAsync(_owner, tampered));

        var narrowedDescriptor = registration.Descriptor with
        {
            AdvertisedCapabilities = stored.NegotiatedCapabilities.Remove(SessionsCapabilities.Replay)
        };
        var unsupportedRegistration = registration with { Descriptor = narrowedDescriptor };
        var unsupportedCatalog = Assert.IsType<ProviderCatalog>(ProviderCatalog.Create(
            [unsupportedRegistration],
            [new ProviderSelection(ProviderSeam.Sessions, NativePostgresSessionsProvider.ProviderId)],
            []).Value);
        var unsupportedBindingService = new SessionsProviderBindingService(
            provider, unsupportedCatalog, new ProviderResolver(unsupportedCatalog), _options,
            _fixture.DataSource, _journal);
        await Assert.ThrowsAsync<SessionPinnedProviderUnavailableException>(() =>
            unsupportedBindingService.VerifyPinnedAsync(_owner, stored));
    }

    [Fact]
    public async Task PolicyEvaluationDerivesJournalEventIdWhenUserTurnSharesReceiptIdAndSupportsExactAndConcurrentRetries()
    {
        Assert.Equal(
            Guid.Parse("8127b805-1dcb-a719-05d5-2e5eb9d22fec"),
            PostgresSessionsJournal.CreatePolicyEvaluationEventId(
                Guid.Parse("00000000-0000-0000-0000-000000000001")));

        var principal = CaptureOwnerPrincipal();
        var identity = new SessionIdentity("project-1", "run-1", "session-1");
        var sharedId = Guid.NewGuid();
        var expectedDerivedId = PostgresSessionsJournal.CreatePolicyEvaluationEventId(sharedId);
        Assert.NotEqual(sharedId, expectedDerivedId);

        var userTurn = await _journal.AppendAsync(principal, "session-1", Turn(sharedId, "turns/shared-id"));
        Assert.Equal(1, userTurn.Event.Position);
        Assert.Equal(sharedId, userTurn.Event.EventId);

        var evidence = PolicyEvaluation(PolicyEvaluationOutcome.Allow, PolicyEvaluationReasonCode.Allowed);
        var receipt = new PolicyEvaluationReceiptView(
            sharedId, "https://identity.test", identity, evidence, DateTimeOffset.UtcNow);

        var first = await _journal.AppendPolicyEvaluationAsync(
            principal, "session-1", receipt, _ => Task.CompletedTask);
        Assert.False(first.IsDuplicate);
        Assert.Equal(expectedDerivedId, first.Event.EventId);
        Assert.Equal(2, first.Event.Position);

        var retries = await Task.WhenAll(
            _journal.AppendPolicyEvaluationAsync(principal, "session-1", receipt, _ => Task.CompletedTask),
            _journal.AppendPolicyEvaluationAsync(principal, "session-1", receipt, _ => Task.CompletedTask));
        Assert.All(retries, retry =>
        {
            Assert.True(retry.IsDuplicate);
            Assert.Equal(expectedDerivedId, retry.Event.EventId);
            Assert.Equal(2, retry.Event.Position);
        });

        var changedReceipt = receipt with
        {
            Evidence = PolicyEvaluation(PolicyEvaluationOutcome.Deny, PolicyEvaluationReasonCode.NoEffectiveGrant)
        };
        await Assert.ThrowsAsync<SessionEventConflictException>(() =>
            _journal.AppendPolicyEvaluationAsync(principal, "session-1", changedReceipt, _ => Task.CompletedTask));

        var replay = await _journal.ReplayAsync(principal, new SessionEventPageRequest("session-1"));
        Assert.Equal(2, replay.Events.Length);
        Assert.Equal(sharedId, replay.Events[0].EventId);
        Assert.Equal(SessionEventKind.Turn, replay.Events[0].Kind);
        Assert.Equal(expectedDerivedId, replay.Events[1].EventId);
        Assert.Equal(SessionEventKind.PolicyEvaluation, replay.Events[1].Kind);

        await using var connection = await _fixture.DataSource.OpenConnectionAsync();
        await using var query = new NpgsqlCommand($"""
            SELECT
                (SELECT count(*) FROM "{_schema}".session_events
                    WHERE project_id = 'project-1' AND run_id = 'run-1' AND event_kind = 'PolicyEvaluation'),
                (SELECT count(*) FROM "{_schema}".outbox_events),
                (SELECT canonical_input->>'policyReceiptId' FROM "{_schema}".session_events
                    WHERE project_id = 'project-1' AND run_id = 'run-1' AND event_id = @derived)
            """, connection);
        query.Parameters.AddWithValue("derived", expectedDerivedId);
        await using var reader = await query.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(1L, reader.GetInt64(0));
        Assert.Equal(2L, reader.GetInt64(1));
        Assert.Equal(sharedId.ToString("D"), reader.GetString(2));
    }

    [Fact]
    public async Task PolicyEvaluationPreservesLegacyRawRowRetriesAndRejectsChangedEvidenceOrSessionOrDeniedAdmission()
    {
        var principal = CaptureOwnerPrincipal();
        var identity = new SessionIdentity("project-1", "run-1", "session-1");
        await _journal.CreateSessionAsync(principal, "session-2", _binding);

        var legacyReceiptId = Guid.NewGuid();
        var evidence = PolicyEvaluation(PolicyEvaluationOutcome.Allow, PolicyEvaluationReasonCode.Allowed);
        var legacyReceipt = new PolicyEvaluationReceiptView(
            legacyReceiptId, "https://identity.test", identity, evidence, DateTimeOffset.UtcNow);

        var identityBytes = System.Text.Encoding.UTF8.GetBytes($"project-1\0run-1\0{legacyReceiptId:D}");
        var digest = System.Security.Cryptography.SHA256.HashData(identityBytes);
        var messageId = $"sessions:{Convert.ToHexString(digest)}";
        var outboxId = new Guid(digest.AsSpan(0, 16));
        var jsonOptions = new System.Text.Json.JsonSerializerOptions
        {
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        };
        var payloadJson = System.Text.Json.JsonSerializer.Serialize<SessionEventPayload>(evidence, jsonOptions);
        var canonicalJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            schemaVersion = SessionsContractVersions.CurrentSchemaVersion,
            eventVersion = SessionsContractVersions.PolicyEvaluationEventVersion,
            eventId = legacyReceiptId,
            projectId = "project-1",
            runId = "run-1",
            sessionId = "session-1",
            payload = (SessionEventPayload)evidence
        }, jsonOptions);
        var occurredAt = DateTimeOffset.UtcNow;
        var envelopeJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            schemaVersion = SessionsContractVersions.CurrentSchemaVersion,
            eventVersion = SessionsContractVersions.PolicyEvaluationEventVersion,
            eventId = legacyReceiptId,
            identity,
            position = 1L,
            occurredAt,
            payload = (SessionEventPayload)evidence,
            objectReferences = Array.Empty<object>()
        }, jsonOptions);

        await using (var connection = await _fixture.DataSource.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await using (var advance = new NpgsqlCommand($"""
                UPDATE "{_schema}".session_run_streams
                SET last_position = 1
                WHERE project_id = 'project-1' AND run_id = 'run-1'
                """, connection, transaction))
                await advance.ExecuteNonQueryAsync();

            await using (var insertEvent = new NpgsqlCommand($"""
                INSERT INTO "{_schema}".session_events
                    (event_id, project_id, run_id, session_id, position, schema_version, event_version,
                     event_kind, occurred_at, payload, canonical_input, object_references)
                VALUES
                    (@event, 'project-1', 'run-1', 'session-1', 1, @schemaVersion, @eventVersion,
                     'PolicyEvaluation', @occurred, @payload, @canonical, '[]'::jsonb)
                """, connection, transaction))
            {
                insertEvent.Parameters.AddWithValue("event", legacyReceiptId);
                insertEvent.Parameters.AddWithValue("schemaVersion", SessionsContractVersions.CurrentSchemaVersion);
                insertEvent.Parameters.AddWithValue("eventVersion", SessionsContractVersions.PolicyEvaluationEventVersion);
                insertEvent.Parameters.AddWithValue("occurred", occurredAt);
                insertEvent.Parameters.AddWithValue("payload", NpgsqlTypes.NpgsqlDbType.Jsonb, payloadJson);
                insertEvent.Parameters.AddWithValue("canonical", NpgsqlTypes.NpgsqlDbType.Jsonb, canonicalJson);
                await insertEvent.ExecuteNonQueryAsync();
            }

            await using (var insertInbox = new NpgsqlCommand($"""
                INSERT INTO "{_schema}".consumer_inbox_receipts (consumer_id, message_id)
                VALUES ('events-and-sessions.session-events', @messageId)
                """, connection, transaction))
            {
                insertInbox.Parameters.AddWithValue("messageId", messageId);
                await insertInbox.ExecuteNonQueryAsync();
            }

            await using (var insertStream = new NpgsqlCommand($"""
                INSERT INTO "{_schema}".outbox_streams (stream_id, last_sequence)
                VALUES ('sessions/project-1/run-1', 1)
                ON CONFLICT (stream_id) DO UPDATE SET last_sequence = 1
                """, connection, transaction))
                await insertStream.ExecuteNonQueryAsync();

            await using (var insertOutbox = new NpgsqlCommand($"""
                INSERT INTO "{_schema}".outbox_events
                    (id, stream_id, sequence, idempotency_key, event_type, event_version, payload, occurred_at)
                VALUES
                    (@outboxId, 'sessions/project-1/run-1', 1, @messageId, 'sessions.event.PolicyEvaluation',
                     @eventVersion, @payload, @occurred)
                """, connection, transaction))
            {
                insertOutbox.Parameters.AddWithValue("outboxId", outboxId);
                insertOutbox.Parameters.AddWithValue("messageId", messageId);
                insertOutbox.Parameters.AddWithValue("eventVersion", SessionsContractVersions.PolicyEvaluationEventVersion);
                insertOutbox.Parameters.AddWithValue("payload", NpgsqlTypes.NpgsqlDbType.Jsonb, envelopeJson);
                insertOutbox.Parameters.AddWithValue("occurred", occurredAt);
                await insertOutbox.ExecuteNonQueryAsync();
            }

            await transaction.CommitAsync();
        }

        var retry = await _journal.AppendPolicyEvaluationAsync(
            principal, "session-1", legacyReceipt, _ => Task.CompletedTask);
        Assert.True(retry.IsDuplicate);
        Assert.Equal(legacyReceiptId, retry.Event.EventId);
        Assert.Equal(1, retry.Event.Position);

        var changedEvidence = legacyReceipt with
        {
            Evidence = PolicyEvaluation(PolicyEvaluationOutcome.Deny, PolicyEvaluationReasonCode.NoEffectiveGrant)
        };
        await Assert.ThrowsAsync<SessionEventConflictException>(() =>
            _journal.AppendPolicyEvaluationAsync(principal, "session-1", changedEvidence, _ => Task.CompletedTask));

        var differentSessionReceipt = legacyReceipt with
        {
            Identity = new SessionIdentity("project-1", "run-1", "session-2")
        };
        await Assert.ThrowsAsync<SessionEventConflictException>(() =>
            _journal.AppendPolicyEvaluationAsync(
                principal, "session-2", differentSessionReceipt, _ => Task.CompletedTask));

        await Assert.ThrowsAsync<SessionAccessDeniedException>(() =>
            _journal.AppendPolicyEvaluationAsync(
                principal,
                "session-1",
                legacyReceipt,
                _ => throw new SessionAccessDeniedException("Admission denied on retry.")));

        await using var verify = await _fixture.DataSource.OpenConnectionAsync();
        await using var countCmd = new NpgsqlCommand($"""
            SELECT count(*) FROM "{_schema}".session_events
            WHERE project_id = 'project-1' AND run_id = 'run-1'
            """, verify);
        Assert.Equal(1L, await countCmd.ExecuteScalarAsync());
    }

    [Fact]
    public async Task PolicyEvaluationSecondReceiptMatchingFirstDerivedIdGetsSeparateDerivedEvent()
    {
        var principal = CaptureOwnerPrincipal();
        var identity = new SessionIdentity("project-1", "run-1", "session-1");
        var evidence = PolicyEvaluation(PolicyEvaluationOutcome.Allow, PolicyEvaluationReasonCode.Allowed);

        var firstReceiptId = Guid.NewGuid();
        var firstDerivedId = PostgresSessionsJournal.CreatePolicyEvaluationEventId(firstReceiptId);
        var secondDerivedId = PostgresSessionsJournal.CreatePolicyEvaluationEventId(firstDerivedId);
        Assert.NotEqual(firstDerivedId, secondDerivedId);

        var first = await _journal.AppendPolicyEvaluationAsync(
            principal,
            "session-1",
            new PolicyEvaluationReceiptView(
                firstReceiptId, "https://identity.test", identity, evidence, DateTimeOffset.UtcNow),
            _ => Task.CompletedTask);
        Assert.False(first.IsDuplicate);
        Assert.Equal(firstDerivedId, first.Event.EventId);
        Assert.Equal(1, first.Event.Position);

        var second = await _journal.AppendPolicyEvaluationAsync(
            principal,
            "session-1",
            new PolicyEvaluationReceiptView(
                firstDerivedId, "https://identity.test", identity, evidence, DateTimeOffset.UtcNow),
            _ => Task.CompletedTask);
        Assert.False(second.IsDuplicate);
        Assert.Equal(secondDerivedId, second.Event.EventId);
        Assert.Equal(2, second.Event.Position);
    }

    [Fact]
    public async Task EventPersistenceFailureRollsBackReceiptAndPositionAndIsNotReturnedAsSuccess()
    {
        await using (var connection = await _fixture.DataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand($"DROP TABLE \"{_schema}\".session_events CASCADE", connection))
            await command.ExecuteNonQueryAsync();

        await Assert.ThrowsAsync<PostgresException>(() =>
            _journal.AppendAsync(
                _owner,
                "session-1",
                Turn(Guid.NewGuid(), "turns/persistence-failure")));

        await using var verify = await _fixture.DataSource.OpenConnectionAsync();
        await using var query = new NpgsqlCommand($"""
            SELECT
                (SELECT last_position FROM "{_schema}".session_run_streams
                    WHERE project_id = 'project-1' AND run_id = 'run-1'),
                (SELECT count(*) FROM "{_schema}".consumer_inbox_receipts),
                (SELECT count(*) FROM "{_schema}".outbox_events)
            """, verify);
        await using var reader = await query.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(0, reader.GetInt64(0));
        Assert.Equal(0, reader.GetInt64(1));
        Assert.Equal(0, reader.GetInt64(2));
    }

    [Fact]
    public async Task NegotiatesLivePostgresThenPinsAndRejectsMismatchedResource()
    {
        var provider = new NativePostgresSessionsProvider();
        var registration = provider.CreateRegistration(_options);
        var catalog = Assert.IsType<Agentweaver.Providers.ProviderCatalog>(
            Agentweaver.Providers.ProviderCatalog.Create(
                [registration],
                [new Agentweaver.Abstractions.ProviderSelection(
                    Agentweaver.Abstractions.ProviderSeam.Sessions,
                    NativePostgresSessionsProvider.ProviderId)],
                []).Value);
        var resolver = new Agentweaver.Providers.ProviderResolver(catalog);
        var request = new Agentweaver.Abstractions.ProviderResolutionRequest(
            Agentweaver.Abstractions.ProviderSeam.Sessions,
            null,
            NativePostgresSessionsProvider.AdapterVersion,
            NativePostgresSessionsProvider.OptionsSchemaVersion,
            SessionsCapabilities.All);
        var activities = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == TelemetrySignals.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Add
        };
        ActivitySource.AddActivityListener(listener);
        var binding = await provider.ResolveNegotiateAndPinAsync(
            resolver, request, _options, _fixture.DataSource, "resource-1", "run-1");
        Assert.True(binding.IsSuccess);
        Assert.Equal("resource-1", binding.Value!.Resource.ResourceId);
        Assert.Equal(_fixture.DatabaseName, _options.ExpectedDatabaseName);
        Assert.Equal(4, binding.Value.Resource.Generation);
        Assert.Equal(SessionsCapabilities.All, binding.Value.NegotiatedCapabilities);
        var activity = Assert.Single(activities);
        Assert.Equal("sessions.provider.binding.pinned", activity.OperationName);
        Assert.Equal("Sessions", activity.GetTagItem("provider.seam"));
        Assert.Equal(NativePostgresSessionsProvider.ProviderId, activity.GetTagItem("provider.resolved.id"));
        Assert.Equal(binding.Value.ProviderId, activity.GetTagItem("provider.pinned.id"));
        Assert.Equal("1.0.0", activity.GetTagItem("provider.adapter.version"));
        Assert.Equal(1, activity.GetTagItem("provider.options.schema_version"));
        Assert.Equal(_options.OptionsRevision, activity.GetTagItem("provider.options.revision"));
        var resourceIdHash = Assert.IsType<string>(activity.GetTagItem("provider.resource.id_hash"));
        Assert.Equal(24, resourceIdHash.Length);
        Assert.NotEqual(_options.ResourceId, resourceIdHash);
        Assert.Equal(_options.ResourceGeneration, activity.GetTagItem("provider.resource.generation"));
        Assert.Equal(SessionsCapabilities.All.OrderBy(value => value, StringComparer.Ordinal),
            Assert.IsType<string[]>(activity.GetTagItem("provider.negotiated_capabilities")));
        Assert.DoesNotContain(activity.Tags, tag =>
            tag.Key.Contains("credential", StringComparison.OrdinalIgnoreCase) ||
            tag.Key.Contains("password", StringComparison.OrdinalIgnoreCase));

        using var failingListener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == TelemetrySignals.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = _ => throw new InvalidOperationException("simulated telemetry export failure")
        };
        ActivitySource.AddActivityListener(failingListener);
        var stillPinned = await provider.ResolveNegotiateAndPinAsync(
            resolver, request, _options, _fixture.DataSource, "resource-1", "run-1");
        Assert.True(stillPinned.IsSuccess);

        var mismatch = await provider.ResolveNegotiateAndPinAsync(
            resolver, request, _options, _fixture.DataSource, "wrong-resource", "run-1");
        Assert.False(mismatch.IsSuccess);
        Assert.Equal(Agentweaver.Providers.ProviderErrorCode.ResourceMismatch, mismatch.Error!.Code);
    }

    private PostgresSessionsJournal NewJournal(NpgsqlDataSource? dataSource = null) =>
        new(dataSource ?? _fixture.DataSource, _options);

    private PostgresAddressedMessageStore NewMessageStore(NpgsqlDataSource? dataSource = null) => new(
        dataSource ?? _fixture.DataSource,
        _options,
        _messagingOptions,
        _messagingProvider,
        _resolver,
        NewJournal(dataSource),
        "https://identity.example");

    private static AddressedMessageDraft Message(
        string idempotencyKey,
        AddressedMessageDeliveryMode deliveryMode,
        string senderSession = "session-1",
        string recipientSession = "session-2") =>
        new(
            new SessionIdentity("project-1", "run-1", senderSession),
            new SessionIdentity("project-1", "run-1", recipientSession),
            idempotencyKey,
            deliveryMode,
            AddressedMessagePurpose.Progress,
            AddressedMessageKind.Text,
            Payload("""{"text":"status"}"""),
            SenderFence: 4,
            RecipientFence: 4);

    private static System.Text.Json.JsonElement Payload(string json)
    {
        using var document = System.Text.Json.JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static AppendSessionEvent Turn(Guid eventId, string key) =>
        new(eventId, SessionsContractVersions.CurrentSchemaVersion, SessionsContractVersions.CurrentEventVersion,
            new TurnSessionPayload("user", Ref(key)));

    private static AppendSessionEvent PolicyEvaluationEvent(
        Guid eventId,
        PolicyEvaluationSessionPayload payload) =>
        new(eventId, SessionsContractVersions.CurrentSchemaVersion,
            SessionsContractVersions.PolicyEvaluationEventVersion, payload);

    private static PolicyEvaluationSessionPayload PolicyEvaluation(
        PolicyEvaluationOutcome outcome,
        PolicyEvaluationReasonCode reasonCode) =>
        new(
            "33333333-3333-3333-3333-333333333333",
            "tenant-1",
            "step-1",
            "grant-1",
            "revision-1",
            "coordination.decision",
            "coordinator.question.respond",
            outcome,
            reasonCode,
            1,
            "agt.default",
            "1.0.0",
            1,
            "options-2026-10");

    private static string CreateRunToken(
        RSA signingKey,
        string issuer,
        string audience,
        string runId = "run-1")
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var header = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", typ = "at+jwt" }));
        var payload = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new
        {
            iss = issuer,
            aud = audience,
            sub = "33333333-3333-3333-3333-333333333333",
            project_id = "project-1",
            run_id = runId,
            scope = "openid",
            nbf = now - 60,
            exp = now + 300
        }));
        var unsignedToken = $"{header}.{payload}";
        var signature = signingKey.SignData(
            Encoding.ASCII.GetBytes(unsignedToken),
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        return $"{unsignedToken}.{Base64Url(signature)}";
    }

    private static string CreateProjectReadToken(
        RSA signingKey,
        string issuer,
        string[] audiences,
        string subject)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var header = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", typ = "at+jwt" }));
        var payload = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new
        {
            iss = issuer,
            aud = audiences,
            sub = subject,
            scope = "api.read",
            nbf = now - 60,
            exp = now + 300
        }));
        var unsignedToken = $"{header}.{payload}";
        var signature = signingKey.SignData(
            Encoding.ASCII.GetBytes(unsignedToken),
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        return $"{unsignedToken}.{Base64Url(signature)}";
    }

    private static string Base64Url(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class AllowForkAdmissionClient : ICoordinationOwnerClient
    {
        public List<(SessionIdentity Source, SessionForkRequest Request)> Admissions { get; } = [];

        public Task<MessageRouteBinding> ValidateMessageRouteAsync(
            HttpContext context,
            string projectId,
            string runId,
            MessageRouteValidationRequest request,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CoordinationSessionBinding> GetSessionBindingAsync(
            HttpContext context,
            string projectId,
            string runId,
            string sessionId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<PolicyEvaluationReceiptView> ReadPolicyEvaluationReceiptAsync(
            HttpContext context,
            SessionIdentity identity,
            Guid receiptId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task ValidatePolicyEvaluationReceiptAdmissionAsync(
            HttpContext context,
            SessionIdentity identity,
            Guid receiptId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ProducedRunCaptureProof> ReadProducedRunCaptureProofAsync(
            HttpContext context,
            SessionIdentity identity,
            string captureId,
            CancellationToken cancellationToken = default,
            bool notFoundIsMissing = false) =>
            throw new NotSupportedException();

        public Task<SessionForkAdmissionReceipt> ValidateSessionForkAdmissionAsync(
            HttpContext context,
            SessionIdentity source,
            SessionForkRequest request,
            CancellationToken cancellationToken = default)
        {
            Admissions.Add((source, request));
            return Task.FromResult(new SessionForkAdmissionReceipt(
                Guid.Parse("11111111-1111-1111-1111-111111111111"),
                source,
                request.TargetSessionId,
                request.SourceEventId,
                request.SourceCursor,
                request.IdempotencyKey,
                1,
                "https://identity.test",
                "33333333-3333-3333-3333-333333333333",
                new string('A', 64)));
        }
    }

    private sealed class FixedSessionsProviderBinder(SessionProviderBinding binding) : ISessionsProviderBinder
    {
        public Task<SessionProviderBinding> ResolveAndPinAsync(
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(binding);

        public Task VerifyPinnedAsync(
            ClaimsPrincipal principal,
            SessionProviderBinding requestedBinding,
            CancellationToken cancellationToken = default) =>
            binding.Matches(requestedBinding)
                ? Task.CompletedTask
                : Task.FromException(new SessionPinnedProviderUnavailableException(
                    "The test provider binding does not match the persisted binding."));
    }

    private static ClaimsPrincipal CaptureOwnerPrincipal()
    {
        var principal = IdentityBrokerPrincipal("project-1", "run-1");
        principal.Identities.Single().AddClaim(new Claim("iss", "https://identity.test"));
        return principal;
    }

    private static ProducedRunCaptureSessionPayload CapturePayload()
    {
        var identity = new SessionIdentity("project-1", "run-1", "session-1");
        var manifestBytes = new byte[] { 0x7B };
        var packageBytes = CapturePackageBytes();
        var acceptedSelectionHash = new string('a', 64);
        var workspaceIncarnationId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var baseSha = new string('b', 40);
        var treeSha = new string('c', 40);
        var manifestSha = Convert.ToHexStringLower(SHA256.HashData(manifestBytes));
        var captureIdentity = ProducedRunCaptureContractValidation.CreateIdentity(
            identity, "source-pin-test", acceptedSelectionHash, "workspace-test",
            workspaceIncarnationId, "main", "repo-test", 1, baseSha, treeSha, manifestSha);
        var proof = new ProducedRunCaptureProof(
            ProducedRunCaptureLimits.ContractVersion,
            identity,
            captureIdentity.CaptureId,
            captureIdentity.EventId,
            "https://identity.test",
            "33333333-3333-3333-3333-333333333333",
            "tenant-test",
            "source-pin-test",
            acceptedSelectionHash,
            "workspace-test",
            workspaceIncarnationId,
            "main",
            "repo-test",
            1,
            baseSha,
            treeSha,
            manifestSha,
            manifestBytes.Length,
            Convert.ToHexStringLower(SHA256.HashData(Array.Empty<byte>())),
            0,
            Convert.ToHexStringLower(SHA256.HashData(packageBytes)),
            packageBytes.Length,
            DateTimeOffset.UnixEpoch);
        return new(proof, ProducedRunCaptureContractValidation.CreatePackageReference(proof));
    }

    private static byte[] CapturePackageBytes()
    {
        var packageBytes = new byte[ProducedRunCaptureLimits.PackageHeaderBytes];
        "AWSCAP01"u8.CopyTo(packageBytes);
        return packageBytes;
    }

    private static ProjectsAuthorizationContextResponse CaptureReadAuthority(string actorId) =>
        new(
            1,
            "https://identity.test",
            actorId,
            "tenant-test",
            1,
            "project-1",
            "run-1",
            [new ProjectsEffectiveAuthority(
                "project", "project-1", [new ProjectsAuthorizationPermissionGrant("readRunSelection", 1)])]);

    private static SessionObjectReference Ref(string key) => new(new ObjectKey(key), "transcript", 128);

    private static ClaimsPrincipal Principal(string? projectId, string? runId, params string[] extraRunIds)
        => IdentityBrokerPrincipal(projectId, runId, extraRunIds);

    private static ClaimsPrincipal IdentityBrokerPrincipal(
        string? projectId, string? runId, params string[] extraRunIds)
    {
        var identity = new ClaimsIdentity("identity-broker-profile", Claims.Name, Claims.Role);
        identity.AddClaim(new Claim(Claims.Subject, "33333333-3333-3333-3333-333333333333"));
        if (projectId is not null) identity.AddClaim(new Claim("project_id", projectId));
        if (runId is not null) identity.AddClaim(new Claim("run_id", runId));
        identity.AddClaims(extraRunIds.Select(value => new Claim("run_id", value)));
        var principal = new ClaimsPrincipal(identity);
        principal.SetScopes(["openid"]);
        principal.SetResources(["agentweaver.events"]);
        return principal;
    }

    private sealed class CaptureProjectsAuthorizationContextClient(
        params ProjectsAuthorizationContextResponse[] responses) : IProjectsAuthorizationContextClient
    {
        private int _callCount;

        public int CallCount => _callCount;

        public Task<ProjectsAuthorizationContextResponse> GetCurrentAsync(
            HttpContext context,
            CancellationToken cancellationToken = default)
        {
            var index = Interlocked.Increment(ref _callCount) - 1;
            return Task.FromResult(responses[Math.Min(index, responses.Length - 1)]);
        }

        public Task<ProjectsAuthorizationContextResponse> GetProjectReadAsync(
            HttpContext context,
            string projectId,
            string ownerAudience,
            CancellationToken cancellationToken) =>
            Task.FromException<ProjectsAuthorizationContextResponse>(
                new NotSupportedException("Project reads are not configured in this test fake."));
    }

    private sealed class ProjectAuthorizationHandler : HttpMessageHandler
    {
        private readonly ProjectsAuthorizationContextResponse _authorization;
        private readonly string? _tenantBProjectId;
        private int _calls;

        public ProjectAuthorizationHandler(
            ProjectsAuthorizationContextResponse authorization,
            string? tenantBProjectId = null)
        {
            _authorization = authorization;
            _tenantBProjectId = tenantBProjectId;
        }

        public int Calls => Volatile.Read(ref _calls);
        public ProjectsAuthorizationContextResponse Authorization => _authorization;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _calls);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            if (request.RequestUri!.AbsolutePath.StartsWith("/api/projects/", StringComparison.Ordinal))
            {
                Assert.Equal($"/api/projects/{_tenantBProjectId}", request.RequestUri.AbsolutePath);
                var tenant = Assert.Single(request.Headers.GetValues("X-Agentweaver-Tenant"));
                if (tenant == "tenant-b")
                {
                    var project = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new { projectId = _tenantBProjectId }),
                        Headers = { CacheControl = new CacheControlHeaderValue { NoStore = true } }
                    };
                    return Task.FromResult(project);
                }

                // Projects hides this tenant-B project from the tenant-A admin.
                Assert.Equal("tenant-1", tenant);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
            Assert.Equal("tenant-1", Assert.Single(request.Headers.GetValues("X-Agentweaver-Tenant")));
            Assert.Equal("/api/authorization/context", request.RequestUri.AbsolutePath);
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(_authorization),
                Headers = { CacheControl = new CacheControlHeaderValue { NoStore = true } }
            };
            return Task.FromResult(response);
        }
    }

    private sealed class CaptureCoordinationOwnerClient : ICoordinationOwnerClient
    {
        private readonly ProducedRunCaptureProof _proof;
        private int _proofReadCount;
        private int _lastNotFoundIsMissing;
        private int _withheld;

        public CaptureCoordinationOwnerClient(ProducedRunCaptureProof proof) => _proof = proof;

        public int ProofReadCount => Volatile.Read(ref _proofReadCount);
        public bool LastNotFoundIsMissing => Volatile.Read(ref _lastNotFoundIsMissing) != 0;
        public void Withhold() => Volatile.Write(ref _withheld, 1);

        public Task<ProducedRunCaptureProof> ReadProducedRunCaptureProofAsync(
            HttpContext context,
            SessionIdentity identity,
            string captureId,
            CancellationToken cancellationToken = default,
            bool notFoundIsMissing = false)
        {
            _ = Interlocked.Increment(ref _proofReadCount);
            Volatile.Write(ref _lastNotFoundIsMissing, notFoundIsMissing ? 1 : 0);
            if (Volatile.Read(ref _withheld) != 0 ||
                _proof.Identity != identity ||
                _proof.CaptureId != captureId)
                return Task.FromException<ProducedRunCaptureProof>(
                    new CoordinationOwnerClientException(
                        notFoundIsMissing ? "source_control_output_capture_not_found" :
                            "coordination_owner_unavailable",
                        notFoundIsMissing ? StatusCodes.Status404NotFound :
                            StatusCodes.Status502BadGateway));
            return Task.FromResult(_proof);
        }

        public Task<MessageRouteBinding> ValidateMessageRouteAsync(
            HttpContext context,
            string projectId,
            string runId,
            MessageRouteValidationRequest request,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CoordinationSessionBinding> GetSessionBindingAsync(
            HttpContext context,
            string projectId,
            string runId,
            string sessionId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<SessionForkAdmissionReceipt> ValidateSessionForkAdmissionAsync(
            HttpContext context,
            SessionIdentity source,
            SessionForkRequest request,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<PolicyEvaluationReceiptView> ReadPolicyEvaluationReceiptAsync(
            HttpContext context,
            SessionIdentity identity,
            Guid receiptId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task ValidatePolicyEvaluationReceiptAdmissionAsync(
            HttpContext context,
            SessionIdentity identity,
            Guid receiptId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class CaptureObjectStore(Func<CancellationToken, Task>? beforeRead = null) : IObjectStore
    {
        private readonly Dictionary<string, byte[]> _objects = new(StringComparer.Ordinal);

        public int Count => _objects.Count;

        public Task WriteAsync(
            ObjectKey key,
            Stream content,
            CancellationToken cancellationToken = default)
        {
            if (_objects.ContainsKey(key.Value))
                throw new InvalidOperationException("Object keys are create-only.");
            return WriteCoreAsync(key, content, cancellationToken);
        }

        public async Task<ObjectRead?> ReadAsync(
            ObjectKey key,
            CancellationToken cancellationToken = default)
        {
            if (beforeRead is not null)
                await beforeRead(cancellationToken);
            if (!_objects.TryGetValue(key.Value, out var bytes))
                return null;
            var stream = new MemoryStream(bytes.ToArray(), writable: false);
            return new ObjectRead(stream, bytes.Length, stream.Dispose);
        }

        public Task<bool> DeleteAsync(ObjectKey key, CancellationToken cancellationToken = default) =>
            Task.FromResult(_objects.Remove(key.Value));

        private async Task WriteCoreAsync(
            ObjectKey key,
            Stream content,
            CancellationToken cancellationToken)
        {
            await using var copy = new MemoryStream();
            await content.CopyToAsync(copy, cancellationToken);
            _objects.Add(key.Value, copy.ToArray());
        }
    }

    private sealed class UnusedCoordinationOwnerClient : ICoordinationOwnerClient
    {
        public Task<MessageRouteBinding> ValidateMessageRouteAsync(
            HttpContext context,
            string projectId,
            string runId,
            MessageRouteValidationRequest request,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The legacy policy route must reject before owner admission.");

        public Task<CoordinationSessionBinding> GetSessionBindingAsync(
            HttpContext context,
            string projectId,
            string runId,
            string sessionId,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The legacy policy route must reject before owner admission.");

        public Task<PolicyEvaluationReceiptView> ReadPolicyEvaluationReceiptAsync(
            HttpContext context,
            SessionIdentity identity,
            Guid receiptId,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The legacy policy route must reject before owner admission.");

        public Task ValidatePolicyEvaluationReceiptAdmissionAsync(
            HttpContext context,
            SessionIdentity identity,
            Guid receiptId,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The legacy policy route must reject before owner admission.");

        public Task<ProducedRunCaptureProof> ReadProducedRunCaptureProofAsync(
            HttpContext context,
            SessionIdentity identity,
            string captureId,
            CancellationToken cancellationToken = default,
            bool notFoundIsMissing = false) =>
            throw new InvalidOperationException("The legacy policy route must reject before owner admission.");

        public Task<SessionForkAdmissionReceipt> ValidateSessionForkAdmissionAsync(
            HttpContext context,
            SessionIdentity source,
            SessionForkRequest request,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The legacy policy route must reject before owner admission.");
    }
}
