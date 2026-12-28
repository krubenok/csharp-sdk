using ModelContextProtocol.Protocol;
using System.Text.Json;

namespace ModelContextProtocol.Server;

#pragma warning disable MCPEXP002 // Use the existing alternate-result seam after the ordinary tool filters.
internal sealed partial class McpServerImpl
{
    private static McpRequestHandler<ListToolsRequestParams, ListToolsResult> ProjectToolList(
        McpRequestHandler<ListToolsRequestParams, ListToolsResult> list) =>
        async (request, cancellationToken) =>
        {
            var result = await list(request, cancellationToken).ConfigureAwait(false);
            bool typed = McpProtocolVersions.UsesTypedToolResults(request.Server.NegotiatedProtocolVersion);
            // Do not mutate a tool, or a cached listing, shared by other clients.
            return new ListToolsResult
            {
                Tools = typed
                    ? [.. result.Tools.Where(t => t.OutputSchema?.ValueKind == JsonValueKind.Object)]
                    : [.. result.Tools.Select(TypedToolSchema.InlineBlockReferences)],
                NextCursor = result.NextCursor,
                TimeToLive = result.TimeToLive,
                CacheScope = result.CacheScope,
                Meta = result.Meta,
                ResultType = result.ResultType,
            };
        };

    private static McpRequestHandler<CallToolRequestParams, ResultOrAlternate<CallToolResult>> ProjectToolCall(
        McpRequestHandler<CallToolRequestParams, ResultOrAlternate<CallToolResult>> call,
        McpRequestHandler<ListToolsRequestParams, ListToolsResult> list,
        McpServerOptions options) =>
        async (request, cancellationToken) =>
        {
            if (!McpProtocolVersions.UsesTypedToolResults(request.Server.NegotiatedProtocolVersion))
            {
                return await call(request, cancellationToken).ConfigureAwait(false);
            }

            string name = request.Params.Name;
            Tool? tool = null;
            bool filtered = options.Filters.Request.ListToolsFilters.Count != 0;
            if (!filtered && options.ToolCollection?.TryGetPrimitive(name, out var registered) == true)
            {
                tool = registered.ProtocolTool;
            }
            else if (filtered || options.Handlers.ListToolsHandler is not null)
            {
                // A handler-backed catalog can be dynamic, paginated or scoped to this identity.
                var parameters = new ListToolsRequestParams { Meta = request.Params.Meta };
                var listing = new RequestContext<ListToolsRequestParams>(request.Server, new JsonRpcRequest
                {
                    Method = RequestMethods.ToolsList,
                    Context = request.JsonRpcRequest.Context,
                }, parameters) { Services = request.Services };
                HashSet<string> cursors = [];
                do
                {
                    listing.JsonRpcRequest.Params = JsonSerializer.SerializeToNode(parameters,
                        McpJsonUtilities.JsonContext.Default.ListToolsRequestParams);
                    var page = await list(listing, cancellationToken).ConfigureAwait(false);
                    tool = page.Tools.FirstOrDefault(t => t.Name == name);
                    parameters.Cursor = page.NextCursor;
                }
                while (tool is null && parameters.Cursor is { } cursor && cursors.Add(cursor));
            }

            if (tool?.OutputSchema is not { ValueKind: JsonValueKind.Object } document)
            {
                throw new McpProtocolException($"Unknown tool: '{name}'", McpErrorCode.InvalidParams);
            }

            var limits = options.ToolResultLimits;
            var output = new TypedToolSchema(document, limits);
            var input = new TypedToolSchema(tool.InputSchema, limits);
            JsonElement arguments = request.Params.Arguments is { } args
                ? JsonSerializer.SerializeToElement(args, McpJsonUtilities.JsonContext.Default.IDictionaryStringJsonElement)
                : JsonElement.Parse("{}");

            CallToolResult ordinary;
            if (!input.Matches(arguments))
            {
                ordinary = new() { IsError = true, Content = [new TextContentBlock { Text = "Invalid tool arguments." }] };
            }
            else
            {
                var invocation = await call(request, cancellationToken).ConfigureAwait(false);
                if (invocation.IsAlternate)
                {
                    return invocation;
                }
                ordinary = invocation.Result!;
            }

            bool error = ordinary.IsError == true;
            var value = error
                ? JsonSerializer.SerializeToElement(ordinary.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text ?? "Tool execution failed.",
                    McpJsonUtilities.JsonContext.Default.String)
                : ordinary.StructuredContent ?? throw new McpProtocolException("Tool did not return a structured value.");

            value = TypedToolContent.Project(value, limits, server: true);
            var typed = new TypedToolResult
            {
                ResultType = "complete",
                Result = value,
                ResultSchema = error ? TypedToolContent.ErrorSchema : ordinary.ResultSchema ?? output.SelectResultSchema(value),
                IsError = ordinary.IsError,
                Meta = ordinary.Meta,
            };
            TypedToolContent.Validate(typed, output, limits);
            return ResultOrAlternate<CallToolResult>.FromAlternate(typed, McpJsonUtilities.JsonContext.Default.TypedToolResult);
        };
}
