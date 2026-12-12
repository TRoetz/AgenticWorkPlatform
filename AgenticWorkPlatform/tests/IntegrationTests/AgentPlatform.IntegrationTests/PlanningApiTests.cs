using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AgentPlatform.ControlPlane.Api.Planning;
using System.Text.Json;
using FluentAssertions;

namespace AgentPlatform.IntegrationTests;

/// <summary>
/// The planning discovery loop (PLANNING-CONTRACT.md §1-§6) driven through the REST API with the
/// scripted runtime: session lifecycle, stage gate, attachment validation, and finalize artifacts.
/// </summary>
public sealed class PlanningApiTests : IClassFixture<ApiFactory>
{
    private static readonly byte[] PngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private readonly ApiFactory _factory;

    public PlanningApiTests(ApiFactory factory) => _factory = factory;

    private HttpClient Client(string actor = "planner", string tenant = "t-planning")
    {
        var c = _factory.CreateClient();
        c.DefaultRequestHeaders.Add("X-Actor-Id", actor);
        c.DefaultRequestHeaders.Add("X-Tenant-Id", tenant);
        return c;
    }

    private static async Task<JsonElement> CreateSessionAsync(HttpClient c, string title, string detail = "standard", string? problem = null)
    {
        var response = await c.PostAsJsonAsync("/api/v1/planning/sessions", new { title, detail, problemStatement = problem });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<JsonElement> GetSessionAsync(HttpClient c, string id)
    {
        var response = await c.GetAsync($"/api/v1/planning/sessions/{id}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static Task<HttpResponseMessage> TurnAsync(HttpClient c, string id, object body) =>
        c.PostAsJsonAsync($"/api/v1/planning/sessions/{id}/turn", body);

    private static async Task<JsonElement> TurnOkAsync(HttpClient c, string id, object body)
    {
        var response = await TurnAsync(c, id, body);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<string> DownloadAsync(HttpClient c, string path)
    {
        var response = await c.GetAsync($"/api/v1/{path}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadAsStringAsync();
    }

    /// <summary>
    /// Accepts pending proposals until none remain — the scripted runtime stops proposing once a
    /// stage's templates are exhausted, so this drains every stage deterministically.
    /// </summary>
    private static async Task ResolveStageAsync(HttpClient c, string id)
    {
        for (var guard = 0; guard < 30; guard++)
        {
            var session = await GetSessionAsync(c, id);
            var pending = FindPendingProposalId(session);
            if (pending is null)
            {
                return;
            }

            await TurnOkAsync(c, id, new { op = "accept", proposalId = pending });
        }

        throw new InvalidOperationException("The planning session never stopped proposing items.");
    }

    private static string? FindPendingProposalId(JsonElement session)
    {
        var proposals = session.GetProperty("proposals").EnumerateArray().ToList();
        for (var i = proposals.Count - 1; i >= 0; i--)
        {
            if (proposals[i].GetProperty("items").EnumerateArray()
                    .Any(item => item.GetProperty("status").GetString() == "proposed"))
            {
                return proposals[i].GetProperty("id").GetString();
            }
        }

        return null;
    }

    private static async Task<HttpResponseMessage> UploadAsync(HttpClient c, string sessionId, string fileName, string contentType, byte[] content, string? caption = null)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        form.Add(file, "file", fileName);
        if (caption is not null)
        {
            form.Add(new StringContent(caption), "caption");
        }

        return await c.PostAsync($"/api/v1/planning/sessions/{sessionId}/attachments", form);
    }

    [Fact]
    public async Task Create_session_starts_stage_one_with_first_proposal()
    {
        var c = Client();
        var session = await CreateSessionAsync(c, "Quarterly reporting hub", "standard", "Reporting takes days.");
        var id = session.GetProperty("id").GetString()!;

        session.GetProperty("title").GetString().Should().Be("Quarterly reporting hub");
        session.GetProperty("detail").GetString().Should().Be("standard");
        session.GetProperty("problemStatement").GetString().Should().Be("Reporting takes days.");
        session.GetProperty("stage").GetInt32().Should().Be(1);
        session.GetProperty("stageName").GetString().Should().Be("Problem & success criteria");
        session.GetProperty("status").GetString().Should().Be("awaitingUser");

        var items = session.GetProperty("items").EnumerateArray().ToList();
        items.Should().HaveCount(2);
        items.Should().OnlyContain(i => i.GetProperty("status").GetString() == "proposed");

        var proposals = session.GetProperty("proposals").EnumerateArray().ToList();
        proposals.Should().HaveCount(1);
        proposals[0].GetProperty("recommendAdvance").GetBoolean().Should().BeFalse();
        proposals[0].GetProperty("questions").EnumerateArray().Should().HaveCount(3);

        var turns = session.GetProperty("turns").EnumerateArray().ToList();
        turns.Should().HaveCount(2);
        turns[0].GetProperty("actor").GetString().Should().Be("user");
        turns[0].GetProperty("op").GetString().Should().Be("start");
        turns[1].GetProperty("actor").GetString().Should().Be("ai");
        turns[1].GetProperty("op").GetString().Should().Be("propose");
        turns[1].GetProperty("proposalId").GetString().Should().Be(proposals[0].GetProperty("id").GetString());
        turns[1].GetProperty("text").GetString().Should().NotBeNullOrEmpty();

        var list = await c.GetFromJsonAsync<JsonElement[]>("/api/v1/planning/sessions");
        list.Should().Contain(s => s.GetProperty("id").GetString() == id);

        var fetched = await GetSessionAsync(c, id);
        fetched.GetProperty("title").GetString().Should().Be("Quarterly reporting hub");
    }

    [Theory]
    [InlineData("sketch", 1, 2)]
    [InlineData("standard", 2, 3)]
    [InlineData("deep", 3, 5)]
    public async Task Detail_clamp_limits_proposal_size(string detail, int expectedItems, int expectedQuestions)
    {
        var c = Client();
        var session = await CreateSessionAsync(c, $"Clamp {detail}", detail);

        session.GetProperty("items").EnumerateArray().Should().HaveCount(expectedItems);
        session.GetProperty("proposals")[0].GetProperty("questions").EnumerateArray().Should().HaveCount(expectedQuestions);
    }

    [Fact]
    public async Task Lifecycle_loops_all_stages_and_finalizes()
    {
        var c = Client();
        var session = await CreateSessionAsync(c, "Quarterly reporting hub", "standard", "Reporting takes days.");
        var id = session.GetProperty("id").GetString()!;
        var firstItemId = session.GetProperty("items")[0].GetProperty("id").GetString()!;

        // revise replaces the body of a proposed item.
        var revised = await TurnOkAsync(c, id, new { op = "revise", itemId = firstItemId, text = "Reporting takes days for the finance team." });
        revised.GetProperty("items").EnumerateArray()
            .First(i => i.GetProperty("id").GetString() == firstItemId)
            .GetProperty("status").GetString().Should().Be("revised");
        revised.GetProperty("items").EnumerateArray()
            .First(i => i.GetProperty("id").GetString() == firstItemId)
            .GetProperty("body").GetString().Should().Be("Reporting takes days for the finance team.");

        // explain re-proposes: the still-proposed items are superseded by a new proposal.
        var explained = await TurnOkAsync(c, id, new { op = "explain", text = "Focus on the reporting queue." });
        explained.GetProperty("proposals").EnumerateArray().Should().HaveCount(2);
        explained.GetProperty("status").GetString().Should().Be("awaitingUser");

        // back reopens the revised item and closes the stage gate again.
        var back = await TurnOkAsync(c, id, new { op = "back", itemId = firstItemId });
        back.GetProperty("items").EnumerateArray()
            .First(i => i.GetProperty("id").GetString() == firstItemId)
            .GetProperty("status").GetString().Should().Be("proposed");

        // advance is gated while the stage still has proposed items.
        var blocked = await TurnAsync(c, id, new { op = "advance" });
        blocked.StatusCode.Should().Be(HttpStatusCode.Conflict);

        await ResolveStageAsync(c, id);
        var advanced = await TurnOkAsync(c, id, new { op = "advance" });
        advanced.GetProperty("stage").GetInt32().Should().Be(2);
        advanced.GetProperty("status").GetString().Should().Be("awaitingUser");

        // Drain and advance through the remaining stages; advancing past stage 5 completes the session.
        for (var stage = 2; stage <= 5; stage++)
        {
            await ResolveStageAsync(c, id);
            var moved = await TurnOkAsync(c, id, new { op = "advance" });
            if (stage < 5)
            {
                moved.GetProperty("stage").GetInt32().Should().Be(stage + 1);
                moved.GetProperty("status").GetString().Should().Be("awaitingUser");
            }
            else
            {
                moved.GetProperty("status").GetString().Should().Be("complete");
            }
        }

        // finalize renders the artifacts from the accepted items.
        var finalizedResponse = await c.PostAsync($"/api/v1/planning/sessions/{id}/finalize", null);
        finalizedResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var finalSession = await finalizedResponse.Content.ReadFromJsonAsync<JsonElement>();
        finalSession.GetProperty("status").GetString().Should().Be("finalized");

        var artifacts = finalSession.GetProperty("artifacts").EnumerateArray().ToList();
        artifacts.Should().HaveCount(2);
        var feature = artifacts.Single(a => a.GetProperty("name").GetString()!.EndsWith(".feature", StringComparison.Ordinal));
        feature.GetProperty("mediaType").GetString().Should().Be("text/plain");
        artifacts.Single(a => a.GetProperty("name").GetString() == "architecture-and-build-plan.md")
            .GetProperty("mediaType").GetString().Should().Be("text/markdown");
        feature.GetProperty("name").GetString().Should().Be("feature-quarterly-reporting-hub.feature");

        var listed = await c.GetFromJsonAsync<JsonElement[]>($"/api/v1/planning/sessions/{id}/artifacts");
        listed.Should().HaveCount(2);

        var featureText = await DownloadAsync(c, $"planning/sessions/{id}/artifacts/{feature.GetProperty("name").GetString()}");
        featureText.Should().Contain("Feature: Quarterly reporting hub");
        featureText.Should().Contain("Background:");
        featureText.Should().Contain("Given the solution runs on [target platforms]");
        featureText.Should().Contain("Scenario:");
        featureText.Should().Contain("Scenario Outline:");
        featureText.Should().Contain("Examples:");
        featureText.Should().Contain("| field | value | saved |");

        var planText = await DownloadAsync(c, $"planning/sessions/{id}/artifacts/architecture-and-build-plan.md");
        planText.Should().Contain("# Architecture & Build Plan");
        planText.Should().Contain("## 1. Problem & success criteria");
        planText.Should().Contain("### Component boundaries");
        planText.Should().Contain("### Phased build plan");
        planText.Should().Contain("## 5. Gherkin synthesis");

        var ops = finalSession.GetProperty("turns").EnumerateArray().Select(t => t.GetProperty("op").GetString()).ToList();
        ops.Should().Contain("start", "propose", "revise", "explain", "back", "advance", "accept", "finalize");

        // A finalized session rejects further changes.
        var postFinalizeTurn = await TurnAsync(c, id, new { op = "advance" });
        postFinalizeTurn.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var postFinalizeUpload = await UploadAsync(c, id, "late.png", "image/png", PngMagic);
        postFinalizeUpload.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var refinalize = await c.PostAsync($"/api/v1/planning/sessions/{id}/finalize", null);
        refinalize.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Advance_gate_blocks_until_items_accepted()
    {
        var c = Client();
        var id = (await CreateSessionAsync(c, "Gate check")).GetProperty("id").GetString()!;

        var blocked = await TurnAsync(c, id, new { op = "advance" });
        blocked.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var problem = await blocked.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("title").GetString().Should().Be("InvalidTransition");
        problem.GetProperty("detail").GetString().Should().Contain("cannot advance");

        await ResolveStageAsync(c, id);
        var allowed = await TurnOkAsync(c, id, new { op = "advance" });
        allowed.GetProperty("stage").GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task Back_without_item_steps_the_stage_back()
    {
        var c = Client();
        var id = (await CreateSessionAsync(c, "Back test")).GetProperty("id").GetString()!;

        var early = await TurnAsync(c, id, new { op = "back" });
        early.StatusCode.Should().Be(HttpStatusCode.Conflict);

        await ResolveStageAsync(c, id);
        await TurnOkAsync(c, id, new { op = "advance" });

        var back = await TurnOkAsync(c, id, new { op = "back" });
        back.GetProperty("stage").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task Attachments_reject_bad_type_and_size()
    {
        var c = Client();
        var id = (await CreateSessionAsync(c, "Attachment validation")).GetProperty("id").GetString()!;

        var wrongType = await UploadAsync(c, id, "notes.txt", "text/plain", "hello"u8.ToArray());
        wrongType.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var fakeImage = await UploadAsync(c, id, "sketch.png", "image/png", [1, 2, 3, 4]);
        fakeImage.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var mismatch = await UploadAsync(c, id, "sketch.png", "text/plain", PngMagic);
        mismatch.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var oversize = await UploadAsync(c, id, "sketch.png", "image/png", PngMagic.Concat(new byte[PlanningSessionService.MaxAttachmentBytes]).ToArray());
        oversize.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var empty = await UploadAsync(c, id, "sketch.png", "image/png", []);
        empty.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Attachments_enforce_the_per_session_limit_and_roundtrip()
    {
        var c = Client();
        var id = (await CreateSessionAsync(c, "Attachment limit")).GetProperty("id").GetString()!;

        var first = await UploadAsync(c, id, "whiteboard.png", "image/png", PngMagic.Concat(new byte[] { 1, 2, 3 }).ToArray(), "whiteboard photo");
        first.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await first.Content.ReadFromJsonAsync<JsonElement>();
        created.GetProperty("name").GetString().Should().Be("whiteboard.png");
        created.GetProperty("caption").GetString().Should().Be("whiteboard photo");
        created.GetProperty("mediaType").GetString().Should().Be("image/png");
        created.GetProperty("size").GetInt64().Should().Be(PngMagic.Length + 3);

        // The same name again becomes a unique name.
        var second = await UploadAsync(c, id, "whiteboard.png", "image/png", PngMagic.Concat(new byte[] { 4, 5, 6 }).ToArray());
        second.StatusCode.Should().Be(HttpStatusCode.Created);
        (await second.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("name").GetString().Should().Be("whiteboard-2.png");

        var download = await c.GetAsync($"/api/v1/planning/sessions/{id}/attachments/whiteboard.png");
        download.StatusCode.Should().Be(HttpStatusCode.OK);
        var bytes = await download.Content.ReadAsByteArrayAsync();
        bytes.Should().Equal(PngMagic.Concat(new byte[] { 1, 2, 3 }).ToArray());

        // Fill the session up to the limit; the next upload is rejected.
        var payload = PngMagic.Concat(new byte[] { 9 }).ToArray();
        for (var i = 3; i <= PlanningSessionService.MaxAttachmentsPerSession; i++)
        {
            var upload = await UploadAsync(c, id, $"shot-{i}.png", "image/png", payload);
            upload.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        var overflow = await UploadAsync(c, id, "overflow.png", "image/png", payload);
        overflow.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var missing = await c.GetAsync($"/api/v1/planning/sessions/{id}/attachments/nope.png");
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Planning_sessions_require_an_actor_and_are_tenant_scoped()
    {
        var anonymous = _factory.CreateClient();
        var unauthorized = await anonymous.PostAsJsonAsync("/api/v1/planning/sessions", new { title = "Nope" });
        unauthorized.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var creator = Client(actor: "creator", tenant: "t-alpha");
        var id = (await CreateSessionAsync(creator, "Alpha session")).GetProperty("id").GetString()!;

        var other = Client(actor: "other", tenant: "t-beta");
        var hidden = await other.GetAsync($"/api/v1/planning/sessions/{id}");
        hidden.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var list = await other.GetFromJsonAsync<JsonElement[]>("/api/v1/planning/sessions");
        list.Should().BeEmpty();
    }

    [Fact]
    public async Task Turn_operations_validate_their_inputs()
    {
        var c = Client();
        var id = (await CreateSessionAsync(c, "Validation")).GetProperty("id").GetString()!;

        var noItem = await TurnAsync(c, id, new { op = "revise", text = "x" });
        noItem.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var noText = await TurnAsync(c, id, new { op = "explain" });
        noText.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var unknownOp = await TurnAsync(c, id, new { op = "dance" });
        unknownOp.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var engineOp = await TurnAsync(c, id, new { op = "start" });
        engineOp.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var wrongProposal = await TurnAsync(c, id, new { op = "accept", proposalId = "bogus" });
        wrongProposal.StatusCode.Should().Be(HttpStatusCode.Conflict);

        var missing = await c.GetAsync("/api/v1/planning/sessions/01ARZ3NDEKTSV4RRFFQ69G5FAV");
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Finalize_requires_a_complete_session()
    {
        var c = Client();
        var id = (await CreateSessionAsync(c, "Early finalize")).GetProperty("id").GetString()!;

        var response = await c.PostAsync($"/api/v1/planning/sessions/{id}/finalize", null);
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }
}
