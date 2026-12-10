using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Schuly.Infrastructure.Mcp;
using Schuly.Infrastructure.Services;

namespace Schuly.API.ApiKeys
{
    /// <summary>
    /// Authenticates a user API key on <c>/api</c>. The principal carries the owner as <c>sub</c>, <c>schuly_auth=api_key</c>, the key's id and the scopes its current
    /// permissions amount to (read from the key on every request), and deliberately no role and no email.
    /// </summary>
    public sealed class ApiKeyAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, McpApiKeyService apiKeys) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "SchulyApiKey";
        public const string AuthClaim = "schuly_auth";
        public const string AuthKind = "api_key";
        public const string KeyIdClaim = "schuly_key_id";
        public const string UserIdClaim = "schuly_user_id";

        protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var token = BearerToken(Request);
            if (!McpSecrets.IsApiKey(token))
                return AuthenticateResult.NoResult();

            var caller = await apiKeys.ValidateAsync(token!, Context.RequestAborted);
            if (caller?.ApiKeyId is not { } keyId)
                return AuthenticateResult.Fail("The API key is invalid, expired or revoked.");

            if (Context.RequestServices.GetService<IUserService>() is { } users)
                await users.TouchLastSeenAsync(caller.ExternalId, null, Context.RequestAborted);

            var claims = new List<Claim> { new("sub", caller.ExternalId), new(AuthClaim, AuthKind), new(KeyIdClaim, keyId.ToString()), new(UserIdClaim, caller.ApplicationUserId.ToString()) };
            claims.AddRange(McpScopes.Granted(caller.Permissions).Select(scope => new Claim(McpScopes.ClaimType, scope)));
            var identity = new ClaimsIdentity(claims, SchemeName, "sub", ClaimTypes.Role);
            return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
        }

        public static string? BearerToken(HttpRequest request)
        {
            string? header = request.Headers.Authorization;
            return !string.IsNullOrEmpty(header) && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header["Bearer ".Length..].Trim() : null;
        }
    }
}
