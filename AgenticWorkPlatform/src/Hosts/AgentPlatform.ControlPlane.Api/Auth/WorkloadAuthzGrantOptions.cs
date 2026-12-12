namespace AgentPlatform.ControlPlane.Api.Auth;

/// <summary>
/// Workload Authorization Grant settings (WAG-CONTRACT): with <see cref="Enabled"/> the
/// platform signs WAG assertions for its agent workloads and exchanges them for scoped
/// Windshift access tokens for workload-initiated calls, instead of presenting the shared
/// service PAT. OFF keeps today's behavior bit-for-bit.
/// </summary>
public sealed class WorkloadAuthzGrantOptions
{
    public const string SectionName = "Identity:WorkloadAuthzGrant";

    /// <summary>Master switch (env: Identity__WorkloadAuthzGrant__Enabled).</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// WiP issuer identifier asserted in every WAG; it must string-match the issuer listed in
    /// Windshift's registration file for this platform (contract §2, §4). Defaults to the
    /// contract's AWP value.
    /// </summary>
    public string Issuer { get; set; } = "http://localhost:5080/wip";
}