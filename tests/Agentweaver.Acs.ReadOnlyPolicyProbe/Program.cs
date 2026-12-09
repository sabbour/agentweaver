using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using AgentControlSpecification;
using Agentweaver.Abstractions;
using Agentweaver.Identity;
using Agentweaver.Orchestrator;
using Agentweaver.Orchestrator.Core;
using Agentweaver.Policy.Acs;
using Agentweaver.Projects.Config;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

StartupHook.RegisterAppResolver();
return await ProbeRunner.RunAsync(args);

static class ProbeRunner
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunFromStartupHook()
    {
        var hookArgs = Environment.GetCommandLineArgs().Skip(1).ToArray();
        return RunAsync(hookArgs).GetAwaiter().GetResult();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static async Task<int> RunAsync(string[] args)
    {
        var mode = args.Length > 0 ? args[0] : throw new InvalidOperationException("Specify orchestrator or projects-config.");
        if (mode != "orchestrator" && mode != "projects-config")
            throw new InvalidOperationException($"Unknown mode: {mode}");

        if (args.Length > 1 && args[1] == "signal")
            return RunSignalCheck();

        var opaPath = Environment.GetEnvironmentVariable("ACS_OPA_PATH") ?? throw new InvalidOperationException("ACS_OPA_PATH missing.");
        if (!File.Exists(opaPath))
            throw new FileNotFoundException("Pinned OPA not found.", opaPath);

        if (!RunCanonicalValidationAndCheckProcessLayout(mode, opaPath))
        {
            Console.WriteLine("policy-probe-complete");
            Console.Out.Flush();
            return 1;
        }

        if (mode == "orchestrator")
            await RunOrchestratorChecksAsync(opaPath);
        else
            await RunProjectsConfigChecksAsync(opaPath);

        Console.WriteLine("policy-probe-complete");
        Console.Out.Flush();
        return 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunSignalCheck()
    {
        using var received = new ManualResetEventSlim(false);
        using var registration = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            Console.WriteLine("policy-probe-sigterm");
            Console.Out.Flush();
            received.Set();
        });

        Console.WriteLine("policy-probe-ready");
        Console.Out.Flush();

        if (!received.Wait(TimeSpan.FromSeconds(25)))
        {
            Console.Error.WriteLine("Timed out waiting for SIGTERM.");
            return 1;
        }

        Console.WriteLine("policy-probe-complete");
        Console.Out.Flush();
        return 23;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool RunCanonicalValidationAndCheckProcessLayout(string mode, string opaPath)
    {
        Require(typeof(NativeAcsArtifactValidator).Assembly.Location.StartsWith("/app/", StringComparison.Ordinal),
            $"Expected Policy.Acs assembly from /app, got {typeof(NativeAcsArtifactValidator).Assembly.Location}");

        var pid1Comm = ReadPid1Comm();
        var dotnetPid = Environment.ProcessId;
        var parentPid = ReadParentPid();
        var defaultArtifact = NativeAcsUnifiedPolicyProfile.DefaultPlatformPolicyArtifact;

        Console.WriteLine($"Probe context: service={mode} pid1={pid1Comm} dotnetPid={dotnetPid} ppid={parentPid} policySha256={defaultArtifact.ContentSha256}");

        var validator = new NativeAcsArtifactValidator(opaPath);
        var validationResult = validator.ValidateComposed(defaultArtifact);
        Console.WriteLine($"ValidateComposed: isValid={validationResult.IsValid} dependencyFailure={validationResult.DependencyFailure?.ToString() ?? "none"} diagnostics={validationResult.Diagnostics.Length}");
        foreach (var diag in validationResult.Diagnostics)
            Console.WriteLine($"ValidateComposed diagnostic: code={diag.Code} path={diag.RelativePath} message={diag.Message}");

        if (validationResult.DependencyFailure == NativeAcsValidationDependencyFailure.OpaUnavailable)
        {
            var manifest = Encoding.UTF8.GetString(defaultArtifact.ManifestBytes.AsSpan());
            var regoModules = defaultArtifact.Files
                .Where(f => f.RelativePath.EndsWith(".rego", StringComparison.Ordinal))
                .ToDictionary(f => f.RelativePath, f => Encoding.UTF8.GetString(f.Bytes.AsSpan()), StringComparer.Ordinal);
            var nativeResult = ArtifactValidator.Validate(manifest, regoModules, opaPath);
            Console.WriteLine($"Native diagnostic rerun: diagnostics={nativeResult.Diagnostics.Count}");
            foreach (var diag in nativeResult.Diagnostics)
                Console.WriteLine($"Native diagnostic rerun: code={diag.Code} message={diag.Message}");
        }

        var processLayoutOk = string.Equals(pid1Comm, "tini", StringComparison.Ordinal) &&
                              dotnetPid != 1 &&
                              parentPid == 1;
        if (!processLayoutOk)
            Console.Error.WriteLine($"Unexpected process layout: pid1={pid1Comm} dotnetPid={dotnetPid} ppid={parentPid}");

        return validationResult.IsValid && validationResult.DependencyFailure is null && processLayoutOk;
    }

    private static string ReadPid1Comm()
    {
        const string path = "/proc/1/comm";
        return File.Exists(path) ? File.ReadAllText(path).Trim() : "unknown";
    }

    private static int ReadParentPid()
    {
        const string path = "/proc/self/status";
        if (!File.Exists(path))
            return -1;
        foreach (var line in File.ReadLines(path))
        {
            if (line.StartsWith("PPid:", StringComparison.Ordinal))
            {
                if (int.TryParse(line.AsSpan(5).Trim(), out var ppid))
                    return ppid;
            }
        }
        return -1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task RunOrchestratorChecksAsync(string opaPath)
{
    Require(typeof(RuntimeRegistrationEndpoints).Assembly.Location.StartsWith("/app/", StringComparison.Ordinal),
        $"Expected Orchestrator assembly from /app, got {typeof(RuntimeRegistrationEndpoints).Assembly.Location}");
    Require(typeof(NativeAcsPolicyEvaluator).Assembly.Location.StartsWith("/app/", StringComparison.Ordinal),
        $"Expected Policy.Acs assembly from /app, got {typeof(NativeAcsPolicyEvaluator).Assembly.Location}");

    var defaultArtifact = NativeAcsUnifiedPolicyProfile.DefaultPlatformPolicyArtifact;
    var source = new FixtureSource(defaultArtifact);
    var store = new FixtureAdmissionStore();
    var configuration = new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?>
        {
            ["Orchestrator:RuntimeRegistration:EnvironmentOwnerAddress"] = "https://environment.test/",
            ["ACS_OPA_PATH"] = opaPath
        }).Build();

    var services = new ServiceCollection();
    Require(services.AddRuntimeRegistrationOwner(
        configuration,
        new OrchestratorOptions(
            "https://issuer.test/", "orchestrator",
            "https://projects.test/", "projects",
            "https://events.test/", "events")),
        "AddRuntimeRegistrationOwner returned false.");
    services.AddSingleton<IRuntimeNativePolicySource>(source);
    services.AddSingleton<IRuntimeNativePolicyAdmissionStore>(store);

    await using var provider = services.BuildServiceProvider();
    using var scope = provider.CreateScope();
    var gate = scope.ServiceProvider.GetRequiredService<RuntimeNativePolicyGate>();
    var (registration, accepted) = RunBinding("byok-model");
    var request = ModelTurnRequest(registration);

    var prep = await gate.PrepareAuthorizeAsync(registration, accepted, request, default);
    await gate.CommitAsync(prep, null, default);
    _ = await gate.RequireVerifyAsync(registration, accepted, request, default);

    var tempWorkRoot = Path.Combine(Path.GetTempPath(), "runtime-native-policy-work");
    Require(Directory.Exists(tempWorkRoot), "Expected /tmp/runtime-native-policy-work to exist.");
    Require(Directory.GetDirectories(tempWorkRoot).Length == 0, "Expected /tmp/runtime-native-policy-work to be cleaned up.");

    var files = defaultArtifact.Files.ToDictionary(f => f.RelativePath, StringComparer.Ordinal);
    var customDeny = NativeAcsUnifiedPolicyProfile.CreateArtifact(
        Encoding.UTF8.GetString(files["policy/actions/data.json"].Bytes.AsSpan()),
        Encoding.UTF8.GetString(files["policy/data.json"].Bytes.AsSpan()),
        "{ \"rules\": [] }",
        Encoding.UTF8.GetString(files["policy/guardrails/data.json"].Bytes.AsSpan()),
        Encoding.UTF8.GetString(files["policy/tool_permissions/data.json"].Bytes.AsSpan()),
        Encoding.UTF8.GetString(files["policy/skills/data.json"].Bytes.AsSpan()));
    source.SetArtifact(customDeny);

    RuntimeAuthorizationException? deniedEx = null;
    try
    {
        await gate.PrepareAuthorizeAsync(registration, accepted, request with { EventId = Guid.NewGuid() }, default);
    }
    catch (RuntimeAuthorizationException ex)
    {
        deniedEx = ex;
    }
    Require(deniedEx is not null && deniedEx.Code == RuntimeNativePolicyGate.DeniedCode,
        $"Expected {RuntimeNativePolicyGate.DeniedCode}, got {deniedEx?.Code}");

    // Negative control: former /app/runtime-native-policy-work fails with native_evaluation_failed and logs 503.
    source.SetArtifact(defaultArtifact);
    var oldEvaluator = new NativeAcsPolicyEvaluator(
        new NativeAcsArtifactValidator(opaPath),
        "/app/runtime-native-policy-work");
    var oldGate = new RuntimeNativePolicyGate(source, new FixtureAdmissionStore(), oldEvaluator);
    RuntimeAuthorizationException? unavailableEx = null;
    try
    {
        await oldGate.PrepareAuthorizeAsync(registration, accepted, request with { EventId = Guid.NewGuid() }, default);
    }
    catch (RuntimeAuthorizationException ex)
    {
        unavailableEx = ex;
    }
    Require(unavailableEx is not null &&
            unavailableEx.Code == RuntimeNativePolicyGate.UnavailableCode &&
            unavailableEx.EvaluatorDiagnosticCode == "native_evaluation_failed" &&
            unavailableEx.NativePolicyBranch == "model_use",
        $"Control check failed: code={unavailableEx?.Code}, diag={unavailableEx?.EvaluatorDiagnosticCode}, branch={unavailableEx?.NativePolicyBranch}");

    var logs = new List<string>();
    var logServices = new ServiceCollection()
        .AddLogging()
        .AddSingleton<ILoggerProvider>(new CapturingLoggerProvider(logs))
        .BuildServiceProvider();
    var httpContext = new DefaultHttpContext { RequestServices = logServices };
    httpContext.Response.Body = new MemoryStream();
    var httpResult = await (Task<IResult>)typeof(RuntimeActionEndpoints)
        .GetMethod("ExecuteAsync", BindingFlags.Static | BindingFlags.NonPublic)!
        .MakeGenericMethod(typeof(object))
        .Invoke(null, [httpContext, new Func<Task<object>>(() => Task.FromException<object>(unavailableEx!))])!;
    await httpResult.ExecuteAsync(httpContext);
    Require(httpContext.Response.StatusCode == 503, $"Expected 503, got {httpContext.Response.StatusCode}");
    httpContext.Response.Body.Position = 0;
    var body = await new StreamReader(httpContext.Response.Body).ReadToEndAsync();
    Require(body == "{\"error\":\"runtime_native_policy_unavailable\"}", $"Unexpected 503 body: {body}");
    Require(logs.Any(l => l.Contains("native_evaluation_failed", StringComparison.Ordinal) && l.Contains("model_use", StringComparison.Ordinal)),
        "Expected 503 log to contain native_evaluation_failed and model_use.");

    Console.WriteLine("Orchestrator read-only container check passed: allow, custom deny, cleanup, and control /app failure.");
}

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task RunProjectsConfigChecksAsync(string opaPath)
{
    Require(typeof(SkillAdmissionService).Assembly.Location.StartsWith("/app/", StringComparison.Ordinal),
        $"Expected Projects.Config assembly from /app, got {typeof(SkillAdmissionService).Assembly.Location}");
    Require(typeof(NativeAcsPolicyEvaluator).Assembly.Location.StartsWith("/app/", StringComparison.Ordinal),
        $"Expected Policy.Acs assembly from /app, got {typeof(NativeAcsPolicyEvaluator).Assembly.Location}");

    var baseFiles = NativeAcsUnifiedPolicyProfile.DefaultPlatformPolicyArtifact.Files.ToDictionary(f => f.RelativePath, StringComparer.Ordinal);
    var allowArtifact = NativeAcsUnifiedPolicyProfile.CreateArtifact(
        Encoding.UTF8.GetString(baseFiles["policy/actions/data.json"].Bytes.AsSpan()),
        Encoding.UTF8.GetString(baseFiles["policy/data.json"].Bytes.AsSpan()),
        Encoding.UTF8.GetString(baseFiles["policy/model_use/data.json"].Bytes.AsSpan()),
        Encoding.UTF8.GetString(baseFiles["policy/guardrails/data.json"].Bytes.AsSpan()),
        Encoding.UTF8.GetString(baseFiles["policy/tool_permissions/data.json"].Bytes.AsSpan()),
        """{"schemaVersion":1,"minimumScore":500,"requireCompletedEvidence":true}""");
    var denyArtifact = NativeAcsUnifiedPolicyProfile.CreateArtifact(
        Encoding.UTF8.GetString(baseFiles["policy/actions/data.json"].Bytes.AsSpan()),
        Encoding.UTF8.GetString(baseFiles["policy/data.json"].Bytes.AsSpan()),
        Encoding.UTF8.GetString(baseFiles["policy/model_use/data.json"].Bytes.AsSpan()),
        Encoding.UTF8.GetString(baseFiles["policy/guardrails/data.json"].Bytes.AsSpan()),
        Encoding.UTF8.GetString(baseFiles["policy/tool_permissions/data.json"].Bytes.AsSpan()),
        """{"schemaVersion":1,"minimumScore":900,"requireCompletedEvidence":true}""");

    var snapshotAllow = new NativeAcsEvaluationSnapshot(
        new SessionIdentity("project-1", "skill-admission", "skill-admission"),
        "tenant-1",
        "skill-admission",
        "skill.admit",
        Skills: new NativeAcsSkillsEvaluationFacts(600, true, false));

    var services = new ServiceCollection();
    var configuration = new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?> { ["ACS_OPA_PATH"] = opaPath }).Build();
    ProjectsConfigNativePolicyRegistration.AddNativeAcsPolicyEvaluator(services, configuration);
    await using var provider = services.BuildServiceProvider();
    using var scope = provider.CreateScope();
    var injectedEvaluator = scope.ServiceProvider.GetRequiredService<NativeAcsPolicyEvaluator>();
    var injectedAllow = await injectedEvaluator.EvaluateComposedAsync(
        allowArtifact, NativeAcsDomainId.Skills, InterventionPoint.PreModelCall, snapshotAllow, projectScope: false, default);
    Require(injectedAllow.Outcome == PolicyEvaluationOutcome.Allow && injectedAllow.ReasonCode == PolicyEvaluationReasonCode.Allowed,
        $"Injected Skills allow failed: {injectedAllow.Outcome} {injectedAllow.DiagnosticCode}");
    var injectedDeny = await injectedEvaluator.EvaluateComposedAsync(
        denyArtifact, NativeAcsDomainId.Skills, InterventionPoint.PreModelCall, snapshotAllow, projectScope: false, default);
    Require(injectedDeny.Outcome == PolicyEvaluationOutcome.Deny,
        $"Injected Skills deny failed: {injectedDeny.Outcome} {injectedDeny.DiagnosticCode}");

    var tempAcsRoot = Path.Combine(Path.GetTempPath(), "acs-evaluation");
    Require(Directory.Exists(tempAcsRoot), "Expected /tmp/acs-evaluation to exist.");
    Require(Directory.GetDirectories(tempAcsRoot).Length == 0, "Expected /tmp/acs-evaluation to be cleaned up after injected path.");

    var dbOptions = new DbContextOptionsBuilder<ProjectsConfigDbContext>()
        .UseNpgsql("Host=localhost;Database=unused")
        .Options;
    await using var db = new ProjectsConfigDbContext(dbOptions);
    var fallbackService = new SkillAdmissionService(db, TimeProvider.System);
    var evaluatorField = typeof(SkillAdmissionService).GetField("_evaluator", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("_evaluator field not found.");
    var fallbackEvaluator = evaluatorField.GetValue(fallbackService) as NativeAcsPolicyEvaluator
        ?? throw new InvalidOperationException("Fallback _evaluator was null.");

    var fallbackAllow = await fallbackEvaluator.EvaluateComposedAsync(
        allowArtifact, NativeAcsDomainId.Skills, InterventionPoint.PreModelCall, snapshotAllow, projectScope: false, default);
    Require(fallbackAllow.Outcome == PolicyEvaluationOutcome.Allow && fallbackAllow.ReasonCode == PolicyEvaluationReasonCode.Allowed,
        $"Fallback Skills allow failed: {fallbackAllow.Outcome} {fallbackAllow.DiagnosticCode}");
    var fallbackDeny = await fallbackEvaluator.EvaluateComposedAsync(
        denyArtifact, NativeAcsDomainId.Skills, InterventionPoint.PreModelCall, snapshotAllow, projectScope: false, default);
    Require(fallbackDeny.Outcome == PolicyEvaluationOutcome.Deny,
        $"Fallback Skills deny failed: {fallbackDeny.Outcome} {fallbackDeny.DiagnosticCode}");
    Require(Directory.GetDirectories(tempAcsRoot).Length == 0, "Expected /tmp/acs-evaluation to be cleaned up after fallback path.");

    // Negative control: former /app/acs-evaluation fails with native_evaluation_failed.
    var oldEvaluator = new NativeAcsPolicyEvaluator(
        new NativeAcsArtifactValidator(opaPath),
        "/app/acs-evaluation");
    var oldResult = await oldEvaluator.EvaluateComposedAsync(
        allowArtifact, NativeAcsDomainId.Skills, InterventionPoint.PreModelCall, snapshotAllow, projectScope: false, default);
    Require(oldResult.Outcome == PolicyEvaluationOutcome.Error && oldResult.DiagnosticCode == "native_evaluation_failed",
        $"Control check failed: {oldResult.Outcome} {oldResult.DiagnosticCode}");

    Console.WriteLine("Projects & Config read-only container check passed: injected, fallback, cleanup, and control /app failure.");
}

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static (RuntimeRegistration Registration, Agentweaver.Orchestrator.AuthorizedRunSelection Accepted) RunBinding(string reference)
    {
        var pin = new RuntimeModelBindingPin(1, reference, "deployment-1", ModelSourceMode.Byok, "7", new string('a', 64))
        {
            ProviderType = "azure"
        };
        var binding = new RuntimeBinding(
            "https://issuer.test/", Guid.NewGuid().ToString("D"), "tenant-1", "project-1", "run-1",
            "session-1", "agent-1", "turn-1", 1, 1, 1, "context-1", new string('b', 64),
            1, "environment-1", "placement-1", 1, "profile-1",
            new Uri("https://runtime.test/configure"), new Uri("https://runtime.test/observe"))
        {
            EnvironmentCurrentFencingGeneration = 1,
            EnvironmentProviderFencingGeneration = 1,
            ModelSelectionReference = reference,
            ModelSourceMode = ModelSourceMode.Byok,
            ModelBindingPin = pin
        };
        var registration = new RuntimeRegistration(Guid.NewGuid(), 1, binding, RuntimeRegistrationState.Active, DateTimeOffset.UtcNow.AddMinutes(5));
        var selection = JsonSerializer.SerializeToElement(
            new { modelSelection = new { reference, sourceMode = "byok", reasoningEffort = "high", modelBindingPin = pin } },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var accepted = new Agentweaver.Orchestrator.AuthorizedRunSelection(
            new Agentweaver.Orchestrator.EffectiveRunSelection("project-1", "run-1", 1, 1, 1, "context-1", selection),
            new Agentweaver.Orchestrator.ProjectsAuthorizationContext(1, binding.ActorIssuer, binding.ActorId, binding.TenantId, 1, "project-1", "run-1", []));
        registration = registration with
        {
            Binding = registration.Binding with
            {
                AcceptedSelectionHash = RuntimeContractValidation.Hash(Encoding.UTF8.GetBytes(selection.GetRawText()))
            }
        };
        return (registration, accepted);
    }

    private static RuntimeActionRequest ModelTurnRequest(RuntimeRegistration registration) =>
        new(1, registration.RuntimeInstanceId, registration.Revision, registration.Binding.ExecutionFence,
            Guid.NewGuid(), "model.turn", RuntimeContractValidation.Hash("prompt"u8));
}

internal static class StartupHook
{
    private static int _resolverRegistered;

    internal static void RegisterAppResolver()
    {
        if (Interlocked.Exchange(ref _resolverRegistered, 1) == 0)
        {
            AssemblyLoadContext.Default.Resolving += (alc, name) =>
            {
                var candidate = Path.Combine("/app", $"{name.Name}.dll");
                return File.Exists(candidate) ? alc.LoadFromAssemblyPath(candidate) : null;
            };
        }
    }

    public static void Initialize()
    {
        RegisterAppResolver();
        var exitCode = ProbeRunner.RunFromStartupHook();
        Environment.Exit(exitCode);
    }
}

file sealed class FixtureSource(NativeAcsArtifact artifact) : IRuntimeNativePolicySource
{
    private NativeAcsArtifact _artifact = artifact;
    private long _revision = 1;
    public void SetArtifact(NativeAcsArtifact artifact) { _artifact = artifact; _revision++; }
    public Task<RuntimeNativePolicySourceSnapshot> ReadAsync(RuntimeRegistration registration, Agentweaver.Orchestrator.AuthorizedRunSelection accepted, CancellationToken cancellationToken)
    {
        ImmutableArray<RuntimeNativePolicyRevision> revisions =
            [new("Platform", "default", "runtime-policy", _revision, _artifact.ContentSha256, _artifact)];
        return Task.FromResult(new RuntimeNativePolicySourceSnapshot(revisions, revisions));
    }
}

file sealed class FixtureAdmissionStore : IRuntimeNativePolicyAdmissionStore
{
    private readonly Dictionary<Guid, RuntimeNativePolicyAdmissionBinding> _items = [];
    public Task<RuntimeNativePolicyAdmissionBinding?> ReadAsync(Guid eventId, CancellationToken cancellationToken) =>
        Task.FromResult(_items.TryGetValue(eventId, out var item) ? item : null);
    public Task StoreAsync(RuntimeNativePolicyAdmissionBinding binding, CancellationToken cancellationToken)
    {
        _items[binding.EventId] = binding;
        return Task.CompletedTask;
    }
}

file sealed class CapturingLoggerProvider(List<string> logs) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new CapturingLogger(logs);
    public void Dispose() { }
    private sealed class CapturingLogger(List<string> logs) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            logs.Add(formatter(state, exception));
    }
}
