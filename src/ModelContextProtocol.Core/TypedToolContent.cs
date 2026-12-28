using ModelContextProtocol.Protocol;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ModelContextProtocol;

/// <summary>Separates the typed envelope, program value and model-facing representation.</summary>
internal static class TypedToolContent
{
    internal static readonly JsonElement ErrorSchema = JsonElement.Parse("""{"type":"string"}""");

    internal static void Validate(TypedToolResult result, TypedToolSchema output, McpToolResultLimits limits, HashSet<string>? paths = null)
    {
        if (result.IsError is true)
        {
            if (result.Result.ValueKind != JsonValueKind.String || !JsonElement.DeepEquals(result.ResultSchema, ErrorSchema))
            {
                throw new McpException("Invalid typed tool execution error.");
            }
            return;
        }

        if (!output.Matches(result.Result, paths) ||
            (!JsonElement.DeepEquals(output.Document, result.ResultSchema) &&
             !new TypedToolSchema(result.ResultSchema, limits, output).Matches(result.Result, paths)))
        {
            throw new McpException("Tool value failed outputSchema or resultSchema validation.");
        }
    }

    internal static JsonElement ProgramValue(CallToolResult result)
    {
        if (result.IsError is true)
        {
            throw new McpToolException(result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text ?? "Tool execution failed.");
        }

        if (result.StructuredContent is { } value)
        {
            return Project(value, stripMetadata: true);
        }

        if (result.Content is [TextContentBlock text])
        {
            return JsonSerializer.SerializeToElement(text.Text, McpJsonUtilities.JsonContext.Default.String);
        }

        var blocks = JsonSerializer.SerializeToElement(result.Content.ToArray(), McpJsonUtilities.JsonContext.Default.ContentBlockArray);
        return Project(blocks, stripMetadata: true);
    }

    internal static CallToolResult Present(TypedToolResult result, HashSet<string> attachments)
    {
        List<ContentBlock> content = [];
        var text = Project(result.Result, stripMetadata: true, attachmentPaths: attachments, content: content);
        content.Insert(0, new TextContentBlock { Text = text.ValueKind == JsonValueKind.String ? text.GetString()! : text.GetRawText() });
        return new()
        {
            Content = content,
            StructuredContent = result.IsError == true ? null : Project(result.Result, stripMetadata: true),
            ResultSchema = result.ResultSchema,
            ResultType = result.ResultType,
            IsError = result.IsError,
            Meta = result.Meta,
        };
    }

    // Only copy paths that change. In particular, an ordinary array of domain records stays a
    // JsonElement even if it is much larger than the host's chat or display budget.
    internal static JsonElement Project(JsonElement value, McpToolResultLimits? limits = null, bool server = false,
        bool stripMetadata = false, HashSet<string>? attachmentPaths = null, List<ContentBlock>? content = null)
    {
        if (limits?.MaxResultCharacters is int limit && value.GetRawText().Length > limit)
        {
            throw new McpToolResultLimitException(nameof(limits.MaxResultCharacters));
        }

        long mediaBytes = 0;
        int nodes = 0;
        return Visit(value, 0, attachmentPaths is { Count: > 0 } ? "" : null);

        JsonElement Visit(JsonElement item, int depth, string? path)
        {
            if (limits is not null)
            {
                if (depth > limits.MaxDepth)
                {
                    throw new McpToolResultLimitException(nameof(limits.MaxDepth));
                }
                if (++nodes > limits.MaxResultNodes)
                {
                    throw new McpToolResultLimitException(nameof(limits.MaxResultNodes));
                }
            }

            if (item.ValueKind == JsonValueKind.Array)
            {
                JsonArray? array = null;
                int index = 0;
                foreach (var child in item.EnumerateArray())
                {
                    var changed = Visit(child, depth + 1, path is null ? null : $"{path}/{index}");
                    if (!changed.Equals(child))
                    {
                        array ??= item.Deserialize(McpJsonUtilities.JsonContext.Default.JsonArray)!;
                        array[index] = changed.Deserialize(McpJsonUtilities.JsonContext.Default.JsonNode);
                    }
                    index++;
                }
                return array is null ? item : JsonSerializer.SerializeToElement(array, McpJsonUtilities.JsonContext.Default.JsonArray);
            }
            if (item.ValueKind != JsonValueKind.Object)
            {
                return item;
            }

            JsonObject? obj = null;
            JsonObject Edit() => obj ??= item.Deserialize(McpJsonUtilities.JsonContext.Default.JsonObject)!;
            // Apply edits to children first, so they cannot restore metadata removed from the parent.
            foreach (var property in item.EnumerateObject())
            {
                string? childPath = path is null ? null : $"{path}/{property.Name.Replace("~", "~0").Replace("/", "~1")}";
                var changed = Visit(property.Value, depth + 1, childPath);
                if (!changed.Equals(property.Value))
                {
                    Edit()[property.Name] = changed.Deserialize(McpJsonUtilities.JsonContext.Default.JsonNode);
                }
            }

            string? block = BlockKind(item);
            if (block is not null)
            {
                if (limits is not null && item.TryGetProperty("annotations", out var annotations) &&
                    annotations.ValueKind == JsonValueKind.Object && annotations.TryGetProperty("audience", out _))
                {
                    if (!server)
                    {
                        throw new McpException("MCP content blocks in tool results cannot carry annotations.audience.");
                    }
                    Edit()["annotations"]!.AsObject().Remove("audience");
                }
                if (stripMetadata && item.TryGetProperty("_meta", out _))
                {
                    Edit().Remove("_meta");
                }
                var payload = block == "resource" ? item.GetProperty("resource") : item;
                if (stripMetadata && block == "resource" && payload.TryGetProperty("_meta", out _))
                {
                    Edit()["resource"]!.AsObject().Remove("_meta");
                }
                if (limits?.MaxMediaBytes is long maximum && block is "image" or "audio" or "resource" &&
                    payload.TryGetProperty(block == "resource" ? "blob" : "data", out var data) &&
                    data.ValueKind == JsonValueKind.String)
                {
                    string encoded = data.GetString()!;
                    mediaBytes += (long)encoded.TrimEnd('=').Length * 3 / 4;
                    if (mediaBytes > maximum)
                    {
                        throw new McpToolResultLimitException(nameof(limits.MaxMediaBytes));
                    }
                }
            }

            JsonElement clean = obj is null ? item : JsonSerializer.SerializeToElement(obj, McpJsonUtilities.JsonContext.Default.JsonObject);
            if (block is not (null or "text") && path is not null && attachmentPaths!.Contains(path))
            {
                content!.Add(clean.Deserialize(McpJsonUtilities.JsonContext.Default.ContentBlock)!);
                return JsonSerializer.SerializeToElement(new JsonObject
                {
                    ["attachment"] = content.Count,
                    ["type"] = block,
                }, McpJsonUtilities.JsonContext.Default.JsonObject);
            }
            return clean;
        }
    }

    // An application object with a field named "audience" is ordinary data. Recognize the
    // required shape of each MCP block, even in a dynamically typed array or object.
    private static string? BlockKind(JsonElement value)
    {
        static bool HasString(JsonElement obj, string name) =>
            obj.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String;

        if (!HasString(value, "type"))
        {
            return null;
        }
        string type = value.GetProperty("type").GetString()!;
        return type switch
        {
            "image" or "audio" when HasString(value, "mimeType") && HasString(value, "data") => type,
            "text" when HasString(value, "text") => type,
            "resource_link" when HasString(value, "uri") && HasString(value, "name") => type,
            "resource" when value.TryGetProperty("resource", out var resource) && resource.ValueKind == JsonValueKind.Object &&
                HasString(resource, "uri") && (HasString(resource, "text") || HasString(resource, "blob")) => type,
            _ => null,
        };
    }
}
