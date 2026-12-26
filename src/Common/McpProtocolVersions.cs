namespace ModelContextProtocol.Protocol;

/// <summary>
/// Internal helpers for MCP protocol revision strings and protocol-era behavior gates.
/// </summary>
internal static class McpProtocolVersions
{
    /// <summary>The planned revision with typed tool results (SEP-3676).</summary>
    public const string March2027ProtocolVersion = "2027-03-30";

    /// <summary>
    /// The 2026-07-28 MCP protocol revision (SEP-2575 + SEP-2567). It removed the <c>initialize</c>
    /// handshake and <c>Mcp-Session-Id</c>, so Streamable HTTP no longer has sessions; it also enabled
    /// MRTR (SEP-2322) and made the standard MCP request headers (<c>Mcp-Method</c>, <c>Mcp-Name</c>)
    /// required. Behaviors that began at this revision are gated by ordinal-comparing the per-request
    /// version against it (see <see cref="IsJuly2026OrLaterProtocolVersion"/>), so it underpins the more
    /// semantically named helpers. Clients use this revision for their initial discovery probe.
    /// </summary>
    public const string July2026ProtocolVersion = "2026-07-28";

    /// <summary>
    /// The 2025-11-25 MCP protocol revision: the latest revision that still supports Streamable HTTP
    /// sessions (the <c>initialize</c> handshake and <c>Mcp-Session-Id</c>); newer revisions remove them.
    /// It is the default version for the <c>initialize</c> and session-resume code paths, and the version
    /// the server advertises when a peer requests an unsupported version on the initialize handshake.
    /// </summary>
    public const string November2025ProtocolVersion = "2025-11-25";

    /// <summary>The 2025-06-18 MCP protocol revision.</summary>
    public const string June2025ProtocolVersion = "2025-06-18";

    /// <summary>The 2025-03-26 MCP protocol revision.</summary>
    public const string March2025ProtocolVersion = "2025-03-26";

    /// <summary>The 2024-11-05 MCP protocol revision.</summary>
    public const string November2024ProtocolVersion = "2024-11-05";

    /// <summary>
    /// Protocol versions that still use the <c>initialize</c> handshake.
    /// </summary>
    internal static readonly string[] InitializeHandshakeProtocolVersions =
    [
        November2024ProtocolVersion,
        March2025ProtocolVersion,
        June2025ProtocolVersion,
        November2025ProtocolVersion,
    ];

    /// <summary>
    /// Protocol versions that use per-request metadata instead of the <c>initialize</c> handshake.
    /// </summary>
    internal static readonly string[] PerRequestMetadataProtocolVersions =
    [
        July2026ProtocolVersion,
        March2027ProtocolVersion,
    ];

    // Existing servers must be able to review their tools before publishing structured values to programs.
    private static readonly string[] s_defaultServerVersions = [.. InitializeHandshakeProtocolVersions, July2026ProtocolVersion];

    /// <summary>
    /// All protocol versions supported by this implementation.
    /// </summary>
    internal static readonly string[] SupportedProtocolVersions =
    [
        .. InitializeHandshakeProtocolVersions,
        .. PerRequestMetadataProtocolVersions,
    ];

    /// <summary>
    /// Returns <see langword="true"/> if the given protocol version is <see cref="July2026ProtocolVersion"/>
    /// or later, the revision that removed the <c>initialize</c> handshake and Streamable HTTP sessions.
    /// Protocol versions are ISO-8601 dates, so an ordinal comparison orders them chronologically.
    /// </summary>
    internal static bool IsJuly2026OrLaterProtocolVersion(string? protocolVersion)
        => !string.IsNullOrEmpty(protocolVersion)
            && StringComparer.Ordinal.Compare(protocolVersion, July2026ProtocolVersion) >= 0;

    /// <summary>
    /// Returns <see langword="true"/> if the given protocol version is supported by this implementation.
    /// </summary>
    internal static bool IsSupportedProtocolVersion(string? protocolVersion)
        => protocolVersion is not null && SupportedProtocolVersions.Contains(protocolVersion);

    /// <summary>Share the same revision selection between discovery, request handling and HTTP header checks.</summary>
    internal static string[] GetServerVersions(string? pinnedVersion, IReadOnlyList<string>? versions)
    {
        if (pinnedVersion is not null && versions is not null)
        {
            throw new McpException("Specify either ProtocolVersion or SupportedProtocolVersions.");
        }

        if (pinnedVersion is not null)
        {
            versions = [pinnedVersion];
        }
        if (versions is null)
        {
            return s_defaultServerVersions;
        }
        if (versions.Count == 0)
        {
            throw new McpException("SupportedProtocolVersions must contain at least one version.");
        }

        var snapshot = versions.Distinct(StringComparer.Ordinal).ToArray();
        foreach (string version in snapshot)
        {
            if (!IsSupportedProtocolVersion(version))
            {
                throw new McpException(
                    $"Unsupported server protocol version '{version}'. Supported protocol versions: " +
                    string.Join(", ", SupportedProtocolVersions) + ".");
            }
        }
        return snapshot;
    }

    /// <summary>Only the adopting revision uses the typed tool wire contract.</summary>
    internal static bool UsesTypedToolResults(string? protocolVersion)
        => protocolVersion == March2027ProtocolVersion;

    /// <summary>
    /// Returns <see langword="true"/> if the given protocol version is available through the
    /// <c>initialize</c> handshake.
    /// </summary>
    internal static bool SupportsInitializeHandshake(string? protocolVersion)
        => protocolVersion is not null && InitializeHandshakeProtocolVersions.Contains(protocolVersion);

    /// <summary>
    /// Returns <see langword="true"/> if the given protocol version requires the handshake-free
    /// per-request metadata path.
    /// </summary>
    internal static bool RequiresPerRequestMetadata(string? protocolVersion)
        => IsJuly2026OrLaterProtocolVersion(protocolVersion);

    /// <summary>
    /// Returns <see langword="true"/> if the given protocol version requires standard MCP request headers
    /// (<c>Mcp-Method</c>, <c>Mcp-Name</c>).
    /// </summary>
    internal static bool RequiresStandardHeaders(string? protocolVersion)
        => RequiresPerRequestMetadata(protocolVersion);

    /// <summary>
    /// Returns <see langword="true"/> if the given protocol version supports Streamable HTTP sessions.
    /// </summary>
    internal static bool SupportsHttpSessions(string? protocolVersion)
        => !RequiresPerRequestMetadata(protocolVersion);

    /// <summary>
    /// Returns <see langword="true"/> if the negotiated protocol version reports unresolvable
    /// resource URIs with the standard JSON-RPC <see cref="McpErrorCode.InvalidParams"/> (-32602)
    /// rather than the legacy <see cref="McpErrorCode.ResourceNotFound"/> (-32002).
    /// </summary>
    internal static bool UseInvalidParamsForMissingResource(string? protocolVersion)
        => IsJuly2026OrLaterProtocolVersion(protocolVersion);
}
