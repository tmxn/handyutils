using System.Diagnostics;
using System.Text;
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
        var log = new AppLog(config.LogFile, args.Contains("--log"));
        var history = new RequestHistory();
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
            logging_enabled = log.Enabled,
            log_file = log.Enabled ? config.LogFile : null,
            recent_requests = history.Recent(),
        }));
        app.MapGet("/openapi.json", () => Results.Json(OpenApiDocument(config.ListenUrl)));
        app.MapGet("/v1/models", () => Results.Json(new
        {
            @object = "list",
            data = new[]
            {
                new { id = "title-fast-model", @object = "model", created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), owned_by = "title-proxy" },
                new { id = "any", @object = "model", created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), owned_by = "title-proxy" },
            },
        }));
        app.MapPost("/v1/chat/completions", async (HttpRequest request, HttpResponse response, CancellationToken cancellationToken) =>
            await HandleChatAsync(request, response, router, log, history, cancellationToken));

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
        HttpRequest request, HttpResponse response, TitleRouter router, AppLog log, RequestHistory history, CancellationToken cancellationToken)
    {
        var started = Stopwatch.StartNew();
        var model = "unknown";
        var stream = false;
        var messages = 0;
        try
        {
            using var document = await JsonDocument.ParseAsync(request.Body, cancellationToken: cancellationToken);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                history.Record(new RequestHistoryEntry(DateTimeOffset.UtcNow, model, stream, messages, "none", 400, 0, started.Elapsed.TotalMilliseconds, "Request body must be a JSON object."));
                return Results.Json(new { error = "Request body must be a JSON object." }, statusCode: 400);
            }
            var payload = JsonNode.Parse(document.RootElement.GetRawText())!.AsObject();
            model = RequestString(payload, "model") ?? "unknown";
            stream = RequestBool(payload, "stream");
            messages = MessageCount(payload);
            log.Info($"Chat request: model={model} stream={stream} messages={messages}");
            var result = await router.SendChatAsync(payload, cancellationToken);
            log.Info($"Chat response: backend={result.Backend} status={result.StatusCode} bytes={result.Body.Length}");
            history.Record(new RequestHistoryEntry(DateTimeOffset.UtcNow, model, stream, messages, result.Backend, result.StatusCode, result.Body.Length, started.Elapsed.TotalMilliseconds, null));
            response.Headers["X-Title-Backend"] = result.Backend;
            response.StatusCode = result.StatusCode;
            if (stream && ToSseBytes(result.Body) is { } sseBytes)
            {
                response.Headers.CacheControl = "no-cache";
                return Results.Bytes(sseBytes, "text/event-stream");
            }
            return Results.Bytes(result.Body, result.ContentType);
        }
        catch (TitleRequestException ex)
        {
            RecordError(history, started, model, stream, messages, 400, ex);
            return Results.Json(new { error = ex.Message }, statusCode: 400);
        }
        catch (JsonException ex)
        {
            RecordError(history, started, model, stream, messages, 400, ex);
            return Results.Json(new { error = $"Invalid JSON: {ex.Message}" }, statusCode: 400);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            history.Record(new RequestHistoryEntry(DateTimeOffset.UtcNow, model, stream, messages, "none", 499, 0, started.Elapsed.TotalMilliseconds, "Client canceled request."));
            return Results.StatusCode(499);
        }
        catch (Exception ex)
        {
            log.Error($"Title request failed: {ex}");
            var statusCode = ex is OperationCanceledException or TimeoutException ? 504 :
                ex is InvalidOperationException ? 503 : 502;
            RecordError(history, started, model, stream, messages, statusCode, ex);
            return Results.Json(new { error = "Title backend unavailable", detail = ex.Message }, statusCode: statusCode);
        }
    }

    private static void RecordError(RequestHistory history, Stopwatch started, string model, bool stream, int messages, int status, Exception ex) =>
        history.Record(new RequestHistoryEntry(
            DateTimeOffset.UtcNow, model, stream, messages, "none", status, 0, started.Elapsed.TotalMilliseconds,
            $"{ex.GetType().Name}: {ex.Message}"));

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
        var dshInput = JsonNode.Parse(
            "{\"messages\":[{\"role\":\"system\",\"content\":\"title instruction\"},{\"role\":\"user\",\"content\":[{\"type\":\"text\",\"text\":\"Write a haiku about a mountain\"}]}],\"stream\":true}")!.AsObject();
        var dshRemote = TitleRequest.ForRemoteChat(dshInput, "TEST SYSTEM PROMPT");
        Check(Text(dshRemote["messages"]![1]!["content"]) == "Write a haiku about a mountain",
            "DSH content-block user messages are extracted");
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

        var sse = ToSseBytes(Encoding.UTF8.GetBytes(
            "{\"id\":\"chatcmpl-test\",\"created\":123,\"model\":\"any\",\"choices\":[{\"finish_reason\":\"stop\",\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"Budget Title\"}}],\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":2,\"total_tokens\":3}}"));
        Check(sse is not null && Encoding.UTF8.GetString(sse).Contains("Budget Title") &&
              Encoding.UTF8.GetString(sse).Contains("data: [DONE]"),
            "streaming responses are synthesized as SSE");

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

    private static JsonObject OpenApiDocument(string serverUrl)
    {
        return new JsonObject
        {
            ["openapi"] = "3.1.0",
            ["info"] = new JsonObject
            {
                ["title"] = "title-proxy",
                ["version"] = "1.0.0",
                ["description"] = "Title-generation proxy with remote fallback and a local CPU-only fallback.",
            },
            ["servers"] = new JsonArray(new JsonObject { ["url"] = serverUrl }),
            ["paths"] = new JsonObject
            {
                ["/health"] = new JsonObject
                {
                    ["get"] = new JsonObject
                    {
                        ["summary"] = "Proxy health",
                        ["operationId"] = "getHealth",
                        ["responses"] = new JsonObject
                        {
                            ["200"] = JsonResponse("Proxy is listening.", HealthSchema()),
                        },
                    },
                },
                ["/v1/models"] = new JsonObject
                {
                    ["get"] = new JsonObject
                    {
                        ["summary"] = "List models",
                        ["operationId"] = "listModels",
                        ["responses"] = new JsonObject
                        {
                            ["200"] = JsonResponse("Available models.", ModelsSchema()),
                        },
                    },
                },
                ["/v1/chat/completions"] = new JsonObject
                {
                    ["post"] = new JsonObject
                    {
                        ["summary"] = "Generate a title",
                        ["operationId"] = "createChatCompletion",
                        ["requestBody"] = new JsonObject
                        {
                            ["required"] = true,
                            ["content"] = new JsonObject
                            {
                                ["application/json"] = new JsonObject { ["schema"] = ChatRequestSchema() },
                            },
                        },
                        ["responses"] = new JsonObject
                        {
                            ["200"] = JsonResponse("Upstream chat completion response.", new JsonObject { ["type"] = "object" }),
                            ["400"] = JsonResponse("Invalid request.", ErrorSchema()),
                        },
                    },
                },
                ["/openapi.json"] = new JsonObject
                {
                    ["get"] = new JsonObject
                    {
                        ["summary"] = "OpenAPI document",
                        ["operationId"] = "getOpenApiDocument",
                        ["responses"] = new JsonObject
                        {
                            ["200"] = JsonResponse("OpenAPI document.", new JsonObject { ["type"] = "object" }),
                        },
                    },
                },
            },
        };
    }

    private static JsonObject JsonResponse(string description, JsonObject schema) =>
        new()
        {
            ["description"] = description,
            ["content"] = new JsonObject
            {
                ["application/json"] = new JsonObject { ["schema"] = schema },
            },
        };

    private static JsonObject HealthSchema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["status"] = new JsonObject { ["type"] = "string" },
            ["remote_urls"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject { ["type"] = "string" },
            },
            ["local_url"] = new JsonObject { ["type"] = "string" },
            ["listen"] = new JsonObject { ["type"] = "string" },
            ["logging_enabled"] = new JsonObject { ["type"] = "boolean" },
            ["log_file"] = new JsonObject { ["type"] = new JsonArray { JsonValue.Create("string"), JsonValue.Create("null") } },
            ["recent_requests"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject { ["type"] = "object" },
            },
        },
    };

    private static JsonObject ModelsSchema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["object"] = new JsonObject { ["type"] = "string" },
            ["data"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject { ["type"] = "object" },
            },
        },
    };

    private static JsonObject ChatRequestSchema() => new()
    {
        ["type"] = "object",
        ["required"] = new JsonArray { JsonValue.Create("messages") },
        ["properties"] = new JsonObject
        {
            ["model"] = new JsonObject { ["type"] = "string" },
            ["messages"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray { JsonValue.Create("role"), JsonValue.Create("content") },
                    ["properties"] = new JsonObject
                    {
                        ["role"] = new JsonObject { ["type"] = "string" },
                        ["content"] = new JsonObject
                        {
                            ["type"] = new JsonArray { JsonValue.Create("string"), JsonValue.Create("array") },
                            ["items"] = new JsonObject { ["type"] = "object" },
                        },
                    },
                },
            },
            ["stream"] = new JsonObject { ["type"] = "boolean" },
        },
    };

    private static JsonObject ErrorSchema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["error"] = new JsonObject { ["type"] = "string" },
        },
    };

    private static byte[]? ToSseBytes(byte[] body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0)
                return null;

            var choice = choices[0];
            string? content = null;
            if (choice.TryGetProperty("message", out var message) &&
                message.TryGetProperty("content", out var contentElement) &&
                contentElement.ValueKind == JsonValueKind.String)
                content = contentElement.GetString();
            else if (choice.TryGetProperty("text", out var textElement) && textElement.ValueKind == JsonValueKind.String)
                content = textElement.GetString();
            if (content is null) return null;

            var id = root.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String
                ? idElement.GetString() ?? "chatcmpl-title-proxy" : "chatcmpl-title-proxy";
            var created = root.TryGetProperty("created", out var createdElement) &&
                createdElement.ValueKind == JsonValueKind.Number && createdElement.TryGetInt64(out var createdValue)
                ? createdValue : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var model = root.TryGetProperty("model", out var modelElement) && modelElement.ValueKind == JsonValueKind.String
                ? modelElement.GetString() ?? "title-fast-model" : "title-fast-model";

            var builder = new StringBuilder();
            void Chunk(JsonObject delta, string? finishReason = null, JsonNode? usage = null)
            {
                var chunk = new JsonObject
                {
                    ["id"] = id,
                    ["created"] = created,
                    ["model"] = model,
                    ["object"] = "chat.completion.chunk",
                    ["choices"] = new JsonArray(new JsonObject
                    {
                        ["index"] = 0,
                        ["delta"] = delta,
                        ["finish_reason"] = finishReason,
                    }),
                };
                if (usage is not null) chunk["usage"] = usage.DeepClone();
                builder.Append("data: ").Append(chunk.ToJsonString()).Append("\n\n");
            }

            Chunk(new JsonObject { ["role"] = "assistant" });
            Chunk(new JsonObject { ["content"] = content });
            JsonNode? usageNode = root.TryGetProperty("usage", out var usageElement)
                ? JsonNode.Parse(usageElement.GetRawText()) : null;
            Chunk(new JsonObject(), finishReason: "stop", usage: usageNode);
            builder.Append("data: [DONE]\n\n");
            return Encoding.UTF8.GetBytes(builder.ToString());
        }
        catch
        {
            return null;
        }
    }

    private static string? RequestString(JsonObject payload, string name) =>
        payload[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool RequestBool(JsonObject payload, string name) =>
        payload[name] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    private static int MessageCount(JsonObject payload) =>
        payload["messages"] is JsonArray messages ? messages.Count : 0;

    private static string? Role(JsonNode? node) =>
        node is JsonObject message && message["role"] is JsonValue value && value.TryGetValue<string>(out var role)
            ? role : null;

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
