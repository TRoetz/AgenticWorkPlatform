namespace AgentPlatform.Orchestration.Durable;

/// <summary>
/// Runtime grant for autonomous approval: when enabled, gated actions proposed by agents are resolved under the
/// reserved autopilot identity instead of suspending the run for a human decision.
/// </summary>
public interface IAutopilotPolicy
{
    bool Enabled { get; }
}