using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace ModelContextProtocol.Tests.Client;

public class TypedToolResultsTests(ITestOutputHelper output) : ClientServerTestBase(output, startServer: false)
{
    private const string March = "2027-03-30";
    private const string July = "2026-07-28";
    private const string Legacy = "2025-11-25";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private void Serve(params McpServerTool[] tools)
    {
        ServiceCollection.Configure<McpServerOptions>(o => o.SupportedProtocolVersions = [March, July, Legacy]);
        McpServerBuilder.WithTools(tools);
        StartServer();
    }

    private static McpServerTool Tool(Delegate handler, string? schema = null, string name = "test") =>
        McpServerTool.Create(handler, new()
        {
            Name = name,
            UseStructuredContent = true,
            OutputSchema = schema is null ? null : JsonElement.Parse(schema),
        });

    private void RewriteResponse(Action<JsonObject> rewrite)
    {
        McpServerBuilder.WithMessageFilters(filters => filters.AddOutgoingFilter(next => async (context, cancellationToken) =>
        {
            if (context.JsonRpcMessage is JsonRpcResponse { Result: JsonObject body } && body.ContainsKey("resultSchema"))
            {
                rewrite(body);
            }
            await next(context, cancellationToken);
        }));
    }

    [Theory]
    [InlineData(null, March)]
    [InlineData(March, March)]
    [InlineData(July, July)]
    [InlineData(Legacy, Legacy)]
    public async Task OneValueHandlerServesEachRevision(string? pin, string revision)
    {
        int calls = 0, formats = 0;
        Serve(McpServerTool.Create(() => { calls++; return new[] { 0, 1 }; }, new()
        {
            Name = "numbers",
            UseStructuredContent = true,
            SerializerOptions = new JsonSerializerOptions { TypeInfoResolver = new DefaultJsonTypeInfoResolver() },
            LegacyContentFormatter = value =>
            {
                formats++;
                Assert.Equal(JsonValueKind.Array, value.ValueKind);
                return [new TextContentBlock { Text = "two numbers" }];
            },
        }), McpServerTool.Create(() => "legacy text", new() { Name = "text" }));

        await using var client = await CreateMcpClientForServer(new() { ProtocolVersion = pin });
        Assert.Equal(revision, client.NegotiatedProtocolVersion);
        var list = await client.ListToolsAsync(cancellationToken: Token);
        Assert.Equal(revision != March, list.Any(t => t.Name == "text"));
        var schema = list.Single(t => t.Name == "numbers").ProtocolTool.OutputSchema!.Value;
        if (revision == Legacy)
        {
            Assert.Equal("object", schema.GetProperty("type").GetString());
            schema = schema.GetProperty("properties").GetProperty("result");
        }
        Assert.Contains("array", schema.GetProperty("type").GetRawText(), StringComparison.Ordinal);

        var value = await client.CallToolValueAsync("numbers", cancellationToken: Token);
        Assert.Equal("[0,1]", (revision == Legacy ? value.GetProperty("result") : value).GetRawText());
        Assert.Equal(1, calls);
        Assert.Equal(revision == March ? 0 : 1, formats);
        if (revision == March)
        {
            var envelope = await client.CallToolTypedAsync("numbers", cancellationToken: Token);
            Assert.True(JsonElement.DeepEquals(schema, envelope.ResultSchema));
            Assert.Equal("complete", envelope.ResultType);
            Assert.Equal(0, formats);
        }
        else
        {
            await Assert.ThrowsAsync<McpException>(() => client.CallToolTypedAsync("numbers", cancellationToken: Token).AsTask());
            Assert.Equal(1, calls);
            var presentation = await client.CallToolAsync("numbers", cancellationToken: Token);
            Assert.Equal("two numbers", Assert.IsType<TextContentBlock>(Assert.Single(presentation.Content)).Text);
            Assert.Equal("legacy text", await client.CallToolValueAsync<string>("text", cancellationToken: Token));
        }
    }

    [Fact]
    public async Task ExplicitJsonNullTakesPrecedenceOverTextButMissingStructuredContentUsesText()
    {
        Serve(Tool(() => JsonElement.Parse("null"), """{"type":"null"}"""),
            Tool(() => (string?)null, """{"type":"null"}""", "clrNull"),
            McpServerTool.Create(() => "null", new() { Name = "text" }));
        await using var client = await CreateMcpClientForServer(new() { ProtocolVersion = July });
        var value = await client.CallToolValueAsync("test", cancellationToken: Token);
        Assert.Equal(JsonValueKind.Null, value.ValueKind);
        Assert.Equal(JsonValueKind.Null, (await client.CallToolValueAsync("clrNull", cancellationToken: Token)).ValueKind);
        Assert.Equal("null", await client.CallToolValueAsync<string>("text", cancellationToken: Token));
    }

    [Fact]
    public async Task AutoDiscoversMarchOnlyAndRequiresExplicitServerSupport()
    {
        ServiceCollection.Configure<McpServerOptions>(o => o.ProtocolVersion = March);
        McpServerBuilder.WithTools([Tool(() => false)]);
        StartServer();
        await using var client = await CreateMcpClientForServer();
        Assert.Equal(March, client.NegotiatedProtocolVersion);
        Assert.False(await client.CallToolValueAsync<bool>("test", cancellationToken: Token));
    }

    [Fact]
    public async Task MarchPinFailsBeforeDispatchOnReleasedServer()
    {
        int calls = 0;
        McpServerBuilder.WithTools([Tool(() => ++calls)]);
        StartServer();
        await Assert.ThrowsAnyAsync<McpException>(() => CreateMcpClientForServer(new() { ProtocolVersion = March }));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task HostGetsDynamicSchemaAndMetadataWhileProgramAndChatGetOnlyTheValue()
    {
        const string log = "Build failed.\nMissing file: main.ts";
        Serve(Tool(() => new TypedToolResult
        {
            Result = JsonElement.Parse("[]"),
            ResultSchema = JsonElement.Parse("""{"type":"array","items":{"type":"integer"}}"""),
            Meta = new JsonObject { ["private"] = "secret" },
        }), Tool(() => log, name: "log"), Tool(() => (string?)null, """{"type":"null"}""", "nothing"));
        await using var client = await CreateMcpClientForServer();
        var host = await client.CallToolTypedAsync("test", cancellationToken: Token);
        Assert.Equal("secret", host.Meta!["private"]!.GetValue<string>());
        var (value, schema) = await client.CallToolValueWithSchemaAsync("test", cancellationToken: Token);
        Assert.Equal(0, value.GetArrayLength());
        Assert.Equal("integer", schema.GetProperty("items").GetProperty("type").GetString());
        Assert.Equal(JsonValueKind.Null, (await client.CallToolValueAsync("nothing", cancellationToken: Token)).ValueKind);
        Assert.Equal(log, await client.CallToolValueAsync<string>("log", cancellationToken: Token));
        var tool = (await client.ListToolsAsync(cancellationToken: Token)).Single(t => t.Name == "test");
        var model = Assert.IsType<AIContent[]>(await tool.InvokeAsync(cancellationToken: Token));
        Assert.Equal("[]", Assert.IsType<TextContent>(Assert.Single(model)).Text);
    }

    [Fact]
    public async Task NarrowUnionAndHandleExecutionErrorsSeparately()
    {
        int calls = 0;
        Serve(Tool((bool fail) =>
        {
            calls++;
            return fail ? throw new McpException("Rejected") : 0;
        }, """{"oneOf":[{"type":"null"},{"type":"integer"}]}"""));
        await using var client = await CreateMcpClientForServer();
        var result = await client.CallToolTypedAsync("test", new Dictionary<string, object?> { ["fail"] = false }, cancellationToken: Token);
        Assert.Equal(0, result.Result.GetInt32());
        Assert.Equal("integer", result.ResultSchema.GetProperty("type").GetString());
        var invalid = await client.CallToolTypedAsync("test", new Dictionary<string, object?> { ["fail"] = "false" }, cancellationToken: Token);
        Assert.True(invalid.IsError);
        Assert.Equal("string", invalid.ResultSchema.GetProperty("type").GetString());
        Assert.Equal(1, calls);
        var ex = await Assert.ThrowsAsync<McpToolException>(() => client.CallToolValueAsync("test",
            new Dictionary<string, object?> { ["fail"] = true }, cancellationToken: Token).AsTask());
        Assert.Contains("Rejected", ex.Message, StringComparison.Ordinal);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(March)]
    [InlineData(July)]
    [InlineData(Legacy)]
    public async Task BuiltInsAreOfflineAndEarlierSchemasAreSelfContained(string revision)
    {
        const string schema = """{"type":"array","items":{"$ref":"urn:mcp:content-block"}}""";
        var tool = Tool(() => JsonElement.Parse("""
            [{"type":"image","mimeType":"image/png","data":"YQ==","annotations":{"priority":0.5,"audience":["user"]},"_meta":{"ui":true}},
             {"type":"resource","resource":{"uri":"file:///report","text":"x","_meta":{"ui":true}}}]
            """), schema);
        tool.ProtocolTool.InputSchema = JsonElement.Parse("""{"type":"object","properties":{"audio":{"$ref":"urn:mcp:audio"}}}""");
        Serve(tool);
        await using var client = await CreateMcpClientForServer(new() { ProtocolVersion = revision });
        var definition = Assert.Single(await client.ListToolsAsync(cancellationToken: Token)).ProtocolTool;
        if (revision != March)
        {
            Assert.DoesNotContain("urn:mcp:", definition.InputSchema.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain("urn:mcp:", definition.OutputSchema!.Value.GetRawText(), StringComparison.Ordinal);
            Assert.Contains("urn:mcp:", tool.ProtocolTool.OutputSchema!.Value.GetRawText(), StringComparison.Ordinal);
            return;
        }
        var host = await client.CallToolTypedAsync("test", cancellationToken: Token);
        Assert.True(host.Result[0].TryGetProperty("_meta", out _));
        var value = await client.CallToolValueAsync("test", cancellationToken: Token);
        Assert.DoesNotContain("_meta", value.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("audience", value.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(0.5, value[0].GetProperty("annotations").GetProperty("priority").GetDouble());
        var presentation = await client.CallToolAsync("test", cancellationToken: Token);
        Assert.IsType<ImageContentBlock>(presentation.Content[1]);
        Assert.IsType<EmbeddedResourceBlock>(presentation.Content[2]);
        Assert.DoesNotContain("YQ==", Assert.IsType<TextContentBlock>(presentation.Content[0]).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeclaredCustomItemsRemainDataForProgramsAndChat()
    {
        const string schema = """
            {"type":"array","items":{"anyOf":[
                {"$ref":"urn:mcp:content-block"},
                {"type":"object","properties":{"type":{"const":"example/chart"}},"required":["type"]}
            ]}}
            """;
        var items = JsonElement.Parse("""["Summary",{"type":"example/chart","values":[1,2]}]""");
        Serve(Tool(() => items, schema));
        await using var client = await CreateMcpClientForServer();
        Assert.True(JsonElement.DeepEquals(items, await client.CallToolValueAsync("test", cancellationToken: Token)));
        var chat = await client.CallToolAsync("test", cancellationToken: Token);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(chat.Content));
        Assert.True(JsonElement.DeepEquals(items, JsonElement.Parse(text.Text)));
    }

    [Fact]
    public async Task RejectsInvalidMediaAtSchemaIdentifiedPathsBeforeProgramDelivery()
    {
        RewriteResponse(body => body["result"]!["data"] = "invalid!");
        Serve(Tool(() => JsonElement.Parse("""{"type":"image","mimeType":"image/png","data":"YQ=="}"""),
            """{"$ref":"urn:mcp:image"}"""));
        await using var client = await CreateMcpClientForServer();
        await Assert.ThrowsAsync<McpException>(() => client.CallToolValueAsync("test", cancellationToken: Token).AsTask());
    }

    [Fact]
    public async Task MissingDiscriminatorDefaultsToComplete()
    {
        RewriteResponse(body => body.Remove("resultType"));
        Serve(Tool(() => 42));
        await using var client = await CreateMcpClientForServer();
        Assert.Equal(42, await client.CallToolValueAsync<int>("test", cancellationToken: Token));
    }

    [Fact]
    public async Task RejectsAmbiguousDiscoveryBeforeDispatchAndDoesNotCacheTheFirstPage()
    {
        int pages = 0, calls = 0;
        ServiceCollection.Configure<McpServerOptions>(o => o.ProtocolVersion = March);
        McpServerBuilder.WithListToolsHandler((request, _) =>
        {
            pages++;
            var first = request.Params.Cursor is null;
            return new ValueTask<ListToolsResult>(new ListToolsResult
            {
                Tools = [new Tool { Name = "test", OutputSchema = JsonElement.Parse(first ? """{"type":"integer"}""" : """{"type":"string"}""") }],
                NextCursor = first ? "next" : null,
            });
        }).WithCallToolHandler((_, _) =>
        {
            calls++;
            return new ValueTask<CallToolResult>(new CallToolResult { StructuredContent = JsonElement.Parse("1") });
        });
        StartServer();
        await using var client = await CreateMcpClientForServer();
        for (int i = 0; i < 2; i++)
        {
            await Assert.ThrowsAsync<McpException>(() => client.CallToolValueAsync("test", cancellationToken: Token).AsTask());
        }
        Assert.Equal(4, pages);
        Assert.Equal(0, calls);
        var entry = new Tool { Name = "test", OutputSchema = JsonElement.Parse("{}") };
        Assert.Throws<ArgumentException>(() => client.AddKnownTools([entry, entry]));
    }

    [Fact]
    public async Task PinsDiscoveryAcrossMutableDefinitionsAndInputRounds()
    {
        int rounds = 0;
        var replacement = new Tool { Name = "test", OutputSchema = JsonElement.Parse("""{"type":"string"}""") };
        Action? onPause = null;
        Serve(Tool((RequestContext<CallToolRequestParams> request) =>
        {
            rounds++;
            if (request.Params.RequestState is null)
            {
                onPause!();
                throw new InputRequiredException(requestState: "continue");
            }
            return 42;
        }));
        await using var client = await CreateMcpClientForServer();
        var listed = Assert.Single(await client.ListToolsAsync(cancellationToken: Token));
        listed.ProtocolTool.OutputSchema = replacement.OutputSchema;
        onPause = () => client.AddKnownTools([replacement]);
        Assert.Equal(42, await client.CallToolValueAsync<int>("test", cancellationToken: Token));
        Assert.Equal(2, rounds);

        // The next invocation uses the replacement schema and rejects the numeric reply exactly once.
        await Assert.ThrowsAsync<McpException>(() => client.CallToolValueAsync("test", cancellationToken: Token).AsTask());
        Assert.Equal(4, rounds);
    }

    [Fact]
    public async Task LocalLimitsNeverTruncateOrReplay()
    {
        int calls = 0;
        Serve(Tool(() => { calls++; return JsonElement.Parse("[0,1]"); }, """{"type":"array"}"""));
        await using var client = await CreateMcpClientForServer(new() { ToolResultLimits = new() { MaxResultNodes = 2 } });
        await Assert.ThrowsAsync<McpToolResultLimitException>(() => client.CallToolValueAsync("test", cancellationToken: Token).AsTask());
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task SchemaBudgetsApplyToLiteralsBeforeInvocation()
    {
        int calls = 0;
        Serve(Tool(() => ++calls, """{"enum":[1,2,3,4,5,6,7,8,9,10]}"""));
        await using var client = await CreateMcpClientForServer(new() { ToolResultLimits = new() { MaxSchemaNodes = 10 } });
        await Assert.ThrowsAsync<McpToolResultLimitException>(() => client.CallToolValueAsync("test", cancellationToken: Token).AsTask());
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task ValidatesPatternAndPatternProperties()
    {
        Serve(Tool(() => JsonElement.Parse("""{"x-foo":"abc"}"""),
            """{"type":"object","patternProperties":{"^x-":{"pattern":"^[a-z]+$"}},"additionalProperties":false}"""));
        await using var client = await CreateMcpClientForServer();
        var value = await client.CallToolValueAsync("test", cancellationToken: Token);
        Assert.Equal("abc", value.GetProperty("x-foo").GetString());
    }

    [Fact]
    public async Task RuntimeCanReferencePinnedSchemaFragmentsAndUnreachableExamplesAreData()
    {
        Serve(Tool(() => new TypedToolResult
        {
            Result = JsonElement.Parse("42"),
            ResultSchema = JsonElement.Parse("""{"$ref":"urn:example:rows#/$defs/id"}"""),
        }, """{"$id":"urn:example:rows","$defs":{"id":{"type":"integer"}},"$ref":"#/$defs/id","examples":[{"$ref":"not-a-schema"}]}"""));
        await using var client = await CreateMcpClientForServer();
        Assert.Equal(42, await client.CallToolValueAsync<int>("test", cancellationToken: Token));
    }

    [Theory]
    [InlineData("""{"result":"bad","resultSchema":{"type":"string"}}""")]
    [InlineData("""{"resultSchema":{"type":"string"}}""")]
    [InlineData("""{"resultSchema":{"$ref":"#"}}""")]
    [InlineData("""{"resultSchema":{"$ref":"https://example.org/external"}}""")]
    [InlineData("""{"resultSchema":{"$defs":{"unused":{"$ref":"#/$defs/missing"}}}}""")]
    [InlineData("""{"resultSchema":{"$defs":{"bad":{"$id":"urn:mcp:image"}}}}""")]
    [InlineData("""{"resultSchema":{"$id":"urn:example:value","type":"number"}}""")]
    [InlineData("""{"resultSchema":false}""")]
    [InlineData("""{"content":[]}""")]
    [InlineData("""{"resultType":null}""")]
    [InlineData("""{"resultType":42}""")]
    [InlineData("""{"resultType":"input_required","requestState":"again"}""")]
    [InlineData("""{"requestState":"again"}""")]
    [InlineData("""{"structuredContent":{}}""")]
    [InlineData("""{"annotations":{"audience":["assistant"]}}""")]
    [InlineData("""{"annotations":null}""")]
    [InlineData("""{"isError":true,"result":"bad","resultSchema":{"type":"string","title":"extra"}}""")]
    [InlineData("""{"isError":true}""")]
    public async Task RejectsInvalidRepliesWithoutReplay(string patch)
    {
        int calls = 0;
        RewriteResponse(body =>
        {
            foreach (var field in JsonNode.Parse(patch)!.AsObject())
            {
                body[field.Key] = field.Value?.DeepClone();
            }
        });
        Serve(Tool(() => ++calls, """{"$id":"urn:example:value","type":"integer"}"""));
        await using var client = await CreateMcpClientForServer();
        await Assert.ThrowsAnyAsync<McpException>(() => client.CallToolValueAsync("test", cancellationToken: Token).AsTask());
        Assert.Equal(1, calls);
    }
}
