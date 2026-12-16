namespace AgentPlatform.Orchestration.Durable;

/// <summary>
/// Runtime grant for autonomous approval: when enabled, gated actions proposed by agents are resolved under the
/// reserved autopilot identity instead of suspending the run for a human decision.
/// </summary>
public interface IAutopilotPolicy
{
    bool Enabled { get; }
}

/// <summary>Run-scoped grant used when a setting (e.g. a project flag) overrides the platform-wide policy.</summary>
public sealed class FixedAutopilotPolicy : IAutopilotPolicy
{
    public FixedAutopilotPolicy(bool enabled) => Enabled = enabled;

    public bool Enabled { get; }
}