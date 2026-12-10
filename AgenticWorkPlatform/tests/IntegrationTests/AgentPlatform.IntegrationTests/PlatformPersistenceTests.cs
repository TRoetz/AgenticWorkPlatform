using System.Net;
using System.Net.Http.Json;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace AgentPlatform.IntegrationTests;

public sealed class PlatformPersistenceTests
{

    private static readonly string[] EligibleApprovers = ["bob"];

    [Fact]
    public async Task ApprovalsAndEvidenceSurviveRestart()
    {
        var dir = Path.Combine(Path.GetTempPath(), "awp-persist-" + Guid.NewGuid().ToString("N"));
        try
        {
            string approvalId;
            string evidenceId;
            var content = Encoding.UTF8.GetBytes("evidence payload for restart test");

            using (var first = new PersistenceFactory(dir))
            {
                var client = first.CreateClient();
                client.DefaultRequestHeaders.Add("X-Tenant-Id", "default");
                client.DefaultRequestHeaders.Add("X-Actor-Id", "alice");

                using var approvalRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/approvals")
                {
                    Content = JsonContent.Create(new
                    {
                        type = "Plan",
                        actionType = "plan.accept",
                        targetResource = "work-item:restart",
                        normalizedArguments = (string?)null,
                        eligibleApprovers = EligibleApprovers,
                        expiresAt = DateTimeOffset.UtcNow.AddDays(7),
                        policyReason = "restart persistence test",
                    }),
                };
                var approvalResponse = await client.SendAsync(approvalRequest);
                approvalResponse.StatusCode.Should().Be(HttpStatusCode.Created);
                approvalId = (await approvalResponse.Content.ReadFromJsonAsync<ApprovalBody>())!.Id;

                using var evidenceRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/evidence")
                {
                    Content = JsonContent.Create(new
                    {
                        name = "note.txt",
                        mediaType = "text/plain",
                        sourceRef = "restart-test",
                        locator = (string?)null,
                        base64Content = Convert.ToBase64String(content),
                    }),
                };
                var evidenceResponse = await client.SendAsync(evidenceRequest);
                evidenceResponse.StatusCode.Should().Be(HttpStatusCode.Created);
                evidenceId = (await evidenceResponse.Content.ReadFromJsonAsync<EvidenceBody>())!.Id;
            }

            using var second = new PersistenceFactory(dir);
            var readClient = second.CreateClient();
            readClient.DefaultRequestHeaders.Add("X-Tenant-Id", "default");
            readClient.DefaultRequestHeaders.Add("X-Actor-Id", "bob");

            var approvals = await readClient.GetFromJsonAsync<List<ApprovalBody>>("/api/v1/approvals");
            approvals!.Should().ContainSingle(x => x.Id == approvalId && x.Status == "Pending");
            var evidence = await readClient.GetFromJsonAsync<List<EvidenceBody>>("/api/v1/evidence");
            evidence!.Should().ContainSingle(x => x.Id == evidenceId && x.SourceRef == "restart-test");

            using var download = await readClient.GetAsync($"/api/v1/evidence/{evidenceId}/content");
            download.StatusCode.Should().Be(HttpStatusCode.OK);
            (await download.Content.ReadAsByteArrayAsync()).Should().BeEquivalentTo(content);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private sealed class PersistenceFactory : WebApplicationFactory<Program>
    {
        private readonly string _dataDirectory;

        public PersistenceFactory(string dataDirectory) => _dataDirectory = dataDirectory;

        protected override void ConfigureWebHost(IWebHostBuilder builder) =>
            builder.UseSetting("Auth:DevHeaders", "true")
                .UseSetting("Platform:DataDirectory", _dataDirectory);
    }

    private sealed record ApprovalBody(string Id, string Status);

    private sealed record EvidenceBody(string Id, string SourceRef);
}