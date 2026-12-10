using Schuly.Domain.Mcp;

namespace Schuly.Application.Dtos
{
    /// <summary>What the consent screen shows about an app asking for access.</summary>
    public record McpAuthorizationRequestDto(bool Valid, string? Error, string? ErrorDescription, string? ClientName, string? ClientUri, string? ClientUriHost, string? RedirectHost, IReadOnlyList<string> RedirectHosts, string? ClientIdHost, string? LogoDataUri, McpPermissionSet Requested, string? RedirectUrl);

    /// <summary>Where the browser goes after the user approved or denied: back to the app, with a code or an error.</summary>
    public record McpAuthorizationDecisionDto(string RedirectUrl);

    public record McpConnectionDto(Guid Id, string ClientName, string? ClientUri, IReadOnlyList<string> RedirectHosts, McpPermissionSet Permissions, DateTime CreatedAt, DateTime? LastUsedAt, string? ClientIdHost = null);

    public record McpApiKeyDto(Guid Id, string Name, string Prefix, McpPermissionSet Permissions, DateTime CreatedAt, DateTime? ExpiresAt, DateTime? LastUsedAt, IReadOnlyList<string> Surfaces, IReadOnlyList<string> Scopes);

    /// <summary>A new key. <see cref="Secret"/> is returned this once and never stored.</summary>
    public record CreatedMcpApiKeyDto(McpApiKeyDto Key, string Secret);

    /// <summary>One recorded call. For <c>Surface</c> "mcp" <c>ToolName</c> is the tool; for "rest" it is the route template and <c>Method</c>, <c>RoutePattern</c> and <c>StatusCode</c> are set.</summary>
    public record McpActivityDto(string ToolName, bool Allowed, DateTime At, string Surface = "mcp", string? Method = null, string? RoutePattern = null, int? StatusCode = null);

    /// <summary>The parameters of an OAuth authorization request, passed through from /oauth/authorize to the consent page and back.</summary>
    public record McpAuthorizationParameters(string? ResponseType, string? ClientId, string? RedirectUri, string? Scope, string? State, string? CodeChallenge, string? CodeChallengeMethod, string? Resource);
}
