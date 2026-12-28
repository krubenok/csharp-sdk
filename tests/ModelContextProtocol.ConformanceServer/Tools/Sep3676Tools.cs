using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using System.Text.Json;

namespace ConformanceServer.Tools;

/// <summary>Tool catalog for the SEP-3676 typed-results scenario.</summary>
internal static class Sep3676Tools
{
    public static IEnumerable<McpServerTool> Create()
    {
        yield return Tool("typed_lookup", Lookup, """
            { "anyOf": [{ "type": "integer", "minimum": 0 }, { "type": "null" }] }
            """);
        yield return Tool("typed_log", () => "Build failed.\nMissing file: main.ts");
        yield return Tool("typed_notify", () => JsonElement.Parse("null"), """{ "type": "null" }""");
        yield return Tool("typed_pause", Pause);
        yield return Tool("typed_query", () => new TypedToolResult
        {
            Result = JsonElement.Parse("[]"),
            ResultSchema = JsonElement.Parse("""
                { "type": "array", "items": { "type": "object", "properties": { "id": { "type": "integer" } }, "required": ["id"] } }
                """),
        }, "{}");
        yield return Tool("typed_record", () => JsonElement.Parse("""{ "enabled": false, "audience": "developers" }"""), """
            {
                "type": "object",
                "properties": { "enabled": { "type": "boolean" }, "audience": { "type": "string" } },
                "required": ["enabled", "audience"]
            }
            """);

        // The SDK validates these arguments and projects the same values for each revision.
        yield return Echo("typed_custom", "items", (JsonElement items) => items, """
            { "type": "array", "items": { "anyOf": [
                { "$ref": "urn:mcp:content-block" },
                { "type": "object", "properties": {
                    "type": { "const": "example/chart" },
                    "values": { "type": "array", "items": { "type": "number" } }
                }, "required": ["type", "values"] }
            ] } }
            """);
        yield return Echo("typed_media", "image", (JsonElement image) => image, """{ "$ref": "urn:mcp:image" }""");
        yield return Echo("typed_mixed", "items", (JsonElement items) => items, """
            { "type": "array", "items": { "$ref": "urn:mcp:content-block" } }
            """);
    }

    private static int Lookup(bool fail = false) => fail ? throw new McpException("Lookup rejected") : 0;

    private static int Pause(RequestContext<CallToolRequestParams> context) =>
        context.Params.RequestState == "resume" ? 42 : throw new InputRequiredException(requestState: "resume");

    private static McpServerTool Tool(string name, Delegate handler, string? schema = null) =>
        McpServerTool.Create(handler, new()
        {
            Name = name,
            UseStructuredContent = true,
            OutputSchema = schema is null ? null : JsonElement.Parse(schema),
        });

    private static McpServerTool Echo(string name, string argument, Delegate handler, string schema)
    {
        var tool = Tool(name, handler, schema);
        tool.ProtocolTool.InputSchema = JsonElement.Parse($$"""
            { "type": "object", "properties": { "{{argument}}": {{schema}} }, "required": ["{{argument}}"] }
            """);
        return tool;
    }
}
