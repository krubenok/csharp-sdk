namespace ModelContextProtocol;

/// <summary>
/// Limits for SEP-3676 schema validation. These are local resource policies and do not change the wire format.
/// </summary>
/// <remarks>
/// Result size limits are opt-in. An exceeded limit throws <see cref="McpToolResultLimitException"/>
/// before delivery. Accepted values are never truncated. Configure message byte limits on the transport.
/// </remarks>
public sealed class McpToolResultLimits
{
    /// <summary>Gets or sets the maximum JSON nesting depth, subject to the serializer's own depth limit.</summary>
    public int MaxDepth { get; set; } = 64;

    /// <summary>Gets or sets the maximum number of nodes in one schema.</summary>
    public int MaxSchemaNodes { get; set; } = 10_000;

    /// <summary>Gets or sets the maximum number of characters in one schema.</summary>
    public int MaxSchemaCharacters { get; set; } = 4_000_000;

    /// <summary>Gets or sets the maximum number of characters in a regular expression.</summary>
    public int MaxPatternCharacters { get; set; } = 1_024;

    /// <summary>Gets or sets the time limit for each regular expression match during validation.</summary>
    public TimeSpan PatternMatchTimeout { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Gets or sets the maximum node count of a result, or <see langword="null"/> for no limit.</summary>
    public int? MaxResultNodes { get; set; }

    /// <summary>Gets or sets the maximum JSON length of a result in characters, or <see langword="null"/> for no limit.</summary>
    public int? MaxResultCharacters { get; set; }

    /// <summary>Gets or sets the decoded media byte budget per result, or <see langword="null"/> for no limit.</summary>
    public long? MaxMediaBytes { get; set; }
}

/// <summary>Indicates that local resource policy prevented validation of a tool definition or result.</summary>
public sealed class McpToolResultLimitException : McpException
{
    internal McpToolResultLimitException(string limit)
        : base($"Tool result validation exceeded the local {limit} limit.")
    {
    }
}
