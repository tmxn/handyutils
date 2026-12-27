using System.Text.Json.Nodes;

namespace TitleProxy;

public sealed class TitleRequestException : Exception
{
    public TitleRequestException(string message) : base(message) { }
}

/// <summary>Converts one title request for each kind of backend.</summary>
public static class TitleRequest
{
    public static JsonObject ForRemoteChat(JsonObject input, string systemPrompt)
    {
        var text = FirstUserText(input);
        var result = Clone(input);

        // Replace, rather than duplicate, any client-supplied system messages.
        result["messages"] = new JsonArray(
            new JsonObject { ["role"] = "system", ["content"] = systemPrompt },
            new JsonObject { ["role"] = "user", ["content"] = text });
        result["stream"] = false; // title responses are small; buffer them for safe fallback/idle ownership
        result["reasoning_budget"] = 0;
        result["reasoning_effort"] = "none";
        var kwargs = result["chat_template_kwargs"] as JsonObject ?? new JsonObject();
        kwargs["enable_thinking"] = false;
        result["chat_template_kwargs"] = kwargs;
        return result;
    }

    public static JsonObject ForLocalChat(JsonObject input)
    {
        var text = FirstUserText(input);
        var result = Clone(input);

        // BananaMind's model card specifies this raw prompt format. It must not
        // receive a system role/message; the formatted text is the user message.
        result["messages"] = new JsonArray(
            new JsonObject { ["role"] = "user", ["content"] = FallbackPrompt(text) });
        result["stream"] = false;
        result.Remove("reasoning_budget");
        result.Remove("reasoning_effort");
        result.Remove("chat_template_kwargs");
        return result;
    }

    public static string FallbackPrompt(string text) =>
        $"Generate a short chat title.\nMessage: {text}\nTitle:";

    private static string FirstUserText(JsonObject input)
    {
        if (input["messages"] is not JsonArray messages)
            throw new TitleRequestException("messages must be an array.");

        foreach (var node in messages)
        {
            if (node is not JsonObject message) continue;
            if (!string.Equals(StringValue(message["role"]), "user", StringComparison.OrdinalIgnoreCase)) continue;
            var content = ContentText(message["content"]);
            if (content is null)
                throw new TitleRequestException("The first user message must contain text.");
            return content;
        }
        throw new TitleRequestException("At least one user message with text content is required.");
    }

    private static string? ContentText(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out var text)) return text;
        if (node is not JsonArray blocks) return null;

        var parts = new List<string>();
        foreach (var block in blocks)
        {
            if (block is not JsonObject content) continue;
            var type = StringValue(content["type"]);
            if (type is not null &&
                !string.Equals(type, "text", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(type, "input_text", StringComparison.OrdinalIgnoreCase))
                continue;
            var blockText = StringValue(content["text"]);
            if (blockText is not null) parts.Add(blockText);
        }
        return parts.Count == 0 ? null : string.Join(" ", parts);
    }

    private static string? StringValue(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static JsonObject Clone(JsonObject input) =>
        JsonNode.Parse(input.ToJsonString())!.AsObject();
}
