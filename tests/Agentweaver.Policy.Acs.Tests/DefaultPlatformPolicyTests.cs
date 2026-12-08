using System.Text;
using Agentweaver.Abstractions;
using Agentweaver.Policy.Acs;
using Xunit;

namespace Agentweaver.Policy.Acs.Tests;

[Collection("Runtime Native Policy")]
public sealed class DefaultPlatformPolicyTests
{
    [Fact]
    public void DefaultPlatformPolicyArtifactIsValidUnifiedProfileAndSupportsProjectBaselineCompatibility()
    {
        var artifact = NativeAcsUnifiedPolicyProfile.DefaultPlatformPolicyArtifact;
        Assert.Equal(NativeAcsUnifiedPolicyProfile.DefaultPlatformPolicyContentSha256, artifact.ContentSha256);
        Assert.Equal(NativeAcsArtifactHash.Compute(artifact), artifact.ContentSha256);

        var inspection = NativeAcsUnifiedPolicyProfile.Inspect(artifact);
        Assert.True(inspection.IsValid);
        Assert.NotNull(inspection.NetworkPolicy);
        Assert.Equal(PlatformEgressMode.Allowlist, inspection.NetworkPolicy!.Mode);
        Assert.Empty(inspection.NetworkPolicy.ApprovedDestinations);
        Assert.NotNull(inspection.ModelUsePolicy);
        Assert.Empty(inspection.ModelUsePolicy!.Rules);
        Assert.NotNull(inspection.GuardrailsPolicy);
        Assert.Empty(inspection.GuardrailsPolicy!.RequiredChecks);
        Assert.Empty(inspection.GuardrailsPolicy.BlockedFindings);
        Assert.NotNull(inspection.SkillsPolicy);

        var hostedVariant = NativeAcsUnifiedPolicyProfile.CreateDefaultPlatformModelUseVariant(
            new NativeAcsModelUseEvaluationFacts(
                "hosted-model",
                "gpt-5.4",
                ModelSourceMode.HostedCopilot,
                "1",
                new string('a', 64),
                null,
                null));
        Assert.True(NativeAcsUnifiedPolicyProfile.Inspect(hostedVariant).IsValid);

        var byokVariant = NativeAcsUnifiedPolicyProfile.CreateDefaultPlatformModelUseVariant(
            new NativeAcsModelUseEvaluationFacts(
                "byok-model",
                "gpt-5.4",
                ModelSourceMode.Byok,
                "2",
                new string('b', 64),
                "azure",
                "provider-1"));
        Assert.True(NativeAcsUnifiedPolicyProfile.Inspect(byokVariant).IsValid);

        var files = artifact.Files.ToDictionary(file => file.RelativePath, StringComparer.Ordinal);
        var projectBaseline = NativeAcsUnifiedPolicyProfile.CreateProjectArtifact(
            Encoding.UTF8.GetString(files["policy/actions/data.json"].Bytes.AsSpan()),
            Encoding.UTF8.GetString(files["policy/model_use/data.json"].Bytes.AsSpan()),
            Encoding.UTF8.GetString(files["policy/guardrails/data.json"].Bytes.AsSpan()),
            Encoding.UTF8.GetString(files["policy/tool_permissions/data.json"].Bytes.AsSpan()),
            Encoding.UTF8.GetString(files["policy/skills/data.json"].Bytes.AsSpan()));
        Assert.True(NativeAcsUnifiedPolicyProfile.IsProjectBaselineCompatibleWithPlatform(
            artifact, projectBaseline, out var failureCode, out _));
        Assert.Null(failureCode);
    }
}
