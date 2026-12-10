using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Schuly.API.Extensions
{
    /// <summary>
    /// Counts attempts against one target (an account, a mail address, a two-factor challenge) across all client addresses, so credential stuffing
    /// from many IPs still runs into a ceiling. Keys are hashes: no address or user name is kept in memory.
    /// </summary>
    public sealed class AccountAttemptTracker(TimeProvider time)
    {
        private sealed class Bucket
        {
            public readonly List<long> Stamps = [];
            public TimeSpan Window;
        }

        private readonly ConcurrentDictionary<string, Bucket> _buckets = new();
        private long _lastSweep;

        /// <summary>Takes one attempt. Returns the stamp to hand to <see cref="Refund"/>, or null with the wait when the target is out of attempts.</summary>
        public long? TryReserve(string key, int maxAttempts, TimeSpan window, out TimeSpan retryAfter)
        {
            var now = time.GetUtcNow().UtcTicks;
            Sweep(now);
            var bucket = _buckets.GetOrAdd(key, _ => new Bucket());
            lock (bucket)
            {
                bucket.Window = window;
                bucket.Stamps.RemoveAll(s => Elapsed(s, now) >= window);
                if (bucket.Stamps.Count >= Math.Max(1, maxAttempts))
                {
                    retryAfter = window - Elapsed(bucket.Stamps[0], now);
                    return null;
                }

                bucket.Stamps.Add(now);
                retryAfter = TimeSpan.Zero;
                return now;
            }
        }

        public void Refund(string key, long stamp)
        {
            if (!_buckets.TryGetValue(key, out var bucket))
                return;
            lock (bucket)
                bucket.Stamps.Remove(stamp);
        }

        private static TimeSpan Elapsed(long from, long to) => TimeSpan.FromTicks(to - from);

        private void Sweep(long now)
        {
            var last = Interlocked.Read(ref _lastSweep);
            if (Elapsed(last, now) < TimeSpan.FromMinutes(1) && last != 0)
                return;
            if (Interlocked.CompareExchange(ref _lastSweep, now, last) != last)
                return;

            foreach (var (key, bucket) in _buckets)
            {
                lock (bucket)
                {
                    bucket.Stamps.RemoveAll(s => Elapsed(s, now) >= bucket.Window);
                    if (bucket.Stamps.Count == 0)
                        _buckets.TryRemove(key, out _);
                }
            }
        }
    }

    /// <summary>
    /// Per-target limit on the anonymous sign-in routes. A sign-in that succeeds gives its attempt back, so only failures count; routes that send a mail count every request.
    /// The refusal is the same 429 whether or not the target exists. Runs after the rate limiter, so a flood from one address is already stopped before the body is read.
    /// </summary>
    public sealed class AccountAttemptMiddleware(RequestDelegate next, AccountAttemptTracker tracker, IOptions<RateLimitOptions> options)
    {
        private const int MaxBodyBytes = 8192;

        private sealed record Rule(string Kind, string[] Fields, bool RefundOnSuccess);

        private static readonly Dictionary<string, Rule> Rules = new(StringComparer.OrdinalIgnoreCase)
        {
            ["/auth/login"] = new("login", ["identifier", "userName", "email"], true),
            ["/auth/register"] = new("mail", ["email", "userName"], false),
            ["/auth/password/forgot"] = new("mail", ["email"], false),
            ["/auth/email/resend-code"] = new("mail", ["email", "identifier", "challenge"], false),
            ["/auth/email/verify-code"] = new("code", ["challenge", "email", "identifier"], true),
            ["/auth/2fa/verify"] = new("2fa", ["challenge"], true),
        };

        public async Task InvokeAsync(HttpContext context)
        {
            if (!HttpMethods.IsPost(context.Request.Method) || !Rules.TryGetValue((context.Request.Path.Value ?? string.Empty).TrimEnd('/'), out var rule) || await ReadTargetAsync(context, rule.Fields) is not { } target)
            {
                await next(context);
                return;
            }

            var key = $"{rule.Kind}:{target}";
            var signIn = options.Value.SignIn;
            if (tracker.TryReserve(key, signIn.PerAccountAttempts, TimeSpan.FromMinutes(Math.Max(1, signIn.PerAccountWindowMinutes)), out var retryAfter) is not { } stamp)
            {
                await RateLimitingExtensions.WriteRejectionAsync(context, retryAfter, context.RequestAborted);
                return;
            }

            await next(context);
            if (rule.RefundOnSuccess && context.Response.StatusCode < StatusCodes.Status400BadRequest)
                tracker.Refund(key, stamp);
        }

        /// <summary>The normalized, hashed target from the JSON body, or null when the body has none (the per-address limit still applies).</summary>
        private static async Task<string?> ReadTargetAsync(HttpContext context, string[] fields)
        {
            var request = context.Request;
            if (request.ContentLength is > MaxBodyBytes || request.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) != true)
                return null;

            request.EnableBuffering();
            var buffer = new byte[MaxBodyBytes + 1];
            var read = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, context.RequestAborted);
            request.Body.Position = 0;
            if (read > MaxBodyBytes)
                return null;

            try
            {
                using var document = JsonDocument.Parse(buffer.AsMemory(0, read));
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    return null;

                foreach (var field in fields)
                {
                    foreach (var property in document.RootElement.EnumerateObject())
                    {
                        if (property.Value.ValueKind != JsonValueKind.String || !property.Name.Equals(field, StringComparison.OrdinalIgnoreCase))
                            continue;
                        var normalized = property.Value.GetString()?.Trim().Normalize(NormalizationForm.FormKC).ToLowerInvariant();
                        if (!string.IsNullOrEmpty(normalized))
                            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
                    }
                }
            }
            catch (JsonException)
            {
            }

            return null;
        }
    }

    public static class AccountAttemptExtensions
    {
        /// <summary>Right after <c>UseRateLimiter</c>.</summary>
        public static WebApplication UseSchulyAccountAttemptLimits(this WebApplication app)
        {
            app.UseMiddleware<AccountAttemptMiddleware>();
            return app;
        }
    }
}
