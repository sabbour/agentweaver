# Specification: Provider selection and enforcement boundaries

> Part of [ADR 0001: Agentweaver 1.0 platform architecture](../decisions/0001-platform-architecture.md). **Status:** Proposed.

This specification is for service and adapter authors. It separates the existing
provider model from later adapter proposals. A proposed adapter is not selectable
because it appears in this document.

## Problem and goals

Core behavior must not depend on one provider's SDK, resource names, or deployment
mechanics. Selection must preserve current authority and negotiated capabilities
without silently choosing a weaker implementation.

## Non-goals

Provider selection does not grant access, pin credentials, replace the model
resolver, or introduce a local product runtime. Later Canvas and optional adapter
work does not become a v1.1 requirement through this specification.

<a id="summary"></a>

## Intended behavior and requirements

- Agentweaver plans 16 provider seams through versioned .NET contracts; the core retains orchestration, authorization, fencing, and enforcement.
- Providers are in-repository adapters. Azure-backed adapters are the defaults, and optional providers must meet the same contracts and isolation requirements.
- Selection is not uniformly one-provider-per-run: seams are exclusive, ordered, platform-singleton, layered, keyed by meter source, or per application.
- A run pins provider identity, options revision, compatible resources, and negotiated capabilities. It never pins a credential or an authorization decision.
- A sandbox executes AgentHost; Storage holds the agent's workspace, while Object Store holds platform artifacts. Snapshots are optional and never substitute for a consistent run manifest.
- Network egress is generated from narrowing intent; cost accounting uses a durable usage ledger rather than telemetry counters.
- Canvas is a planned rendering seam beside Application Hosting. The current source catalog still names 15 seams; Canvas is not implemented.

## Today in 0.x

Paths refer to the 0.x code on the `dev` branch.

The 0.x API binds most operations to particular backends: Kubernetes sandbox resources, an Azure Files
shared persistent volume, Postgres memory, AGT policy, and GitHub. `SandboxExecutorFactory` selects local or
Kubernetes executors; the local paths do not carry into the cloud-only 1.0 platform. The AgentHost pod has
two regular containers and runs under `kata-vm-isolation` (`k8s/base/sandbox-template-agenthost.yaml`).

Runs, run events, and MAF checkpoints provide partial session state. `CopilotAIAgent` serializes the Copilot
SDK session into a checkpoint, whereas `AddressedMessageService` already persists addressed messages.
Deleting a fenced sandbox claim suspends placement but does not capture a VM snapshot. The common workspace
PVC is mounted by the API, worker, and AgentHost (`k8s/base/pvc-workspace.yaml`); it is not a per-run
isolation boundary.

Kubernetes and Cilium policies are static at deployment, not derived from project egress intent
(`k8s/base/networkpolicy-sandbox.yaml`, `k8s/base/cilium-network-policy-sandbox.yaml`). Usage is emitted as
`agentweaver.token.usage` to Azure Monitor. An earlier `token_usage_records` table lost its writer; **0.x
has no durable usage table today**. There is no spend-budget enforcement
(`packages/Agentweaver.AgentRuntime/CopilotAIAgent.cs`,
`apps/Agentweaver.Api/Metrics/AppInsightsMetricsService.cs`).

Azure Key Vault is the production secret store, reached through workload identity. The database keeps
credential references rather than BYOK and GitHub credentials. GitHub-specific interfaces exist, but no
general source-control contract exists. OpenTelemetry and Azure Monitor export telemetry; run events are
domain state, not an OpenTelemetry substitute.

## Contracts and boundaries

### Provider model

### Boundaries and layering

The dependency direction is **clients → core services → `Agentweaver.Abstractions` → adapters → external
systems**. The web and native CLI reach the core; they do not pick a provider by talking
to its SDK. Core services own the session tree, MAF workflows, gates, run journal, tenancy checks, and
application publish decisions. They depend on provider-neutral interfaces and records in
`Agentweaver.Abstractions`.

Each implementation lives in an in-repository `Agentweaver.Providers.<Seam>.<Implementation>` package and
registers with .NET dependency injection (DI). **DI contracts are canonical**, even when an adapter talks to
a sidecar over gRPC, an external service over HTTP, or Kubernetes custom resources. Public contracts do not
expose provider SDK objects or version-sensitive MAF types. For example, `EnvironmentId`, `Placement`,
`EndpointDescriptor`, and `SnapshotRef` are Agentweaver terms; the adapter maps its own resource names.

A concept becomes part of a shared contract only when two implementations need it, including the default.
Otherwise it remains a versioned adapter option. Provider-specific resource names, router headers, and
placement mechanics belong in mappings, not the core. The GitHub Copilot SDK is the sole AgentHost model
harness; changing the sandbox does not change that harness.

### Selection and cardinality

Invocation-bound Environment creation keeps invocation provenance separate from provider
selection. A current Core binding admits an owner operation, not a provider
resource. Environment records the real operation/result identities in its own
transaction and retains provider identity only after an actual provider result.
See [invocation-bound creation](../environment-sandbox.md#p1-invocation-bound-creation).
This does not change adapter selection, native mount evidence, or Host joining.

Projects choose only from providers enabled in the platform catalog. Where an override is allowed,
resolution applies **platform default → project override**; platform policy can narrow the result. A run
cannot substitute another provider mid-flight because an endpoint is slow or unavailable.

| Cardinality | Seams | Resolution and binding |
| --- | --- | --- |
| Exclusive | Sessions, Sandbox, Storage, Memory, Source Control; Snapshots paired to Sandbox | One effective provider per applicable scope; pin its identity and options at run start. Snapshots may be `None`. For Sessions, one authoritative provider is pinned per run; a capture-only mirror may also observe journal entries but has no authority. |
| Ordered composite | Guardrails, Telemetry | Platform-enabled ordered set; a project may add, remove, or reorder only permitted entries. Pin the ordered set per run. |
| Platform-singleton | Policy, Secrets, Messaging, Object Store | One deployment-wide provider, fixed at service startup; projects cannot replace it. Project policy rules may only narrow. |
| Layered | Network Policy | One platform provider per enforcement layer: required L3/L4 and optional L7. Projects narrow egress intent, never select a provider. Pin the applied intent generation per run. |
| Keyed by meter source | Cost | The pinned model binding determines the pricing provider; unpriced usage remains recorded. |
| Per application | Application Hosting | Owner chooses a platform-enabled provider; pin it to each deployed revision, not to an agent run. |
| Per canvas | Canvas (planned) | Choose an enabled renderer and pin its adapter, format version, and catalog to the canvas revision. Core retains surface lifecycle and action authorization. |

The model resolver remains a separate existing concern. Its effective Copilot or bring-your-own-key (BYOK)
binding is pinned with the run and selects the Cost provider, but Model is not a new seam. A new run may
resolve new defaults; an existing run keeps its pinned choices.

### Customer-provided model provider drafts

Projects & Config stores customer-provided model provider metadata as a Draft head and an immutable revision
ledger. A draft can have Platform or Project scope. Each revision records the provider type, HTTPS base URL,
deployment, supported reasoning efforts, optional prompt capacity, and a configuration hash. Public Gateway
routes support list, read, create, and update in both scopes. Draft metadata does not enable a provider or
change run-time model selection. Activation, credentials, and rate-card data remain separate.

Every read and write requires both `api.read` and `projects.admin`. Platform drafts require an unbound
PlatformAdmin request. Project drafts require a request bound to that exact project, with no run binding, and
the caller must be a project Owner or PlatformAdmin. Saves use an expected revision and an operation ID:
stale revisions conflict, and a repeated operation ID replays only the same request.

### Descriptors and capability negotiation

An adapter registers a `ProviderDescriptor`: seam, stable provider ID, adapter version, advertised
capabilities, versioned options schema, and hosting pattern. The `ProviderCatalog` lists the enabled
descriptors and permitted project overrides. A resolver validates the options revision and cross-seam
compatibility before provisioning. A resource can negotiate fewer capabilities than its descriptor
advertises: a particular sandbox may not support snapshots, or a volume may not attach to a selected managed
runtime.

The core pins the **negotiated** resource capabilities after provisioning, including isolation class, image
digest, container/resource shape, storage attachment mode, and relevant resource generations. It rechecks
the capability before capture, restore, suspend, or other destructive operations. Unsupported operations
fail explicitly with `CapabilityUnavailable`; no implicit downgrade to a weaker mode. Descriptors enable
discovery, not an entitlement to bypass policy.

The resolution sequence includes per-turn revalidation; a pinned binding does not make yesterday's
authorization current.

```mermaid
sequenceDiagram
    participant O as Orchestrator
    participant C as Provider catalog
    participant R as Resolver
    participant E as Environment manager
    participant I as Identity and policy
    participant H as AgentHost
    participant G as Trusted outbound gateway outside guest
    O->>C: Read platform defaults and enabled descriptors
    O->>R: Resolve project overrides and cardinality
    R->>R: Check advertised capabilities and cross-seam compatibility
    R-->>O: Candidate bindings and immutable options revisions
    O->>E: Provision environment and attach storage
    E-->>O: Resource generations and negotiated capabilities
    O->>R: Verify pairing and pin effective binding
    loop Each turn or resume
        O->>I: Revalidate authorization and policy
        alt Proposed credential-less mode
            O->>H: Bind gateway-only identity and supported runtime profile
            O->>H: Dispatch with pinned binding and fencing generation
            H->>G: Request bound operation without upstream credentials
            G->>O: Validate current action, registration and fences
            G->>I: Acquire exact upstream credential
            I-->>G: Credential for trusted use only
            G->>O: Recheck authority after waits before authenticated dispatch
        else Explicit legacy credential delivery
            I-->>H: Deliver scoped short-lived credentials
            O->>H: Dispatch with pinned binding and fencing generation
        end
    end
```

### Contracts and core invariants

Interfaces use opaque IDs and immutable references. An `OperationRef` is a durable handle for an
asynchronous action, with `pending`, `ready`, or `failed` status that survives service restarts. Cancelling
a wait does not silently cancel the underlying action. Commands take idempotency keys and ownership/fencing
generations; callbacks and late completions must not resurrect a superseded run. Resource references never
contain filesystem paths, credentials, or provider authorization.

The contract relationships separate registration, selection, execution, and credentials.

```mermaid
classDiagram
    class ProviderDescriptor {
        +Seam seam
        +ProviderId id
        +Version version
        +Capabilities advertised
        +OptionsSchema schema
        +HostingPattern hosting
    }
    class ProviderCatalog {
        +EnabledProviders()
    }
    class ProviderResolver {
        +Resolve(scope)
        +Negotiate(resource)
    }
    class PinnedBinding {
        +ProviderId id
        +Version version
        +OptionsRevision options
        +Capabilities negotiated
        +ResourceGenerations generations
    }
    class OperationRef {
        +OperationId id
        +OperationStatus status
    }
    class SecretRef {
        +SecretId id
        +Purpose purpose
    }
    class SandboxProvider {
        +Provision(spec)
        +ListOwned(owner)
        +Release(environment)
    }
    class StorageProvider {
        +Provision(spec, generation, idempotencyKey)
        +Release(resource, generation, idempotencyKey)
    }
    class WorkspaceVolumeLifecycle {
        +Bind(volume, environment, fence)
        +Unbind(binding, fence)
        +Attach(binding, sandbox, mode)
        +Flush(binding, dataGeneration)
    }
    class SnapshotProvider {
        +Capture(environment)
        +Restore(snapshot)
    }
    WorkspaceVolumeLifecycle --> SandboxProvider
    WorkspaceVolumeLifecycle --> StorageProvider
    ProviderCatalog --> ProviderDescriptor
    ProviderResolver --> ProviderCatalog
    ProviderResolver --> PinnedBinding
    SandboxProvider --> OperationRef
    StorageProvider --> OperationRef
    SnapshotProvider --> OperationRef
    PinnedBinding --> SecretRef : references
```

All execution paths traverse core-owned enforcement gates: model invocation, tool registration and
invocation, MCP traffic, sandbox execution, secret redemption, and control-plane mutation. AGT decides
policy; Guardrails classify content and feed findings into that decision. Decorators around adapter calls
add telemetry and audit but are **not** a security boundary. Authorization and policy are revalidated at
every turn and resume; credentials are redeemed anew. Enforcement fails closed, even if an adapter or
gateway reports a permissive capability.

### Credentials and adapter hosting

A binding stores a `SecretRef` or accepted connection reference, never a token.
Identity alone redeems or mints purpose/run-bound upstream credentials.
Authenticated delivery into the current guest AgentHost is **legacy credential
delivery**, not credential-less execution. In the proposed credential-less mode,
upstream credentials stay in trusted services outside the guest and are inserted
only after current action, destination and binding validation at the L7 gateway.
An incompatible SDK requires a supported trusted external runtime profile or
explicit unavailable capability, never a raw token fallback. Resume repeats
current authority and placement checks; it cannot restore credential-bearing guest
state. A provider receives credentials only for its trusted operation; project
options and snapshot metadata never carry their values. See the
[credential-less sandbox proposal](../identity-secrets.md#credential-less-sandbox-proposal)
for protocol limits, trust assumptions and proposed admission changes.

Adapters have five deployment patterns. The contract and enforcement boundary remain the same even when the
implementation is outside the service process.

```mermaid
flowchart LR
    C["Control-plane core on AKS"] --> A[".NET Abstractions"]
    A --> I["In-process adapter"]
    A --> S["Sidecar adapter"]
    A --> R["Remote-service adapter"]
    A --> K["Kubernetes CRD adapter"]
    A --> M["Managed-runtime adapter"]
    I --> X["Azure APIs or native Postgres"]
    S --> Y["gRPC sidecar"]
    R --> Z["HTTP or gRPC service"]
    K --> Q["Kubernetes controller"]
    M --> P["Managed sandbox control plane"]
    Q --> H["AgentHost inside sandbox"]
    P --> H
    H --> G["Data-plane Tool & MCP gateway"]
```

In-process libraries cover native state and Azure clients. A sidecar can host a non-.NET session
implementation. A remote service can host a Python memory adapter or OpenSandbox. Kubernetes controllers
implement agent-sandbox and, if adopted, pod snapshot/restore. Managed sandbox runtimes offer placement and
optional volume capabilities. AgentHost is **inside** the execution environment, not the Sandbox adapter;
its authenticated A2A endpoint and configure/refresh protocol survive placement changes. Control-plane
services run as AKS deployments; data-plane helpers may live in or beside a sandbox.

### Conformance and contract evolution

`Agentweaver.Abstractions.Testing` supplies per-seam contract suites and in-memory fakes. Every adapter must
pass the applicable suite, including fencing, idempotent retry, failed operations, capability
unavailability, owner scoping, credential non-disclosure, and recovery after restart. Each seam suite also
runs against at least two implementations or fakes to catch vocabulary biased toward one adapter. Cross-seam
tests exercise Snapshot/Sandbox pairing and Storage/Sandbox attach compatibility.

`Agentweaver.Abstractions` follows semantic versioning; experimental seams are marked `[Experimental]`.
Options schemas, adapter versions, and negotiated capabilities are recorded with bindings. A contract
upgrade cannot reinterpret a pinned option or reference silently. Service API and event compatibility is
tested separately as described in [Services and release](services-and-release.md).

## Seam catalog

The defaults below describe the cutover path. A later provider is an extension point, not a dependency for
cutover. The owner names the service responsible for the adapter lifecycle; core enforcement can involve
other services.

To see which implementation is active in each area of a running deployment, use the
[platform components report](../../guide/platform-components.md). A test in
`tests/Agentweaver.Providers.Tests` keeps the area list of that report in sync with this table.

| Seam | Purpose | Owning service | Azure/default adapter | Later adapters | Cardinality |
| --- | --- | --- | --- | --- | --- |
| Sessions | Journal, playback, and optional capture | Events & Sessions | Native Postgres journal | Optional AgentSessions provider (read-only replay of verified record exports) | Exclusive authority per run |
| Snapshots | Capture and explicitly restore environments | Environment manager | `None` at cutover; gated AKS Blob-backed pod snapshots | OpenSandbox-native; managed-runtime snapshots after Azure support | Exclusive, paired |
| Sandbox | Provision, observe, fence, and release AgentHost environments | Environment manager | agent-sandbox on AKS | OpenSandbox; Agent Substrate after AKS proof; post-cutover Container Apps Sandboxes evaluation | Exclusive |
| Storage | Durable agent workspace volumes and bindings | Environment manager | Azure Files CSI | Elastic SAN deferred outside parity and cutover scope; future agent filesystem providers | Exclusive |
| Memory | Authoritative knowledge records and retrieval | Knowledge | Native Postgres | Cosmos and Redis source candidates for parity | Exclusive |
| Policy | Decide permitted actions through AGT | Orchestrator | AGT .NET kernel, YAML rules | —; other rule languages configure AGT, not another adapter | Platform-singleton |
| Guardrails | Classify untrusted model inputs/results/output | Orchestrator | Azure AI Content Safety Prompt Shields for supported checks | Purview DLP; Llama Guard/Prompt Guard; NeMo Guardrails | Ordered composite |
| Network Policy | Materialize and verify egress intent | Environment manager | Cilium L3/L4/FQDN; own Tool & MCP gateway L7 | Plain Kubernetes NetworkPolicy where sufficient; agentgateway L7 | Layered |
| Cost | Price durable usage by meter source | Events & Sessions | Copilot AI-credit pricing; Azure BYOK pricing by cutover | Other source-specific rate cards | Keyed by meter source |
| Application Hosting | Serve durable web preview and published revisions | Environment manager | Built-in AKS web runtime planned for parity | No other implementations in the current plan | Per application |
| Canvas | Render interactive content and supply a typed host bridge | Web frontend / Applications | A2UI renderer planned for parity | GitHub Canvas compatibility research and reverse engineering for parity | Per canvas |
| Secrets | Resolve credential references for trusted callers | Identity | Azure Key Vault with workload identity | None required for cutover | Platform-singleton |
| Source Control | Repository access, changes, PRs, and merge | Source Control & Merge | GitHub | Other Git repository and review systems | Exclusive |
| Telemetry | Export traces, metrics, and logs | Cross-service; Events & Sessions integration | OpenTelemetry to Azure Monitor | Other OTLP exporters | Ordered composite |
| Messaging | Carry durable cross-service events | Events & Sessions delivery; service-owned outboxes | Postgres transactional outbox and relay | Azure Service Bus transport | Platform-singleton |
| Object Store | Hold opaque platform blobs and artifacts | Events & Sessions integration; platform-wide | Azure Blob | — | Platform-singleton |

## Reviewed, not seams

These concerns have an existing resolver, an open protocol, one intentional backend, or an internal owner.
Adding a provider interface would duplicate a boundary without a second viable implementation.

| Candidate | Why it is not a provider seam |
| --- | --- |
| Model | The effective resolver already selects Copilot-hosted or project BYOK models (platform → project). Pin its output with the run; pricing belongs to Cost. User-level BYOK is out of scope ([R5](../decisions/0001-platform-architecture.md#risk-register)). |
| Context | Azure context caching is a deployment setting, not a client backend. Append prompt material from stable to volatile: base charter → skills → project memory → run context; record cached-input-token usage. The Copilot SDK controls the prefix, tool list, and compaction. |
| Tools | Custom tools are a small SDK registration set; external tools already use MCP. Permission metadata belongs on tools, not a new provider. MCP annotations are untrusted unless the server is trusted. |
| Skills | `SKILL.md` is an open format. Catalog, imports, uploads, and generation are configuration, not competing skill backends. |
| MCP Servers | MCP itself is the adapter protocol. The catalog accepts a configured MCP Registry API URL; enablement, OAuth, record-before-transmit, and gateway enforcement remain core-owned. |
| Image Registry | OCI Distribution is the protocol. An approved registry URL and credential reference are configuration; publication is a control-plane operation, not agent access. |
| State Store | Azure Database for PostgreSQL is fixed. Relational transactions, fencing, and the outbox are required; tests can use disposable Postgres containers. Large bytes go to Object Store. |
| Surfaces | Core owns surface identity, lifecycle, and action authority. Canvas is the separate renderer seam; MCP Apps remains an open protocol, not another seam. |

The Orchestrator accepted-run skill reader forwards the original bearer and tenant selector to Projects.
It requires current `readRunSelection` permission and an exact runtime registration/selection match.
It reads the accepted agent's ordered skill revisions, verifies content and resource hashes, and checks
current permission again after the content read. Enabled legacy skills without imported pins are denied.
The source connects this reader to the skill owner, runtime route, and SDK loader.
Deployed skill loading and acceptance of the complete skill-import workflow remain unproved.

## Sessions

**Owner:** Events & Sessions. **Cardinality:** exclusive authority, with an optional capture-only
mirror that observes journal entries but has no authority. The native Postgres adapter appends the
authoritative run journal and supplies ordered playback. Clients, audit, usage attribution, and context
rebuilding consume this journal. AgentSessions is one optional Sessions provider implementation in the
`Agentweaver.Providers.Sessions.AgentSessions` package. It registers in the provider catalog like any other
Sessions provider, verifies record hash chains, and serves read-only replay for runs that select it. It does
not mediate model calls or claim deterministic re-execution, and the platform builds and runs without it
([R1](../decisions/0001-platform-architecture.md#risk-register)). See
[Agent primitives proof of concept](agent-primitives.md#agentsessions-as-an-optional-sessions-provider).

The initial native host candidate resolves and negotiates the PostgreSQL Sessions provider
through the shared provider catalog, then persists the exact pin for the project/run when
its first session is created. Later journal operations verify that same provider,
options revision, resource generation, and capabilities instead of resolving a replacement.
This source slice is not a deployed service; see the [journal reference](../../architecture/events-sessions.md).

The Copilot SDK session snapshot is a **disposable conversation cache**, stored as an opaque blob in Object
Store at turn boundaries. The MAF workflow checkpoint tracks steps, children, and gates and references that
cache. If a cache is missing or incompatible with the harness version or pinned model binding, AgentHost
rebuilds context from the journal. The run does not depend on serializing a provider's private session
format. Playback is exact recorded history; a fork or re-execution may produce different results. See
[Sessions and coordination](sessions-and-coordination.md) for journal and manifest ownership.

## Snapshots

### Contract, pairing, and explicit restore

**Owner:** Environment manager. **Cardinality:** one optional Snapshot provider paired with the exclusive
Sandbox binding. `Capture(environment, scope, reason)` returns an opaque `SnapshotRef` and durable
`OperationRef`; `Restore(snapshot, environmentSpec)` creates a new environment; `Describe` and `Delete`
complete the lifecycle. A descriptor advertises `Full` (memory and guest filesystem) or `Data` scope,
isolation classes, storage backend, retention, and cross-node support. The core negotiates these per
resource and validates the same isolation class, image digest, container set, and resource shape before
restore.

The cutover default is **no VM snapshot provider**. Suspend still fences turns, persists the Copilot
cache and MAF checkpoint, flushes the journal and workspace, and releases placement. Resume creates a new
environment from those durable records. `Capture` or `Restore` without the required capability returns
`CapabilityUnavailable`, rather than pretending that deleting a pod captured memory.

An AKS pod snapshot/restore capability with an Azure Blob store is the prospective default **after** its
adoption gate. Its CRD-hosted adapter creates a manual capture request and waits for a Ready condition. To
restore, it puts an **explicit** snapshot reference on the new sandbox template. Implicit "latest matching
template" restore is disabled: a matching template may belong to another run. OpenSandbox-native snapshots
can use the same contract if they meet the Azure durability and isolation requirements.

### Consistency and adoption gate

Snapshots preserve guest state, not the workspace PVC. The Orchestrator's consistency manifest records the
session cache, MAF checkpoint, journal position, storage generation or checkpoint/tree hash, snapshot
reference, network-intent generation, lifecycle state, and fencing generation separately. Resume verifies
each entry and re-applies network intent before dispatch. The protocol and its ordering are defined in
[Sessions and coordination](sessions-and-coordination.md). There is no atomic environment-plus-volume
snapshot ([R4](../decisions/0001-platform-architecture.md#risk-register)).

Adoption requires public preview, an Azure Blob end-to-end capture/restore, restore through warm-pool
sandbox claims rather than only direct pods, and capture/restore within the AgentHost startup budget. The
AgentHost moves to the Kata v2 RuntimeClass only after that gate: the capability depends on the supported VM
runtime and identical restore resources. The current two regular containers are compatible; init,
native-sidecar, and ephemeral containers must be excluded. After a restored guest receives a new address,
the authenticated A2A client reconnects and configure is idempotent. Legacy mode
refreshes delivered guest credentials. Credential-less mode rebinds only the
gateway identity and current trusted runtime profile; credential-bearing guest
snapshots are not admissible.
None of this is a cutover prerequisite ([R3](../decisions/0001-platform-architecture.md#risk-register)).

## Sandbox

### Environment-owned Sandbox lifecycle

**Owner:** Environment manager. **Cardinality:** exclusive. The current source candidate adds
`Provision`, `Describe`, `ListOwned(owner)`, and `Release` provider operations and Environment routes for
provision, inspect, explicit abandon, and reconciliation. Each Environment has a stable owner tuple and
lifecycle fence; each Sandbox lease persists its immutable selected provider/options, operation ID, resource
generation, provider fence, current retirement fence, and resource binding. Admission allows one current
Sandbox lease per Environment before provider dispatch. Provider IDs, resource references, endpoints, and
placements remain distinct; the public endpoint and placement values are opaque references.

The default `agent-sandbox` adapter writes a `SandboxTemplate`, zero-replica `SandboxWarmPool`, and
`SandboxClaim` in Kubernetes. The claim uses the admitted v1beta1 `warmPoolRef` schema and
`DeleteForeground` policy. The adapter validates the exact claim/template/pool owner labels, resource UIDs,
RuntimeClass handler, PVC UID and owner-generation annotations, and actual Pod owner, mount, and egress
selector. The immutable run selection must contain exactly one matching Sandbox candidate; provider ID,
adapter version, schema, options revision, and capabilities must match the configured adapter. Missing or
mismatched selection is denied without fallback.

The adapter does not implement suspend/resume, provider lifecycle events, or automatic model dispatch.
Its optional accepted BuildTest profile enables a separate immutable command operation.
Environment resolves the full Core checkpoint, reserves the original operation ID, and rechecks owner and placement before provider effects.
The command and trusted file collector use separate gated Pods and offline, role-scoped policies.
Only command exit zero permits the collector; command logs are not required-file evidence.
The collector uses the exact Workspace PVC read-only and validates bounded no-follow file receipts.
Missing or invalid required output fails; bound collector interruption cannot become successful command completion.
Core retains MAF checkpoints, run status, and interruption acknowledgement.
Version 2 uses the shared repository-preparation helper in a trusted native init container.
The command cannot mount its private state.
The separate collector seals the full baseline and declared output bytes from the exact prepared repository.
Environment retains references, while Source Control persists the existing pending output document and Events acknowledges its package.
Only a canonical acknowledgment verified through Core permits exact-UID native Pod cleanup and a successful Core terminal receipt.
Retry retains the same bytes and does not execute another command.
The BuildTest Pod admission contract, including exact RuntimeClass selectors, is described in
[Environment Sandbox](../environment-sandbox.md#buildtest-command-and-output-collection).
Source checks do not prove native Kubernetes execution or full BuildTest acceptance.
The separate [AgentHost candidate](../agenthost.md) implements authenticated configuration and A2A source routes.
Environment owns registered endpoint/profile and placement evidence; Orchestrator owns runtime registration and accepted run bindings.
No provider can weaken VM isolation when the selection requires it.

The current lease source stores the full Environment owner tuple, lifecycle generation,
resource generation, provider/current fencing generations, lease revision, and expiry.
Its placement getter retains the lease lock during the final authorization callback.
The resource ID can be a planned claim identity; it is not relabeled as a physical
Kubernetes UID. Registered runtime profiles match the complete provider reference.
The profile callback returns the existing Orchestrator owner context under that lock.
This lookup does not reserve authority after the HTTP response.

### Readiness, retirement, and retention

`ReadyForDispatch` requires an active exact Environment fence, current `WriteProjects` and separate
`ReadRunSelection` authority, the exact owner-bound Workspace PVC generation, observed VM RuntimeClass
and Pod isolation, the exact attached PVC, and a fresh readback of the requested verified Cilium policy
generation before and after provider observation. Environment reserves the exact Workspace generation as
attached before provider dispatch and detaches it only after exact Sandbox placement retirement; Workspace
replace and release therefore cannot race a live mount. Kubernetes Sandbox and container Ready conditions
do not imply Environment or AgentHost readiness. The adapter reports observed `scheduled`, `image ready`,
and `started` phases. AgentHost adds actual `configured` and `ready` timestamps after authenticated current-owner checks.
Its readiness owner lookup retains the lease while it observes Sandbox and egress state from the pinned selection.
Policy-object verification is not datapath proof.

An exact `Finished=True` Agent Sandbox condition with a supported reason and current observed generation can
retire Sandbox placement only. An explicit abandon also requires fresh Projects authority and a durable
owner CAS that fences the provider generation. A timeout, scheduling/image failure, stale credential,
provider lookup error, or missing status is not proof of abandonment. No background orphan reaper or Core
terminal/superseded run-status API is included; automatic run-status reclamation remains unavailable until
its owning contract exists.

Release uses the original provider binding, exact current lease/resource/fences, and UID-preconditioned
foreground deletion, then verifies the claim and its Sandbox/Pod children are absent before removing its
owner-specific pool and template. `KnownOwnedAbsent` means a successful exact lookup found no claim or
children; transient or unauthorized lookup failures remain errors. Sandbox placement cleanup never releases
or erases Workspace Storage. Storage reclaim/retention remains controlled by its own owner lifecycle.

A differing valid provider result that arrives after terminal release is recorded in a separate,
owner-scoped cleanup queue. The terminal lease's resource and partial-release evidence are preserved.
Current-owner reconciliation claims at most one queued resource, uses the original lease fence and provider
binding for release, and stores the validated receipt under a current-fence CAS. Expiring claim tokens avoid
concurrent deletion and allow retry after a reconciler stops.

The complete current behavior, configuration, API boundaries, and test limits are in the
[Environment Sandbox lifecycle guide](../environment-sandbox.md) and
[Sandbox testing guide](../../guide/environment-sandbox-testing.md).

### Managed-runtime contract check

Agent Substrate is a **neutrality test target**, not a required backend. Its adapter must pass the
Sandbox conformance suite and an AKS proof with VM-level isolation before enablement. Its current snapshot
store lacks Azure Blob: its snapshot capability stays disabled while durable snapshot data would require GCS
or S3, with no compatibility gateway in between
([R8](../decisions/0001-platform-architecture.md#risk-register)). The adapter is a future implementation;
core does not acquire its vocabulary.

| Agent Substrate adapter term | Neutral contract meaning | Adapter responsibility |
| --- | --- | --- |
| `ateapi.Control` | Sandbox operations | Call gRPC through a generated C# client. |
| `actor` | Logical environment | Keep ID stable across placement changes. |
| `worker pool` | Placement configuration | Expose negotiated capacity, not an Agentweaver resource type. |
| `router header` | Endpoint routing metadata | Keep it opaque to the core. |
| `Pause` / `Suspend` | Negotiated suspend mode | Emit provider-initiated lifecycle events. |
| `tags` | Opaque `SnapshotRef` mapping | Never infer a "latest" snapshot for another run. |

This implementation can poll `Get`/`List` to synthesize lifecycle events if it has no watch stream. Its
present per-environment volumes do not satisfy shared RWX or existing-PVC attach; the Storage resolver must
reject those pairings. AKS availability of required certificate APIs and nested virtualization remains an
adoption test, not an assumption.

Container Apps Sandboxes is another post-cutover evaluation under the existing Sandbox contract,
not an Application Hosting implementation. Before enablement, its adapter must prove
the selected isolation, authenticated AgentHost configure/refresh and A2A channels,
compatible workspace attachment, egress enforcement, leases, fencing, and release.
Unsupported capabilities fail explicitly. This plan does not claim that the service
already meets those requirements or authorize provisioning it.
The [compatibility evaluation](container-apps-sandboxes-evaluation.md) compares
the actual microVM service, not Dynamic Sessions, with the current contracts and compatible
0.x contracts. It records a no-go for current enablement, rejected PVC/Cilium
pairings, and the evidence needed for any separately approved implementation.

## Storage

### Workspace volumes and ownership

**Owner:** Environment manager. **Cardinality:** exclusive. Storage exposes volume-shaped **agent
workspace** semantics, not an Object Store for platform records. A `WorkspaceVolume` declares name, owner
(run, agent, or team within one project), binding mode (`environment` or `shared`), access (`RWO`, `RWX`,
`ROX`), provider class, capacity, advertised consistency mode, reclaim policy (`Delete`/`Retain`), and
owner-deletion policy (`Delete`/`Retain`/`Unbind`). Status includes phase (`Requested`, `Provisioning`, `Ready`,
`Bound`, `Attached`, `Releasing`, `Released`, or `Failed`), conditions, transition revision, resource generation,
data generation, and pinned protocol/driver version for placement.

Environment persists each immutable volume specification and its current status in its owner schema. Typed
volume operations compare `TransitionRevision` under the full `EnvironmentGenerationFence`; external effects
are reserved, then completed with exact resource verification or marked for owner reconciliation. The
provider is an adapter, not the lifecycle authority.

`environment` creates one backing volume per environment and fences its single writer in Agentweaver, not
merely through a CSI access flag. `shared` binds a selected group with multi-writer semantics. Its selector
authorization denies undeclared agents and environments by default; sharing never crosses projects.
`VolumeBinding` records the environment, mount path, read-only flag, and opaque publish context for the
Sandbox adapter. Ownership and lifecycle follow the volume owner, not a pod or node, so data survives
suspension and relocation.

`Provision`, `Bind`/`Unbind`, `Attach(sandbox, mode)`, `Flush`, and `Release` take generations and
idempotency keys. Attach may mount a volume or materialize files when the sandbox permits it. `Flush`
returns the workspace generation for the consistency manifest. Bind compatibility is checked against the
Sandbox capabilities and pinned protocol/driver version; an unsupported attach fails before dispatch.
Environment persists the exact Storage provider reference beside separate transition, resource, and data
generations. Provision and replacement advance the resource generation only after verifying the returned
provider reference; bind, attach, flush, and their inverse operations must continue using that same reference.
Only a verified durable flush advances the data generation. Release clears the active provider reference but
retains the last resource generation in its tombstone.
`TransitionRevision` is the owner-side CAS revision and advances for each completed lifecycle transition.
`ResourceGeneration` identifies the exact provider resource; `Create` keeps it at 0 with no resource, while
`Provision` from 0 or `Replace` from an existing generation advances it exactly once after owner-verified
success. Bind/Unbind/Attach/Detach/Flush/Release preserve the pinned resource generation, including a
released tombstone. `DataGeneration` starts at 0 and advances only after an owner-verified durable flush.
Operations carry the full Environment owner fence and an idempotency key. After a provider effect succeeds,
Environment completes the owner transition with a non-cancelable commit; cancellation during an uncertain
provider call is recorded for reconciliation.

The Azure Files CSI adapter implements only the Storage provider's generation-scoped provision/release
boundary. It derives a stable PVC name from project, Environment identity (for Environment-bound volumes),
volume ID, and generation, and validates the matching owner annotations and requested capacity/access mode.
Each generation pins a non-secret identity for the Kubernetes API target so a later service configuration
cannot release resources through a different cluster endpoint. It verifies the bound PV's claim UID and
uses UID preconditions when changing reclaim policy or deleting a claim. Its StorageClass must use the
approved `uid=1000`, `gid=1000`, file/dir modes, `mfsymlinks`, strict cache, and `actimeo=30` options.
The requested StorageClass must match the provider's configured class or provisioning fails before
Kubernetes calls. The PV uses `Delete` only when an environment-bound volume requests `Delete` for both its
reclaim and owner-deletion policies; all other combinations use `Retain`.
Environment pins the adapter version, options schema and revision, non-secret options snapshot, cluster
target identity, and exact claim/PV release descriptor with each provisioned generation. Release receipts bind the exact provider
resource and idempotency key. `Retained` requires a read-back of the exact PV's `Retain` policy. `Released`
requires either a UID-preconditioned claim delete followed by reads confirming both claim absence and
absence of the exact saved PV, or a retry that confirms those same identities are already absent. A missing
claim alone is not proof of release. The receipt confirms Kubernetes control-plane removal; it does not
promise Azure Files data erasure or completion of asynchronous CSI backend cleanup. Environment validates
the receipt before recording owner-side release completion. `AlreadyAbsent` is not accepted as a release
receipt for either reclaim policy. An uncertain Release can be retried by replaying the same idempotency key;
the provider rechecks the pinned claim/PV identities before the owner records completion.
The owner rejects Release while the volume is Bound or Attached; callers must first Unbind and Detach it.
Provider rejections known to occur before a Kubernetes mutation fail that operation without requiring
reconciliation, while ambiguous failures remain recorded for reconciliation. Deterministic volume and
StorageClass preflight rejections return their specific code with HTTP 422; replaying a failed transition
does not return success, and an unresolved or cleanup-pending transition returns HTTP 202.

A Replace cleanup work item is inserted atomically with the owner CAS that pins the verified target. It
preserves the exact old resource reference and generation, original provider binding/options snapshot and
release descriptor from completed owner history, both reclaim and owner-deletion policies, source-operation
proof, and stable idempotency key. The old reference is kept only in that durable cleanup work; it is not
available through the current volume snapshot for rebinding. The Environment owner claims pending work under
the current lifecycle fence and expected lease revision, with a database-time expiry and unique lease ID.
Before cleanup, the owner prevents deleting the current generation; `shared` plus `Delete` stays blocked
because there is no authoritative cross-owner reference registry. The worker uses the original pinned
binding, rechecks current authorization around the provider call, and can complete only with the matching
unexpired lease and exact `Released` receipt. `Retained` records preservation and leaves cleanup blocked;
an `AlreadyAbsent` disposition cannot close work. Failures and expired leases remain durably retryable, and
Environment release is blocked while any cleanup is incomplete. The provider receipt cannot attest
owner-side sharing or data erasure.
The adapter advertises durable flush only through a trusted mounted-workspace callback.
A provisioned PVC alone does not prove durability or Sandbox attachment.
Flush requires a writable, strict-consistency Environment volume and its pinned cluster, PVC, and PV identities.
The adapter checks the complete claim specification and approved mount options before and after that callback.
Only its exact verified receipt can advance the Environment data generation.
Shared and read-only volumes are rejected.
The adapter still does not advertise Sandbox attachment; Environment negotiates that capability separately.
See [the Environment suspend flush path](../environment-sandbox.md#trusted-suspend-workspace-flush) for ownership, replay, and authority checks.

![Sequence showing generation-scoped Azure Files PVC provisioning, claim/PV UID checks, and separate
Sandbox attachment negotiation and receipt-based mounted flush. The adapter does not mount the volume itself.
Source checks do not prove live CSI durability.](../../diagrams/flagship/v1-storage-volume-provisioning.png)

[Full-size diagram](../../diagrams/flagship/v1-storage-volume-provisioning.png) ·
[Editable draw.io source](../../diagrams/drawio/generated/flagship/v1-storage-volume-provisioning.drawio)

### Defaults, optional features, and limits

The cutover Azure provider uses Azure Files CSI for RWO or RWX workspaces.
Elastic SAN is deferred outside parity scope and is not a cutover requirement. If reconsidered,
its RWO constraint limits it to `environment` volumes, never a substitute for a shared volume
([R15](../decisions/0001-platform-architecture.md#risk-register)). Future Blob-backed agent filesystem
providers can implement the same volume contract after product readiness. A managed sandbox can bind its own
durable volume if it satisfies the selected mode; otherwise the run must choose a compatible Sandbox/Storage
pair.

A mount manifest assembles declared sources, each read-only or read-write: repository checkout, skills,
optional read-only memory projection, shared team folder, and datasets. Knowledge records remain
authoritative; Git remains the source-control authority. Optional negotiated `Branch`,
`Checkpoint`/`Rewind`, `Search`, `AuditSink`, and `Clone` capabilities support parallel agents and non-Git
state without becoming prerequisites. Provider MCP tools for those operations still pass tool permission and
AGT gates. Their audit logs supplement Telemetry, not the run journal.

No contract promises atomic environment-plus-volume snapshots, application-level locking, or raw block
devices. Short-lived folder-scoped grants are issued by Identity, never put in a volume binding. The neutral
contract absorbs changes to future volume APIs
([R2](../decisions/0001-platform-architecture.md#risk-register),
[R14](../decisions/0001-platform-architecture.md#risk-register)).

## Memory

**Owner:** Knowledge. **Cardinality:** exclusive. Native Postgres remains the default.
The optional `cosmos.memory` and `redis.memory` source candidates join it behind the
same Memory contract. Each selected provider owns its authoritative memory records,
decisions, session context, revisions, and accepted-effect delivery state. Knowledge
keeps the authorization, context composition, and provider-binding boundary. The
Sessions journal and transactional control-plane state remain in PostgreSQL.

The contract reads, writes, searches, and versions records within project and agent
authorization. Every adapter must preserve revision checks, idempotency, proposal
promotion, scope isolation, and durable retention before enablement. Cosmos validates
an existing `/projectId`-partitioned container, its required search composite index,
and its non-expiring default TTL; it never provisions the container. Redis requires a
TLS endpoint and negotiates a standalone primary with healthy AOF-always persistence,
`noeviction`, no replicas or cluster, and non-expiring namespace data. Redis is a
Memory provider, not merely a cache in front of PostgreSQL; its persistence and eviction
policy must not discard authoritative records. No run silently switches providers
after a failure.
Read-only workspace projections remain views, not another writable store. No particular
preview toolkit or remote Python service is required
([R7](../decisions/0001-platform-architecture.md#risk-register)).

## Policy

**Owner:** Orchestrator, with gates in every calling core service. **Cardinality:** platform-singleton.
The legacy action-policy path resolves and pins the in-process `agt.dotnet-yaml`
adapter through the shared provider catalog. The Agent Governance Toolkit (AGT)
.NET kernel evaluates agent actions against platform and project rules.
Project rules cannot broaden the platform decision. The
[native ACS Policy contract](../../specs/native-acs-composable-domains.md)
defines a separate artifact and evaluation path.

The adapter requires at least one valid platform policy with `default_action: deny`, and accepts only
unambiguous `allow` and `deny` rules. Deny-overrides applies to matching rules within each document, and
every configured document must independently allow. Platform and project document sets are evaluated
separately, and both sets must allow; a project rule can never broaden the platform decision. AGT receives
a fixed service identity while the bounded, authenticated Agentweaver actor is passed as `actor_id`
context. Invalid policy, context, or evaluation returns a typed error; the adapter does not itself grant
action authority or wire protected-effect call sites.

The source-only `ExecutableActionGuard` requires an injected current grant-owner lookup and compares its
validated descriptor against the authenticated HTTPS issuer and subject, project/run/session/step, exact
action catalog ID, purpose, grant reference/revision, expiry, and execution fence. The subject and
project/run claims must come from one authenticated identity and share the same issuer; missing, duplicate,
or cross-issuer bindings deny. Unknown, revoked, expired, stale, mismatched, or unavailable grants fail
closed. The owner lookup remains responsible for current tenant membership and grant authority; a tenant
claim in the bearer token is not required. AGT is an additional narrowing decision; it cannot supply a grant.
Identity and tenancy permissions stay core-owned; admission controls for Kubernetes are infrastructure, not
agent-action policy. Tool permission metadata replaces a literal tool-name classifier, and untrusted MCP
tool annotations alone never grant authority.

Before a protected effect, the guard requires a durable append through the native Sessions journal. The
typed, redacted `PolicyEvaluation` evidence binds the action, actor/tenant/project/run/session/step, purpose,
grant reference/revision, fence, and policy/provider/options identities and versions. It excludes rule
text, tool arguments, credentials, and free-form error details. The generic run-scoped append endpoint
currently rejects every `PolicyEvaluation` payload because actor equality does not establish trusted
Orchestrator Core writer provenance. No trusted grant owner or writer is wired in this source slice, so a
missing dependency or append rejection prevents the callback; this is not a positive protected-effect path
or an authorization grant.

## Guardrails

**Owner:** Orchestrator. **Cardinality:** ordered composite. Classifiers inspect user/model input, tool and
MCP results, and model output at core-owned gates, then send findings to AGT for the final decision. They
are not substitutes for Policy or for gateway enforcement. Descriptors state supported direction and content
classes; a stage requiring an unavailable check fails closed instead of implying that one classifier covers
every stage.

Azure AI Content Safety Prompt Shields is the default for supported prompt-injection checks on user input
and tool results. Later ordered checks can add Microsoft Purview DLP, Llama Guard/Prompt Guard, or NeMo
Guardrails. Projects can select or reorder only platform-enabled checks. The ordered result, versions, and
failures are journaled; classifier transport and credentials remain outside prompt content.

A response-body read that ends early returns `Unavailable`. The existing gate fails closed and withholds
content. A later caller retry may succeed after the transport recovers; the classifier does not retry
automatically.

The Orchestrator Core `GuardrailsContentGate` is the fail-closed gate for this contract. It consumes an
owner-produced ordered stage/content pin, runs checks in that exact order, sends bounded finding codes to
the existing AGT provider, records redacted provider/version metadata through the evidence journal, and
rechecks owner authority after classifier and journal waits. It hashes the exact immutable classifier
input with SHA-256 and includes that digest beside the owner snapshot digest in authority checks and
evidence. Its declared default capabilities are limited to text at the user-input and tool-result stages;
model input/output, MCP discovery, structured results, and non-text content require an exact capability
on every check in the accepted stage pin. Permission metadata and MCP annotations are provenance only and
never grant tool authority.

At the implemented model-turn user-input gate, the opt-in native `model-use`
domain checks the validated model pin and native `guardrails` owns the
normalized finding decision. The catalog resolver, classifiers, action
authorization, model permission, and dispatch guards retain their own checks.
Guardrails receives exact check pins and normalized findings plus an
owner-verified turn ID and argument digest. The profile rejects auto-approval,
`require_approval`, and `on_timeout: allow`. Broader Guardrails coverage is
proposed; the list of stage capabilities does not define active runtime gates.

An allowed-to-escalate finding suspends the exact turn before a coordinator
approval gate opens. The suspension stores the retained native evaluation and
binds it to the turn and digest. A retry after a restart recovers the same gate.
An approved retry resolves the retained native result, validates current
authority and restrictions, and consumes one grant. A pending different gate is
a collision.

### Native Policy runtime registration

When Orchestrator enables runtime registration through its
Environment owner address, it registers the native Policy source and gate.
It registers the approval store when the native gate is registered. The native
evaluator registration requires an absolute `ACS_OPA_PATH`.

<a id="p2-runtime-gate-for-model-turn-user-input"></a>

### Runtime gate for model-turn user input

The Orchestrator runs the ordered Guardrails checks on model-turn user input during runtime action
admission (`/internal/runtime/actions/authorize`):

1. The Orchestrator reads the ordered Guardrails selection that Projects recorded in the accepted run
   snapshot. When the snapshot has no Guardrails selection, admission is unchanged and the runtime never
   sends prompt text.
2. When checks apply, plain admission returns HTTP 428 with `runtime_guardrails_content_required` before
   it issues a grant. The runtime then calls `/internal/runtime/actions/authorize-content` with the exact
   UTF-8 text whose SHA-256 digest is the request input hash. The limit is 256 KiB of text.
3. `GuardrailsStagePlanResolver` binds the accepted checks to the registered classifiers for the
   `UserInput` stage and `Text` content class. A reordered, added, disabled, stale, or unregistered check
   fails closed.
4. After the grant is issued and before the policy receipt is written, `GuardrailsContentGate` runs each
   check in order. `PromptShieldsClassifier` calls Azure AI Content Safety `text:shieldPrompt` with the
   Orchestrator workload identity. A detected attack becomes the `prompt_shields.user_prompt_attack`
   finding.
5. The gate sends the findings to the configured action-policy baseline. With
   native composition, action policy remains independent and native Guardrails
   owns the normalized finding decision.
6. The Orchestrator appends one immutable evidence row per operation to the `guardrails_evaluations`
   table (Orchestrator migration 028). The row holds digests, provider IDs, versions, finding codes, and
   the AGT outcome. It never holds the content. Classifier timeouts and unavailable classifiers aren't
   recorded, so a retry can reach the final decision.

When the opt-in native composition is present, its required checks join the
accepted plan before the 428 response. Native model permission runs on both
authorize paths. Its Guardrails result runs after classifier findings. A native
escalation returns `409 runtime_native_policy_approval_pending` after durable
suspension and gate publication. Verify rechecks the exact Policy source
binding and consumes an approved handoff once. Any hard native denial,
unavailable dependency, stale revision, revoked source, or model mismatch
withholds the turn.

A withheld turn has no policy receipt, so the runtime can't verify or perform it. Classifier timeouts and
unavailable classifiers, journals, or owners return HTTP 503 and fail closed. Tool-approval denial and
concurrency behavior are unchanged: tool actions never carry content, and a 428 for an action without
content fails with `runtime_guardrails_content_unsupported`.

Prompt Shields is the only supported check at this user-input gate. The gate doesn't check tool results or MCP results yet.
Those checks run at the `ToolResult` stage after the Tool & MCP gateway returns remote results to the
Orchestrator. For configuration, see
[Guardrails settings](../../reference/runtime-configuration.md#guardrails-settings).

AgentSuite policy documents and per-agent policy bindings are the interoperable policy format. The
Projects & Config AgentSuite import is the only loader. It
retains each policy and binds it to the effective agent ID and policy digest. Importing or persisting a
policy doesn't prove that the runner enforces it. The AgentSuite v2 policy carries only a network egress
allow-list, which Guardrails doesn't enforce. A bound agent keeps the `policy_not_enforced` blocker until
an owner that advertises `network/egress-allow/v1` accepts the binding.

## Network Policy

### Egress intent and contract

**Owner:** Environment manager. **Cardinality:** layered. The core compiles one `EgressIntent` per
environment and run from **platform baseline ∩ project narrowing ∩ run needs**. It groups FQDN patterns,
CIDRs, ports, and protocols by purpose: pinned model endpoint, enabled MCP servers, source control, package
registries, preview ingress, and control-plane callbacks. Key Vault and Entra
credential acquisition are trusted-side egress, not direct guest permissions.
Optional L7 rules name MCP
servers/tools, A2A peers, or HTTP methods/paths, plus gateway `SecretRef` credential injection and audit
level.

L7 is required for the proposed credential-less mode. Its exact protocol profile,
trusted credential insertion, forced mediation and current action checks are
defined in the [credential-less sandbox proposal](../identity-secrets.md#credential-less-sandbox-proposal);
this is not current L7 adapter or datapath evidence.

`Apply(environmentSelector, intent, generation)` returns the applied generation; `Verify` and `Revoke`
reconcile it. Capabilities advertise L3/L4, FQDN, MCP/A2A/model-aware L7, credential injection, rate limits,
token metrics, and audit export. Project administrators may narrow destinations but cannot broaden the
platform baseline. If a provider cannot enforce a required constraint, provisioning fails rather than
substituting a broad HTTPS allow rule.

### Enforcement and readiness

Cilium on AKS is the default L3/L4/FQDN adapter, generating policies per environment rather than applying
one static sandbox allowlist. Plain Kubernetes `NetworkPolicy` can implement a restricted fallback without
FQDN support where a deployment's requirements permit it. Sandbox-native egress allowlists are mapped in
Sandbox adapters, not trusted as tenancy boundaries. No environment becomes ready until policy generation is
confirmed; resume re-applies and verifies it before AgentHost dispatch. The verified generation enters the
consistency manifest.

The `Agentweaver.Environment` source compiles typed purpose-grouped rules from the
platform/project/run intersection, rechecks Projects & Config authorization on each operation, and uses
Kubernetes object-UID, resource-version, and intent-generation fences before pinning the verified L3/L4
binding. Its readback proves the exact Cilium policy object only, not enforcement in the datapath.
The shared platform-egress provider also has an append-only reservation that binds an exact request to
its source epoch, generation, object UID, and `resourceVersion`. Its reserved apply path remains
unregistered. See [Environment egress](../environment-egress.md#durable-apply-reservations).
Environment propagates verified selectors into Sandbox templates and validates them on the actual Pod.
BuildTest adds separate operation- and role-scoped deny-all policies for command and collector Pods.
These source paths do not include deployed Kubernetes identity/RBAC or prove datapath enforcement. See
[Environment egress](../environment-egress.md) for the source and test boundary.

The platform's own **Tool & MCP gateway** fills the default L7 data-plane slot at cutover. It handles
credential injection, permitted routes, rate limits, and audit for MCP, A2A, and model egress; agentgateway
is an optional later implementation. AGT decisions and record-before-transmit for outbound calls remain at
core gates. Cilium alone cannot make all public-address HTTPS egress FQDN-only; the remaining limitation is
explicit rather than treated as an authorization guarantee
([R16](../decisions/0001-platform-architecture.md#risk-register),
[R17](../decisions/0001-platform-architecture.md#risk-register)).

### Platform egress provider

The shared AgentHost egress baseline uses a second contract on the same L3L4
provider: `IPlatformEgressProvider` in `Agentweaver.Abstractions`. The
provider gets only the mode, the exact hosts, the generation, and an opaque
source hash. It does not see users, projects, requests, or audit data.

| Capability | Required | Meaning |
| --- | --- | --- |
| `egress.private-range-exclusion` | Yes | Denies the excluded ranges in both modes. |
| `egress.status` | Yes | Reports the generation, the intent hash, and the source hash. |
| `egress.public-https` | For `PublicHttps` | Allows public addresses on TCP 443. |
| `egress.exact-host` | For `Allowlist` | Renders allow rules for exact DNS names on TCP 443 only. |
| `egress.blocked-attempts`, `egress.allowed-flows`, `egress.run-attribution`, `egress.enforced-status`, `egress.tls-trust` | No | Optional reporting and trust functions. |

The provider returns `Failed` with `capability_unavailable` for a mode that it
does not advertise, and changes nothing. Every provider must pass the
conformance kit in `PlatformEgressTests.cs`. The Cilium provider does not
advertise `egress.exact-host` until the Kata spike (#2633) proves it. The
opt-in Environment client reads the pending Projects artifact and compiles an
unadmitted candidate; it does not register `IPlatformEgressPolicySource`, a
provider, or a reconciler. Admitted policy still comes only from
`IPlatformEgressPolicySource`. See
[Environment egress](../environment-egress.md#platform-egress-provider-and-reconciler).
The fixed composed ACS profile keeps action and network data separate; its
egress candidate compiler reads only the network domain and preserves the full
artifact hash.

## Cost

### Durable usage and pricing

**Owner:** Events & Sessions for the ledger and Cost adapters; Orchestrator for budgets. **Cardinality:**
keyed by meter source. AgentHost emits per-turn usage with run, session, agent, pinned model binding, meter
source, input/output/cached/reasoning tokens, request count, provider-reported units, and duration. Events &
Sessions persists it in an append-only usage ledger with idempotent ingestion. Telemetry may export a
counter too, but Azure Monitor metrics are **not** the accounting record.

`Price(usage, binding)` returns an estimate with amount, unit (AI credits or currency), versioned rate card,
and `estimate`, `reconciled`, or `unpriced` status. `Quote(plannedWork)` permits pre-flight checks.
`Reconcile(period, scope)` is optional and cannot rewrite the underlying usage. The Copilot adapter prices
published input, cached-input, cache-write, and output token rates directly; each estimate stores its
immutable rate-card version and provenance, so a rate change does not silently reprice history
([R18](../decisions/0001-platform-architecture.md#risk-register)).

The current source implements meter-keyed candidate selection through the existing
`ProviderCatalog` and `ProviderResolver.ResolveCost`. The catalog owner supplies
one enabled provider per source; Projects & Config's native run-selection routes
persist the key and checked adapter/options versions, revision and capabilities.
Projects persists candidates, not negotiated resource bindings.
Separate source primitives add `PinCost`/`VerifyCost`, the Copilot Cost adapter,
and an append-only PostgreSQL ledger. They do not establish effective SDK
model/source provenance or authorize a usage producer.

The separate runtime pipeline supplies that authority through a current registration,
validated bearer, purpose-bound observe credential, and actual SDK facts.
Orchestrator commits immutable source receipts after current owner and grant checks.
Events accepts only receipt references and prices them through the existing keyed resolver.
No parallel Cost resolver or model provider seam is introduced.

The Copilot adapter prices SDK-reported token categories directly from its
provider-supplied per-token card. The card records its source URL, retrieval date,
currency conversion, token-rate unit, and context tiers. It does not derive or apply
a model multiplier. Each entry retains an immutable rate-card version. Missing
measurements, rates, or unsupported sources remain explicitly unpriced; they do not
block admission and do not count toward Copilot credit limits.
The optional HTTP consumer accepts only immutable source receipt references.

The standalone Azure BYOK cost adapter accepts an explicitly configured, versioned
Azure Retail Prices card with model-scoped standard input/output token rates and a
declared currency. It does not fetch live prices or quote BYOK work. Missing token
counts, unsupported cache categories, unknown models, and changed bindings remain
`unpriced`, not zero-cost. Events verifies trusted Azure provider and deployment
facts bound to the accepted runtime model pin and rejects any Azure BYOK claim
that fails the check. Only usage that also carries its dispatch message ID passes
`RequireTrustedAzureByok` and can be priced. Azure pricing is off until the
`EventsAndSessions:Cost:Azure` section supplies an explicit, versioned rate card;
until then admitted Azure BYOK usage stays `unpriced`. Other BYOK providers stay
`unpriced`. Provisioned throughput stays `unpriced` per event; a report-only
allocator splits a fixed period charge by token share with exact largest-remainder
rounding and never changes ledger rows. Events also serves represented-spend
evidence: per-bucket run and period totals, dispatch witnesses, and a monotonic
accounting cursor from one ledger snapshot. Other meter sources provide their own pricing.
Sandbox compute cost is a later meter source, not part of the model-cost
contract.

### Budgets and combined data flow

Orchestrator applies project, run, and agent soft/hard budgets through workflow run limits. A soft limit
notifies; a hard limit stops new dispatch and pauses at the next turn boundary. A hard limit requires a
priced source, or run start is rejected. Enforcement uses estimates; reconciliation corrects reports and
**never retroactively stops a run** ([R19](../decisions/0001-platform-architecture.md#risk-register)).
Dashboards query the ledger instead of reconstructing cost from App Insights. Usage attribution uses the
pinned binding even if the project later changes its model.

The two lanes show how egress readiness and priced usage meet a run's enforcement boundaries without
treating telemetry as state.

```mermaid
flowchart LR
    subgraph E["Egress and readiness"]
        P["Platform baseline"] --> I["Narrowing intersection"]
        J["Project policy"] --> I
        N["Run needs"] --> I
        I --> L["Cilium L3/L4"]
        I --> G["Tool & MCP gateway L7"]
        L --> V["Verified intent generation"]
        G --> V
        V --> H["AgentHost ready"]
    end
    subgraph C["Usage and cost"]
        U["AgentHost turn usage"] --> D["Durable usage ledger"]
        D --> M["Meter source selection"]
        M --> F["Copilot credits"]
        M --> A["Azure BYOK rates"]
        F --> T["Versioned estimate"]
        A --> T
        T --> B["Workflow budget limits"]
        T --> R["Optional bill reconciliation"]
    end
```

#### Scoped spend budgets and dispatch exposure

`runLimits.spendBudgets` defines budget buckets. Each bucket is one meter source and unit, such as
`copilot.nano_aiu` in `AIC` or `byok.tokens` in `USD`, at one scope:

- **Run** budgets limit the run's total.
- **Agent** budgets limit one agent's total in the run.
- **Project** budgets limit the project's total for an explicit period with an inclusive start and an
  exclusive end.

A project can add budgets. It can only narrow a platform budget that has the same `BudgetId`: the same
bucket and period, lower or equal limits, and a reserve that is at least the platform reserve. The
accepted run selection pins run and agent budgets. Orchestrator reads project budgets from Projects for
each dispatch, so a tightened project budget applies to the next dispatch of every run.

Events is the only usage ledger. Orchestrator stores no spend amounts. Migration
`029_spend_budget_exposure.sql` adds two tables to the Orchestrator schema:

- `spend_budget_reservations` holds one reservation of `ReservePerDispatch` per admitted dispatch and
  bucket. A reservation is `outstanding` until Events accounts for the dispatch, and then it becomes
  `retired`. Triggers reject deletes, truncates, and every other change.
- `spend_budget_accounting_cursors` holds the highest Events accounting cursor that admission observed for
  each project and meter source. Triggers reject decreases and deletes.

Admission runs in the native dispatch preparation transaction, before the AgentHost sends anything. For
each applicable bucket, Orchestrator:

1. Takes a transaction-scoped advisory lock for the bucket, so concurrent dispatches for the same bucket
   are admitted one at a time.
1. Reads Events spend evidence for the bucket, including witnesses for up to 64 outstanding dispatches.
1. Rejects evidence whose cursor is lower than the stored cursor.
1. Retires a reservation only when its dispatch completed and Events witnesses every source receipt in the
   dispatch completion manifest. Partial receipts don't retire exposure.
1. Admits the dispatch only when committed spend, the reserves of outstanding dispatches, and the new
   reserve stay within the hard limit. An outstanding reservation counts its full reserve even when
   Events already holds some of its receipts.
1. Stores the reservation and the cursor in the same transaction as the dispatch.

Reservations count as exposure, so dispatches that start before their usage reaches Events can't exceed
the hard limit together. A retry of the same dispatch reserves once.

A coordinator root model turn has no dispatch row. The RuntimeAction owner admits it with the same steps
in the transaction that issues its `model.turn` grant, and the turn ID is the reservation ID. A denied root
turn gets no grant. Its reservation retires only after the root-turn completion is recorded and Events
witnesses every usage event in that completion. RubberDuck records this completion after a successful owner
turn. A root turn that fails before the completion is recorded keeps its reservation outstanding. A retry of
an older RubberDuck receipt can replay the same operation. The replay must match the saved output before the
Orchestrator records new completion evidence. The reservation retires only if the replay returns verifiable
completion evidence or the owner ledger already has matching evidence. If neither source can prove completion,
the reservation stays outstanding; the system does not reduce or delete it.

In a run bucket, an outstanding reservation lowers the capacity that remains for the run. A project bucket
is shared by all runs of the project, so these reservations add up until the period ends. When more than 64
reservations are outstanding in a hard project bucket, every dispatch in that bucket is denied with
`runtime_spend_budget_exposure_unbounded`. Spend can't exceed the limit in either case.

The design makes these choices:

- **Full reserve until retirement.** Events can hold some receipts of a dispatch before it holds all of
  them. Counting a partial priced amount instead of the full reserve could undercount, so a reservation
  keeps its full reserve until every receipt is witnessed.
- **Forward-only cursor.** Two Events reads can return out of order. If an older read were accepted
  after a newer read retired a reservation, the older total wouldn't include that dispatch's spend and
  capacity would reopen. Rejecting a lower cursor prevents this.
- **Bucket identity without revision or limits.** Editing a budget's limits, revision, or period end
  keeps the same bucket, so reservations from before the edit still count against the new limit.
- **Bounded witnesses.** One Events read witnesses at most 64 dispatches. A hard bucket with more
  outstanding reservations can't prove which ones are accounted for, so admission denies the dispatch
  instead of guessing.
- **Sorted lock order.** A dispatch can match several buckets. Orchestrator locks them in bucket-key order,
  so two dispatches that share buckets can't deadlock.
- **One transaction.** Admission, reservations, cursor, notifications, and the dispatch row commit
  together. If any step fails, including an outbox write or an owner authority check, the transaction
  rolls back and nothing is reserved or sent.

A denial records the `orchestrator.run.spend_budget_dispatch_denied` outbox event, stores no
reservation, and stops the dispatch before send. Dispatch preparation then fails with the error code, the
same way it fails for a Copilot hard credit limit, so no new turn starts. The first time
committed spend reaches a soft limit, Orchestrator records one
`orchestrator.run.spend_budget_soft_limit_reached` outbox event per bucket and period.

Hard budgets fail closed. Soft-only budgets never block, and they send no notification when evidence is
unavailable.

| Error code | Cause |
| --- | --- |
| `runtime_spend_budget_exhausted` | Committed spend plus exposure would exceed the hard limit. |
| `runtime_spend_evidence_unavailable` | Events evidence for a hard budget can't be read or validated. |
| `runtime_spend_evidence_stale` | Events evidence is older than evidence that admission already observed. |
| `runtime_spend_budget_pricing_missing` | The bucket of a hard budget contains unpriced usage. |
| `runtime_spend_budget_period_uncovered` | No configured period of a hard project budget contains the current time. |
| `runtime_spend_budget_exposure_unbounded` | A hard budget has more than 64 outstanding dispatches. |
| `runtime_spend_budget_reservation_conflict` | A retried dispatch doesn't match its stored reservation. |

```mermaid
sequenceDiagram
    participant O as Orchestrator
    participant P as Projects
    participant E as Events
    participant H as AgentHost
    O->>P: Read current project budgets
    O->>O: Lock bucket
    O->>E: Read spend evidence and outstanding witnesses
    E-->>O: Totals, witnesses, cursor
    O->>O: Check cursor, retire accounted reservations
    alt Committed spend plus exposure within hard limit
        O->>O: Store reservation and cursor
        O-->>H: Dispatch prepared
        H->>E: Usage receipts after send
    else Over hard limit or evidence unusable
        O->>O: Record denial outbox event
        O-->>H: Denied before send
    end
```

## Application Hosting

**Owner:** Environment manager. **Cardinality:** chosen per application, pinned per deployed revision. A
live preview runs in the agent sandbox and has no hosting provider. Durable `preview` and `published` stages
serve an immutable, tested web revision through the built-in AKS runtime. It is the only
Application Hosting implementation in the current plan. Image-backed, owner-managed,
and Container Apps hosting adapters are removed from this plan for now.
A2UI rendering belongs to Canvas, not Application Hosting. Publishing an image uses
a control-plane registry credential, never one given to the agent.

The complete application lifecycle, viewer authorization at the Gateway/Identity edge, deployment
operations, and surface panel are specified in [Applications and
surfaces](applications-and-surfaces.md#application-hosting). Application Hosting runs the **agent's output**
beyond its run; Sandbox runs **the agent**. Agentweaver keeps its own UI.

## Canvas

**Owner:** Web frontend / Applications. **Cardinality:** selected per canvas and pinned
per canvas revision. This planned seam is separate from Application Hosting: it renders
interactive content within Agentweaver's surface panel rather than operating an
application server or an agent sandbox.

The planned adapters are A2UI and a GitHub Canvas-compatible adapter. The parity scope includes
research and reverse engineering behind this boundary. The
[GitHub Canvas research findings](applications-and-surfaces.md#github-canvas-evidence-and-versions)
establish experimental declaration, typed-action callback, and lifecycle shapes;
no portable GitHub content format, rendering catalog, or browser bridge is established.
No interoperability was executed. The GitHub Canvas adapter implements only the
admitted declaration/action subset, and only after the Canvas C1 owner-state
contract exists.

Both adapters require bounded validated schemas, negotiated rendering capabilities,
and immutable adapter/profile/content pins. A2UI pins its specification and component
catalog. GitHub discovery is unversioned declaration metadata, not a content/catalog
pin; its global SDK wire version is not a Canvas format version. The selected
supported SDK/CLI pair and Agentweaver profile must be explicit. Reuse C1 conformance
for instances, current authority, idempotency, reconnect, and revision affinity.

Core owns surface instances, viewer authorization, workflow gates, and typed
`surface_*` actions. A renderer cannot authorize work or mint credentials.
The [Canvas design](applications-and-surfaces.md#canvas-provider) defines the host
bridge and the relationship to applications, A2UI, and MCP Apps.
The current source enum and resolver do not yet implement this sixteenth seam.

## Secrets

**Owner:** Identity. **Cardinality:** platform-singleton. Azure Key Vault via AKS workload identity is the
backend. Core and adapters exchange `SecretRef`s and purpose-bound credential requests, not secret
values in provider descriptors, run bindings, Postgres state, workspace files, or snapshot manifests. The
trusted control plane redeems references and refreshes short-lived run credentials over authenticated
channels. In the proposed credential-less mode, only trusted external consumers
receive upstream values; the L7 gateway validates current action authority and
injects authentication outside the sandbox. A guest-redeemable reference or
federated assertion is not a substitute for that boundary. The current Secrets
contract does not implement this L7 admission or guest isolation.
Kubernetes Secrets are not the credential store. This generalizes 0.x Key Vault-backed BYOK and GitHub
references (`apps/Agentweaver.Api/Auth/UserModelProviderSettingsService.cs`,
`apps/Agentweaver.Api/Auth/GitHubConnectionsCredentialVault.cs`).

The current `Agentweaver.Abstractions` contract supplies `SecretRef` (opaque ID
and explicit version), `SecretRedemptionRequest` (purpose, run ID, and optional
internal `MaximumLifetime` policy cap),
`ISecretRedemption` (trusted Identity/control-plane implementation with cancellation),
and `SecretCredential` (explicit value access, expiry and invalidation). Identifiers
are nonempty, at most 256 ASCII characters, and limited to letters, digits, `.`,
`_`, `-`, `:`. The value is not a public property and is absent from default JSON,
`ToString()` and contract validation exceptions. Callers must not serialize the
string returned by `GetValue`; invalidation drops this object's reference but
cannot erase copies of an immutable .NET string. Authenticated delivery, purpose
policy, secure storage and refresh belong to future trusted service implementations;
neither these data contracts nor a provider adapter grant access on their own.

`Agentweaver.Identity` is an **implemented CANDIDATE** authorization wrapper around
`ISecretRedemption`. The host supplies an authenticated actor/project/run context;
the authority supplies an immutable active, unexpired grant for the exact
actor/project/run/purpose and `SecretRef` ID and version. Missing, ambiguous,
revoked, expired or mismatched grants deny before backend access. The wrapper
re-reads the authority after asynchronous acquisition, invalidates acquired
credentials on every post-acquisition failure, and compares the original grant
ID, revision and expiry as well as its bindings. It limits expiry metadata on
the original credential through `SecretCredential.LimitLifetime`, without
reading or copying a value; backend invalidation remains effective. It does not
implement a grant store, network authentication, or a deployed Identity service.

`Agentweaver.Secrets.AzureKeyVault` implements redemption for the trusted control
plane with the Azure Key Vault SDK. The configured vault URI is validated; callers
inject a workload-identity-capable `TokenCredential` or an already configured
`SecretClient`, or explicitly compose Azure Identity's
`WorkloadIdentityCredential` from a tenant, client, and projected token-file path
inside the adapter library. The adapter fetches the exact referenced version and
returns a credential that expires within five minutes by default, or up to ten
minutes when explicitly requested within `(0, 10m]` (sooner if the vault secret
expires). Azure Identity manages token caching and projected-file refresh; the
adapter has no file watcher or immediate-rotation guarantee. SDK transport tests
cover both OAuth exchange and Key Vault requests without contacting Azure. This
does not implement Identity authorization or prove an AKS deployment.

## Source Control

**Owner:** Source Control & Merge. **Cardinality:** exclusive. The GitHub adapter owns repository identity
and access, short-lived checkout credentials, issue/PR interaction, webhooks, review state, and merge
integration. The core keeps worktree isolation, merge locking, authorization, and workflow gates independent
of a forge. An additional repository/review-system adapter must implement those capabilities or declare them
unavailable; it cannot fabricate a PR.

0.x has **only narrow GitHub-specific interfaces**, such as `IGitHubPullRequestClient` and token-provider
contracts, alongside `GitHubCapabilityBroker` and `WorktreeManager`. It does not have a general
source-control abstraction (`packages/Agentweaver.Domain`,
`apps/Agentweaver.Api/Sandbox/RunRepositoryCredentialRegistry.cs`). The new seam is a contract redesign, not
a claim that another forge already works.

The source implements the neutral contracts in `Agentweaver.Abstractions` and the
`Agentweaver.SourceControl` package. Its GitHub adapter negotiates the configured physical repository,
supports issue and pull-request operations, reads review and exact-commit merge-check evidence, and sends
merge requests with the expected head SHA. Effective branch rules and required checks fail closed when
unknown or unsupported. The expected base SHA is a fresh preflight under the retained PostgreSQL
repository lock; GitHub's merge request does not provide an atomic expected-base comparison.
Required checks combine repository rulesets and classic branch protection. Check-run responses are parsed
from GitHub's wrapper and item schemas, and only evidence for the exact pinned head SHA is accepted.
Issue-write capability is negotiated only when GitHub reports that issues are enabled for the repository.
Open pull-request list entries may omit the `merged` field; reuse still requires one exact repository,
head branch, and base match. Repository owner and name comparisons are case-insensitive, while the provider
repository ID remains exact.
Authority or grant revocation before the merge request becomes a persisted conflict with
no merge write, including a failed recheck after `merge_started`. Once the provider
accepts the merge, Orchestrator retains the true merged state and SHA even if authority
changes afterward or the request caller disconnects; bounded owner-controlled settlement persists the
merge result independently of request cancellation, and replay from another host reads the persisted
result without issuing another merge request.

If an approved intent's fence becomes stale while execution waits for the repository lock,
the execution path rechecks current Projects authority, Core decision state, and the exact
grant through the current-grant lookup. A scoped owner-store compare-and-swap records
`source_control_run_binding_changed` only when the accepted selection and revisions are
unchanged, the run and session fences agree at a newer value, the typed approval version is
superseded, and the original grant is superseded and not current. This handling is limited
to merge execution; ordinary intent reads do not expose stale intents, and no merge request
is sent.

Projects stores one repository identity and an explicit Source Control authentication
mode. Legacy secret mode uses versioned API and checkout `SecretRef`s plus an optional
webhook `SecretRef`; configurations that omit `authMode` remain in secret mode.
GitHub App mode uses a stable Identity-owned `identityConnectionId`, has no API or checkout
`SecretRef`, and does not store provider tokens or numeric installation/repository IDs.
The short-lived, actor-bound repository-selection code is submitted only in the initial
authorized Orchestrator `/pin` request; it is never persisted in project/run
configuration or the durable pin. Identity binds its first use to that project and run,
stores only its hash, and allows later mint requests for the same project using the
hash. The durable Orchestrator pin contains only the Identity connection/revision,
installation and repository IDs, selection hash, actual permission digest, and the
verified `IssueWriteGranted` bit. After resolving the exact provider from the accepted
run selection, Orchestrator rechecks current Projects and Core authority and persists
the provider/resource generation and negotiated capabilities against the accepted
selection hash and execution fence.

Legacy secret mode redeems its API reference through Identity.Broker; secret values
are operation-scoped and invalidated. In GitHub App mode, each API or checkout
operation instead requests a fresh installation token from Identity, which rechecks
the active run grant and exact repository binding. The token is limited to one
repository with `contents:write` and `pull_requests:write`; `issues:write` is requested
only when required by the pinned provider and must be present in GitHub's returned
permission map before IssueWrite is retained. A denied requested permission fails
closed without a narrower retry. The digest is computed from the actual returned
permissions, historical remints preserve the accepted scope, GitHub's expiry is
honored, and the token is invalidated after the operation. The default Orchestrator
audience remains unchanged; the internal Identity endpoint requires the validated
run-bound Broker bearer.

The authenticated run-scoped Orchestrator API exposes issue creation, exact-head/base pull-request
create-or-reuse, review reads, workspace preparation/diff, typed merge intents, and the relay endpoint.
Each operation loads the persisted pin, checks the current accepted selection and run fence, obtains
the API or checkout credential through the selected SecretRef or GitHub App path, and rechecks authority
around provider calls. Workspace
manifests bind run, repository, resource generation, base SHA, and branch; they contain no credentials.
Short-lived checkout values are invalidated after each operation and redacted from Git diagnostics.
Set `SourceControl:WorkspaceRoot` to an absolute path shared with the trusted run caller to enable
workspace routes. If it is absent, those routes return unavailable rather than using an implicit host
directory. Workspace diffs are bounded; absolute workspace paths are returned only to the authenticated
run-scoped caller and are not persisted in owner records.

Produced-run output capture is also owned by Source Control. The authenticated caller captures an
existing bound workspace as one sealed Git tree: the requested base is `HEAD`, and tracked edits and
untracked files in the resulting tree are included. The canonical manifest and proof bind the actual
workspace branch; it contributes to the deterministic capture identity. A retry for an unresolved
capture must use the original base and branch. A mismatch conflicts without reopening or rereading the
workspace. The manifest also binds each safe relative path, Git mode, SHA-256 digest, and byte length;
the bounded diff and packed file bytes are hashed as well. Limits are 10,000 files, 16 MiB per file,
64 MiB total file content, a 32 MiB manifest, and an 8 MiB diff. This is a sealed tree capture, not
an atomic filesystem snapshot.

Source Control persists the capture proof and exact sealed package bytes as pending before sending
the package to Events & Sessions. This durable copy lets a retry after a lost response or process
restart resend the same bytes without reading the live checkout. A different snapshot conflicts
while that workspace has an unresolved capture. Events verifies the proof and package, stores the
immutable package in Object Store, and appends the typed capture event to the session journal. The
journal event ID and position are the provenance for authorized historical reads; Source Control
makes its owner record readable only after the exact acknowledgement is admitted. Admission rechecks
current Projects authority and run state, then locks the owner/session rows before reading the latest
decision in a new statement in the same transaction. This prevents a decision committed during a lock
wait from being missed. Reads recheck current authority and run state after the journal/object fetch.
Replays must match the original proof and journal entry. A pending or unadmitted capture is not visible,
and there is no fallback to the live workspace or a caller-supplied event ID.

Capture is allowed only while the run is active, idle, or blocked. Authorized history reads recheck
current Projects authority, accepted selection, and run state before and after fetching file bytes by
the journal event ID, verifying journal position, package digest, manifest, and file digest before
returning them. Completed runs remain readable; failed or indeterminate runs and pending captures are
withheld as not found.
Paged history validates captures one row at a time and returns summary metadata and cursor fields,
not package, manifest, or patch bytes. Single-capture detail/diff/file reads continue to validate the
full record. These routes support later retained-UI browsing; they do not add a browser UI or change
the current UI surface.

The authenticated run-bound webhook relay accepts raw payloads up to 1 MiB plus GitHub delivery, event,
and signature headers. It verifies HMAC over those exact bytes, matches the repository name and provider ID
to the immutable pin, refreshes Projects/Core authority, and records a durable repository-scoped delivery
identity. Identical delivery replays are idempotent; changed payload or foreign binding conflicts. This
route-specific limit does not change the default 64 KiB limit on other routes. The relay records the
delivery only; it does not start a workflow. The public GitHub POST path is denied
because the base has no trusted relay identity; deployment and direct GitHub delivery remain unavailable
until such a relay is separately approved and deployed.

The run pin, explicit project team-sync, webhook, merge, and produced-output
capture owner flow is summarized below. Team sync reads only `.squad/` files and
commits reviewed changes after checking the previewed branch, blob IDs, and
complete resulting-tree limits. Orchestrator rechecks authority before
returning a snapshot and immediately before the commit updates the branch. Its
contents-only token stays on the internal service path. The drawing describes
the source boundary, not a deployed service or public webhook endpoint.

<p align="center">
  <a href="../../diagrams/flagship/v1-source-control-owner-flow.png">
    <img src="../../diagrams/flagship/v1-source-control-owner-flow.png" alt="Agentweaver's Source Control owner flow. Accepted project configuration selects either exact API/checkout/webhook SecretRefs or an Identity GitHub App connection and repository. Run-scoped operations use a short-lived repository-selection code only for initial pinning, then Identity checks the run binding and returns a temporary repository token. Explicit project team sync uses current project authority and a project-scoped token limited to contents:read or contents:write. Reads and commits are restricted to regular .squad/ files; Orchestrator rechecks authority before returning a snapshot and immediately before updating the branch. Commits require the previewed branch and blob IDs and enforce the file and content limits on the resulting tree. Tokens and App private-key values are not stored or returned to callers. IssueWrite is retained only when the GitHub token response confirms issues:write. Typed issue, pull-request, review, and checkout operations use the pinned provider binding. Workspaces isolate each run and return a bounded diff. GitHub webhooks are accepted only through an authenticated project/run relay, with raw-byte HMAC verification, pinned repository checks, and durable delivery deduplication; direct GitHub posts are rejected. Merge requires a server-read pull request, immutable intent, typed approval, current authority and grant, exact-head required checks, and a repository-scoped PostgreSQL lock. Pre-effect revocation is a persisted conflict without a merge write; post-effect revocation retains the true merge SHA for replay. Expected base is a preflight only, and uncertain remote outcomes remain explicit. Source Control persists exact pending output bytes for retry across restart; Events journal IDs and Object Store bytes provide provenance for admitted output. Admission and historical reads recheck current authority and run state; completed history is retained while failed, indeterminate, and pending captures are withheld." />
  </a>
</p>
<p align="center" class="aw-diagram-links"><a href="../../diagrams/flagship/v1-source-control-owner-flow.png">Open full-size PNG</a> · <a href="../../diagrams/drawio/generated/flagship/v1-source-control-owner-flow.drawio">Open editable draw.io source</a></p>

GitHub App mode uses the following separate source contract; it does not
establish that the Identity or Source Control owner routes are admitted or
deployed:

```mermaid
flowchart LR
    Browser["Retained browser"]
    Gateway["Gateway BFF"]
    Identity["Identity Broker"]
    Config["Accepted config: githubApp + identityConnectionId"]
    Source["Source Control owner"]
    Core["Projects & Core"]
    Store["Source Control owner store"]
    ProjectUser["Project-scoped caller"]
    Browser -->|"Repo App session cookie + CSRF: list and select repository"| Identity
    Identity -->|"Metadata + single-use selectionCode"| Browser
    Config --> Source
    Browser -->|"Run bearer + tenant + selectionCode"| Gateway
    Gateway -->|"Same run bearer and tenant"| Source
    Source -->|"Current authority and accepted repository"| Core
    Source -->|"Pin exact provider IDs server-side"| Store
    ProjectUser -->|"Explicit team-sync request"| Source
    Source -->|"Current project write authority"| Core
    Source -->|"Contents-only token over private mTLS"| Identity
    Identity -->|"contents:read or contents:write"| GitHub
    Source -->|"Read .squad or commit expected base and blobs"| GitHub
```

## Telemetry

**Owner:** each instrumented service; Events & Sessions integrates exporters. **Cardinality:** ordered
composite. OpenTelemetry records traces, metrics, and logs, exporting to Azure Monitor by default and
optionally other OTLP sinks. Trace context propagates through provider routing hops, AgentHost, and the Tool
& MCP gateway. AGT audit and provider storage audit can enrich these signals. The run journal, delivery
state, and usage ledger remain durable domain records even when exporters are down. Telemetry exporters
never decide whether a turn is authorized or accounted for.

The lower-layer [OpenTelemetry foundation](../../../packages/Agentweaver.Telemetry/README.md)
registers native .NET ActivitySource, Meter, and logging providers with a service
resource identity. It has no built-in exporter or network call. The dependent
[Azure Monitor integration](../../../packages/Agentweaver.Telemetry.AzureMonitor/README.md)
composes the three supported signal exporters through the Azure SDK with explicit
configuration and an optional injected credential. OTLP sinks remain caller
composition; transport-specific context propagation remains service integration
work. Neither successful export nor exporter availability changes durable state.

## Messaging

**Owner:** Events & Sessions for message delivery state; each originating service owns its outbox.
**Cardinality:** platform-singleton. Postgres transactions write state and outbox records together; a relay
delivers events at least once, and consumers deduplicate by idempotency key. Per-thread sequence numbers
preserve addressed-message ordering without promising exactly-once transport
([R9](../decisions/0001-platform-architecture.md#risk-register)). Azure Service Bus may later carry
delivery, but the transaction, acknowledgment, and session message semantics stay in core. A transport
acknowledgment means receipt, not approval or completed work.
The Postgres foundation now includes a bounded, caller-invoked `OutboxRelay`:
it publishes through an injected `IOutboxPublisher` before fenced acknowledgment
and reports publish failure or a stale acknowledgment explicitly. This library
primitive does not run a relay service, provision a broker, or guarantee exactly-once
delivery.

## Object Store

**Owner:** platform-wide shared adapter; Events & Sessions owns run artifact references. **Cardinality:**
platform-singleton. Azure Blob holds large opaque platform objects: Copilot session caches, MAF checkpoint
payloads, snapshot manifests/artifacts, run artifacts, and large logs. Postgres retains authoritative
identities, journal positions, references, and retention decisions. The sandbox does not see an Object Store
container as its workspace. Storage is for agent-visible files and mount bindings; Object Store is for
records the agent must not edit. A future agent filesystem implementation may also use Azure Blob
internally, but that does not collapse the two authorization boundaries.
The foundational `IObjectStore` contract uses validated relative opaque keys and caller-owned input
streams; reads return caller-disposable streams and content lengths. Azure Blob implements
atomic create-only writes (`If-None-Match: *`), read, and delete against one injected,
platform-owned container. Missing blobs return null/false; conflicts and service errors
propagate. Postgres still owns references and retention; this library does not schedule
deletion or grant agent access to its container.

Events stores journal entries and artifact references in PostgreSQL; the Object Store
adapter stores the referenced bytes in Blob. A trusted owner writes bytes before
committing a reference and serves authorized reads without granting AgentHost direct
container access. These are separate operations, not one Blob/PostgreSQL transaction.
See [Events and Blob have different jobs](../persistence-objects.md#events-and-blob-have-different-jobs)
for the planned flow and the current missing service composition.

## Not ported (cloud-only)

The 1.0 runtime does not port the 0.x local executor factory or its `MxcSandboxExecutor`,
`WslMxcSandboxExecutor`, `LinuxBwrapExecutor`, `LinuxNativeMxcSandboxExecutor`, and `PassthroughExecutor`
variants. It does not use environment-variable runtime detection. The local filesystem workspace provider,
file checkpoint path, `SqliteDb`, SQL Server/SQLite runtime branches, SQLite-to-Postgres migrator, and
legacy SQLite PVC migration path are also dropped. Their **cloud behaviors** are rebuilt through Azure
volumes and Postgres-backed state, not by retaining dual local/cloud code paths.

## Failure and recovery

Provider loss is not permission to change a run's binding. Retain the immutable
pin, fail unsupported capabilities explicitly, and reconcile uncertain lifecycle
effects through the existing owner operation and fence. An optional snapshot
cannot replace a consistent journal, workspace, and workflow checkpoint.

## Acceptance and validation

| Criterion | How to verify | Evidence boundary |
| --- | --- | --- |
| Resolve the correct cardinality and reject disallowed overrides | Provider catalog/resolver tests, including exact adapter and options versions | Source-level selection, not provisioned resources |
| Preserve isolation, negotiated capability, and resource generation | Adapter and Environment lifecycle tests for the selected pairing | Provider-specific effects need separate authorized integration checks |
| Recheck authority before protected effects | Owner and runtime authorization tests, including stale grants and fences | A provider pin or catalog entry is not authority |

## Alternatives considered

| Option | Why not |
| --- | --- |
| Make every seam project-selectable | Policy, Secrets, outbox, and Object Store establish platform trust and consistency boundaries; arbitrary project selection breaks them. |
| Put HTTP/gRPC/CRD shapes in core | Ties domain types to one adapter and makes provider replacement a service rewrite. |
| Treat a pod deletion or SDK session cache as a full snapshot | Neither captures a consistent environment and workspace; explicit manifest validation is required. |
| Use telemetry metrics as the usage ledger | Metrics can aggregate or disappear and cannot support accurate budgets or bill reconciliation. |
| Require a preview provider for cutover | Optional upstream maturity and Azure Blob/isolation gates must not block journal-backed suspend/resume. |
| Copy the local execution and database variants | Agentweaver is intentionally cloud-only; their behavior has cloud-native equivalents. |

<a id="phasing"></a>

## Rollout and compatibility

| Delivery scope | Provider work |
| --- | --- |
| Foundation contracts and infrastructure | DI contracts, catalog/resolvers/pinning, conformance kit, Postgres schemas and outbox, Blob Object Store, Key Vault/workload identity, OpenTelemetry/Azure Monitor. |
| Core services and default providers | Native Sessions/Memory, agent-sandbox, Azure Files, Cilium intent, AGT, GitHub, Copilot cost ledger; AgentHost startup phases, retention, reclaim, and run fencing. |
| Parity and cutover | Manifest-based suspend/resume, Guardrails, permission metadata, own Tool & MCP gateway and MCP catalog, Cosmos and Redis Memory providers, Azure BYOK pricing/budgets, built-in AKS Application Hosting, Canvas and A2UI with GitHub declaration/action research and a separate GitHub Canvas adapter, context ordering and cache telemetry; exact-SHA AKS persona harnesses and parity-map acceptance. Research is not implementation or interoperability. No Elastic SAN or additional hosting adapters. |
| Optional post-cutover adapters | Gated AKS snapshot/restore; OpenSandbox, Agent Substrate, and Container Apps Sandboxes evaluation; AgentSessions write and capture support; agent filesystem providers; agentgateway. Elastic SAN has no committed delivery stage. |

No parity or cutover requirement depends on an optional post-cutover provider. The active 0.x line supplies behavioral parity
evidence until cutover.

## Related risks

- [R1](../decisions/0001-platform-architecture.md#risk-register): the capture-only sessions adapter must justify itself against the native journal.
- [R2](../decisions/0001-platform-architecture.md#risk-register): agent filesystem providers are not ready for the cutover path.
- [R3](../decisions/0001-platform-architecture.md#risk-register): AKS pod snapshots require a public-preview, Azure Blob, warm-pool, and latency gate.
- [R4](../decisions/0001-platform-architecture.md#risk-register): the consistency manifest accounts for volume data outside snapshots.
- [R5](../decisions/0001-platform-architecture.md#risk-register): BYOK resolution stops at platform and project scope.
- [R6](../decisions/0001-platform-architecture.md#risk-register): AGT's .NET YAML kernel is the baseline until other rule languages reach parity.
- [R7](../decisions/0001-platform-architecture.md#risk-register): Cosmos and Redis Memory providers are in parity scope; optional preview libraries are not prerequisites, and AgentSessions is an optional Sessions provider.
- [R8](../decisions/0001-platform-architecture.md#risk-register): the managed-runtime adapter needs an AKS VM-isolation proof and Azure snapshot durability.
- [R9](../decisions/0001-platform-architecture.md#risk-register): messaging uses at-least-once delivery, idempotency, and sequence numbers.
- [R14](../decisions/0001-platform-architecture.md#risk-register): neutral volume contracts absorb upstream API changes.
- [R15](../decisions/0001-platform-architecture.md#risk-register): Elastic SAN is deferred outside parity and cutover scope and cannot substitute for shared workspace volumes.
- [R16](../decisions/0001-platform-architecture.md#risk-register): Cilium's public HTTPS/FQDN limit requires a separate L7 gate.
- [R17](../decisions/0001-platform-architecture.md#risk-register): the own Tool & MCP gateway is the default; agentgateway is optional.
- [R18](../decisions/0001-platform-architecture.md#risk-register): versioned credit rates preserve historical cost interpretations.
- [R19](../decisions/0001-platform-architecture.md#risk-register): budget checks use estimates, while reconciliation changes reports only.
- [R24](../decisions/0001-platform-architecture.md#risk-register): hosting choice, viewer authorization, and external adapters have explicit adoption boundaries.
