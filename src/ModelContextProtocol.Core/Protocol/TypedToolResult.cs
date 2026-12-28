using System.Text.Json;
using System.Text.Json.Serialization;

namespace ModelContextProtocol.Protocol;

/// <summary>
/// A completed SEP-3676 tool invocation. Keep the envelope, including <see cref="Result.Meta"/>,
/// in the host. Use <see cref="Client.McpClient.CallToolValueAsync(string, IReadOnlyDictionary{string, object}, RequestOptions, CancellationToken)"/> for program delivery.
/// </summary>
public sealed class TypedToolResult : Result
{
    /// <summary>Gets or sets the native JSON value, including JSON null, or the execution error string.</summary>
    [JsonPropertyName("result")]
    public required JsonElement Result { get; set; }

    /// <summary>Gets or sets the JSON Schema 2020-12 document for this invocation.</summary>
    [JsonPropertyName("resultSchema")]
    public required JsonElement ResultSchema { get; set; }

    /// <summary>Gets or sets whether the tool reported an execution failure.</summary>
    [JsonPropertyName("isError")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? IsError { get; set; }
}
