using System.Security.Cryptography;
using System.Text;
using AgentPlatform.SharedKernel;

namespace AgentPlatform.Governance.Domain;

/// <summary>Spec 10.3 tool classification.</summary>
public enum ToolClass
{
    ReadPublic, ReadInternal, CreateReversible, ModifyControlled, PublishExternal, ProductionChange, Destructive, CredentialSecurity,
}

public enum Classification { Public, Internal, Confidential, Restricted }

public enum PolicyEffect { Allow, RequireApproval, Deny }

public sealed record PolicyDecision(PolicyEffect Effect, string Reason, string PolicyVersion);

public sealed record ToolRequest(
    string ToolName,
    ToolClass Class,
    string Resource,
    Classification DataClassification,
    string NormalizedArguments,
    string AgentId);

public interface IPolicyDecisionPoint
{
    PolicyDecision Decide(ToolRequest request, CapabilityGrant? grant, DateTimeOffset now);
}

/// <summary>Default, fail-closed policy implementing spec 10.3 and 11.2 layer 3.</summary>
public sealed class DefaultPolicyDecisionPoint : IPolicyDecisionPoint
{
    public const string Version = "policy-1";

    public PolicyDecision Decide(ToolRequest request, CapabilityGrant? grant, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (grant is null)
        {
            return Deny("No capability grant.");
        }

        if (grant.ExpiresAt <= now)
        {
            return Deny("Capability grant expired.");
        }

        if (!grant.AllowsTool(request.ToolName, request.Resource))
        {
            return Deny("Tool or resource not in capability grant.");
        }

        if (request.DataClassification > grant.ClassificationCeiling)
        {
            return Deny("Data classification exceeds ceiling.");
        }

        return request.Class switch
        {
            ToolClass.ReadPublic or ToolClass.ReadInternal => new PolicyDecision(PolicyEffect.Allow, "Read within grant.", Version),
            ToolClass.CreateReversible => new PolicyDecision(PolicyEffect.RequireApproval, "Reversible write requires approval.", Version),
            ToolClass.ModifyControlled or ToolClass.PublishExternal or ToolClass.ProductionChange =>
                new PolicyDecision(PolicyEffect.RequireApproval, "Consequential action requires approval.", Version),
            _ => Deny("Class denied by default."),
        };
    }

    private static PolicyDecision Deny(string reason) => new(PolicyEffect.Deny, reason, Version);
}

public sealed record ToolScope(string ToolName, string ResourcePrefix);

/// <summary>Scoped, expiring capability grant (spec principle 3).</summary>
public sealed record CapabilityGrant(
    Ulid ExecutionId,
    IReadOnlyList<ToolScope> Permissions,
    Classification ClassificationCeiling,
    DateTimeOffset ExpiresAt)
{
    public bool AllowsTool(string tool, string resource) =>
        Permissions.Any(p => p.ToolName == tool && IsWithinResourcePrefix(p.ResourcePrefix, resource));

    private static bool IsWithinResourcePrefix(string prefix, string resource)
    {
        var normalizedPrefix = NormalizeResource(prefix);
        var normalizedResource = NormalizeResource(resource);
        if (HasTraversal(normalizedPrefix) || HasTraversal(normalizedResource) ||
            !normalizedResource.StartsWith(normalizedPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        return normalizedPrefix.Length == 0 || normalizedPrefix.EndsWith('/') ||
            normalizedResource.Length == normalizedPrefix.Length || normalizedResource[normalizedPrefix.Length] == '/';
    }

    private static string NormalizeResource(string value)
    {
        var normalized = value;
        for (var i = 0; i < 3; i++)
        {
            var decoded = Uri.UnescapeDataString(normalized);
            if (decoded == normalized)
            {
                break;
            }

            normalized = decoded;
        }

        return normalized.Replace('\\', '/');
    }

    private static bool HasTraversal(string value)
    {
        var path = value.Split(['?', '#'], 2)[0];
        return path.Split('/').Any(segment => segment is "." or "..");
    }
}

/// <summary>HMAC-signed grant token; tampering or expiry fails verification.</summary>
public sealed class CapabilityGrantSigner
{
    private readonly byte[] _key;

    public CapabilityGrantSigner(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length < 32)
        {
            throw new ArgumentException("Signing key must be at least 32 bytes.", nameof(key));
        }

        _key = key;
    }

    public string Sign(CapabilityGrant grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(Canonical(grant)));
        return $"{payload}.{Convert.ToHexString(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(payload)))}";
    }

    public bool Verify(string token, CapabilityGrant grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        return !string.IsNullOrEmpty(token) && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(Sign(grant)), Encoding.UTF8.GetBytes(token));
    }

    private static string Canonical(CapabilityGrant g) =>
        $"{g.ExecutionId}|{g.ClassificationCeiling}|{g.ExpiresAt.ToUnixTimeSeconds()}|" +
        string.Join(';', g.Permissions.Select(p => $"{p.ToolName}@{p.ResourcePrefix}"));
}

public enum ApprovalType { Plan, ConsequentialAction, CapabilityElevation, Exception, DeliverableAcceptance, BreakGlass }

public enum ApprovalStatus { Pending, Approved, Rejected, RevisionRequested, Expired, Consumed }

public sealed record ApprovalEvent(string ApproverId, ApprovalStatus Decision, string? Comment, DateTimeOffset At, string PolicyVersion);

/// <summary>Approval bound to a frozen payload hash; single-use, expiring, no self-approval (spec 11.5, 11.6).</summary>
public sealed class ApprovalRequest
{
    public ApprovalRequest(
        Ulid id, ApprovalType type, string requesterId, string actionType, string targetResource, string normalizedArguments,
        IReadOnlyCollection<string> eligibleApprovers, DateTimeOffset expiresAt, string policyReason)
    {
        Id = id;
        Type = type;
        RequesterId = requesterId;
        ActionType = actionType;
        TargetResource = targetResource;
        NormalizedArguments = normalizedArguments;
        PayloadHash = HashPayload(actionType, targetResource, normalizedArguments);
        EligibleApprovers = eligibleApprovers;
        ExpiresAt = expiresAt;
        PolicyReason = policyReason;
        Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    }

    /// <summary>Rehydrates persisted state verbatim for stores; trusts the frozen status, decision, and row version.</summary>
    public static ApprovalRequest Restore(
        Ulid id, ApprovalType type, string requesterId, string actionType, string targetResource, string normalizedArguments,
        IReadOnlyCollection<string> eligibleApprovers, DateTimeOffset expiresAt, string policyReason, string token,
        ApprovalStatus status, ApprovalEvent? decision, long rowVersion)
    {
        return new ApprovalRequest(
            id, type, requesterId, actionType, targetResource, normalizedArguments, eligibleApprovers, expiresAt, policyReason,
            token, status, decision, rowVersion);
    }

    private ApprovalRequest(
        Ulid id, ApprovalType type, string requesterId, string actionType, string targetResource, string normalizedArguments,
        IReadOnlyCollection<string> eligibleApprovers, DateTimeOffset expiresAt, string policyReason, string token,
        ApprovalStatus status, ApprovalEvent? decision, long rowVersion)
    {
        Id = id;
        Type = type;
        RequesterId = requesterId;
        ActionType = actionType;
        TargetResource = targetResource;
        NormalizedArguments = normalizedArguments;
        PayloadHash = HashPayload(actionType, targetResource, normalizedArguments);
        EligibleApprovers = eligibleApprovers;
        ExpiresAt = expiresAt;
        PolicyReason = policyReason;
        Token = token;
        Status = status;
        Decision = decision;
        RowVersion = rowVersion;
    }

    public Ulid Id { get; }

    public ApprovalType Type { get; }

    public string RequesterId { get; }

    public string ActionType { get; }

    public string TargetResource { get; }

    /// <summary>Frozen argument payload the approval was requested against; part of the payload hash.</summary>
    public string NormalizedArguments { get; }

    public string PayloadHash { get; }

    public IReadOnlyCollection<string> EligibleApprovers { get; }

    public DateTimeOffset ExpiresAt { get; }

    public string PolicyReason { get; }

    /// <summary>Opaque single-use token tied to request ID and payload hash.</summary>
    public string Token { get; }

    public ApprovalStatus Status { get; private set; } = ApprovalStatus.Pending;

    public ApprovalEvent? Decision { get; private set; }

    public long RowVersion { get; private set; }

    /// <summary>Serializes mutations so concurrent resolves/consumes cannot double-spend a single-use approval.</summary>
    private readonly object _gate = new();

    public static string HashPayload(string actionType, string target, string args) =>
        "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{actionType}\n{target}\n{args}"))).ToLowerInvariant();

    public Result<ApprovalStatus> Resolve(
        string approverId, ApprovalStatus decision, string? comment, long expectedVersion, DateTimeOffset now, string policyVersion)
    {
        lock (_gate)
        {
            if (decision is ApprovalStatus.Pending or ApprovalStatus.Expired or ApprovalStatus.Consumed)
            {
                return Result.Failure<ApprovalStatus>("InvalidInput", "Not a decision.");
            }

            if (expectedVersion != RowVersion || Status != ApprovalStatus.Pending)
            {
                return Result.Failure<ApprovalStatus>("ConcurrencyConflict", "Approval already resolved or modified.");
            }

            if (now >= ExpiresAt)
            {
                Status = ApprovalStatus.Expired;
                RowVersion++;
                return Result.Failure<ApprovalStatus>("Expired", "Approval expired.");
            }

            if (approverId == RequesterId)
            {
                return Result.Failure<ApprovalStatus>("SelfApproval", "Requester cannot resolve their own approval.");
            }

            if (!EligibleApprovers.Contains(approverId))
            {
                return Result.Failure<ApprovalStatus>("Forbidden", "Approver not eligible.");
            }

            Status = decision;
            Decision = new ApprovalEvent(approverId, decision, comment, now, policyVersion);
            RowVersion++;
            return Result.Success(Status);
        }
    }

    /// <summary>Consumes an approval for exactly one execution of the identical payload.</summary>
    public Result<bool> Consume(string token, string actionType, string target, string normalizedArguments, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (Status != ApprovalStatus.Approved)
            {
                return Result.Failure<bool>("NotApproved", "Approval is not in Approved state.");
            }

            if (now >= ExpiresAt)
            {
                Status = ApprovalStatus.Expired;
                RowVersion++;
                return Result.Failure<bool>("Expired", "Approval expired.");
            }

            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token ?? string.Empty), Encoding.UTF8.GetBytes(Token)) ||
                HashPayload(actionType, target, normalizedArguments) != PayloadHash)
            {
                return Result.Failure<bool>("PayloadMismatch", "Token or payload does not match the approved request.");
            }

            Status = ApprovalStatus.Consumed;
            RowVersion++;
            return Result.Success(true);
        }
    }
}
