using System.Net;
using GptPlusManager.Core.Codex;

namespace GptPlusManager.Core.Tests;

public sealed class ProviderHealthProbeTests
{
    private sealed class Handler(Func<CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://example.test/v1/models", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer fixture-token", request.Headers.Authorization?.ToString());
            Assert.Null(request.Content);
            return respond(ct);
        }
    }

    [Theory]
    [InlineData(200, """{"data":[{"id":"one"},{"id":"one"},{"id":"two"}]}""", true, "2 个模型")]
    [InlineData(200, "<html>Sign in</html>", null, "未识别")]
    [InlineData(401, "bad fixture-token", false, "密钥被拒绝")]
    [InlineData(403, "", false, "访问受限")]
    [InlineData(404, "", null, "未提供")]
    [InlineData(429, "", false, "请求受限")]
    [InlineData(503, "", false, "503")]
    public async Task ReportsModelEndpointStateWithoutExposingResponse(int status, string body, bool? healthy, string expected)
    {
        var handler = new Handler(_ => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent(body)
        }));
        using var http = new HttpClient(handler);
        var result = await new ProviderHealthProbe(http).CheckAsync("https://example.test/v1/", "Bearer fixture-token");
        Assert.Equal(healthy, result.Healthy);
        Assert.Contains(expected, result.Status);
        Assert.DoesNotContain("fixture-token", result.Status);
        Assert.True(result.Milliseconds >= 0);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("https://example.test", "")]
    [InlineData("https://example.test/?token=abc", "fixture-token")]
    [InlineData("http://example.test", "fixture-token")]
    [InlineData("not a url", "fixture-token")]
    public async Task InvalidOrUnprotectedSettings_DoNotSendSecrets(string url, string key)
    {
        var handler = new Handler(_ => throw new Exception("unexpected network call"));
        using var http = new HttpClient(handler);
        Assert.NotEqual(true, (await new ProviderHealthProbe(http).CheckAsync(url, key)).Healthy);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task CancellationAndTimeout_AreDistinct()
    {
        var handler = new Handler(_ => throw new TaskCanceledException());
        using var http = new HttpClient(handler);
        var probe = new ProviderHealthProbe(http);
        var result = await probe.CheckAsync("https://example.test/v1", "fixture-token");
        Assert.Contains("超时", result.Status);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            probe.CheckAsync("https://example.test/v1", "fixture-token", new CancellationToken(true)));
        Assert.Equal(1, handler.Calls);
    }
}
