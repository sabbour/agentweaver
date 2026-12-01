using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agentweaver.Abstractions;
using Agentweaver.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Agentweaver.Projects.Config;

internal interface IModelProviderRemovalLegacyCheckClient
{
    Task<bool> HasUnresolvedLegacyDisableClaimAsync(
        ModelProviderBindingScope scope,
        string? projectId,
        string providerId,
        CancellationToken cancellationToken);
}

internal sealed class UnavailableModelProviderRemovalLegacyCheckClient : IModelProviderRemovalLegacyCheckClient
{
    public Task<bool> HasUnresolvedLegacyDisableClaimAsync(
        ModelProviderBindingScope scope,
        string? projectId,
        string providerId,
        CancellationToken cancellationToken) =>
        throw new ModelProviderRemovalException("provider_removal_unavailable", 503);
}

internal sealed class BrokerProviderRemovalLegacyCheckClient : IModelProviderRemovalLegacyCheckClient
{
    internal const string SectionName = "ProjectsConfig:ProviderRemovalLegacyCheck";
    internal const string ChannelKey = "ProviderRemovalLegacyCheck";
    internal const string Route = "/internal/byok/provider-removals/legacy-disable-check";
    private const int MaximumResponseBytes = 16 * 1024;
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(3);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false,
        MaxDepth = 16,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly Func<HttpClient> _createHttpClient;
    private readonly Uri _endpoint;

    internal BrokerProviderRemovalLegacyCheckClient(
        IHttpClientFactory httpClientFactory,
        Uri endpoint)
        : this(() => httpClientFactory.CreateClient(ChannelKey), endpoint)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
    }

    internal BrokerProviderRemovalLegacyCheckClient(
        HttpClient httpClient,
        Uri endpoint)
        : this(() => httpClient, endpoint)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
    }

    private BrokerProviderRemovalLegacyCheckClient(
        Func<HttpClient> createHttpClient,
        Uri endpoint)
    {
        _createHttpClient = createHttpClient;
        _endpoint = endpoint;
    }

    public async Task<bool> HasUnresolvedLegacyDisableClaimAsync(
        ModelProviderBindingScope scope,
        string? projectId,
        string providerId,
        CancellationToken cancellationToken)
    {
        var payload = new LegacyDisableClaimCheckRequest(scope, projectId, providerId);
        if (!payload.IsValid)
            throw new ModelProviderRemovalException("model_provider_draft_invalid_request", 400);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CheckTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
            {
                Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions)),
            };
            request.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true, NoCache = true };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var response = await _createHttpClient()
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Headers.CacheControl?.NoStore != true)
                throw new ModelProviderRemovalException("provider_removal_unavailable", 503);
            if (response.Content.Headers.ContentLength is > MaximumResponseBytes)
                throw new ModelProviderRemovalException("provider_removal_unavailable", 503);
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            await using var bounded = new MemoryStream();
            var buffer = new byte[4096];
            while (true)
            {
                var count = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                if (count == 0)
                    break;
                if (bounded.Length + count > MaximumResponseBytes)
                    throw new ModelProviderRemovalException("provider_removal_unavailable", 503);
                await bounded.WriteAsync(buffer.AsMemory(0, count), timeout.Token).ConfigureAwait(false);
            }
            var parsed = JsonSerializer.Deserialize<LegacyDisableClaimCheckResponse>(bounded.ToArray(), JsonOptions)
                ?? throw new ModelProviderRemovalException("provider_removal_unavailable", 503);
            return parsed.HasUnresolvedLegacyDisableClaim;
        }
        catch (ModelProviderRemovalException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            throw new ModelProviderRemovalException("provider_removal_unavailable", 503);
        }
    }

    internal static void Register(IServiceCollection services, IConfiguration configuration)
    {
        var acceptanceEnabled = configuration.GetValue<bool>(ModelProviderRemovalEndpoints.AcceptanceEnabledConfigKey);
        var section = configuration.GetSection(SectionName);
        if (!section.Exists())
        {
            if (acceptanceEnabled)
                throw new InvalidOperationException(
                    $"{ModelProviderRemovalEndpoints.AcceptanceEnabledConfigKey} requires {SectionName}:Tls.");
            services.AddSingleton<IModelProviderRemovalLegacyCheckClient, UnavailableModelProviderRemovalLegacyCheckClient>();
            return;
        }
        var options = (section.GetSection("Tls").Get<RuntimeServiceTlsOptions>()
            ?? throw new InvalidOperationException("Provider removal legacy check requires an explicit TLS profile."))
            .Validate("Projects", "IdentityBroker");
        if (options.PeerCertificateSha256Pins!.Contains(
                options.LocalCertificateSha256!, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("The IdentityBroker peer requires a different service certificate.");
        var endpoint = new Uri(new Uri(options.PeerOwnerAddress!, UriKind.Absolute), Route);
        services.AddKeyedSingleton(ChannelKey, options);
        services.AddKeyedSingleton<RuntimeServiceTlsIdentity>(ChannelKey, (sp, _) =>
            new RuntimeServiceTlsIdentity(
                options, "Projects", "IdentityBroker", sp.GetRequiredService<TimeProvider>()));
        services.AddHttpClient(ChannelKey, client => client.Timeout = CheckTimeout)
            .ConfigurePrimaryHttpMessageHandler(sp =>
                sp.GetRequiredKeyedService<RuntimeServiceTlsIdentity>(ChannelKey).CreateHandler());
        services.AddSingleton<IModelProviderRemovalLegacyCheckClient>(sp =>
            new BrokerProviderRemovalLegacyCheckClient(
                sp.GetRequiredService<IHttpClientFactory>(),
                endpoint));
    }
}
