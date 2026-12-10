using Schuly.Domain.Mcp;
using Schuly.Infrastructure.Mcp;

namespace Schuly.API.ApiKeys
{
    /// <summary>
    /// Opts an endpoint in to being called with a user API key, and names the area and level the key needs (the same <see cref="McpArea"/> and
    /// <see cref="McpAccessLevel"/> as the MCP tools). An endpoint without it answers 403 to a key: keys are default-deny. Several attributes on one action
    /// all have to be satisfied. The public OpenAPI document is generated from this attribute, so it lists exactly what a key may call.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
    public sealed class ApiKeyAccessAttribute(McpArea area, McpAccessLevel level) : Attribute
    {
        public McpArea Area { get; } = area;
        public McpAccessLevel Level { get; } = level;

        public string Scope => McpScopes.For(Area, Level);
    }
}
