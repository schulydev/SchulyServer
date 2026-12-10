using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Schuly.API.Email;
using Schuly.Infrastructure.Services;

namespace Schuly.API.ApiKeys
{
    public static class ApiKeyExtensions
    {
        /// <summary>The default scheme for <c>/api</c>: a bearer token with the API key prefix goes to the key handler, everything else to the sign-in JWT.</summary>
        public const string ApiScheme = "SchulyApi";

        public const int RequestsPerMinute = 120;

        public static IServiceCollection AddSchulyApiKeys(this IServiceCollection services)
        {
            services.AddAuthentication()
                .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(ApiKeyAuthenticationHandler.SchemeName, null)
                .AddPolicyScheme(ApiScheme, null, options => options.ForwardDefaultSelector = context => IsApiKeyRequest(context) ? ApiKeyAuthenticationHandler.SchemeName : JwtBearerDefaults.AuthenticationScheme);

            // After every other registration, so the sign-in layer's default does not win.
            services.PostConfigure<AuthenticationOptions>(options =>
            {
                options.DefaultScheme = ApiScheme;
                options.DefaultAuthenticateScheme = ApiScheme;
                options.DefaultChallengeScheme = ApiScheme;
            });

            services.AddSingleton<IApiKeyCreatedNotifier, SmtpApiKeyCreatedNotifier>();
            return services;
        }

        /// <summary>Goes right after <c>UseAuthorization</c>, so a JWT-only endpoint has already refused the key.</summary>
        public static WebApplication UseSchulyApiKeyAccess(this WebApplication app)
        {
            app.UseMiddleware<ApiKeyAccessMiddleware>();
            return app;
        }

        private static bool IsApiKeyRequest(HttpContext context) =>
            context.Request.Path.StartsWithSegments("/api") && Schuly.Infrastructure.Mcp.McpSecrets.IsApiKey(ApiKeyAuthenticationHandler.BearerToken(context.Request));


        /// <summary>One bucket per key, so a runaway script cannot starve the user's other keys or their own sign-in session. Other requests get no limiter here.</summary>
        public static PartitionedRateLimiter<HttpContext> KeyLimiter(int perMinute = RequestsPerMinute) =>
            PartitionedRateLimiter.Create<HttpContext, string>(context =>
                context.User.FindFirst(ApiKeyAuthenticationHandler.KeyIdClaim)?.Value is { Length: > 0 } keyId
                    ? RateLimitPartition.GetSlidingWindowLimiter("apikey:" + keyId, _ => new SlidingWindowRateLimiterOptions { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1), SegmentsPerWindow = 6 })
                    : RateLimitPartition.GetNoLimiter("none"));

        /// <summary>A daily quota per key on top of the per-minute limit, so a key that stays under 120 a minute still cannot read everything around the clock.</summary>
        public static PartitionedRateLimiter<HttpContext> KeyDailyLimiter(int perDay = 10_000) =>
            PartitionedRateLimiter.Create<HttpContext, string>(context =>
                context.User.FindFirst(ApiKeyAuthenticationHandler.KeyIdClaim)?.Value is { Length: > 0 } keyId
                    ? RateLimitPartition.GetFixedWindowLimiter("apikey-day:" + keyId, _ => new FixedWindowRateLimiterOptions { PermitLimit = perDay, Window = TimeSpan.FromDays(1) })
                    : RateLimitPartition.GetNoLimiter("none"));
    }
}
