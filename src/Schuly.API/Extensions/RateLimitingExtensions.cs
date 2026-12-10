using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Schuly.API.Extensions
{
    public static class LinkRateLimits
    {
        public const string Start = "link-start";
        public const string Submit = "link-submit";
        public const string Poll = "link-poll";
    }

    public static class AccountRateLimits
    {
        public const string Delete = "account-delete";
    }

    /// <summary>Named per-user policies for endpoints that are expensive for the server. Apply with <c>[EnableRateLimiting(...)]</c>.</summary>
    public static class ExpensiveRateLimitPolicies
    {
        public const string Export = "export";
        public const string Sync = "sync";
        public const string Download = "download";
        public const string Upload = "upload";
        public const string ApiKeyCreate = "apikey-create";
    }

    /// <summary>Marks an endpoint as heavy: besides its named policy, one user may only have a few of these running at once (<c>RateLimits:Expensive:ConcurrentPerUser</c>).</summary>
    [AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
    public sealed class HeavyRequestAttribute : Attribute;

    public static class RateLimitingExtensions
    {
        private static readonly HashSet<string> SecretRoutes = new(StringComparer.OrdinalIgnoreCase)
        {
            "/auth/login", "/auth/register", "/auth/password/forgot", "/auth/password/reset", "/auth/email/verify", "/auth/email/verify-code", "/auth/email/resend-code",
            "/auth/2fa/verify", "/auth/2fa/step-up/verify", "/auth/external/exchange", "/auth/magic-link", "/auth/magic-link/verify",
        };

        public static IServiceCollection AddSchulyRateLimiting(this IServiceCollection services, IConfiguration? configuration = null)
        {
            if (configuration is not null)
                services.Configure<RateLimitOptions>(configuration.GetSection(RateLimitOptions.SectionName));
            else
                services.AddOptions<RateLimitOptions>();
            services.TryAddSingleton(TimeProvider.System);
            services.AddSingleton<AccountAttemptTracker>();

            services.AddRateLimiter(_ => { });
            services.AddOptions<RateLimiterOptions>().Configure<IOptions<RateLimitOptions>>((options, limitOptions) =>
            {
                var limits = limitOptions.Value;
                options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                options.OnRejected = async (context, token) =>
                {
                    var retryAfter = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var value) ? value : TimeSpan.FromSeconds(1);
                    await WriteRejectionAsync(context.HttpContext, retryAfter, token);
                };
                options.AddSchulyPolicies(limits);

                var perUser = PartitionedRateLimiter.Create<HttpContext, string>(context =>
                {
                    // API-key requests are counted by the KeyLimiter (per key) and stay out of the user's own bucket.
                    if (context.User.HasClaim(ApiKeys.ApiKeyAuthenticationHandler.AuthClaim, ApiKeys.ApiKeyAuthenticationHandler.AuthKind))
                        return RateLimitPartition.GetNoLimiter("api-key");

                    var subject = context.User.Identity?.IsAuthenticated == true
                        ? context.User.FindFirst("sub")?.Value ?? context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                        : null;

                    var partitionKey = subject is { Length: > 0 } ? $"sub:{subject}" : $"ip:{ClientKey(context.Connection.RemoteIpAddress)}";
                    return RateLimitPartition.GetSlidingWindowLimiter(partitionKey, _ => Sliding(limits.PerUserPerMinute));
                });

                options.GlobalLimiter = PartitionedRateLimiter.CreateChained(
                    perUser,
                    IpCeilingLimiter(limits.PerIpPerMinute),
                    ApiKeys.ApiKeyExtensions.KeyLimiter(limits.ApiKeys.PerKeyPerMinute),
                    ApiKeys.ApiKeyExtensions.KeyDailyLimiter(limits.ApiKeys.PerKeyPerDay),
                    LinkIpLimiter(),
                    SignInIpLimiter(limits.SignIn),
                    AnonymousIpLimiter(limits.Anonymous),
                    HeavyRequestLimiter(limits.Expensive.ConcurrentPerUser));
            });

            return services;
        }

        /// <summary>The named per-user policies (linking, account deletion, expensive endpoints). Hosts that map the real controllers need them registered.</summary>
        public static RateLimiterOptions AddSchulyPolicies(this RateLimiterOptions options, RateLimitOptions limits)
        {
            AddLinkPolicy(options, LinkRateLimits.Start, 10);
            AddLinkPolicy(options, LinkRateLimits.Submit, 20);
            AddLinkPolicy(options, LinkRateLimits.Poll, 60);
            AddLinkPolicy(options, AccountRateLimits.Delete, 5, TimeSpan.FromMinutes(15));

            var expensive = limits.Expensive;
            AddLinkPolicy(options, ExpensiveRateLimitPolicies.Export, expensive.ExportPerHour, TimeSpan.FromHours(1));
            AddLinkPolicy(options, ExpensiveRateLimitPolicies.Sync, expensive.SyncPerWindow, TimeSpan.FromMinutes(expensive.SyncWindowMinutes));
            AddLinkPolicy(options, ExpensiveRateLimitPolicies.Download, expensive.DownloadsPerMinute);
            AddLinkPolicy(options, ExpensiveRateLimitPolicies.Upload, expensive.UploadsPerMinute);
            AddLinkPolicy(options, ExpensiveRateLimitPolicies.ApiKeyCreate, limits.ApiKeys.CreatePerHour, TimeSpan.FromHours(1));
            return options;
        }

        public static async Task WriteRejectionAsync(HttpContext context, TimeSpan retryAfter, CancellationToken token = default)
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
            await context.Response.WriteAsJsonAsync(new { message = "Too many requests. Please wait a moment and try again." }, token);
        }

        private static SlidingWindowRateLimiterOptions Sliding(int permits) => new() { PermitLimit = permits, Window = TimeSpan.FromMinutes(1), SegmentsPerWindow = 6 };

        private static RateLimitPartition<string> Fixed(string key, int permits, TimeSpan? window = null) =>
            RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = window ?? TimeSpan.FromMinutes(1) });

        /// <summary>
        /// Per-client-IP cap on everything, signed in or not. The IP is Connection.RemoteIpAddress, which the ForwardedHeaders middleware has already resolved;
        /// X-Forwarded-For is never read here. Loopback is exempt: it is this machine's own reverse proxy or Helply's internal calls, not a client.
        /// </summary>
        public static PartitionedRateLimiter<HttpContext> IpCeilingLimiter(int perMinute) =>
            PartitionedRateLimiter.Create<HttpContext, string>(context =>
                context.Connection.RemoteIpAddress is { } address && IPAddress.IsLoopback(address)
                    ? RateLimitPartition.GetNoLimiter("loopback")
                    : RateLimitPartition.GetSlidingWindowLimiter($"ip-ceiling:{ClientKey(context.Connection.RemoteIpAddress)}", _ => Sliding(perMinute)));

        /// <summary>
        /// Per-client-IP cap on linking start/submit. The IP is Connection.RemoteIpAddress, which the ForwardedHeaders
        /// middleware (run earlier, with the configured trusted proxies) has already resolved; X-Forwarded-For is never read here.
        /// </summary>
        public static PartitionedRateLimiter<HttpContext> LinkIpLimiter(int startPerMinute = 30, int submitPerMinute = 60) =>
            PartitionedRateLimiter.Create<HttpContext, string>(context =>
            {
                if (!HttpMethods.IsPost(context.Request.Method))
                    return RateLimitPartition.GetNoLimiter("none");

                var path = context.Request.Path.Value ?? string.Empty;
                var (kind, permits) = path switch
                {
                    _ when path.StartsWith("/api/linking/providers/", StringComparison.OrdinalIgnoreCase) && path.EndsWith("/start", StringComparison.OrdinalIgnoreCase) => ("start", startPerMinute),
                    _ when path.StartsWith("/api/linking/sessions/", StringComparison.OrdinalIgnoreCase) && path.EndsWith("/submit", StringComparison.OrdinalIgnoreCase) => ("submit", submitPerMinute),
                    _ => ("", 0),
                };
                if (permits == 0)
                    return RateLimitPartition.GetNoLimiter("none");

                var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                return Fixed($"link-ip-{kind}:{ip}", permits);
            });

        /// <summary>Per-client-IP caps on the anonymous sign-in routes, so passwords cannot be guessed quickly from one address. The per-account limit lives in <see cref="AccountAttemptMiddleware"/>.</summary>
        public static PartitionedRateLimiter<HttpContext> SignInIpLimiter(SignInRateLimits limits) =>
            PartitionedRateLimiter.Create<HttpContext, string>(context =>
            {
                if (!HttpMethods.IsPost(context.Request.Method))
                    return RateLimitPartition.GetNoLimiter("none");

                var path = NormalizePath(context.Request.Path.Value);
                if (SecretRoutes.Contains(path))
                    return Fixed($"signin-secret:{ClientKey(context.Connection.RemoteIpAddress)}", limits.PerIpPerMinute);
                if (path == "/auth/refresh")
                    return Fixed($"signin-refresh:{ClientKey(context.Connection.RemoteIpAddress)}", limits.RefreshPerIpPerMinute);
                return RateLimitPartition.GetNoLimiter("none");
            });

        /// <summary>
        /// Per-client-IP caps on the anonymous private-mode proxy, matched by route shape so they hold for every plugin and plugin version:
        /// every <c>/api/plugins/{plugin}/stateless/**</c> route, plus the other anonymous routes. A POST whose last segment is <c>login</c> or <c>data</c> carries a school
        /// password and gets the strict limit; a <c>download</c> segment gets the download limit; the rest are data routes. IPv6 clients count as their /64.
        /// </summary>
        public static PartitionedRateLimiter<HttpContext> AnonymousIpLimiter(AnonymousRateLimits limits)
        {
            var credentialSuffixes = new HashSet<string>(limits.CredentialRouteSuffixes, StringComparer.OrdinalIgnoreCase);
            var rates = PartitionedRateLimiter.Create<HttpContext, string>(context =>
            {
                var (kind, permits) = ClassifyAnonymous(context, credentialSuffixes, limits);
                return permits == 0 ? RateLimitPartition.GetNoLimiter("none") : Fixed($"anon-{kind}:{ClientKey(context.Connection.RemoteIpAddress)}", permits);
            });
            var concurrency = PartitionedRateLimiter.Create<HttpContext, string>(context =>
                IsStateless(NormalizePath(context.Request.Path.Value))
                    ? RateLimitPartition.GetConcurrencyLimiter($"anon-concurrency:{ClientKey(context.Connection.RemoteIpAddress)}", _ => new ConcurrencyLimiterOptions { PermitLimit = limits.ConcurrentPerIp, QueueLimit = 0 })
                    : RateLimitPartition.GetNoLimiter("none"));
            return PartitionedRateLimiter.CreateChained(rates, concurrency);
        }

        private static (string Kind, int Permits) ClassifyAnonymous(HttpContext context, HashSet<string> credentialSuffixes, AnonymousRateLimits limits)
        {
            var path = NormalizePath(context.Request.Path.Value);
            if (IsStateless(path))
            {
                var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (HttpMethods.IsPost(context.Request.Method) && credentialSuffixes.Contains(segments[^1]))
                    return ("credential", limits.CredentialPerIpPerMinute);
                if (segments.Contains("download", StringComparer.Ordinal))
                    return ("download", limits.DownloadPerIpPerMinute);
                return ("data", limits.DataPerIpPerMinute);
            }

            return path is "/api/app" or "/api/app/school-systems" or "/api/linking/callback" || (path.StartsWith("/api/linking/providers/", StringComparison.Ordinal) && path.EndsWith("/icon.svg", StringComparison.Ordinal))
                ? ("general", limits.GeneralPerIpPerMinute)
                : ("", 0);
        }

        private static bool IsStateless(string path)
        {
            // /api/plugins/{plugin}/stateless[/...]
            var segments = path.Split('/', 5, StringSplitOptions.RemoveEmptyEntries);
            return segments.Length >= 4 && segments[0] == "api" && segments[1] == "plugins" && segments[3] == "stateless";
        }

        private static string NormalizePath(string? path) => (path ?? string.Empty).TrimEnd('/').ToLowerInvariant();

        /// <summary>Concurrent requests per user (or key, or address) on endpoints marked <see cref="HeavyRequestAttribute"/>.</summary>
        public static PartitionedRateLimiter<HttpContext> HeavyRequestLimiter(int concurrent) =>
            PartitionedRateLimiter.Create<HttpContext, string>(context =>
                context.GetEndpoint()?.Metadata.GetMetadata<HeavyRequestAttribute>() is null
                    ? RateLimitPartition.GetNoLimiter("none")
                    : RateLimitPartition.GetConcurrencyLimiter($"heavy:{Subject(context)}", _ => new ConcurrencyLimiterOptions { PermitLimit = concurrent, QueueLimit = 0 }));

        /// <summary>The caller for per-user policies: the API key, else the signed-in user, else the client address.</summary>
        public static string Subject(HttpContext context) =>
            context.User.FindFirst(ApiKeys.ApiKeyAuthenticationHandler.KeyIdClaim)?.Value is { Length: > 0 } keyId ? $"key:{keyId}"
            : context.User.FindFirst("sub")?.Value ?? context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? $"ip:{ClientKey(context.Connection.RemoteIpAddress)}";

        public static string ClientKey(IPAddress? address)
        {
            if (address is null)
                return "unknown";
            if (address.IsIPv4MappedToIPv6)
                return address.MapToIPv4().ToString();
            if (address.AddressFamily != AddressFamily.InterNetworkV6)
                return address.ToString();

            var bytes = address.GetAddressBytes();
            Array.Clear(bytes, 8, 8);
            return new IPAddress(bytes).ToString();
        }

        private static void AddLinkPolicy(RateLimiterOptions options, string name, int permits, TimeSpan? window = null) =>
            options.AddPolicy(name, context => Fixed($"{name}:{Subject(context)}", permits, window));
    }
}
