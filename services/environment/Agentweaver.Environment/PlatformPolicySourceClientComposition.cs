using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Agentweaver.Environment;

internal static class PlatformPolicySourceClientComposition
{
    internal static bool AddPlatformPolicySourceClient(
        this WebApplicationBuilder builder,
        Uri projectsBaseAddress)
    {
        if (!PlatformPolicySourceClientTls.IsEnabled(builder.Configuration))
            return false;

        var expectedClientDnsName = string.Equals(
            builder.Configuration["Environment:PlatformPolicyProof:Role"],
            "Worker",
            StringComparison.Ordinal)
            ? PlatformPolicySourceClientTls.HeadWorkerDnsName
            : PlatformPolicySourceClientTls.EnvironmentDnsName;
        var tlsIdentity = PlatformPolicySourceClientTls.CreateIdentity(
            builder.Configuration,
            projectsBaseAddress,
            TimeProvider.System,
            expectedClientDnsName);
        builder.Services.AddSingleton(tlsIdentity);
        builder.Services.AddSingleton(new PlatformPolicySourceHttpClient(projectsBaseAddress, tlsIdentity));
        builder.Services.AddSingleton<IPlatformPolicySourceReader>(services =>
            services.GetRequiredService<PlatformPolicySourceHttpClient>());
        builder.Services.AddScoped<ICanonicalPlatformPolicySourceReader>(services =>
            new SerializedCanonicalPlatformPolicySourceReader(
                projectsBaseAddress,
                services.GetRequiredService<PlatformPolicySourceClientTlsIdentity>()));
        return true;
    }
}
