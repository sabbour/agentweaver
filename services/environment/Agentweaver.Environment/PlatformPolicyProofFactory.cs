using Npgsql;

namespace Agentweaver.Environment;

public sealed class PlatformPolicyProofFactory : IDisposable
{
    private readonly HttpClient reader;
    private readonly HttpClient writer;
    private readonly KubernetesCiliumPolicyResourceStore resourceStore;

    private PlatformPolicyProofFactory(
        Uri origin,
        byte[] ca,
        string readerTokenFile,
        string writerTokenFile,
        NpgsqlDataSource dataSource,
        CiliumEgressProviderOptions providerOptions,
        CiliumPlatformEgressOptions options,
        TimeProvider timeProvider,
        PlatformPolicyRoleIdentity? readerIdentity = null,
        PlatformPolicyRoleIdentity? writerIdentity = null,
        KubernetesSelfSubjectReviewClient? workerIdentityCheck = null)
    {
        reader = new HttpClient(KubernetesServiceAccountHandler.Create(readerTokenFile, ca))
        {
            BaseAddress = origin,
        };
        HttpClient? createdWriter = null;
        try
        {
            createdWriter = new HttpClient(KubernetesServiceAccountHandler.Create(writerTokenFile, ca))
            {
                BaseAddress = origin,
            };
            writer = createdWriter;
            resourceStore = new KubernetesCiliumPolicyResourceStore(writer);
            var reservations = new PlatformEgressApplyReservationStore(dataSource, timeProvider);
            var inventoryReader = new KubernetesPlatformPolicyInventoryReader(reader);
            var egressProvider = new CiliumPlatformEgressProvider(
                resourceStore, providerOptions, options, timeProvider, reservations);
            var proofStore = new PlatformPolicyProofStore(dataSource, timeProvider);
            var readerPeer = new LocalPlatformPolicyReaderPeer(
                inventoryReader,
                readerIdentity is null ? null : new KubernetesSelfSubjectReviewClient(reader, readerIdentity));
            var writerPeer = new LocalPlatformPolicyWriterPeer(
                egressProvider,
                resourceStore,
                writerIdentity is null ? null : new KubernetesSelfSubjectReviewClient(writer, writerIdentity),
                proofStore);
            Coordinator = new PlatformPolicyProofCoordinator(
                inventoryReader,
                egressProvider,
                proofStore,
                timeProvider,
                readerPeer,
                writerPeer,
                workerIdentityCheck);
        }
        catch
        {
            createdWriter?.Dispose();
            reader.Dispose();
            throw;
        }
    }

    public PlatformPolicyProofCoordinator Coordinator { get; }

    public static PlatformPolicyProofFactory Create(
        string apiAddress,
        byte[] clusterCaCertificate,
        string readerTokenFile,
        string writerTokenFile,
        NpgsqlDataSource dataSource,
        CiliumEgressProviderOptions providerOptions,
        CiliumPlatformEgressOptions options,
        TimeProvider timeProvider) =>
        CreateWithIdentities(
            apiAddress,
            clusterCaCertificate,
            readerTokenFile,
            writerTokenFile,
            dataSource,
            providerOptions,
            options,
            timeProvider,
            readerIdentity: null,
            writerIdentity: null,
            workerIdentityCheck: null);

    internal static PlatformPolicyProofFactory CreateWithIdentities(
        string apiAddress,
        byte[] clusterCaCertificate,
        string readerTokenFile,
        string writerTokenFile,
        NpgsqlDataSource dataSource,
        CiliumEgressProviderOptions providerOptions,
        CiliumPlatformEgressOptions options,
        TimeProvider timeProvider,
        PlatformPolicyRoleIdentity? readerIdentity,
        PlatformPolicyRoleIdentity? writerIdentity,
        KubernetesSelfSubjectReviewClient? workerIdentityCheck)
    {
        var origin = PlatformPolicyProofCoordinator.RequireProofOrigin(
            Uri.TryCreate(apiAddress, UriKind.Absolute, out var address) ? address : null);
        ArgumentNullException.ThrowIfNull(clusterCaCertificate);
        try
        {
            if (string.Equals(
                Path.GetFullPath(readerTokenFile), Path.GetFullPath(writerTokenFile),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new PlatformPolicyProofException(
                    "policy_fence_unavailable", "The policy reader and writer token files must be separate.");
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new PlatformPolicyProofException(
                "policy_fence_unavailable", "The policy reader and writer token file paths are invalid.");
        }
        if (readerIdentity is not null && writerIdentity is not null &&
            string.Equals(readerIdentity.ExpectedUsername, writerIdentity.ExpectedUsername, StringComparison.Ordinal))
        {
            throw new PlatformPolicyProofException(
                "policy_fence_conflict", "The policy reader and writer must use distinct service accounts.");
        }
        return new PlatformPolicyProofFactory(
            origin, clusterCaCertificate.ToArray(), readerTokenFile, writerTokenFile,
            dataSource, providerOptions, options, timeProvider,
            readerIdentity, writerIdentity, workerIdentityCheck);
    }

    internal Task<CiliumNetworkPolicyDocument?> ReadWriterAsync(
        string @namespace, string name, CancellationToken cancellationToken) =>
        resourceStore.GetAsync(@namespace, name, cancellationToken);

    public void Dispose()
    {
        reader.Dispose();
        writer.Dispose();
    }
}
