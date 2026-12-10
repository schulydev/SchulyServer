namespace Schuly.Domain.Mcp
{
    /// <summary>
    /// An OAuth client identified by a client ID metadata document: <see cref="ClientId"/> is the https URL the document is served from. This row is a snapshot of
    /// that document taken when a user approved the app; the document itself is the source of truth and is refetched when its cache lifetime ends. Public clients only.
    /// </summary>
    public class McpOAuthClient : Base
    {
        public required string ClientId { get; set; }
        public required string ClientName { get; set; }
        public List<string> RedirectUris { get; set; } = [];
        public string? ClientUri { get; set; }
        public string? LogoUri { get; set; }
        public DateTime? MetadataFetchedAt { get; set; }
        public DateTime? MetadataExpiresAt { get; set; }
    }
}
