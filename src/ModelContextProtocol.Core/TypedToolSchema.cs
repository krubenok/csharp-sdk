using Json.Schema;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ModelContextProtocol;

/// <summary>A call-scoped, offline JSON Schema 2020-12 validator for SEP-3676.</summary>
internal sealed class TypedToolSchema
{
    private static readonly JsonSchema[] s_blocks = CreateBlockSchemas();
    private static readonly EvaluationOptions s_flag = new() { OutputFormat = OutputFormat.Flag };
    private static readonly EvaluationOptions s_paths = new() { OutputFormat = OutputFormat.Hierarchical };

    private readonly McpToolResultLimits _limits;
    private readonly JsonSchema _schema;
    private readonly Dictionary<Uri, JsonElement> _identifiers = [];
    private readonly bool _hasBlockReferences;
    private readonly bool _hasAbsoluteId;

    internal JsonElement Document { get; }

    internal TypedToolSchema(JsonElement document, McpToolResultLimits limits, TypedToolSchema? advertised = null)
    {
        if (document.ValueKind != JsonValueKind.Object)
        {
            throw new McpException("A typed tool requires an object-valued JSON schema.");
        }

        Document = document;
        _limits = limits;
        if (document.GetRawText().Length > limits.MaxSchemaCharacters)
        {
            throw new McpToolResultLimitException(nameof(limits.MaxSchemaCharacters));
        }

        // Never consult a host-provided download callback, including one installed on the global registry.
        var options = NewOptions();
        foreach (var block in s_blocks)
        {
            options.SchemaRegistry.Register(block);
        }

        var scope = new Uri($"https://mcp.invalid/{Guid.NewGuid():N}/schema");
        _hasAbsoluteId = document.TryGetProperty("$id", out var id) &&
            id.ValueKind == JsonValueKind.String && Uri.TryCreate(id.GetString(), UriKind.Absolute, out _);
        if (advertised?._hasAbsoluteId == true)
        {
            options.SchemaRegistry.Register(advertised._schema);
        }

        try
        {
            int nodes = 0;
            var targets = new HashSet<Uri>();
            CheckBudget(document, 0, ref nodes);
            Inspect(document, scope, targets);
            foreach (var binding in _identifiers)
            {
                if (advertised is not null && advertised._identifiers.TryGetValue(binding.Key, out var existing) &&
                    !JsonElement.DeepEquals(existing, binding.Value))
                {
                    throw new McpException("Conflicting tool schema identifiers.");
                }
            }
            foreach (Uri target in targets)
            {
                if (s_blocks.Any(b => b.BaseUri == target))
                {
                    _hasBlockReferences = true;
                }
                else if (target != scope && !_identifiers.ContainsKey(target) &&
                         !(advertised?._hasAbsoluteId == true && advertised._schema.BaseUri == target))
                {
                    throw new McpException("Unresolved tool schema reference.");
                }
            }

            _hasBlockReferences |= advertised?._hasBlockReferences == true;
            _schema = JsonSchema.Build(document, options, scope);
            CheckReferences(_schema.Root, [], [], 0);
        }
        catch (Exception ex) when (ex is not McpException)
        {
            throw new McpException("Invalid tool schema or unresolved reference.", ex);
        }
    }

    // Count all nodes, including literals in enum, const and examples.
    private void CheckBudget(JsonElement node, int depth, ref int nodes)
    {
        if (++nodes > _limits.MaxSchemaNodes)
        {
            throw new McpToolResultLimitException(nameof(_limits.MaxSchemaNodes));
        }
        if (depth > _limits.MaxDepth)
        {
            throw new McpToolResultLimitException(nameof(_limits.MaxDepth));
        }
        if (node.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in node.EnumerateObject())
            {
                CheckBudget(property.Value, depth + 1, ref nodes);
            }
        }
        else if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in node.EnumerateArray())
            {
                CheckBudget(child, depth + 1, ref nodes);
            }
        }
    }

    // Walk only actual schema positions. An example object containing "$id" is ordinary data.
    private void Inspect(JsonElement node, Uri scope, HashSet<Uri> targets)
    {
        if (node.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (node.TryGetProperty("$schema", out var dialect) &&
            dialect.GetString() is not ("https://json-schema.org/draft/2020-12/schema" or "https://json-schema.org/draft/2020-12/schema#"))
        {
            throw new McpException("Expected JSON Schema 2020-12.");
        }

        if (node.TryGetProperty("$id", out var id))
        {
            scope = new Uri(scope, id.GetString());
            if (scope.Fragment is not ("" or "#") ||
                s_blocks.Any(b => string.Equals(b.BaseUri.AbsoluteUri, scope.AbsoluteUri.TrimEnd('#'), StringComparison.OrdinalIgnoreCase)) ||
                _identifiers.ContainsKey(scope))
            {
                throw new McpException("Conflicting tool schema identifiers.");
            }
            _identifiers.Add(scope, node);
        }

        foreach (var property in node.EnumerateObject())
        {
            switch (property.Name)
            {
                case "$ref" or "$dynamicRef":
                    targets.Add(new Uri(scope, property.Value.GetString()));
                    break;
                case "pattern":
                    CheckPattern(property.Value.GetString()!);
                    break;
                case "properties" or "patternProperties" or "$defs" or "definitions" or "dependentSchemas":
                    foreach (var child in property.Value.EnumerateObject())
                    {
                        if (property.NameEquals("patternProperties"))
                        {
                            CheckPattern(child.Name);
                        }
                        Inspect(child.Value, scope, targets);
                    }
                    break;
                case "allOf" or "anyOf" or "oneOf" or "prefixItems":
                    foreach (var child in property.Value.EnumerateArray())
                    {
                        Inspect(child, scope, targets);
                    }
                    break;
                case "items" or "contains" or "additionalProperties" or "unevaluatedProperties" or "unevaluatedItems"
                    or "not" or "if" or "then" or "else" or "propertyNames" or "contentSchema":
                    Inspect(property.Value, scope, targets);
                    break;
            }
        }

        void CheckPattern(string pattern)
        {
            if (pattern.Length > _limits.MaxPatternCharacters)
            {
                throw new McpToolResultLimitException(nameof(_limits.MaxPatternCharacters));
            }
        }
    }

    // JsonSchema.Net defers unresolved fragments until evaluation. Check inactive definitions too,
    // and allow recursion only when it descends into a child of the JSON instance.
    private void CheckReferences(JsonSchemaNode node, HashSet<JsonSchemaNode> seen, Dictionary<JsonSchemaNode, int> path, int level)
    {
        if (path.TryGetValue(node, out int previous) && previous == level)
        {
            throw new McpException("Non-progressing recursive tool schema.");
        }
        if (!seen.Add(node))
        {
            return;
        }
        if (path.Count > _limits.MaxDepth)
        {
            throw new McpToolResultLimitException(nameof(_limits.MaxDepth));
        }

        path.Add(node, level);
        foreach (var keyword in node.Keywords)
        {
            string name = keyword.Handler.Name;
            // JsonSchema.Net's default expressions have no timeout. Limit only the local
            // compiled keywords, without changing process-wide Regex settings.
            if (name == "pattern" && keyword.Value is Regex pattern)
            {
                keyword.Value = WithTimeout(pattern);
            }
            if (name == "patternProperties" && keyword.Value is Dictionary<string, Regex> patterns)
            {
                keyword.Value = patterns.ToDictionary(p => p.Key, p => WithTimeout(p.Value));
            }
            if (name is "$ref" or "$dynamicRef" && keyword.Subschemas.Length == 0)
            {
                throw new McpException("Unresolved tool schema fragment.");
            }
            int childLevel = name is "items" or "prefixItems" or "contains" or "properties" or "patternProperties"
                or "additionalProperties" or "unevaluatedProperties" or "unevaluatedItems" or "propertyNames" ? level + 1 : level;
            foreach (var child in keyword.Subschemas)
            {
                CheckReferences(child, seen, path, childLevel);
            }
        }
        path.Remove(node);

        Regex WithTimeout(Regex regex) =>
            new(regex.ToString(), regex.Options & ~RegexOptions.Compiled, _limits.PatternMatchTimeout);
    }

    internal bool Matches(JsonElement value, HashSet<string>? attachments = null)
    {
        try
        {
            var evaluation = _schema.Evaluate(value, _hasBlockReferences ? s_paths : s_flag);
            return evaluation.IsValid && (!_hasBlockReferences || CheckBlocks(evaluation, value, attachments));
        }
        catch (RegexMatchTimeoutException)
        {
            throw new McpToolResultLimitException(nameof(_limits.PatternMatchTimeout));
        }
        catch (Exception ex)
        {
            throw new McpException("Could not validate the tool value.", ex);
        }
    }

    // JSON Schema treats contentEncoding and format as annotations. Check binary data and
    // timestamps only where a built-in schema matched, never by guessing from a domain field.
    private static bool CheckBlocks(EvaluationResults result, JsonElement root, HashSet<string>? paths)
    {
        if (!result.IsValid)
        {
            return true;
        }
        if (result.SchemaLocation.Fragment is "" or "#" && s_blocks.Any(b => b.BaseUri == result.SchemaLocation))
        {
            var block = root;
            var pointer = result.InstanceLocation;
            for (int i = 0; i < pointer.SegmentCount; i++)
            {
                string key = pointer[i].ToString();
                block = block.ValueKind == JsonValueKind.Array
                    ? block[int.Parse(key, CultureInfo.InvariantCulture)]
                    : block.GetProperty(key);
            }
            if (block.ValueKind == JsonValueKind.Object)
            {
                if (block.TryGetProperty("annotations", out var annotations) &&
                    annotations.TryGetProperty("lastModified", out var modified) && !modified.TryGetDateTimeOffset(out _))
                {
                    return false;
                }
                string? type = block.GetProperty("type").GetString();
                var payload = type == "resource" ? block.GetProperty("resource") : block;
                if (type is "image" or "audio" or "resource" &&
                    payload.TryGetProperty(type == "resource" ? "blob" : "data", out var data))
                {
#if NET
                    if (!System.Buffers.Text.Base64.IsValid(data.GetString()))
#else
                    if (!data.TryGetBytesFromBase64(out _))
#endif
                    {
                        return false;
                    }
                }
                paths?.Add(pointer.ToString());
            }
        }
        if (result.Details is { } children)
        {
            foreach (var child in children)
            {
                if (!CheckBlocks(child, root, paths))
                {
                    return false;
                }
            }
        }
        return true;
    }

    // Only detach a branch when it is unambiguous and its references remain resolvable.
    internal JsonElement SelectResultSchema(JsonElement value)
    {
        string keyword = Document.TryGetProperty("oneOf", out var union) ? "oneOf" : "anyOf";
        if (!Document.TryGetProperty(keyword, out union) || union.GetArrayLength() > 64)
        {
            return Document;
        }

        JsonElement? selected = null;
        int index = 0;
        foreach (var branch in union.EnumerateArray())
        {
            if (branch.ValueKind != JsonValueKind.Object)
            {
                return Document;
            }
            JsonElement candidate = branch;
            if (_hasAbsoluteId)
            {
                candidate = JsonSerializer.SerializeToElement(new JsonObject
                {
                    ["$ref"] = $"{_schema.BaseUri.AbsoluteUri.TrimEnd('#')}#/{keyword}/{index}",
                }, McpJsonUtilities.JsonContext.Default.JsonObject);
            }
            else if (Document.TryGetProperty("$defs", out var definitions))
            {
                var schema = branch.Deserialize(McpJsonUtilities.JsonContext.Default.JsonObject)!;
                schema["$defs"] ??= definitions.Deserialize(McpJsonUtilities.JsonContext.Default.JsonNode);
                candidate = JsonSerializer.SerializeToElement(schema, McpJsonUtilities.JsonContext.Default.JsonObject);
            }

            try
            {
                if (new TypedToolSchema(candidate, _limits, this).Matches(value))
                {
                    if (selected.HasValue)
                    {
                        return Document;
                    }
                    selected = candidate;
                }
            }
            catch (McpException)
            {
                return Document;
            }
            index++;
        }
        return selected ?? Document;
    }

    // Pre-March validators do not recognize the built-in URNs. Use their inline definitions
    // for both input and output, including references inside the older {result: ...} wrapper.
    internal static Tool InlineBlockReferences(Tool tool)
    {
        JsonElement Inline(JsonElement schema)
        {
            if (schema.ValueKind != JsonValueKind.Object || !schema.GetRawText().Contains("urn:mcp:"))
            {
                return schema;
            }
            var root = schema.Deserialize(McpJsonUtilities.JsonContext.Default.JsonObject)!;
            AIFunctionMcpServerTool.VisitSchema(root, obj =>
            {
                if (obj["$ref"] is JsonValue reference && reference.TryGetValue<string>(out var name) &&
                    s_blocks.FirstOrDefault(b => b.BaseUri.AbsoluteUri == name) is { } block)
                {
                    var inline = block.Root.Source.Deserialize(McpJsonUtilities.JsonContext.Default.JsonObject)!;
                    inline.Remove("$id");
                    obj.Remove("$ref");
                    (obj["allOf"] ??= new JsonArray()).AsArray().Add((JsonNode)inline);
                }
                return true;
            });
            return JsonSerializer.SerializeToElement(root, McpJsonUtilities.JsonContext.Default.JsonObject);
        }

        JsonElement input = Inline(tool.InputSchema);
        JsonElement? output = tool.OutputSchema is { } schema ? Inline(schema) : null;
        if (tool.InputSchema.Equals(input) && Nullable.Equals(tool.OutputSchema, output))
        {
            return tool;
        }
        return new Tool
        {
            Name = tool.Name,
            InputSchema = input,
            OutputSchema = output,
            Title = tool.Title,
            Description = tool.Description,
            Annotations = tool.Annotations,
            Icons = tool.Icons,
            Meta = tool.Meta,
        };
    }

    private static BuildOptions NewOptions() => new()
    {
        Dialect = Dialect.Draft202012,
        SchemaRegistry = new SchemaRegistry { Fetch = static (_, _) => throw new McpException("Unresolved tool schema reference.") },
    };

    private static JsonSchema[] CreateBlockSchemas()
    {
        var options = NewOptions();
        const string annotations = """
            "_meta":{"type":"object"},"annotations":{"type":"object","properties":{
              "priority":{"type":"number","minimum":0,"maximum":1},"lastModified":{"type":"string"},
              "audience":{"type":"array","items":{"enum":["user","assistant"]}}}}
            """;
        JsonSchema Block(string id, string type, string required, string fields) =>
            JsonSchema.FromText($$$"""
                {"$id":"urn:mcp:{{{id}}}","type":"object","required":["type",{{{required}}}],
                 "properties":{"type":{"const":"{{{type}}}"},{{{annotations}}},{{{fields}}} }}
                """, options);

        const string media = """
            "data":{"type":"string"},"mimeType":{"type":"string"}
            """;
        return
        [
            Block("image", "image", "\"data\",\"mimeType\"", media),
            Block("audio", "audio", "\"data\",\"mimeType\"", media),
            Block("resource-link", "resource_link", "\"uri\",\"name\"", """
                "uri":{"type":"string"},"name":{"type":"string"},"title":{"type":"string"},
                "mimeType":{"type":"string"},"size":{"type":"integer"},"description":{"type":"string"},
                "icons":{"type":"array","items":{"type":"object","required":["src"],"properties":{
                  "src":{"type":"string"},"mimeType":{"type":"string"},"sizes":{"type":"array","items":{"type":"string"}},
                  "theme":{"enum":["light","dark"]}}}}
                """),
            Block("embedded-resource", "resource", "\"resource\"", """
                "resource":{"type":"object","required":["uri"],"properties":{"uri":{"type":"string"},
                  "mimeType":{"type":"string"},"_meta":{"type":"object"},"text":{"type":"string"},"blob":{"type":"string"}},
                  "anyOf":[{"required":["text"]},{"required":["blob"]}]}
                """),
            JsonSchema.FromText($$$"""
                {"$id":"urn:mcp:content-block","anyOf":[{"type":"string"},
                  {"type":"object","required":["type","text"],"properties":{
                    "type":{"const":"text"},"text":{"type":"string"},{{{annotations}}} }},
                  {"$ref":"urn:mcp:image"},{"$ref":"urn:mcp:audio"},{"$ref":"urn:mcp:resource-link"},
                  {"$ref":"urn:mcp:embedded-resource"}]}
                """, options),
        ];
    }
}
