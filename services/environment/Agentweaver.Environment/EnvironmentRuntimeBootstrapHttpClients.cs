using System.Security.Cryptography.X509Certificates;
using Agentweaver.Identity;

namespace Agentweaver.Environment;

internal static class EnvironmentRuntimeBootstrapHttpClients
{
    internal static readonly string SharedClientName =
        typeof(EnvironmentRuntimeBootstrapDelivery).Name;

    internal static IServiceCollection Add(
        IServiceCollection services,
        X509Certificate2? agentHostClientCert,
        Func<string, HttpMessageHandler>? createHandler = null)
    {
        createHandler ??= _ => CreateHandler(agentHostClientCert);
        services.AddHttpClient<EnvironmentRuntimeBootstrapDelivery>(client =>
                client.Timeout = EnvironmentRuntimeBootstrapDelivery.SharedTransportTimeout)
            .ConfigurePrimaryHttpMessageHandler(() => createHandler(SharedClientName));
        services.AddHttpClient(EnvironmentRuntimeBootstrapDelivery.FirstActivationHttpClientName, client =>
                client.Timeout = EnvironmentRuntimeBootstrapDelivery.FirstActivationTransportTimeout)
            .ConfigurePrimaryHttpMessageHandler(() =>
                createHandler(EnvironmentRuntimeBootstrapDelivery.FirstActivationHttpClientName));
        services.AddHttpClient(EnvironmentRuntimeBootstrapDelivery.HostReadinessHttpClientName, client =>
                client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() =>
                createHandler(EnvironmentRuntimeBootstrapDelivery.HostReadinessHttpClientName));
        return services;
    }

    private static HttpMessageHandler CreateHandler(X509Certificate2? agentHostClientCert)
    {
        var handler = RuntimeSandboxHttpTransport.CreateHandler();
        if (agentHostClientCert is not null)
        {
            handler.SslOptions.ClientCertificates ??= [];
            handler.SslOptions.ClientCertificates.Add(agentHostClientCert);
        }
        return handler;
    }
}
