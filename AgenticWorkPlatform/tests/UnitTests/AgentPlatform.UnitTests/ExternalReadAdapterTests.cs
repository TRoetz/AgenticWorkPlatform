using System.Net;
using System.Text;
using AgentPlatform.Integrations.ExternalRead;
using FluentAssertions;

namespace AgentPlatform.UnitTests;

public sealed class ExternalReadAdapterTests
{
    [Fact]
    public async Task GitHub_adapter_uses_bearer_auth_and_fixed_api_path()
    {
        using var handler = new RecordingHandler();
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://api.github.test/") };
        var adapter = new GitHubReadAdapter(client, new StaticExternalAccessTokenProvider("test-token"));

        using var result = await adapter.GetRepositoryAsync("contoso", "work-platform", CancellationToken.None);

        handler.Method.Should().Be(HttpMethod.Get);
        handler.Path.Should().Be("/repos/contoso/work-platform");
        handler.Authorization.Should().Be("Bearer test-token");
        result.RootElement.GetProperty("full_name").GetString().Should().Be("contoso/work-platform");
    }

    [Fact]
    public async Task GitHub_adapter_rejects_path_injection_before_sending_request()
    {
        using var handler = new RecordingHandler();
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://api.github.test/") };
        var adapter = new GitHubReadAdapter(client, new StaticExternalAccessTokenProvider("test-token"));

        var action = () => adapter.GetRepositoryAsync("contoso/other", "repo", CancellationToken.None);

        await action.Should().ThrowAsync<ArgumentException>();
        handler.Method.Should().BeNull();
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public HttpMethod? Method { get; private set; }

        public string? Path { get; private set; }

        public string? Authorization { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Method = request.Method;
            Path = request.RequestUri!.PathAndQuery;
            Authorization = request.Headers.Authorization?.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"full_name\":\"contoso/work-platform\"}", Encoding.UTF8, "application/json"),
            });
        }
    }
}
