using System.Globalization;
using Microsoft.Extensions.Logging;

namespace CodingAgent.Infrastructure.Agents;

/// <summary>
/// 为 OpenAI 兼容网关提供最小化、安全且非干扰的诊断信息。
/// 仅记录请求方法、脱敏后的地址和失败状态码，不读取或记录 header value、请求正文或响应正文。
/// </summary>
internal sealed class OpenAICompatibilityHandler(
    HttpMessageHandler innerHandler,
    ILogger<OpenAICompatibilityHandler> logger) : DelegatingHandler(innerHandler)
{
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        // 某些兼容网关的 WAF 会拦截 Semantic Kernel/OpenAI SDK 的默认 User-Agent。
        // 使用稳定、中性的产品标识，不影响 OpenAI 协议和认证。
        request.Headers.UserAgent.Clear();
        request.Headers.UserAgent.ParseAdd("CodingAgent/1.0");

        TryLogRequest(request);

        var response = await base.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            TryLogFailure(response);

        return response;
    }

    private void TryLogRequest(HttpRequestMessage request)
    {
        try
        {
            logger.LogDebug(
                "OpenAI compatible request: {Method} {Uri}",
                request.Method.Method,
                GetSafeUri(request.RequestUri));
        }
        catch (Exception)
        {
            // Diagnostics must never affect the provider request.
        }
    }

    private void TryLogFailure(HttpResponseMessage response)
    {
        try
        {
            logger.LogWarning(
                "OpenAI compatible response failed: HTTP {StatusCode}",
                (int)response.StatusCode);
        }
        catch (Exception)
        {
            // Diagnostics must never affect the provider response.
        }
    }

    private static string GetSafeUri(Uri? uri)
    {
        try
        {
            if (uri is null)
                return "<none>";

            if (!uri.IsAbsoluteUri)
                return "<relative>";

            var host = uri.HostNameType == UriHostNameType.IPv6
                ? $"[{uri.IdnHost}]"
                : uri.IdnHost;
            var port = uri.IsDefaultPort
                ? string.Empty
                : $":{uri.Port.ToString(CultureInfo.InvariantCulture)}";
            var path = uri.GetComponents(UriComponents.Path, UriFormat.UriEscaped);
            if (path.Length == 0)
                path = "/";
            else if (path[0] != '/')
                path = $"/{path}";

            return $"{uri.Scheme}://{host}{port}{path}";
        }
        catch (Exception)
        {
            return "<unavailable>";
        }
    }
}
