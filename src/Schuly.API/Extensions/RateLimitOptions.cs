namespace Schuly.API.Extensions
{
    /// <summary>Every request limit the server enforces. Bound from the <c>RateLimits</c> section; each value has a default that suits normal use of the app.</summary>
    public sealed class RateLimitOptions
    {
        public const string SectionName = "RateLimits";

        /// <summary>Requests per minute for one signed-in user (or one IP when nobody is signed in). API keys have their own limits and are not counted here.</summary>
        public int PerUserPerMinute { get; set; } = 600;

        /// <summary>Requests per minute for one client address regardless of who is signed in, so many accounts or keys from one place cannot add up past the per-user limits. Loopback is exempt.</summary>
        public int PerIpPerMinute { get; set; } = 1200;

        /// <summary>The largest request body Kestrel accepts. Upload actions raise it for themselves.</summary>
        public long MaxRequestBodyBytes { get; set; } = 1_048_576;

        /// <summary>The larger body limit on <c>/mcp</c>, so tools that send mail or OneNote pages with content are not cut off by <see cref="MaxRequestBodyBytes"/>.</summary>
        public long McpMaxRequestBodyBytes { get; set; } = 10_485_760;

        public int RequestHeadersTimeoutSeconds { get; set; } = 15;

        public SignInRateLimits SignIn { get; set; } = new();
        public AnonymousRateLimits Anonymous { get; set; } = new();
        public ExpensiveRateLimits Expensive { get; set; } = new();
        public ApiKeyRateLimits ApiKeys { get; set; } = new();
    }

    public sealed class SignInRateLimits
    {
        /// <summary>Per client address, for the routes that take or check a secret (<c>/auth/login</c>, register, password reset, email codes, second factor, external exchange).</summary>
        public int PerIpPerMinute { get; set; } = 30;

        /// <summary>Per client address for <c>/auth/refresh</c>, which carries a high-entropy token rather than a guessable secret.</summary>
        public int RefreshPerIpPerMinute { get; set; } = 60;

        /// <summary>
        /// Per target and client address: failed sign-ins (and every mail-sending request) allowed per window, then a hard 429. Keyed on the normalized identifier, never reveals whether it exists.
        /// Scoped to the address so an attacker elsewhere cannot lock the real owner out.
        /// </summary>
        public int PerAccountAttempts { get; set; } = 5;

        public int PerAccountWindowMinutes { get; set; } = 15;

        /// <summary>Per target across all addresses: failed sign-ins per hour before attempts are spaced out one after another (never refused for this alone).</summary>
        public int AllAddressesFailuresPerHour { get; set; } = 30;

        /// <summary>How many attempts on one target may wait for their slot at once. Only when the queue is full is a new one refused (429), and never one from an address that signed in to this target within 30 days.</summary>
        public int DelayQueueLength { get; set; } = 10;

        /// <summary>The delay added per attempt over <see cref="AllAddressesFailuresPerHour"/>, up to <see cref="DelayMaxSeconds"/>.</summary>
        public int DelayStepMilliseconds { get; set; } = 1000;

        public int DelayMaxSeconds { get; set; } = 5;

        /// <summary>Per short code challenge (second factor, step-up, e-mail code) across all addresses: failures per <see cref="PerAccountWindowMinutes"/> before a hard 429. The owner starts a new sign-in for a new challenge.</summary>
        public int CodeFailuresPerTarget { get; set; } = 10;

        /// <summary>Per mail target across all addresses (register, password/forgot, email/resend-code): requests per hour before a hard 429.</summary>
        public int MailPerTargetPerHour { get; set; } = 20;
    }

    public sealed class AnonymousRateLimits
    {
        /// <summary>Private-mode routes that carry a school password (POST whose last path segment is in <see cref="CredentialRouteSuffixes"/>), per client address.</summary>
        public int CredentialPerIpPerMinute { get; set; } = 30;

        /// <summary>Every other anonymous <c>/api/plugins/{plugin}/stateless/**</c> route, per client address.</summary>
        public int DataPerIpPerMinute { get; set; } = 600;

        /// <summary>Stateless routes with a <c>download</c> path segment, per client address.</summary>
        public int DownloadPerIpPerMinute { get; set; } = 120;

        /// <summary>Other anonymous routes (<c>/api/app</c>, linking callback and icons), per client address.</summary>
        public int GeneralPerIpPerMinute { get; set; } = 120;

        /// <summary>Stateless requests one client address may have in flight at once. A private-mode refresh sends about seven in parallel and a school shares one address.</summary>
        public int ConcurrentPerIp { get; set; } = 32;

        /// <summary>Requests beyond <see cref="ConcurrentPerIp"/> wait in a queue (oldest first) instead of being refused; only past this many waiting are they rejected.</summary>
        public int QueuePerIp { get; set; } = 32;

        public string[] CredentialRouteSuffixes { get; set; } = ["login", "data"];
    }

    public sealed class ExpensiveRateLimits
    {
        public int ExportPerHour { get; set; } = 3;
        public int SyncPerWindow { get; set; } = 6;
        public int SyncWindowMinutes { get; set; } = 10;
        public int DownloadsPerMinute { get; set; } = 60;
        public int UploadsPerMinute { get; set; } = 10;

        /// <summary>Requests per user running at once on the heavy endpoints (export, sync, document and attachment transfers, Helply turns).</summary>
        public int ConcurrentPerUser { get; set; } = 4;
    }

    public sealed class ApiKeyRateLimits
    {
        public int PerKeyPerMinute { get; set; } = 120;
        public int PerKeyPerDay { get; set; } = 10_000;
        public int CreatePerHour { get; set; } = 10;
    }
}
