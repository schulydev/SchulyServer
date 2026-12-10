using System.Text.Json.Serialization;
using Schuly.Domain.Mcp;

namespace Schuly.Infrastructure.Mcp
{
    public class McpOAuthOptions
    {
        public const string SectionName = "Mcp";

        /// <summary>Public origin of this server (for example https://app.schuly.dev). When empty it is taken from the request, which the forwarded-headers setup makes correct behind the proxy.</summary>
        public string? PublicUrl { get; set; }

        /// <summary>How long an API key lasts when the request names no expiry.</summary>
        public TimeSpan DefaultApiKeyLifetime { get; set; } = TimeSpan.FromDays(90);

        /// <summary>Browser origins besides this server's own that may call /mcp. Empty by default: desktop and CLI clients send no Origin at all.</summary>
        public List<string> AllowedOrigins { get; set; } = [];

        public TimeSpan AccessTokenLifetime { get; set; } = TimeSpan.FromMinutes(15);
        public TimeSpan RefreshTokenLifetime { get; set; } = TimeSpan.FromDays(30);
        public TimeSpan CodeLifetime { get; set; } = TimeSpan.FromSeconds(60);
        public int MaxApiKeysPerUser { get; set; } = 20;

        /// <summary>Client metadata documents are fetched from URLs anyone can name, so lookups that miss the cache are capped per caller address and per client_id URL (never per host, so one noisy host path cannot block its real clients).</summary>
        public int MaxMetadataFetchesPerIpPerMinute { get; set; } = 20;

        public int MaxMetadataFetchesPerClientPerMinute { get; set; } = 6;

        /// <summary>Failed fetches per target host and minute after which new clients on that host are refused for the rest of the minute. Clients with a good copy are exempt.</summary>
        public int MaxMetadataFailuresPerHostPerMinute { get; set; } = 30;
    }

    /// <summary>The query of an authorization request, exactly as the client sent it.</summary>
    public record AuthorizationRequest(string? ResponseType, string? ClientId, string? RedirectUri, string? Scope, string? State, string? CodeChallenge, string? CodeChallengeMethod, string? Resource);

    public enum AuthorizationRequestStatus
    {
        Valid,

        /// <summary>The client or redirect URI cannot be trusted, so the user must not be sent anywhere: show the error instead.</summary>
        Fatal,

        /// <summary>The client is known and the redirect URI matches, so the error goes back to it.</summary>
        Redirect,
    }

    public record AuthorizationRequestCheck(AuthorizationRequestStatus Status, string? Error, string? ErrorDescription, string? ClientName, string? ClientUri, string? RedirectUri, McpPermissionSet Requested, string? Resource, IReadOnlyList<string>? ClientRedirectUris = null)
    {
        public static AuthorizationRequestCheck Fatal(string error, string description) => new(AuthorizationRequestStatus.Fatal, error, description, null, null, null, McpPermissionSet.None(), null);
    }

    public record TokenResponse([property: JsonPropertyName("access_token")] string AccessToken, [property: JsonPropertyName("token_type")] string TokenType, [property: JsonPropertyName("expires_in")] long ExpiresIn, [property: JsonPropertyName("refresh_token")] string? RefreshToken, [property: JsonPropertyName("scope")] string Scope);

    public record OAuthError(string Error, string Description);

    /// <summary>A failed client metadata lookup. <see cref="Upstream"/> is true only when the client's own host was at fault (5xx, 429, network, timeout), never when our rate limiter or failure budget said no.</summary>
    public record FetchError(string Error, string Description, bool Upstream) : OAuthError(Error, Description);

    /// <summary>Who a valid MCP credential belongs to and what it may do.</summary>
    public record McpCaller(Guid ApplicationUserId, string ExternalId, McpPermissionSet Permissions, string Kind, Guid? GrantId, Guid? ApiKeyId);

    public record McpGrantSummary(Guid Id, string ClientName, string? ClientUri, IReadOnlyList<string> RedirectHosts, McpPermissionSet Permissions, DateTime CreatedAt, DateTime? LastUsedAt, string? ClientIdHost = null);

    public record McpApiKeySummary(Guid Id, string Name, string Prefix, McpPermissionSet Permissions, DateTime CreatedAt, DateTime? ExpiresAt, DateTime? LastUsedAt);

    public record CreatedMcpApiKey(McpApiKeySummary Key, string Secret);

    public record McpActivityEntry(string ToolName, bool Allowed, DateTime At, McpSurface Surface = McpSurface.Mcp, string? Method = null, string? RoutePattern = null, int? StatusCode = null);
}
