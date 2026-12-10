namespace Schuly.Domain.Mcp
{
    public enum McpSurface
    {
        Mcp = 0,
        Rest = 1,
    }

    /// <summary>One tool call by a connection: which tool, when, and whether its permissions allowed it. Never the arguments or the result.</summary>
    public class McpActivity : Base
    {
        public Guid ApplicationUserId { get; set; }
        public ApplicationUser? ApplicationUser { get; set; }

        public Guid? McpGrantId { get; set; }
        public Guid? McpApiKeyId { get; set; }

        /// <summary>The tool name for <see cref="McpSurface.Mcp"/>; for <see cref="McpSurface.Rest"/> the route template.</summary>
        public required string ToolName { get; set; }
        public bool Allowed { get; set; }

        public McpSurface Surface { get; set; } = McpSurface.Mcp;

        /// <summary>REST only: the HTTP method.</summary>
        public string? Method { get; set; }

        /// <summary>REST only: the route template (<c>api/Exams/search</c>), never the raw path or query string.</summary>
        public string? RoutePattern { get; set; }

        /// <summary>REST only: the response status the request ended with.</summary>
        public int? StatusCode { get; set; }
    }
}
