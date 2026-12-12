namespace AgentPlatform.ControlPlane.Api.Planning;

/// <summary>
/// One item proposed by the facilitator runtime; the service stamps the id and the current stage.
/// </summary>
/// <param name="Kind">Item kind from the contract's Item shape.</param>
/// <param name="Title">Short heading shown on the proposal card.</param>
/// <param name="Body">Full item body, with [bracketed] unknowns the user must fill in.</param>
public sealed record ProposedItemSpec(PlanningItemKind Kind, string Title, string Body);

/// <summary>
/// Runtime result (PLANNING-CONTRACT.md §4): the proposal body plus the narration the AI speaks
/// with the proposal card; the narration rides the ai/propose turn's text.
/// </summary>
public sealed record DiscoveryPromptResult(
    string Narration,
    IReadOnlyList<ProposedItemSpec> Items,
    IReadOnlyList<string> Questions,
    bool RecommendAdvance);

/// <summary>
/// The facilitator runtime behind a planning turn: <see cref="MafDiscoveryRuntime"/> when Ai:Endpoint
/// is configured, <see cref="ScriptedDiscoveryRuntime"/> as the deterministic dev/test fallback.
/// Detail level and attachment captions ride on <paramref name="session"/>.
/// </summary>
public interface IDiscoveryRuntime
{
    Task<DiscoveryPromptResult> PromptAsync(PlanningSession session, IReadOnlyList<PlanningTurn> transcript, CancellationToken cancellationToken);
}
