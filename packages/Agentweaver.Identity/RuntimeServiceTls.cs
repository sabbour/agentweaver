using System.Collections.Immutable;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Agentweaver.Identity;

/// <summary>Direct mTLS identity, endpoint, listener, and certificate-pin configuration for a runtime service pair.</summary>
public sealed record RuntimeServiceTlsOptions
{
    public string? LocalServiceName { get; init; }
    public string? LocalServicePrincipalId { get; init; }
    public string? LocalCertificatePemPath { get; init; }
    public string? LocalPrivateKeyPemPath { get; init; }
    public string? LocalCertificateSha256 { get; init; }
    public int ListenerPort { get; init; }
    public string? PeerServiceName { get; init; }
    public string? PeerServicePrincipalId { get; init; }
    public string? PeerOwnerAddress { get; init; }
    public string[]? PeerCertificateSha256Pins { get; init; }

    /// <summary>Returns a validated copy with its own peer-certificate pin array.</summary>
    public RuntimeServiceTlsOptions Validate(string localServiceName, string peerServiceName)
    {
        if (LocalServiceName != localServiceName || PeerServiceName != peerServiceName ||
            !Guid.TryParse(LocalServicePrincipalId, out var localPrincipal) || localPrincipal == Guid.Empty ||
            !Guid.TryParse(PeerServicePrincipalId, out var peerPrincipal) || peerPrincipal == Guid.Empty ||
            localPrincipal == peerPrincipal ||
            LocalCertificatePemPath is not { Length: > 0 } certificatePath ||
            LocalPrivateKeyPemPath is not { Length: > 0 } keyPath ||
            !Path.IsPathFullyQualified(certificatePath) || !Path.IsPathFullyQualified(keyPath) ||
            certificatePath == keyPath || ListenerPort is < 1 or > 65535 ||
            !IsPin(LocalCertificateSha256) ||
            PeerCertificateSha256Pins is not { Length: > 0 and <= 4 } pins ||
            pins.Any(pin => !IsPin(pin)) ||
            pins.Distinct(StringComparer.OrdinalIgnoreCase).Count() != pins.Length ||
            !Uri.TryCreate(PeerOwnerAddress, UriKind.Absolute, out var peerAddress) ||
            !RuntimeContractValidation.IsHttpsEndpoint(peerAddress) || peerAddress.AbsolutePath != "/")
            throw new InvalidOperationException("The direct runtime service TLS profile is invalid.");
        return this with { PeerCertificateSha256Pins = pins.ToArray() };
    }

    /// <summary>Returns true only for 64 ASCII hexadecimal characters; false otherwise.</summary>
    public static bool IsPin(string? value) =>
        value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    public override string ToString() => nameof(RuntimeServiceTlsOptions) + " [REDACTED]";
}

/// <summary>Optional client certificate settings for outbound mTLS calls to AgentHost.</summary>
public sealed record RuntimeServiceTlsClientOptions
{
    public string? CertificatePemPath { get; init; }
    public string? PrivateKeyPemPath { get; init; }
    public string? CertificateSha256 { get; init; }

    public X509Certificate2 LoadCertificate(TimeProvider timeProvider)
    {
        if (CertificatePemPath is not { Length: > 0 } certPath ||
            PrivateKeyPemPath is not { Length: > 0 } keyPath ||
            !Path.IsPathFullyQualified(certPath) || !Path.IsPathFullyQualified(keyPath) ||
            certPath == keyPath ||
            CertificateSha256 is not null && !RuntimeServiceTlsOptions.IsPin(CertificateSha256))
            throw new InvalidOperationException("The AgentHost client TLS profile is invalid.");

        return RuntimeServiceTlsIdentity.LoadClientCertificate(
            certPath, keyPath, timeProvider, CertificateSha256);
    }

    public override string ToString() => nameof(RuntimeServiceTlsClientOptions) + " [REDACTED]";
}

/// <summary>
/// Loads the local certificate and applies mutual TLS, custom-root server validation, EKU,
/// validity, and peer certificate pin checks to direct service connections.
/// </summary>
public sealed class RuntimeServiceTlsIdentity : IDisposable
{
    public const SslProtocols AllowedProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
    private const string ClientAuthentication = "1.3.6.1.5.5.7.3.2";
    private const string ServerAuthentication = "1.3.6.1.5.5.7.3.1";
    private readonly ImmutableArray<byte[]> _peerPins;
    private readonly TimeProvider _timeProvider;
    private readonly RuntimeServiceTlsOptions _options;
    private readonly string _backendCaFile;

    /// <summary>Loads and validates a local client/server certificate against its declared fingerprint.</summary>
    /// <exception cref="InvalidOperationException">The profile or local certificate is invalid.</exception>
    public RuntimeServiceTlsIdentity(
        RuntimeServiceTlsOptions options, string localServiceName, string peerServiceName,
        TimeProvider? timeProvider = null)
        : this(options, localServiceName, peerServiceName, timeProvider, backendCaFile: null)
    {
    }

    /// <summary>Loads and validates a local client/server certificate against its declared fingerprint.</summary>
    /// <exception cref="InvalidOperationException">The profile or local certificate is invalid.</exception>
    public RuntimeServiceTlsIdentity(
        RuntimeServiceTlsOptions options, string localServiceName, string peerServiceName,
        TimeProvider? timeProvider, string? backendCaFile)
    {
        _options = options.Validate(localServiceName, peerServiceName);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _backendCaFile = backendCaFile ?? RuntimeOwnerHttpTransport.ServiceBackendCaFile;
        _peerPins = _options.PeerCertificateSha256Pins!
            .Select(Convert.FromHexString).ToImmutableArray();
        var loaded = X509Certificate2.CreateFromPemFile(
            _options.LocalCertificatePemPath!, _options.LocalPrivateKeyPemPath!);
        if (OperatingSystem.IsWindows())
        {
            var pkcs12 = loaded.Export(X509ContentType.Pkcs12);
            loaded.Dispose();
            try
            {
                Certificate = X509CertificateLoader.LoadPkcs12(
                    pkcs12, null, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pkcs12);
            }
        }
        else
        {
            Certificate = loaded;
        }
        if (!Certificate.HasPrivateKey ||
            !HasCertificatePurpose(Certificate, ClientAuthentication, _timeProvider.GetUtcNow()) ||
            !HasCertificatePurpose(Certificate, ServerAuthentication, _timeProvider.GetUtcNow()) ||
            !CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(Certificate.RawData), Convert.FromHexString(_options.LocalCertificateSha256!)))
        {
            Certificate.Dispose();
            throw new InvalidOperationException("The runtime service certificate does not match its TLS profile.");
        }
    }

    public X509Certificate2 Certificate { get; }

    /// <summary>Loads and validates a PEM client-auth certificate and optional SHA-256 pin.</summary>
    public static X509Certificate2 LoadClientCertificate(
        string certificatePemPath,
        string privateKeyPemPath,
        TimeProvider timeProvider,
        string? expectedSha256 = null)
    {
        var loaded = X509Certificate2.CreateFromPemFile(certificatePemPath, privateKeyPemPath);
        X509Certificate2 certificate;
        if (OperatingSystem.IsWindows())
        {
            var pkcs12 = loaded.Export(X509ContentType.Pkcs12);
            loaded.Dispose();
            try
            {
                certificate = X509CertificateLoader.LoadPkcs12(
                    pkcs12, null, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pkcs12);
            }
        }
        else
        {
            certificate = loaded;
        }

        if (!certificate.HasPrivateKey ||
            !HasCertificatePurpose(certificate, ClientAuthentication, timeProvider.GetUtcNow()) ||
            expectedSha256 is not null &&
            !CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(certificate.RawData), Convert.FromHexString(expectedSha256)))
        {
            certificate.Dispose();
            throw new InvalidOperationException("The runtime client certificate does not match its TLS profile.");
        }
        return certificate;
    }
    public int ListenerPort => _options.ListenerPort;
    public string LocalServiceName => _options.LocalServiceName!;
    public string PeerServiceName => _options.PeerServiceName!;
    public Uri PeerOwnerAddress => new(_options.PeerOwnerAddress!, UriKind.Absolute);

    /// <summary>
    /// Returns true only when the peer certificate has no non-chain TLS errors and passes the mounted-CA,
    /// client-purpose, and pin checks; returns false otherwise.
    /// </summary>
    public bool AcceptClientCertificate(
        X509Certificate2? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        // System trust does not contain the mounted backend CA, so validate against that root.
        return ValidatePinnedClientCertificate(
            certificate, chain, errors, _options.PeerCertificateSha256Pins!,
            _backendCaFile, _timeProvider.GetUtcNow());
    }

    /// <summary>
    /// Returns true only when the certificate has no non-chain TLS errors, the CA file exists, one to four
    /// pins are configured, the certificate chains to that CA, is valid for client authentication, and one
    /// pin matches; false otherwise. Pin comparisons use fixed time.
    /// </summary>
    public static bool ValidatePinnedClientCertificate(
        X509Certificate? certificate,
        X509Chain? peerChain,
        SslPolicyErrors errors,
        IReadOnlyCollection<string> sha256Pins,
        string caFile,
        DateTimeOffset now,
        X509RevocationMode revocationMode = X509RevocationMode.Online)
    {
        var unexpectedErrors = errors & ~SslPolicyErrors.RemoteCertificateChainErrors;
        if (certificate is null || unexpectedErrors != SslPolicyErrors.None ||
            sha256Pins.Count is < 1 or > 4 || !File.Exists(caFile))
            return false;

        using var root = X509CertificateLoader.LoadCertificateFromFile(caFile);
        using var converted = certificate is X509Certificate2
            ? null
            : X509CertificateLoader.LoadCertificate(certificate.Export(X509ContentType.Cert));
        var leaf = certificate as X509Certificate2 ?? converted!;
        if (!HasCertificatePurpose(leaf, ClientAuthentication, now))
            return false;

        using var validationChain = new X509Chain();
        // The backend root is mounted for the service and is not installed in system trust.
        validationChain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        validationChain.ChainPolicy.CustomTrustStore.Add(root);
        validationChain.ChainPolicy.ApplicationPolicy.Add(new Oid(ClientAuthentication));
        validationChain.ChainPolicy.RevocationMode = revocationMode;
        validationChain.ChainPolicy.RevocationFlag = X509RevocationFlag.ExcludeRoot;
        validationChain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
        validationChain.ChainPolicy.DisableCertificateDownloads = true;
        validationChain.ChainPolicy.VerificationTime = now.UtcDateTime;
        if (peerChain is not null)
        {
            foreach (var element in peerChain.ChainElements.Cast<X509ChainElement>().Skip(1))
                validationChain.ChainPolicy.ExtraStore.Add(element.Certificate);
        }
        if (!validationChain.Build(leaf) ||
            validationChain.ChainStatus.Any(status => status.Status != X509ChainStatusFlags.NoError))
            return false;

        return IsPinnedClientCertificateLeaf(leaf, sha256Pins, now);
    }

    /// <summary>
    /// Returns true only when the certificate is within its validity window, is not a CA, has client-auth
    /// usage, and matches one of one to four configured pins; false otherwise. Pin comparisons use fixed time.
    /// </summary>
    public static bool IsPinnedClientCertificateLeaf(
        X509Certificate? certificate,
        IReadOnlyCollection<string> sha256Pins,
        DateTimeOffset now)
    {
        if (certificate is null || sha256Pins.Count is < 1 or > 4)
            return false;
        using var converted = certificate is X509Certificate2
            ? null
            : X509CertificateLoader.LoadCertificate(certificate.Export(X509ContentType.Cert));
        var leaf = certificate as X509Certificate2 ?? converted!;
        if (!HasCertificatePurpose(leaf, ClientAuthentication, now))
            return false;

        var digest = SHA256.HashData(leaf.RawData);
        return sha256Pins.Any(pin =>
            RuntimeServiceTlsOptions.IsPin(pin) &&
            CryptographicOperations.FixedTimeEquals(Convert.FromHexString(pin), digest));
    }

    /// <summary>Rejects peer connections that do not use the configured direct TLS listener and certificate.</summary>
    public void RequirePeerConnection(
        bool isHttps, SslProtocols? protocol, int localPort, X509Certificate2? certificate)
    {
        RequireDirectTls(isHttps, protocol, localPort, ListenerPort);
        if (!AcceptPeerCertificate(certificate, ClientAuthentication))
            throw new RuntimeAuthorizationException("runtime_remote_tool_result_service_peer_denied");
    }

    /// <summary>Requires HTTPS with TLS 1.2 or 1.3 on the expected listener port.</summary>
    public static void RequireDirectTls(
        bool isHttps, SslProtocols? protocol, int localPort, int listenerPort)
    {
        if (!isHttps || protocol is not (SslProtocols.Tls12 or SslProtocols.Tls13))
            throw new RuntimeAuthorizationException("runtime_remote_tool_result_https_required");
        if (localPort != listenerPort)
            throw new RuntimeAuthorizationException("runtime_remote_tool_result_service_listener_denied");
    }

    /// <summary>Builds a non-redirecting TLS client with backend-CA trust and online revocation, pinned to the peer.</summary>
    public HttpClientHandler CreateHandler() =>
        CreateHandler(_backendCaFile);

    /// <summary>Creates the pinned mTLS owner handler using the specified service backend CA file.</summary>
    internal HttpClientHandler CreateHandler(string caFile)
    {
        if (!HasCertificatePurpose(Certificate, ClientAuthentication, _timeProvider.GetUtcNow()))
            throw new RuntimeAuthorizationException("runtime_remote_tool_result_service_certificate_expired");
        if (!File.Exists(caFile))
            throw new InvalidOperationException("The service backend CA ConfigMap is required.");

        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            CheckCertificateRevocationList = true,
            SslProtocols = AllowedProtocols,
            ClientCertificateOptions = ClientCertificateOption.Manual,
            ServerCertificateCustomValidationCallback = (_, certificate, chain, errors) =>
                AcceptServerCertificate(certificate, chain, errors, caFile)
        };
        handler.ClientCertificates.Add(Certificate);
        return handler;
    }

    /// <summary>
    /// Returns true only when backend-CA, hostname, server-purpose, and peer-pin checks pass; returns false
    /// when any check fails.
    /// </summary>
    internal bool AcceptServerCertificate(
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors errors,
        string caFile,
        X509RevocationMode revocationMode = X509RevocationMode.Online) =>
        chain is not null &&
        RuntimeOwnerHttpTransport.ValidateServerCertificate(
            certificate, chain, errors, caFile, revocationMode, disableCertificateDownloads: false) &&
        AcceptPeerCertificate(certificate, ServerAuthentication);

    /// <summary>
    /// Returns true only when the certificate is valid for the requested purpose and its digest matches a
    /// configured pin; false otherwise. Pin comparisons use fixed time.
    /// </summary>
    private bool AcceptPeerCertificate(X509Certificate? certificate, string purpose)
    {
        if (certificate is null)
            return false;

        using var converted = certificate is X509Certificate2
            ? null
            : X509CertificateLoader.LoadCertificate(certificate.Export(X509ContentType.Cert));
        var leaf = certificate as X509Certificate2 ?? converted!;
        return HasCertificatePurpose(leaf, purpose, _timeProvider.GetUtcNow()) &&
               _peerPins.Any(pin => CryptographicOperations.FixedTimeEquals(
                   pin, SHA256.HashData(leaf.RawData)));
    }

    /// <summary>
    /// Returns true only when the certificate is within its validity window, is not a CA, and has the
    /// requested extended key usage; returns false otherwise.
    /// </summary>
    private static bool HasCertificatePurpose(
        X509Certificate2 certificate, string purpose, DateTimeOffset now) =>
        now >= certificate.NotBefore.ToUniversalTime() &&
        now < certificate.NotAfter.ToUniversalTime() &&
        !certificate.Extensions.OfType<X509BasicConstraintsExtension>()
            .Any(extension => extension.CertificateAuthority) &&
        certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>()
            .Any(extension => extension.EnhancedKeyUsages.Cast<Oid>().Any(usage => usage.Value == purpose));

    public void Dispose() => Certificate.Dispose();
}
