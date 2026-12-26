namespace ModelContextProtocol;

/// <summary>
/// Indicates a tool execution failure reported by the server when requesting a program value.
/// Protocol and validation failures are reported separately.
/// </summary>
public sealed class McpToolException : McpException
{
    /// <summary>Initializes the exception with the tool's error message.</summary>
    public McpToolException(string message) : base(message)
    {
    }
}
