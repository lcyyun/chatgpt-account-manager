using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;

namespace GptPlusManager.Core.Codex;

public sealed record ProviderHealth(bool? Healthy, string Status, long? Milliseconds = null);

/// <summary>只读模型列表，不发送对话，不跟随重定向，不向界面传递响应原文。</summary>
public sealed class ProviderHealthProbe(HttpClient? client = null)
{
    private static readonly HttpClient Shared = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    }) { MaxResponseContentBufferSize = 2 * 1024 * 1024 };

    public async Task<ProviderHealth> CheckAsync(string baseUrl, string? apiKey, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!Uri.TryCreate(baseUrl.Trim().TrimEnd('/'), UriKind.Absolute, out var url)
            || url.Scheme is not ("https" or "http") || url.UserInfo.Length > 0 || url.Query.Length > 0 || url.Fragment.Length > 0)
            return new(false, "地址格式错误");
        if (url.Scheme == "http" && !url.IsLoopback)
            return new(null, "请改用 HTTPS 再检测");
        if (string.IsNullOrWhiteSpace(apiKey)) return new(null, "未设置可用密钥");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var timer = Stopwatch.StartNew();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url.AbsoluteUri.TrimEnd('/') + "/models");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ProviderApiKey.Normalize(apiKey));
            using var response = await (client ?? Shared).SendAsync(request, timeout.Token).ConfigureAwait(false);
            var ms = timer.ElapsedMilliseconds;
            if (!response.IsSuccessStatusCode)
            {
                return response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => new(false, "密钥被拒绝 (401)", ms),
                    HttpStatusCode.Forbidden => new(false, "访问受限 (403)", ms),
                    HttpStatusCode.TooManyRequests => new(false, "请求受限 (429)", ms),
                    HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed => new(null, "可达，未提供 /models", ms),
                    _ => new(false, $"HTTP {(int)response.StatusCode}", ms)
                };
            }
            var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            var count = ProviderModelProbe.ParseModelIds(body).Count;
            return count > 0 ? new(true, $"在线 · {count} 个模型", ms) : new(null, "可达，未识别到模型", ms);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new(false, "请求超时"); }
        catch (HttpRequestException) { return new(false, "网络或 TLS 连接失败"); }
        catch (FormatException) { return new(false, "密钥格式错误"); }
        catch (InvalidOperationException) { return new(false, "响应格式异常"); }
    }
}
