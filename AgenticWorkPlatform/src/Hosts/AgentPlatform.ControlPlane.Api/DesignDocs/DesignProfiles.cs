namespace AgentPlatform.ControlPlane.Api.DesignDocs;

/// <summary>
/// The design agent profiles whose runs produce markdown design documents. Their
/// structuredOutput carries a <c>documents</c> array that
/// <see cref="DesignDocMaterializer"/> writes into the project's docs folder (standalone)
/// or into Windshift pages (integration mode).
/// </summary>
public static class DesignProfiles
{
    public const string SolutionArchitect = "solution-architect";
    public const string SoftwareArchitect = "software-architect";
    public const string LeadUiDesigner = "lead-ui-designer";

    public static readonly IReadOnlySet<string> Names = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        SolutionArchitect,
        SoftwareArchitect,
        LeadUiDesigner,
    };

    public static bool IsDesign(string? agentProfile) => agentProfile is not null && Names.Contains(agentProfile);
}