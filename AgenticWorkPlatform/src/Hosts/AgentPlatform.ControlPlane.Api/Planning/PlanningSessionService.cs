using System.Net.Http.Headers;
using AgentPlatform.ControlPlane.Api.Auth;
using AgentPlatform.ControlPlane.Api.DesignDocs;
using AgentPlatform.SharedKernel;
using Microsoft.Extensions.Options;

namespace AgentPlatform.ControlPlane.Api.Planning;

/// <summary>
/// The planning state machine (PLANNING-CONTRACT.md §1-§3): five stages of accept/revise/explain/
/// back/advance turns, each forward move followed by an AI proposal, a stage gate that only opens
/// when the stage's items are accepted, and finalize artifacts rendered from the accepted items.
/// </summary>
public sealed class PlanningSessionService
{
    /// <summary>Attachment ceiling per file (PLANNING-CONTRACT.md §5).</summary>
    public const long MaxAttachmentBytes = 10 * 1024 * 1024;

    /// <summary>Attachment ceiling per session (PLANNING-CONTRACT.md §5).</summary>
    public const int MaxAttachmentsPerSession = 20;

    private static readonly Dictionary<string, string> ExtensionMedia = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png",
        [".jpeg"] = "image/jpeg",
        [".jpg"] = "image/jpeg",
        [".webp"] = "image/webp",
        [".gif"] = "image/gif",
    };

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static readonly Action<ILogger, string, Exception?> LogNoPagesTarget = LoggerMessage.Define<string>(
        LogLevel.Information, new EventId(1, "PlanningNoPagesTarget"),
        "Planning session {Session} stays local: no Windshift pages target is configured.");

    private static readonly Action<ILogger, string, Exception?> LogPublishFailed = LoggerMessage.Define<string>(
        LogLevel.Warning, new EventId(2, "PlanningPublishFailed"),
        "Planning session {Session}: artifact publishing failed.");

    private readonly PlanningSessionStore _store;
    private readonly IDiscoveryRuntime _runtime;
    private readonly IClock _clock;
    private readonly WindshiftPagesClient _pages;
    private readonly IConfiguration _config;
    private readonly IOptions<WindshiftOptions> _windshiftOptions;
    private readonly IOptions<WorkloadAuthzGrantOptions> _wagOptions;
    private readonly ILogger<PlanningSessionService> _logger;
    private readonly EditionPlanningProjectSource _projectSource;

    public PlanningSessionService(
        PlanningSessionStore store,
        IDiscoveryRuntime runtime,
        IClock clock,
        WindshiftPagesClient pages,
        IConfiguration config,
        IOptions<WindshiftOptions> windshiftOptions,
        IOptions<WorkloadAuthzGrantOptions> wagOptions,
        ILogger<PlanningSessionService> logger,
        EditionPlanningProjectSource projectSource)
    {
        _store = store;
        _runtime = runtime;
        _clock = clock;
        _pages = pages;
        _config = config;
        _windshiftOptions = windshiftOptions;
        _wagOptions = wagOptions;
        _logger = logger;
        _projectSource = projectSource;
    }

    public Result<PlanningSession> Get(string sessionId, string tenantId) =>
        Find(sessionId, tenantId) is { } session
            ? Result.Success(session)
            : Result.Failure<PlanningSession>("NotFound", $"Planning session '{sessionId}' was not found.");

    public IReadOnlyList<PlanningSessionSummary> List(string tenantId) =>
        _store.List()
            .Where(session => string.Equals(session.TenantId, tenantId, StringComparison.Ordinal))
            .Select(session => new PlanningSessionSummary(session.Id, session.Title, session.Detail, session.Stage, session.Status, session.UpdatedAt, session.ProjectId, session.ProjectSource))
            .ToList();

    /// <summary>
    /// Creates a session and runs the opening proposal: a user start turn, then the facilitator's
    /// first proposal, leaving the session awaitingUser (PLANNING-CONTRACT.md §1).
    /// </summary>
    public async Task<Result<PlanningSession>> CreateAsync(
        string tenantId, string title, PlanningDetailLevel detail, string? problemStatement, string? projectId, string? projectSource, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return Result.Failure<PlanningSession>("Validation", "A session title is required.");
        }

        var now = _clock.UtcNow;
        var (tag, tagError) = await _projectSource.ResolveAsync(projectSource, projectId, cancellationToken).ConfigureAwait(false);
        if (tagError is not null)
        {
            return Result.Failure<PlanningSession>("Validation", tagError);
        }

        var session = new PlanningSession(
            Ulid.New(now).ToString(),
            tenantId,
            title.Trim(),
            detail,
            string.IsNullOrWhiteSpace(problemStatement) ? null : problemStatement.Trim(),
            PlanningStages.First,
            PlanningStages.NameOf(PlanningStages.First),
            PlanningSessionStatus.Active,
            [], [], [], [], [], null, now, now, tag?.Id, tag?.Source);

        _store.EnsureSessionDirectories(session.Id);
        session = WithUserTurn(session, PlanningTurnOp.Start);
        session = await AddProposalAsync(session, cancellationToken).ConfigureAwait(false);
        _store.Save(session);
        return Result.Success(session);
    }

    /// <summary>
    /// Tags (or, with a null id, untags) a session under a project so the project detail page can
    /// surface the discovery scope feeding its goals. The registry follows the session's source:
    /// 'awp' projects or - in crew-connected deployments - Windshift workspaces.
    /// </summary>
    public async Task<Result<PlanningSession>> SetProjectAsync(
        string sessionId, string tenantId, string? projectId, string? projectSource, CancellationToken cancellationToken)
    {
        var session = Find(sessionId, tenantId);
        if (session is null)
        {
            return Result.Failure<PlanningSession>("NotFound", $"Planning session '{sessionId}' was not found.");
        }

        var (tag, tagError) = await _projectSource.ResolveAsync(projectSource, projectId, cancellationToken).ConfigureAwait(false);
        if (tagError is not null)
        {
            return Result.Failure<PlanningSession>("Validation", tagError);
        }

        session = session with { ProjectId = tag?.Id, ProjectSource = tag?.Source };
        _store.Save(session);
        return Result.Success(session);
    }

    /// <summary>
    /// Applies one turn op. Forward ops (accept with accepted items, explain, advance) are followed
    /// by an AI proposal; revise and back never re-propose. Status is recomputed after every op:
    /// a pending proposal means awaitingUser, none means active.
    /// </summary>
    public async Task<Result<PlanningSession>> TurnAsync(
        string sessionId, string tenantId, string op, string? itemId, string? text, string? proposalId, CancellationToken cancellationToken)
    {
        if (!Enum.TryParse<PlanningTurnOp>(op, ignoreCase: true, out var parsed))
        {
            return Result.Failure<PlanningSession>("Validation", $"Unknown turn operation '{op}'.");
        }

        var session = Find(sessionId, tenantId);
        if (session is null)
        {
            return Result.Failure<PlanningSession>("NotFound", $"Planning session '{sessionId}' was not found.");
        }

        if (session.Status is PlanningSessionStatus.Finalized)
        {
            return Result.Failure<PlanningSession>("InvalidTransition", "This session is finalized.");
        }

        switch (parsed)
        {
            case PlanningTurnOp.Accept:
                return await AcceptAsync(session, proposalId, cancellationToken).ConfigureAwait(false);
            case PlanningTurnOp.Revise:
                return Revise(session, itemId, text);
            case PlanningTurnOp.Explain:
                return await ExplainAsync(session, text, cancellationToken).ConfigureAwait(false);
            case PlanningTurnOp.Back:
                return Back(session, itemId);
            case PlanningTurnOp.Advance:
                return await AdvanceAsync(session, cancellationToken).ConfigureAwait(false);
            default:
                return Result.Failure<PlanningSession>(
                    "Validation",
                    $"'{op}' is not a turn operation; start and propose are engine-generated and finalize has its own endpoint.");
        }
    }

    /// <summary>
    /// Renders and stores the finalize artifacts from the accepted items (PLANNING-CONTRACT.md §6),
    /// then publishes them: Windshift pages when the identity mode is windshift and a pages target
    /// resolves (page links recorded on the session), otherwise DesignDocs:Root when set. Publishing
    /// is best-effort — the artifacts already live under the session directory.
    /// </summary>
    public async Task<Result<PlanningSession>> FinalizeAsync(string sessionId, string tenantId, CancellationToken cancellationToken)
    {
        var session = Find(sessionId, tenantId);
        if (session is null)
        {
            return Result.Failure<PlanningSession>("NotFound", $"Planning session '{sessionId}' was not found.");
        }

        if (session.Status is PlanningSessionStatus.Finalized)
        {
            return Result.Failure<PlanningSession>("InvalidTransition", "This session is already finalized.");
        }

        if (session.Status != PlanningSessionStatus.Complete)
        {
            return Result.Failure<PlanningSession>(
                "InvalidTransition",
                "Finalize requires a complete session — advance through all five stages first.");
        }

        var featureName = PlanningArtifacts.FeatureFileName(session.Title);
        var feature = PlanningArtifacts.RenderFeature(session);
        var plan = PlanningArtifacts.RenderPlan(session);
        _store.WriteArtifact(session.Id, featureName, feature);
        _store.WriteArtifact(session.Id, PlanningArtifacts.PlanFileName, plan);

        var pageLinks = await PublishAsync(session, featureName, feature, plan, cancellationToken).ConfigureAwait(false);
        var now = _clock.UtcNow;
        var finalized = session with
        {
            Status = PlanningSessionStatus.Finalized,
            Artifacts =
            [
                new PlanningArtifact(featureName, PlanningArtifacts.FeatureMediaType),
                new PlanningArtifact(PlanningArtifacts.PlanFileName, PlanningArtifacts.PlanMediaType),
            ],
            PageLinks = pageLinks,
            UpdatedAt = now,
            Turns = session.Turns.Append(
                new PlanningTurn(Ulid.New(now).ToString(), PlanningTurnActor.User, PlanningTurnOp.Finalize, null, null, null, now)).ToList(),
        };

        _store.Save(finalized);
        return Result.Success(finalized);
    }

    /// <summary>
    /// Validates and stores one image attachment (PLANNING-CONTRACT.md §5): images only
    /// (png/jpeg/jpg/webp/gif), ≤ 10 MiB each, ≤ 20 per session, with an optional caption.
    /// </summary>
    public Result<PlanningAttachment> AddAttachment(string sessionId, string tenantId, string? fileName, string? contentType, string? caption, byte[] content)
    {
        var session = Find(sessionId, tenantId);
        if (session is null)
        {
            return Result.Failure<PlanningAttachment>("NotFound", $"Planning session '{sessionId}' was not found.");
        }

        if (session.Status is PlanningSessionStatus.Finalized)
        {
            return Result.Failure<PlanningAttachment>("InvalidTransition", "This session is finalized; attachments cannot be added.");
        }

        if (string.IsNullOrWhiteSpace(fileName))
        {
            return Result.Failure<PlanningAttachment>("Validation", "A file name is required.");
        }

        var extension = Path.GetExtension(fileName);
        if (!ExtensionMedia.TryGetValue(extension, out var expectedMedia))
        {
            return Result.Failure<PlanningAttachment>("Validation", "Attachments must be images (png, jpeg, jpg, webp, gif).");
        }

        if (!string.IsNullOrWhiteSpace(contentType))
        {
            if (!MediaTypeHeaderValue.TryParse(contentType, out var parsedType))
            {
                return Result.Failure<PlanningAttachment>("Validation", $"The content type '{contentType}' is not valid.");
            }

            if (!string.Equals(parsedType.MediaType, expectedMedia, StringComparison.OrdinalIgnoreCase))
            {
                return Result.Failure<PlanningAttachment>(
                    "Validation",
                    $"The file extension expects {expectedMedia}, but the content type is {parsedType.MediaType}.");
            }
        }

        if (!HasImageMagic(expectedMedia, content))
        {
            return Result.Failure<PlanningAttachment>("Validation", "The file content does not match its image type.");
        }

        if (content.Length == 0)
        {
            return Result.Failure<PlanningAttachment>("Validation", "The uploaded file is empty.");
        }

        if (content.Length > MaxAttachmentBytes)
        {
            return Result.Failure<PlanningAttachment>("Validation", $"Attachments are limited to {MaxAttachmentBytes / (1024 * 1024)} MiB each.");
        }

        if (session.Attachments.Count >= MaxAttachmentsPerSession)
        {
            return Result.Failure<PlanningAttachment>("Validation", $"A session accepts at most {MaxAttachmentsPerSession} attachments.");
        }

        var name = SanitizeAndUniquify(fileName, session.Attachments);
        try
        {
            _store.WriteAttachment(session.Id, name, content);
        }
        catch (ArgumentException)
        {
            return Result.Failure<PlanningAttachment>("Validation", $"The file name '{fileName}' cannot be stored.");
        }

        var attachment = new PlanningAttachment(name, caption?.Trim() ?? string.Empty, content.Length, expectedMedia);
        var updated = session with
        {
            Attachments = session.Attachments.Append(attachment).ToList(),
            UpdatedAt = _clock.UtcNow,
        };
        _store.Save(updated);
        return Result.Success(attachment);
    }

    public Result<(PlanningAttachment Attachment, byte[] Content)> GetAttachment(string sessionId, string tenantId, string name)
    {
        var session = Find(sessionId, tenantId);
        if (session is null)
        {
            return Result.Failure<(PlanningAttachment, byte[])>("NotFound", $"Planning session '{sessionId}' was not found.");
        }

        var attachment = session.Attachments.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.Ordinal));
        if (attachment is null)
        {
            return Result.Failure<(PlanningAttachment, byte[])>("NotFound", $"Attachment '{name}' was not found.");
        }

        try
        {
            if (_store.TryGetAttachment(session.Id, attachment.Name, out var content))
            {
                return Result.Success((attachment, content));
            }
        }
        catch (ArgumentException)
        {
            // A name that cannot resolve to a file inside the session reads as missing.
        }

        return Result.Failure<(PlanningAttachment, byte[])>("NotFound", $"Attachment '{name}' has no stored file.");
    }

    public Result<(PlanningArtifact Artifact, byte[] Content)> GetArtifact(string sessionId, string tenantId, string name)
    {
        var session = Find(sessionId, tenantId);
        if (session is null)
        {
            return Result.Failure<(PlanningArtifact, byte[])>("NotFound", $"Planning session '{sessionId}' was not found.");
        }

        var artifact = session.Artifacts.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.Ordinal));
        if (artifact is null)
        {
            return Result.Failure<(PlanningArtifact, byte[])>("NotFound", $"Artifact '{name}' was not found.");
        }

        try
        {
            if (_store.TryGetArtifact(session.Id, artifact.Name, out var content))
            {
                return Result.Success((artifact, content));
            }
        }
        catch (ArgumentException)
        {
            // A name that cannot resolve to a file inside the session reads as missing.
        }

        return Result.Failure<(PlanningArtifact, byte[])>("NotFound", $"Artifact '{name}' has no stored file.");
    }

    // --- turn ops --------------------------------------------------------------------------------

    private async Task<Result<PlanningSession>> AcceptAsync(PlanningSession session, string? proposalId, CancellationToken cancellationToken)
    {
        var pending = PendingProposal(session);
        if (pending is null)
        {
            return Result.Failure<PlanningSession>("InvalidTransition", "There is no pending proposal to accept.");
        }

        if (!string.IsNullOrWhiteSpace(proposalId) && !string.Equals(proposalId.Trim(), pending.Id, StringComparison.Ordinal))
        {
            return Result.Failure<PlanningSession>(
                "InvalidTransition",
                $"Proposal '{proposalId}' is not the pending proposal '{pending.Id}'.");
        }

        var proposedIds = pending.Items
            .Where(item => item.Status is PlanningItemStatus.Proposed)
            .Select(item => item.Id)
            .ToHashSet(StringComparer.Ordinal);

        session = ApplyStatus(session, proposedIds, PlanningItemStatus.Accepted);
        session = WithUserTurn(session, PlanningTurnOp.Accept, proposalId: pending.Id);

        // The accepted items free the facilitator to propose the next concrete items for this stage.
        session = await AddProposalAsync(session, cancellationToken).ConfigureAwait(false);
        _store.Save(session);
        return Result.Success(session);
    }

    private Result<PlanningSession> Revise(PlanningSession session, string? itemId, string? text)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            return Result.Failure<PlanningSession>("Validation", "Revise requires an itemId.");
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return Result.Failure<PlanningSession>("Validation", "Revise requires replacement text.");
        }

        var target = session.Items.FirstOrDefault(i => string.Equals(i.Id, itemId, StringComparison.Ordinal));
        if (target is null)
        {
            return Result.Failure<PlanningSession>("NotFound", $"Item '{itemId}' was not found.");
        }

        session = ApplyItem(session, target.Id, target with { Body = text, Status = PlanningItemStatus.Revised });
        session = WithUserTurn(session, PlanningTurnOp.Revise, itemId: target.Id, text: text);
        session = session with { Status = ComputeStatus(session) };
        _store.Save(session);
        return Result.Success(session);
    }

    private async Task<Result<PlanningSession>> ExplainAsync(PlanningSession session, string? text, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Result.Failure<PlanningSession>("Validation", "Explain requires guidance text.");
        }

        session = WithUserTurn(session, PlanningTurnOp.Explain, text: text);

        // The guidance reshapes the proposal: still-proposed items of the current stage are superseded and
        // dropped from both the session and every proposal that embedded them, so the re-proposal replaces
        // them instead of stacking on top and no ghost item resurfaces as pending.
        var discarded = session.Items
            .Where(i => i.Stage == session.Stage && i.Status is PlanningItemStatus.Proposed)
            .Select(i => i.Id)
            .ToHashSet(StringComparer.Ordinal);

        session = session with
        {
            Items = session.Items.Where(i => !discarded.Contains(i.Id)).ToList(),
            Proposals = session.Proposals
                .Select(p => p with { Items = p.Items.Where(i => !discarded.Contains(i.Id)).ToList() })
                .ToList(),
        };

        session = await AddProposalAsync(session, cancellationToken).ConfigureAwait(false);
        _store.Save(session);
        return Result.Success(session);
    }

    private Result<PlanningSession> Back(PlanningSession session, string? itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            if (session.Stage <= PlanningStages.First)
            {
                return Result.Failure<PlanningSession>("InvalidTransition", "Cannot go back past stage 1.");
            }

            var previous = session.Stage - 1;
            session = session with { Stage = previous, StageName = PlanningStages.NameOf(previous) };
            session = WithUserTurn(session, PlanningTurnOp.Back);
        }
        else
        {
            var target = session.Items.FirstOrDefault(i => string.Equals(i.Id, itemId, StringComparison.Ordinal));
            if (target is null)
            {
                return Result.Failure<PlanningSession>("NotFound", $"Item '{itemId}' was not found.");
            }

            // Reverting reopens the item: its proposal becomes pending again and the stage gate closes.
            session = ApplyItem(session, target.Id, target with { Status = PlanningItemStatus.Proposed });
            session = WithUserTurn(session, PlanningTurnOp.Back, itemId: target.Id);
        }

        session = session with { Status = ComputeStatus(session) };
        _store.Save(session);
        return Result.Success(session);
    }

    private async Task<Result<PlanningSession>> AdvanceAsync(PlanningSession session, CancellationToken cancellationToken)
    {
        // Engine-checked gate (PLANNING-CONTRACT.md §1): a stage advances only when its items are accepted.
        var stillProposed = session.Items.Count(i => i.Stage == session.Stage && i.Status is PlanningItemStatus.Proposed);
        if (stillProposed > 0)
        {
            return Result.Failure<PlanningSession>(
                "InvalidTransition",
                $"Stage {session.Stage} ({session.StageName}) cannot advance yet: {stillProposed} item(s) are still proposed. Accept or resolve them first.");
        }

        session = WithUserTurn(session, PlanningTurnOp.Advance);
        if (session.Stage >= PlanningStages.Last)
        {
            session = session with { Status = PlanningSessionStatus.Complete };
        }
        else
        {
            var next = session.Stage + 1;
            session = session with { Stage = next, StageName = PlanningStages.NameOf(next) };
            session = await AddProposalAsync(session, cancellationToken).ConfigureAwait(false);
        }

        _store.Save(session);
        return Result.Success(session);
    }

    // --- proposal plumbing -----------------------------------------------------------------------

    private async Task<PlanningSession> AddProposalAsync(PlanningSession session, CancellationToken cancellationToken)
    {
        var result = await _runtime.PromptAsync(session, session.Turns, cancellationToken).ConfigureAwait(false);
        var now = _clock.UtcNow;
        var items = session.Items.ToList();
        var proposalItems = new List<PlanningItem>();
        foreach (var spec in result.Items)
        {
            var item = new PlanningItem(
                Ulid.New(now).ToString(), session.Stage, spec.Kind, spec.Title.Trim(), spec.Body, PlanningItemStatus.Proposed);
            items.Add(item);
            proposalItems.Add(item);
        }

        var proposal = new PlanningProposal(Ulid.New(now).ToString(), session.Stage, proposalItems, result.Questions, result.RecommendAdvance);
        var turn = new PlanningTurn(
            Ulid.New(now).ToString(), PlanningTurnActor.Ai, PlanningTurnOp.Propose, null, result.Narration, proposal.Id, now);

        var updated = session with
        {
            Items = items,
            Proposals = session.Proposals.Append(proposal).ToList(),
            Turns = session.Turns.Append(turn).ToList(),
            UpdatedAt = now,
        };

        return updated with { Status = ComputeStatus(updated) };
    }

    /// <summary>
    /// The pending proposal is the newest one that still has proposed items — an accepted proposal is
    /// done, a reverted item reopens its proposal, and an exhausted stage leaves nothing pending.
    /// </summary>
    private static PlanningProposal? PendingProposal(PlanningSession session)
    {
        for (var i = session.Proposals.Count - 1; i >= 0; i--)
        {
            if (session.Proposals[i].Items.Any(item => item.Status is PlanningItemStatus.Proposed))
            {
                return session.Proposals[i];
            }
        }

        return null;
    }

    private static PlanningSessionStatus ComputeStatus(PlanningSession session) =>
        session.Status is PlanningSessionStatus.Finalized
            ? PlanningSessionStatus.Finalized
            : PendingProposal(session) is null ? PlanningSessionStatus.Active : PlanningSessionStatus.AwaitingUser;

    private PlanningSession WithUserTurn(PlanningSession session, PlanningTurnOp op, string? itemId = null, string? text = null, string? proposalId = null)
    {
        var now = _clock.UtcNow;
        var turn = new PlanningTurn(Ulid.New(now).ToString(), PlanningTurnActor.User, op, itemId, text, proposalId, now);
        return session with
        {
            Turns = session.Turns.Append(turn).ToList(),
            UpdatedAt = now,
        };
    }

    /// <summary>Applies an item status change to the session items and to every proposal embedding them.</summary>
    private static PlanningSession ApplyStatus(PlanningSession session, HashSet<string> itemIds, PlanningItemStatus status) => session with
    {
        Items = session.Items.Select(i => itemIds.Contains(i.Id) ? i with { Status = status } : i).ToList(),
        Proposals = session.Proposals
            .Select(p => p with { Items = p.Items.Select(i => itemIds.Contains(i.Id) ? i with { Status = status } : i).ToList() })
            .ToList(),
    };

    private static PlanningSession ApplyItem(PlanningSession session, string itemId, PlanningItem replacement) => session with
    {
        Items = session.Items.Select(i => string.Equals(i.Id, itemId, StringComparison.Ordinal) ? replacement : i).ToList(),
        Proposals = session.Proposals
            .Select(p => p with { Items = p.Items.Select(i => string.Equals(i.Id, itemId, StringComparison.Ordinal) ? replacement : i).ToList() })
            .ToList(),
    };

    // --- attachments ------------------------------------------------------------------------------

    internal static bool HasImageMagic(string mediaType, ReadOnlySpan<byte> content)
    {
        switch (mediaType)
        {
            case "image/png":
                return content.Length >= 8 && content[..8].SequenceEqual(PngSignature);
            case "image/jpeg":
                return content.Length >= 3 && content[0] == 0xFF && content[1] == 0xD8 && content[2] == 0xFF;
            case "image/webp":
                return content.Length >= 12 && content[..4].SequenceEqual("RIFF"u8) && content[8..12].SequenceEqual("WEBP"u8);
            case "image/gif":
                return content.Length >= 6 && (content[..6].SequenceEqual("GIF87a"u8) || content[..6].SequenceEqual("GIF89a"u8));
            default:
                return false;
        }
    }

    private static string SanitizeAndUniquify(string fileName, IReadOnlyList<PlanningAttachment> existing)
    {
        var leaf = Path.GetFileName(fileName.Replace('\\', '/'));
        var cleaned = new string(leaf.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '-').ToArray()).Trim('-');
        if (cleaned.Length == 0)
        {
            cleaned = "attachment";
        }

        var taken = existing.Select(a => a.Name).ToHashSet(StringComparer.Ordinal);
        if (!taken.Contains(cleaned))
        {
            return cleaned;
        }

        var stem = Path.GetFileNameWithoutExtension(cleaned);
        var extension = Path.GetExtension(cleaned);
        for (var i = 2; ; i++)
        {
            var candidate = $"{stem}-{i}{extension}";
            if (!taken.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    // --- publish -----------------------------------------------------------------------------------

    private async Task<IReadOnlyList<string>?> PublishAsync(
        PlanningSession session, string featureName, string feature, string plan, CancellationToken cancellationToken)
    {
        try
        {
            if (_windshiftOptions.Value.IsWindshift)
            {
                var target = ResolveWindshiftPagesTarget();
                if (target is null)
                {
                    LogNoPagesTarget(_logger, session.Id, null);
                    return null;
                }

                var links = new List<string>();
                var docs = new[]
                {
                    new DesignDoc(featureName, $"{session.Title} — Gherkin contract", feature),
                    new DesignDoc(PlanningArtifacts.PlanFileName, $"{session.Title} — architecture & build plan", plan),
                };

                foreach (var doc in docs)
                {
                    var pageId = await _pages.UpsertPageAsync(target, doc, cancellationToken).ConfigureAwait(false);
                    if (pageId is int id)
                    {
                        links.Add($"{target.BaseUrl.TrimEnd('/')}/workspaces/{target.WorkspaceId}/pages/{id}");
                    }
                }

                return links.Count > 0 ? links : null;
            }

            var root = _config["DesignDocs:Root"];
            if (string.IsNullOrWhiteSpace(root))
            {
                return null;
            }

            var directory = Path.Combine(root, "planning", PlanningArtifacts.Slug(session.Title));
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, featureName), feature);
            File.WriteAllText(Path.Combine(directory, PlanningArtifacts.PlanFileName), plan);
            return null;
        }
        catch (Exception ex)
        {
            // Publishing is best-effort: the artifacts already live under the session directory.
            LogPublishFailed(_logger, session.Id, ex);
            return null;
        }
    }

    /// <summary>
    /// The Windshift pages target for planning artifacts: workspace + service PAT, mirroring
    /// DesignDocMaterializer. While the Workload Authorization Grant flag is ON the broker mints
    /// per-profile tokens and planning pages carry no agent profile, so publishing stands down.
    /// </summary>
    private WindshiftPageTarget? ResolveWindshiftPagesTarget()
    {
        var rawWorkspaceId = _config["DesignDocs:WindshiftWorkspaceId"];
        if (!int.TryParse(rawWorkspaceId, out var workspaceId) || workspaceId <= 0)
        {
            return null;
        }

        var baseUrl = _config["Identity:Windshift:BaseUrl"];
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return null;
        }

        if (_wagOptions.Value.Enabled)
        {
            return null;
        }

        var token = _config["Identity:Windshift:ServiceToken"];
        return string.IsNullOrWhiteSpace(token) ? null : new WindshiftPageTarget(baseUrl, token!, workspaceId);
    }

    private PlanningSession? Find(string sessionId, string tenantId) =>
        _store.Get(sessionId) is { } session && string.Equals(session.TenantId, tenantId, StringComparison.Ordinal) ? session : null;
}
