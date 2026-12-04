using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Agentweaver.Identity;

/// <summary>Loads the configured Kestrel endpoints once and composes service-owned endpoint settings.</summary>
public static class KestrelEndpointComposition
{
    private const string MainHttpsEndpointName = "MainHttps";
    private static readonly ConditionalWeakTable<IWebHostBuilder, EndpointComposition> Compositions = new();

    /// <summary>
    /// Parses a configured Kestrel endpoint URL, accepting exact <c>+</c> and <c>*</c> wildcard
    /// authorities with an explicit numeric port and optional single trailing slash before <see cref="Uri.TryCreate"/>.
    /// </summary>
    public static bool TryParseBindUri(string? value, [NotNullWhen(true)] out Uri? uri)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            uri = null;
            return false;
        }

        var schemeEnd = value.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd > 0)
        {
            var rest = value.AsSpan(schemeEnd + 3);
            var authorityEnd = rest.IndexOfAny('/', '?', '#');
            var authority = authorityEnd >= 0 ? rest[..authorityEnd] : rest;
            var atIndex = authority.LastIndexOf('@');
            if (atIndex >= 0)
            {
                var hostPort = authority[(atIndex + 1)..];
                if (hostPort.Length > 0 && hostPort[0] is '+' or '*')
                {
                    uri = null;
                    return false;
                }
            }
            else if (authority.Length > 0 && authority[0] is '+' or '*')
            {
                var scheme = value[..schemeEnd];
                if (!Uri.CheckSchemeName(scheme) || rest.Length < 3 || rest[1] != ':')
                {
                    uri = null;
                    return false;
                }

                var portAndSlash = rest[2..];
                var hasTrailingSlash = portAndSlash.EndsWith("/", StringComparison.Ordinal);
                var portSpan = hasTrailingSlash ? portAndSlash[..^1] : portAndSlash;
                if (portSpan.Length == 0 || !AllAsciiDigits(portSpan) ||
                    !int.TryParse(portSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
                    port is < 1 or > 65535)
                {
                    uri = null;
                    return false;
                }

                var normalized = hasTrailingSlash
                    ? $"{scheme}://localhost:{port}/"
                    : $"{scheme}://localhost:{port}";
                return Uri.TryCreate(normalized, UriKind.Absolute, out uri);
            }
        }

        return Uri.TryCreate(value, UriKind.Absolute, out uri);
    }

    /// <summary>
    /// Extracts the effective port for a sibling Kestrel endpoint URL, falling back to
    /// <see cref="BindingAddress.Parse"/> for wildcard forms such as <c>http://*:+8444</c>.
    /// </summary>
    public static bool TryParseSiblingBindPort(string? value, out int port)
    {
        if (TryParseBindUri(value, out var uri) && uri.Port is >= 1 and <= 65535)
        {
            port = uri.Port;
            return true;
        }

        if (!string.IsNullOrWhiteSpace(value))
        {
            try
            {
                var binding = BindingAddress.Parse(value);
                if (binding.Port is >= 1 and <= 65535)
                {
                    port = binding.Port;
                    return true;
                }
            }
            catch (FormatException)
            {
            }
        }

        port = 0;
        return false;
    }

    private static bool AllAsciiDigits(ReadOnlySpan<char> value)
    {
        foreach (var ch in value)
        {
            if (!char.IsAsciiDigit(ch))
                return false;
        }
        return true;
    }

    /// <summary>Adds an endpoint callback to the host's shared Kestrel configuration.</summary>
    public static void AddEndpoint(
        WebApplicationBuilder builder,
        Action<KestrelConfigurationLoader, KestrelServerOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        Compositions.GetValue(builder.WebHost, _ => new EndpointComposition(builder)).Add(configure);
    }

    /// <summary>
    /// Promotes a single valid HTTPS hosting URL into <c>Kestrel:Endpoints</c>
    /// when a registered <c>ProviderHostRequest</c> or loopback CRL listener would otherwise hide it
    /// and no unrelated or explicit endpoint is configured.
    /// </summary>
    public static bool AddHostingUrlFallback(
        WebApplicationBuilder builder,
        IReadOnlyCollection<string> knownProviderListenerNames,
        bool hasLoopbackListener)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(knownProviderListenerNames);

        if (knownProviderListenerNames.Count == 0 && !hasLoopbackListener)
            return false;

        if (bool.TryParse(builder.Configuration[WebHostDefaults.PreferHostingUrlsKey], out var preferHostingUrls) &&
            preferHostingUrls)
            return false;

        var endpoints = builder.Configuration.GetSection("Kestrel:Endpoints").GetChildren().ToArray();
        var knownNames = new HashSet<string>(knownProviderListenerNames, StringComparer.OrdinalIgnoreCase);
        if (endpoints.Any(endpoint => !knownNames.Contains(endpoint.Key)))
            return false;

        var rawUrls = builder.Configuration[WebHostDefaults.ServerUrlsKey];
        if (string.IsNullOrWhiteSpace(rawUrls))
            return false;

        var urlEntries = rawUrls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (urlEntries.Length != 1)
            return false;

        var hostingUrl = urlEntries[0];
        BindingAddress binding;
        try
        {
            binding = BindingAddress.Parse(hostingUrl);
        }
        catch (FormatException)
        {
            return false;
        }

        if (!string.Equals(binding.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            binding.Port is < 1 or > 65535 ||
            !string.IsNullOrEmpty(binding.PathBase) ||
            !TryParseBindUri(hostingUrl, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            uri.Port != binding.Port ||
            uri.AbsolutePath != "/" ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            !string.IsNullOrEmpty(uri.UserInfo))
            return false;

        foreach (var endpoint in endpoints)
        {
            if (TryParseSiblingBindPort(endpoint["Url"], out var otherPort) && otherPort == binding.Port)
                throw new InvalidOperationException(
                    $"Main HTTPS listener port {binding.Port} conflicts with configured endpoint '{endpoint.Key}'.");
        }

        if (hasLoopbackListener &&
            int.TryParse(builder.Configuration[$"{LoopbackCrlEndpoint.SectionName}:LoopbackPort"], out var crlPort) &&
            crlPort == binding.Port)
        {
            throw new InvalidOperationException(
                $"Main HTTPS listener port {binding.Port} conflicts with {LoopbackCrlEndpoint.SectionName} LoopbackPort.");
        }

        builder.Configuration[$"Kestrel:Endpoints:{MainHttpsEndpointName}:Url"] = hostingUrl;
        return true;
    }

    private sealed class EndpointComposition
    {
        private readonly List<Action<KestrelConfigurationLoader, KestrelServerOptions>> _callbacks = [];

        public EndpointComposition(WebApplicationBuilder builder)
        {
            builder.WebHost.ConfigureKestrel(server =>
            {
                // Load the endpoint section once so later service callbacks cannot replace earlier listeners.
                var loader = server.Configure(builder.Configuration.GetSection("Kestrel"));
                foreach (var callback in _callbacks)
                    callback(loader, server);
            });
        }

        public void Add(Action<KestrelConfigurationLoader, KestrelServerOptions> configure) =>
            _callbacks.Add(configure);
    }
}
