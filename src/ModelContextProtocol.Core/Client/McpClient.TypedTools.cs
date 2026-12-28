using ModelContextProtocol.Protocol;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ModelContextProtocol.Client;

public abstract partial class McpClient
{
    internal Func<string, Tool?>? FindKnownTool;
    internal McpToolResultLimits ToolResultLimits = new();

    /// <summary>Invokes a tool once and returns its JSON value without MCP host metadata.</summary>
    /// <remarks>
    /// With SEP-3676, validates both the advertised and the returned schema. Earlier servers
    /// provide structured content, a single text string, or an array of content blocks. A
    /// <c>result</c> field on an earlier object may be application data and is never unwrapped.
    /// </remarks>
    /// <exception cref="McpToolException">The tool reported an execution error.</exception>
    public async ValueTask<JsonElement> CallToolValueAsync(
        string toolName,
        IReadOnlyDictionary<string, object?>? arguments = null,
        RequestOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (!McpProtocolVersions.UsesTypedToolResults(NegotiatedProtocolVersion))
        {
            var legacy = await CallToolAsync(toolName, arguments, options: options, cancellationToken: cancellationToken).ConfigureAwait(false);
            return TypedToolContent.ProgramValue(legacy);
        }

        var (value, _) = await CallToolValueWithSchemaAsync(toolName, arguments, options, cancellationToken).ConfigureAwait(false);
        return value;
    }

    /// <summary>Invokes a tool and deserializes the program value using the configured JSON serializer.</summary>
    /// <remarks>For Native AOT, supply generated metadata for <typeparamref name="T"/> in <see cref="RequestOptions.JsonSerializerOptions"/>.</remarks>
    /// <exception cref="McpToolException">The tool reported an execution error.</exception>
    public async ValueTask<T?> CallToolValueAsync<T>(
        string toolName,
        IReadOnlyDictionary<string, object?>? arguments = null,
        RequestOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var serializer = options?.JsonSerializerOptions ?? McpJsonUtilities.DefaultOptions;
        serializer.MakeReadOnly();
        var type = serializer.GetTypeInfo<T>();
        var value = await CallToolValueAsync(toolName, arguments, options, cancellationToken).ConfigureAwait(false);
        return value.Deserialize(type);
    }

    /// <summary>Returns the validated program value and its runtime schema. Requires the typed tool revision.</summary>
    /// <exception cref="McpToolException">The tool reported an execution error.</exception>
    public async ValueTask<(JsonElement Result, JsonElement ResultSchema)> CallToolValueWithSchemaAsync(
        string toolName,
        IReadOnlyDictionary<string, object?>? arguments = null,
        RequestOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var reply = await CallToolTypedAsync(toolName, arguments, options, cancellationToken).ConfigureAwait(false);
        if (reply.IsError == true)
        {
            throw new McpToolException(reply.Result.GetString()!);
        }
        return (TypedToolContent.Project(reply.Result, stripMetadata: true), reply.ResultSchema);
    }

    /// <summary>Invokes a tool and returns its validated SEP-3676 envelope, including execution failures and host metadata.</summary>
    /// <remarks>
    /// Earlier revisions are rejected before dispatch. If the client has no definition for the tool it
    /// fetches all discovery pages first. Refresh discovery after changing the authorization context.
    /// </remarks>
    public ValueTask<TypedToolResult> CallToolTypedAsync(
        string toolName,
        IReadOnlyDictionary<string, object?>? arguments = null,
        RequestOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        Throw.IfNull(toolName);
        var serializer = options?.JsonSerializerOptions ?? McpJsonUtilities.DefaultOptions;
        serializer.MakeReadOnly();
        return InvokeTypedToolAsync(new()
        {
            Name = toolName,
            Arguments = ToArgumentsDictionary(arguments, serializer),
            Meta = options?.GetMetaForRequest(),
        }, null, cancellationToken);
    }

    private async ValueTask<CallToolResult> PresentTypedToolAsync(CallToolRequestParams parameters, CancellationToken cancellationToken)
    {
        HashSet<string> attachments = [];
        var result = await InvokeTypedToolAsync(parameters, attachments, cancellationToken).ConfigureAwait(false);
        return TypedToolContent.Present(result, attachments);
    }

    private async ValueTask<TypedToolResult> InvokeTypedToolAsync(
        CallToolRequestParams parameters, HashSet<string>? attachments, CancellationToken cancellationToken)
    {
        if (!McpProtocolVersions.UsesTypedToolResults(NegotiatedProtocolVersion))
        {
            throw new McpException("The negotiated protocol revision does not support typed tool results.");
        }

        string name = parameters.Name;
        var context = McpJsonUtilities.JsonContext.Default;
        var payload = JsonSerializer.SerializeToNode(parameters, context.CallToolRequestParams);
        var tool = FindKnownTool?.Invoke(name);
        if (tool is null)
        {
            var listing = await ListToolsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            tool = listing.FirstOrDefault(t => t.ProtocolTool.Name == name)?.ProtocolTool;
        }
        if (tool?.OutputSchema is not { } schema)
        {
            throw new McpException($"No matching typed definition for tool '{name}'.");
        }

        // Resolve input references without moving argument errors from the server to the client.
        // Hold the output validator across every input round, including list-change notifications.
        _ = new TypedToolSchema(tool.InputSchema, ToolResultLimits);
        var output = new TypedToolSchema(schema, ToolResultLimits);
        var response = await SendRequestAsync(new JsonRpcRequest
        {
            Method = RequestMethods.ToolsCall,
            Params = payload,
            Context = new() { PinnedTool = tool },
        }, cancellationToken).ConfigureAwait(false);

        if (response.Result is not JsonObject wire ||
            !wire.ContainsKey("result") || wire["resultSchema"] is not JsonObject ||
            wire.ContainsKey("content") || wire.ContainsKey("structuredContent") ||
            wire.ContainsKey("inputRequests") || wire.ContainsKey("requestState") ||
            (wire.ContainsKey("annotations") && (wire["annotations"] is not JsonObject annotations || annotations.ContainsKey("audience"))) ||
            (wire.ContainsKey("isError") && wire["isError"]?.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)) ||
            (wire.ContainsKey("_meta") && wire["_meta"] is not JsonObject))
        {
            throw new McpException("Malformed typed tool result.");
        }

        var result = wire.Deserialize(context.TypedToolResult)!;
        if (result.ResultType is not (null or "complete"))
        {
            throw new McpException("Expected a complete typed tool result.");
        }
        TypedToolContent.Project(result.Result, ToolResultLimits);
        TypedToolContent.Validate(result, output, ToolResultLimits, attachments);
        return result;
    }
}
