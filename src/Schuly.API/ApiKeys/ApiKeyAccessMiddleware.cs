using Microsoft.AspNetCore.Routing;
using Schuly.Infrastructure.Mcp;

namespace Schuly.API.ApiKeys
{
    /// <summary>
    /// Runs after authorization. For a request authenticated with an API key it refuses (403) every endpoint that has no <see cref="ApiKeyAccessAttribute"/> or whose
    /// scopes the key's current permissions do not cover, then records the call (method, route template, status; nothing else) in the key's activity.
    /// Requests authenticated any other way pass untouched.
    /// </summary>
    public sealed class ApiKeyAccessMiddleware(RequestDelegate next)
    {
        public async Task InvokeAsync(HttpContext context, McpActivityLog activity)
        {
            var user = context.User;
            if (!user.HasClaim(ApiKeyAuthenticationHandler.AuthClaim, ApiKeyAuthenticationHandler.AuthKind))
            {
                await next(context);
                return;
            }

            var endpoint = context.GetEndpoint();
            var required = endpoint?.Metadata.GetOrderedMetadata<ApiKeyAccessAttribute>() ?? [];
            var allowed = required.Count > 0 && required.All(a => user.HasClaim(McpScopes.ClaimType, a.Scope));
            if (allowed)
            {
                await next(context);
            }
            else
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new { message = required.Count == 0 ? "API keys cannot call this endpoint." : "This API key does not have the permission this endpoint needs." });
            }

            if (Guid.TryParse(user.FindFirst(ApiKeyAuthenticationHandler.KeyIdClaim)?.Value, out var keyId) && Guid.TryParse(user.FindFirst(ApiKeyAuthenticationHandler.UserIdClaim)?.Value, out var userId))
            {
                try
                {
                    await activity.RecordRestAsync(userId, keyId, context.Request.Method, (endpoint as RouteEndpoint)?.RoutePattern.RawText, context.Response.StatusCode, allowed, CancellationToken.None);
                }
                catch (Exception)
                {
                    // The audit trail is best effort; the response is already decided.
                }
            }
        }
    }
}
