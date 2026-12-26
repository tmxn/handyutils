using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace TitleProxy;

public sealed record UpstreamResult(int StatusCode, string? ContentType, byte[] Body)
{
    public string Backend { get; init; } = string.Empty;
}

/// <summary>Tries each configured remote in order, then the owned local CPU server.</summary>
public sealed class TitleRouter : IDisposable
{
    private readonly TitleProxyConfig _config;
    private readonly AppLog _log;
    private readonly LocalServerManager _local;
    private readonly HttpClient _http;

    public TitleRouter(TitleProxyConfig config, AppLog log, LocalServerManager local)
    {
        _config = config;
        _log = log;
        _local = local;
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(config.RequestTimeoutSeconds) };
    }

    public async Task<UpstreamResult> SendChatAsync(JsonObject input, CancellationToken cancellationToken)
    {
        var remotePayload = TitleRequest.ForRemoteChat(input, _config.RemoteSystemPrompt);
        foreach (var remoteUrl in _config.RemoteUrls)
        {
            if (!await IsHealthyAsync(remoteUrl, cancellationToken))
            {
                _log.Info($"Remote title server unavailable: {remoteUrl}");
                continue;
            }

            try
            {
                var result = await SendAsync(remoteUrl, "/v1/chat/completions", remotePayload, cancellationToken);
                if ((result.StatusCode >= 200 && result.StatusCode < 300) || !IsRetryable(result.StatusCode))
                    return result with { Backend = remoteUrl };
                _log.Info($"Remote title server {remoteUrl} returned HTTP {result.StatusCode}; trying the next backend.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                _log.Info($"Remote title server {remoteUrl} request failed: {ex.Message}; trying the next backend.");
            }
        }

        var localPayload = TitleRequest.ForLocalChat(input);
        await _local.BeginRequestAsync(cancellationToken);
        try
        {
            var result = await SendAsync(_config.LocalBaseUrl, "/v1/chat/completions", localPayload, cancellationToken);
            return result with { Backend = "local" };
        }
        finally
        {
            await _local.EndRequestAsync();
        }
    }

    private async Task<bool> IsHealthyAsync(string baseUrl, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(_config.HealthTimeoutMilliseconds));
        try
        {
            using var response = await _http.GetAsync(baseUrl + "/health", timeout.Token);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return false; }
        catch (HttpRequestException) { return false; }
    }

    private async Task<UpstreamResult> SendAsync(
        string baseUrl, string path, JsonObject payload, CancellationToken cancellationToken)
    {
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(payload.ToJsonString()));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl + path)
        {
            Content = content,
        };
        using var response = await _http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        return new UpstreamResult(
            (int)response.StatusCode,
            response.Content.Headers.ContentType?.ToString(),
            body);
    }

    private static bool IsRetryable(int statusCode) =>
        statusCode is 404 or 500 or 502 or 503 or 504;

    public void Dispose() => _http.Dispose();
}
