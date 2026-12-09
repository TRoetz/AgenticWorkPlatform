using System.Diagnostics;
using System.Text.RegularExpressions;

namespace AgentPlatform.SharedKernel;

public static partial class Telemetry
{
    public const string SourceName = "AgentPlatform";
    public const string MeterName = "AgentPlatform";

    public static ActivitySource Source { get; } = new(SourceName);

    /// <summary>Redacts bearer tokens and secret-looking key/value pairs before anything is logged (spec 22.3).</summary>
    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var step = BearerPattern().Replace(text, "Bearer [REDACTED]");
        return SecretPattern().Replace(step, "$1=[REDACTED]");
    }

    [GeneratedRegex(@"Bearer\s+[A-Za-z0-9\-._~+/]+=*", RegexOptions.IgnoreCase)]
    private static partial Regex BearerPattern();

    [GeneratedRegex(@"(password|secret|apikey|api_key|token)\s*[=:]\s*\S+", RegexOptions.IgnoreCase)]
    private static partial Regex SecretPattern();
}
