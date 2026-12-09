using System.Reflection;
using AgentPlatform.SharedKernel;
using FluentAssertions;

namespace AgentPlatform.ArchitectureTests;

/// <summary>Enforces spec 15.1 dependency rules against compiled assemblies.</summary>
public class DependencyRuleTests
{
    private static readonly string[] ForbiddenInDomain =
    [
        "Microsoft.Agents", "Microsoft.DurableTask", "Microsoft.EntityFrameworkCore", "Microsoft.AspNetCore", "ModelContextProtocol",
        "Azure.", "Microsoft.Extensions.Hosting",
    ];

    private static IEnumerable<Assembly> Load(params string[] names) => names.Select(n => Assembly.Load(n));

    private static IEnumerable<string> References(Assembly a) => a.GetReferencedAssemblies().Select(r => r.Name!);

    [Fact]
    public void Domain_and_application_assemblies_have_no_framework_dependencies()
    {
        var assemblies = Load(
            "AgentPlatform.SharedKernel", "AgentPlatform.WorkManagement.Domain", "AgentPlatform.WorkManagement.Application",
            "AgentPlatform.Governance.Domain", "AgentPlatform.Evidence.Domain");
        foreach (var a in assemblies)
        {
            References(a).Where(r => ForbiddenInDomain.Any(f => r.StartsWith(f, StringComparison.Ordinal)))
                .Should().BeEmpty($"{a.GetName().Name} must stay framework free");
        }
    }

    [Fact]
    public void Domain_does_not_reference_outer_layers()
    {
        var domain = Assembly.Load("AgentPlatform.WorkManagement.Domain");
        References(domain).Where(r => r.StartsWith("AgentPlatform.", StringComparison.Ordinal))
            .Should().BeSubsetOf(["AgentPlatform.SharedKernel"]);
    }

    [Fact]
    public void Orchestration_does_not_reference_agent_framework_directly()
    {
        References(Assembly.Load("AgentPlatform.Orchestration.Durable")).Should().NotContain(r => r.StartsWith("Microsoft.Agents", StringComparison.Ordinal));
    }

    [Fact]
    public void Sharedkernel_is_a_leaf()
    {
        References(typeof(Ulid).Assembly).Should().NotContain(r => r.StartsWith("AgentPlatform.", StringComparison.Ordinal));
    }
}
