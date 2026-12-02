using Agentweaver.Identity;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Npgsql;

namespace Agentweaver.Environment;

internal sealed record PlatformPolicyPeerTopology(string Role, bool ProjectsListenerEnabled = false);

internal static class PlatformPolicyPeerComposition
{
    private const string Section = "Environment:PlatformPolicyProof";
    private const string ReaderClient = "PlatformPolicyReaderPeer";
    private const string WriterClient = "PlatformPolicyWriterPeer";
    private const string ReaderListener = "PlatformPolicyReaderPeer";
    private const string WriterListener = "PlatformPolicyWriterPeer";
    internal const string ProjectsChannelKey = "PlatformPolicyProof";
    internal const string ProjectsTlsSection = $"{Section}:ProjectsTls";

    public static PlatformPolicyPeerTopology? Configure(
        WebApplicationBuilder builder,
        Uri kubernetesAddress,
        string defaultTokenPath,
        string kubernetesCaFile,
        CiliumEgressProviderOptions providerOptions,
        CiliumPlatformEgressOptions platformOptions)
    {
        var role = builder.Configuration[$"{Section}:Role"];
        var hasProjectsTls = builder.Configuration.GetSection(ProjectsTlsSection).Exists();
        var hasProjectsEndpoint = builder.Configuration.GetSection($"Kestrel:Endpoints:{ProjectsChannelKey}").Exists();
        if (string.IsNullOrWhiteSpace(role))
        {
            if (hasProjectsTls || hasProjectsEndpoint)
                throw new InvalidOperationException(
                    "Environment Platform Policy Worker proof endpoint and TLS configuration require Role=Worker.");
            return null;
        }
        var proofOptions = platformOptions with
        {
            ExactHostVerifiedForKata =
                builder.Configuration.GetValue<bool?>($"{Section}:ExactHostVerifiedForKata") ?? false,
        };
        var backendCaFile = builder.Configuration["Environment:PlatformPolicyProof:BackendCaFile"];
        if (role == "Reader" || role == "Writer")
        {
            if (hasProjectsTls || hasProjectsEndpoint)
                throw new InvalidOperationException(
                    "Environment Platform Policy Worker proof endpoint and TLS configuration are not allowed on Reader or Writer roles.");
            var expectedService = role == "Reader" ? "PlatformPolicyReader" : "PlatformPolicyWriter";
            var key = role == "Reader" ? ReaderListener : WriterListener;
            var profile = ReadProfile(
                builder, $"{Section}:WorkerPeerTls", expectedService, "PlatformPolicyWorker");
            builder.Services.AddKeyedSingleton(key, profile);
            builder.Services.AddKeyedSingleton<RuntimeServiceTlsIdentity>(key, (services, _) =>
                new(profile, expectedService, "PlatformPolicyWorker", services.GetRequiredService<TimeProvider>(), backendCaFile));
            ConfigureListener(builder, key, profile.ListenerPort);

            var tokenPath = builder.Configuration[$"{Section}:ServiceAccountTokenFile"] ?? defaultTokenPath;
            var identity = new PlatformPolicyRoleIdentity(
                role.ToLowerInvariant(),
                "agentweaver",
                role == "Reader"
                    ? "environment-platform-policy-reader"
                    : "environment-platform-egress-writer",
                tokenPath);
            builder.Services.AddSingleton(new PlatformPolicyRoleIdentity(
                identity.RoleName, identity.Namespace, identity.ServiceAccountName, identity.TokenFilePath));
            builder.Services.AddHttpClient("PlatformPolicyKubernetes", client =>
            {
                client.BaseAddress = kubernetesAddress;
                client.Timeout = TimeSpan.FromSeconds(20);
            }).ConfigurePrimaryHttpMessageHandler(() =>
                KubernetesServiceAccountHandler.Create(tokenPath, File.ReadAllBytes(kubernetesCaFile)));
            if (role == "Reader")
            {
                builder.Services.AddSingleton<IPlatformPolicyReaderPeer>(services =>
                {
                    var http = services.GetRequiredService<IHttpClientFactory>()
                        .CreateClient("PlatformPolicyKubernetes");
                    var inventory = new KubernetesPlatformPolicyInventoryReader(http);
                    return new LocalPlatformPolicyReaderPeer(
                        inventory, new KubernetesSelfSubjectReviewClient(http, identity));
                });
            }
            else
            {
                builder.Services.AddSingleton<IPlatformPolicyWriterPeer>(services =>
                {
                    var http = services.GetRequiredService<IHttpClientFactory>()
                        .CreateClient("PlatformPolicyKubernetes");
                    var raw = new KubernetesCiliumPolicyResourceStore(http);
                    var provider = new CiliumPlatformEgressProvider(
                        raw,
                        providerOptions,
                        proofOptions,
                        services.GetRequiredService<TimeProvider>(),
                        new PlatformEgressApplyReservationStore(
                            services.GetRequiredService<NpgsqlDataSource>(),
                            services.GetRequiredService<TimeProvider>()));
                    return new LocalPlatformPolicyWriterPeer(
                        provider,
                        raw,
                        new KubernetesSelfSubjectReviewClient(http, identity),
                        new PlatformPolicyProofStore(
                            services.GetRequiredService<NpgsqlDataSource>(),
                            services.GetRequiredService<TimeProvider>()));
                });
            }

            return new(role);
        }

        if (role != "Worker")
            throw new InvalidOperationException("Environment Platform Policy proof role is invalid.");

        if (hasProjectsEndpoint && !hasProjectsTls)
            throw new InvalidOperationException(
                $"Kestrel:Endpoints:{ProjectsChannelKey} requires {ProjectsTlsSection} configuration.");

        var projectsListenerEnabled = IssueSyncServiceTransport.AddChannel(
            builder,
            ProjectsChannelKey,
            ProjectsTlsSection,
            "PlatformPolicyWorker",
            "Projects",
            listener: true,
            backendCaFile: backendCaFile);

        AddWorkerClient(
            builder, ReaderClient, $"{Section}:ReaderTls", "PlatformPolicyReader", backendCaFile);
        AddWorkerClient(
            builder, WriterClient, $"{Section}:WriterTls", "PlatformPolicyWriter", backendCaFile);
        builder.Services.AddSingleton<IPlatformPolicyReaderPeer>(services =>
            new HttpPlatformPolicyReaderPeer(
                services.GetRequiredService<IHttpClientFactory>().CreateClient(ReaderClient)));
        builder.Services.AddSingleton<IPlatformPolicyWriterPeer>(services =>
            new HttpPlatformPolicyWriterPeer(
                services.GetRequiredService<IHttpClientFactory>().CreateClient(WriterClient)));
        var workerTokenPath = builder.Configuration[$"{Section}:ServiceAccountTokenFile"] ?? defaultTokenPath;
        var workerIdentity = new PlatformPolicyRoleIdentity(
            "worker", "agentweaver", "environment-platform-policy-worker", workerTokenPath);
        builder.Services.AddHttpClient("PlatformPolicyWorkerKubernetes", client =>
        {
            client.BaseAddress = kubernetesAddress;
            client.Timeout = TimeSpan.FromSeconds(20);
        }).ConfigurePrimaryHttpMessageHandler(() =>
            KubernetesServiceAccountHandler.Create(workerTokenPath, File.ReadAllBytes(kubernetesCaFile)));
        builder.Services.AddSingleton(services => new PlatformPolicyProofStore(
            services.GetRequiredService<NpgsqlDataSource>(),
            services.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton(services =>
        {
            var kubernetes = services.GetRequiredService<IHttpClientFactory>()
                .CreateClient("PlatformPolicyWorkerKubernetes");
            return new KubernetesSelfSubjectReviewClient(kubernetes, workerIdentity);
        });
        builder.Services.AddKeyedSingleton(ProjectsChannelKey, (services, _) =>
            new CiliumPlatformEgressProvider(
                RenderOnlyPolicyResourceStore.Instance,
                providerOptions,
                proofOptions,
                services.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton(services => new PlatformPolicyProofCoordinator(
            null!,
            services.GetRequiredKeyedService<CiliumPlatformEgressProvider>(ProjectsChannelKey),
            services.GetRequiredService<PlatformPolicyProofStore>(),
            services.GetRequiredService<TimeProvider>(),
            services.GetRequiredService<IPlatformPolicyReaderPeer>(),
            services.GetRequiredService<IPlatformPolicyWriterPeer>(),
            services.GetRequiredService<KubernetesSelfSubjectReviewClient>()));
        if (projectsListenerEnabled)
        {
            builder.Services.AddScoped<IPlatformPolicyProofOrchestrator>(services =>
                new PlatformPolicyProofOrchestrator(
                    proofOptions,
                    services.GetRequiredService<IConfiguration>(),
                    services.GetRequiredService<PlatformPolicyProofStore>(),
                    services.GetRequiredService<PlatformPolicyProofCoordinator>(),
                    services.GetRequiredService<IPlatformPolicyReaderPeer>(),
                    services.GetRequiredService<IPlatformPolicyWriterPeer>(),
                    services.GetRequiredKeyedService<CiliumPlatformEgressProvider>(ProjectsChannelKey),
                    services.GetService<PlatformPolicySourceHttpClient>(),
                    services.GetRequiredService<KubernetesSelfSubjectReviewClient>()));
        }
        return new(role, projectsListenerEnabled);
    }

    public static void Map(WebApplication app, PlatformPolicyPeerTopology topology)
    {
        if (topology.Role == "Reader")
        {
            app.MapPlatformPolicyReaderPeer(
                app.Services.GetRequiredService<IPlatformPolicyReaderPeer>(),
                context => IsWorkerPeer(context, ReaderListener));
        }
        else if (topology.Role == "Writer")
        {
            app.MapPlatformPolicyWriterPeer(
                app.Services.GetRequiredService<IPlatformPolicyWriterPeer>(),
                context => IsWorkerPeer(context, WriterListener));
        }
        else if (topology.Role == "Worker" && topology.ProjectsListenerEnabled)
        {
            app.MapPlatformPolicyProofInternalEndpoints(enabled: true);
        }
    }

    private static bool IsWorkerPeer(HttpContext context, string key)
    {
        try
        {
            context.RequestServices.GetRequiredKeyedService<RuntimeServiceTlsIdentity>(key)
                .RequirePeerConnection(
                    context.Request.IsHttps,
                    context.Features.Get<ITlsHandshakeFeature>()?.Protocol,
                    context.Connection.LocalPort,
                    context.Features.Get<ITlsConnectionFeature>()?.ClientCertificate);
            return true;
        }
        catch (RuntimeAuthorizationException)
        {
            return false;
        }
    }

    private static void AddWorkerClient(
        WebApplicationBuilder builder, string key, string sectionName, string peerName, string? backendCaFile)
    {
        var profile = ReadProfile(
            builder, sectionName, "PlatformPolicyWorker", peerName);
        builder.Services.AddKeyedSingleton(key, profile);
        builder.Services.AddKeyedSingleton<RuntimeServiceTlsIdentity>(key, (services, _) =>
            new(profile, "PlatformPolicyWorker", peerName, services.GetRequiredService<TimeProvider>(), backendCaFile));
        builder.Services.AddHttpClient(key, client =>
        {
            client.BaseAddress = new Uri(profile.PeerOwnerAddress!);
            client.Timeout = TimeSpan.FromSeconds(20);
        }).ConfigurePrimaryHttpMessageHandler(services =>
            services.GetRequiredKeyedService<RuntimeServiceTlsIdentity>(key).CreateHandler());
    }

    private static RuntimeServiceTlsOptions ReadProfile(
        WebApplicationBuilder builder, string sectionName, string local, string peer)
    {
        var section = builder.Configuration.GetSection(sectionName);
        return (section.Get<RuntimeServiceTlsOptions>()
            ?? throw new InvalidOperationException(
                $"Environment Platform Policy proof requires {sectionName} TLS configuration."))
            .Validate(local, peer);
    }

    private static void ConfigureListener(
        WebApplicationBuilder builder, string key, int port)
    {
        var endpoints = builder.Configuration.GetSection("Kestrel:Endpoints");
        if (!Uri.TryCreate(endpoints[key + ":Url"], UriKind.Absolute, out var address) ||
            address.Scheme != Uri.UriSchemeHttps ||
            address.Port != port ||
            endpoints.GetChildren().Any(endpoint => endpoint.Key != key &&
                Uri.TryCreate(endpoint["Url"], UriKind.Absolute, out var other) && other.Port == port))
        {
            throw new InvalidOperationException(
                $"Environment Platform Policy peer '{key}' requires a dedicated configured HTTPS listener on port {port}.");
        }

        // Keep every private listener on the host's single Kestrel endpoint loader.
        KestrelEndpointComposition.AddEndpoint(builder, (loader, server) =>
            loader.Endpoint(key, endpoint =>
            {
                var identity = server.ApplicationServices
                    .GetRequiredKeyedService<RuntimeServiceTlsIdentity>(key);
                endpoint.HttpsOptions.ServerCertificate = identity.Certificate;
                endpoint.HttpsOptions.SslProtocols = RuntimeServiceTlsIdentity.AllowedProtocols;
                endpoint.HttpsOptions.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                endpoint.HttpsOptions.CheckCertificateRevocation = true;
                endpoint.HttpsOptions.ClientCertificateValidation = identity.AcceptClientCertificate;
            }));
    }

    private sealed class RenderOnlyPolicyResourceStore : ICiliumPolicyResourceStore
    {
        public static RenderOnlyPolicyResourceStore Instance { get; } = new();
        public Task<CiliumNetworkPolicyDocument?> GetAsync(
            string @namespace, string name, CancellationToken cancellationToken) =>
            throw new NotSupportedException("The proof worker cannot read Kubernetes directly.");
        public Task<CiliumNetworkPolicyDocument> CreateAsync(
            CiliumNetworkPolicyDocument policy, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<CiliumNetworkPolicyDocument> ReplaceAsync(
            CiliumNetworkPolicyDocument policy, string expectedResourceVersion,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<CiliumNetworkPolicyDocument> ReplaceAsync(
            CiliumNetworkPolicyDocument policy, string expectedUid, string expectedResourceVersion,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task DeleteAsync(
            string @namespace, string name, string expectedResourceVersion,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
