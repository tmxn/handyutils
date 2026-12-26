using System.Text.Json;
using System.Text.Json.Nodes;

namespace TitleProxy;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Contains("--version"))
        {
            Console.WriteLine("title-proxy 1.0.0");
            return 0;
        }
        if (args.Contains("--selftest")) return SelfTest();

        var baseDir = FindBaseDir();
        var config = TitleProxyConfig.Load(baseDir);
        var log = new AppLog(config.LogFile);
        var builder = WebApplication.CreateBuilder(Array.Empty<string>());
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls(config.ListenUrl);
        builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = config.MaxRequestBytes);

        await using var local = new LocalServerManager(config, log);
        using var router = new TitleRouter(config, log, local);
        local.Start();
        var app = builder.Build();

        app.MapGet("/health", () => Results.Json(new
        {
            status = "ok",
            remote_urls = config.RemoteUrls,
            local_url = config.LocalBaseUrl,
            listen = config.ListenUrl,
        }));
        app.MapPost("/v1/chat/completions", async (HttpRequest request, HttpResponse response, CancellationToken cancellationToken) =>
            await HandleChatAsync(request, response, router, log, cancellationToken));

        log.Info($"title-proxy listening on {config.ListenUrl}; remote order: {string.Join(", ", config.RemoteUrls)}; local: {config.LocalBaseUrl}");
        await app.RunAsync();
        return 0;
    }

    private static string FindBaseDir()
    {
        var current = Directory.GetCurrentDirectory();
        if (File.Exists(Path.Combine(current, "title-proxy.txt"))) return current;
        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(processPath))
        {
            var executableDirectory = Path.GetDirectoryName(processPath);
            if (!string.IsNullOrEmpty(executableDirectory) &&
                File.Exists(Path.Combine(executableDirectory, "title-proxy.txt")))
                return executableDirectory;
        }
        var output = AppContext.BaseDirectory;
        if (File.Exists(Path.Combine(output, "title-proxy.txt"))) return output;
        return current;
    }

    private static async Task<IResult> HandleChatAsync(
        HttpRequest request, HttpResponse response, TitleRouter router, AppLog log, CancellationToken cancellationToken)
    {
        try
        {
            using var document = await JsonDocument.ParseAsync(request.Body, cancellationToken: cancellationToken);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return Results.Json(new { error = "Request body must be a JSON object." }, statusCode: 400);
            var payload = JsonNode.Parse(document.RootElement.GetRawText())!.AsObject();
            var result = await router.SendChatAsync(payload, cancellationToken);
            response.Headers["X-Title-Backend"] = result.Backend;
            response.StatusCode = result.StatusCode;
            return Results.Bytes(result.Body, result.ContentType);
        }
        catch (TitleRequestException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: 400);
        }
        catch (JsonException ex)
        {
            return Results.Json(new { error = $"Invalid JSON: {ex.Message}" }, statusCode: 400);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Results.StatusCode(499);
        }
        catch (Exception ex)
        {
            log.Error($"Title request failed: {ex}");
            var statusCode = ex is OperationCanceledException or TimeoutException ? 504 :
                ex is InvalidOperationException ? 503 : 502;
            return Results.Json(new { error = "Title backend unavailable", detail = ex.Message }, statusCode: statusCode);
        }
    }

    private static int SelfTest()
    {
        var failures = 0;
        void Check(bool condition, string name)
        {
            Console.WriteLine($"{(condition ? "PASS" : "FAIL")}: {name}");
            if (!condition) failures++;
        }

        var input = JsonNode.Parse(
            "{\"messages\":[{\"role\":\"system\",\"content\":\"old\"},{\"role\":\"user\",\"content\":\"write a C# method\"}],\"stream\":true}")!.AsObject();
        var remote = TitleRequest.ForRemoteChat(input, "TEST SYSTEM PROMPT");
        Check(remote["messages"] is JsonArray remoteMessages && remoteMessages.Count == 2,
            "remote request replaces messages with system + first user");
        Check(Role(remote["messages"]![0]) == "system" && Text(remote["messages"]![0]!["content"]) == "TEST SYSTEM PROMPT",
            "remote request uses configured system prompt");
        Check(Text(remote["messages"]![1]!["content"]) == "write a C# method",
            "remote request preserves first user text");
        Check(remote["stream"]?.GetValue<bool>() == false && remote["reasoning_budget"]?.GetValue<int>() == 0,
            "remote request is buffered and no-thinking");

        var local = TitleRequest.ForLocalChat(input);
        Check(local["messages"] is JsonArray localMessages && localMessages.Count == 1 && Role(localMessages[0]) == "user",
            "local request has one user message and no system message");
        Check(Text(local["messages"]![0]!["content"]) ==
              "Generate a short chat title.\nMessage: write a C# method\nTitle:",
            "local request uses BananaMind raw prompt format");
        Check(local["chat_template_kwargs"] is null && local["reasoning_budget"] is null,
            "local request removes remote thinking fields");

        var config = new TitleProxyConfig(Directory.GetCurrentDirectory());
        Check(config.RemoteUrls.Count == 2 && config.RemoteUrls[0].Contains("192.168.18.128") &&
              config.RemoteUrls[1].Contains("192.168.18.125"), "remote fallback order is configurable and defaults correctly");
        var cpuArgs = config.CpuArguments();
        Check(cpuArgs.Contains("-ngl") && cpuArgs[cpuArgs.IndexOf("-ngl") + 1] == "0" &&
              cpuArgs.Contains("-dev") && cpuArgs[cpuArgs.IndexOf("-dev") + 1] == "none",
            "local launch is CPU-only");

        Console.WriteLine(failures == 0 ? "SELFTEST OK" : $"SELFTEST FAILED ({failures})");
        return failures == 0 ? 0 : 1;
    }

    private static string? Role(JsonNode? node) =>
        node is JsonObject message && message["role"] is JsonValue value && value.TryGetValue<string>(out var role)
            ? role : null;

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
