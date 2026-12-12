using System.Text.Json;
using Microsoft.Extensions.AI;

namespace AgentPlatform.ControlPlane.Api.Planning;

/// <summary>
/// Facilitator runtime over the configured model (PLANNING-CONTRACT.md §4), sharing the Ai:Endpoint
/// plumbing and the solution-architect persona with <see cref="AgentRuntime.Maf.MafAgentRuntime"/>.
/// Attachments ride along as image content when the connection supports vision: Microsoft.Extensions.AI
/// exposes no capability flag, so an image rejection degrades once to captions + filenames with a warning
/// (Planning:Vision=off skips images entirely).
/// </summary>
public sealed class MafDiscoveryRuntime : IDiscoveryRuntime
{
    private static readonly JsonSerializerOptions EnvelopeJson = new(JsonSerializerDefaults.Web);

    private static readonly Action<ILogger, string, int, Exception?> LogVisionRejected = LoggerMessage.Define<string, int>(
        LogLevel.Warning, new EventId(1, "PlanningVisionRejected"),
        "Facilitator model {Model} rejected attachment images; retrying stage {Stage} with captions only.");

    private readonly IChatClient _chat;
    private readonly string _model;
    private readonly string _persona;
    private readonly PlanningSessionStore _store;
    private readonly ILogger<MafDiscoveryRuntime> _logger;
    private readonly bool _visionEnabled;

    public MafDiscoveryRuntime(
        IChatClient chat,
        string model,
        string persona,
        PlanningSessionStore store,
        ILogger<MafDiscoveryRuntime> logger,
        bool visionEnabled)
    {
        _chat = chat;
        _model = model;
        _persona = persona;
        _store = store;
        _logger = logger;
        _visionEnabled = visionEnabled;
    }

    public async Task<DiscoveryPromptResult> PromptAsync(PlanningSession session, IReadOnlyList<PlanningTurn> transcript, CancellationToken cancellationToken)
    {
        var prompt = FacilitatorPrompt.Build(session, transcript, _persona);
        var (maxQuestions, maxItems) = FacilitatorPrompt.Clamps(session.Detail);

        var images = new List<(PlanningAttachment Attachment, byte[] Bytes)>();
        if (_visionEnabled)
        {
            foreach (var attachment in session.Attachments)
            {
                if (attachment.MediaType.StartsWith("image/", StringComparison.Ordinal) &&
                    _store.TryGetAttachment(session.Id, attachment.Name, out var bytes))
                {
                    images.Add((attachment, bytes));
                }
            }
        }

        var userContents = new List<AIContent>
        {
            new TextContent($"Provide the proposal for stage {session.Stage} ({session.StageName}) now, as the JSON envelope described."),
        };
        userContents.AddRange(images.Select(pair => new DataContent(pair.Bytes, pair.Attachment.MediaType)));

        ChatResponse response;
        try
        {
            response = await _chat.GetResponseAsync(
                [
                    new ChatMessage(ChatRole.System, prompt),
                    new ChatMessage(ChatRole.User, userContents),
                ],
                null,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (images.Count > 0 && IsVisionRejection(ex))
        {
            // The connection does not take images after all: fall back to the captions the prompt carries.
            LogVisionRejected(_logger, _model, session.Stage, ex);
            response = await _chat.GetResponseAsync(
                [
                    new ChatMessage(ChatRole.System, prompt),
                    new ChatMessage(ChatRole.User, [userContents[0]]),
                ],
                null,
                cancellationToken).ConfigureAwait(false);
        }

        var envelope = Parse(response.Text) ?? throw new InvalidOperationException("The facilitator model did not return a valid proposal envelope.");

        var items = (envelope.Items ?? [])
            .Where(item => !string.IsNullOrWhiteSpace(item.Title) && !string.IsNullOrWhiteSpace(item.Body))
            .Select(item => new ProposedItemSpec(ParseKind(item.Kind), item.Title!.Trim(), item.Body!))
            .Take(maxItems)
            .ToList();

        var questions = (envelope.Questions ?? [])
            .Where(q => !string.IsNullOrWhiteSpace(q))
            .Select(q => q.Trim())
            .Take(maxQuestions)
            .ToList();

        var narration = string.IsNullOrWhiteSpace(envelope.Narration)
            ? $"Stage {session.Stage} — {PlanningStages.NameOf(session.Stage)}: {items.Count} item(s) proposed by {_model}."
            : envelope.Narration!.Trim();

        return new DiscoveryPromptResult(narration, items, questions, envelope.RecommendAdvance);
    }

    private static bool IsVisionRejection(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current.Message.Contains("image", StringComparison.OrdinalIgnoreCase) ||
                current.Message.Contains("vision", StringComparison.OrdinalIgnoreCase) ||
                current.Message.Contains("multimodal", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static PlanningItemKind ParseKind(string? kind) =>
        Enum.TryParse<PlanningItemKind>(kind, ignoreCase: true, out var parsed) ? parsed : PlanningItemKind.Framing;

    private static Envelope? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<Envelope>(StripFence(text), EnvelopeJson);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string StripFence(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            var first = trimmed.IndexOf('\n', StringComparison.Ordinal);
            var last = trimmed.LastIndexOf("```", StringComparison.Ordinal);
            if (first >= 0 && last > first)
            {
                trimmed = trimmed[(first + 1)..last];
            }
        }

        return trimmed;
    }

    private sealed record Envelope(string? Narration, List<ItemDto>? Items, List<string>? Questions, bool RecommendAdvance);

    private sealed record ItemDto(string? Kind, string? Title, string? Body);
}
