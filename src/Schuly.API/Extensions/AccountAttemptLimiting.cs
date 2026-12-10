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
    public sealed class AccountAttemptTracker(TimeProvider time, int maxKnownTargets = AccountAttemptTracker.DefaultMaxKnownTargets, int maxKnownPerTarget = AccountAttemptTracker.DefaultMaxKnownPerTarget)
    {
        public const int DefaultMaxKnownTargets = 100_000;
        public const int DefaultMaxKnownPerTarget = 5;
        private readonly int _maxKnownTargets = Math.Max(1, maxKnownTargets);
        private readonly int _maxKnownPerTarget = Math.Max(1, maxKnownPerTarget);

        private sealed class Bucket
        {
            public readonly List<long> Stamps = [];
            public TimeSpan Window;
            public long NextAllowed;
            public int Waiting;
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

        /// <summary>
        /// Takes one attempt on a target that is slowed down, never locked: past <paramref name="freeAttempts"/> in the window each attempt spaces the next one out by
        /// <paramref name="step"/> per attempt over, up to <paramref name="max"/>. Under one lock the attempt reserves the slot <c>max(now, NextAllowed)</c> and moves <c>NextAllowed</c> past it,
        /// so parallel attempts are served one after another and the caller waits <paramref name="wait"/>. Every request is served eventually; only when <paramref name="maxQueue"/> attempts
        /// already wait is a new one refused (null, <paramref name="queueFull"/>), unless <paramref name="exempt"/>, which neither waits nor is refused. Call <see cref="Release"/> once the wait is over.
        /// </summary>
        public long? ReserveSlot(string key, TimeSpan window, int freeAttempts, TimeSpan step, TimeSpan max, int maxQueue, bool exempt, out TimeSpan wait, out bool queueFull)
        {
            var now = time.GetUtcNow().UtcTicks;
            Sweep(now);
            var bucket = _buckets.GetOrAdd(key, _ => new Bucket());
            lock (bucket)
            {
                bucket.Window = window;
                bucket.Stamps.RemoveAll(s => Elapsed(s, now) >= window);
                queueFull = false;
                wait = TimeSpan.Zero;
                if (exempt)
                {
                    bucket.Stamps.Add(now);
                    return now;
                }

                var slot = Math.Max(now, bucket.NextAllowed);
                if (slot > now && bucket.Waiting >= Math.Max(0, maxQueue))
                {
                    queueFull = true;
                    wait = Elapsed(now, slot);
                    return null;
                }

                bucket.Stamps.Add(now);
                var excess = bucket.Stamps.Count - freeAttempts;
                bucket.NextAllowed = excess > 0 ? slot + Math.Min(max.Ticks, step.Ticks * excess) : slot;
                if (slot > now)
                {
                    bucket.Waiting++;
                    wait = Elapsed(now, slot);
                }

                return now;
            }
        }

        /// <summary>Ends a wait that <see cref="ReserveSlot"/> handed out.</summary>
        public void Release(string key)
        {
            if (!_buckets.TryGetValue(key, out var bucket))
                return;
            lock (bucket)
                bucket.Waiting = Math.Max(0, bucket.Waiting - 1);
        }

        /// <summary>The known-good pairs of one target, most recently confirmed first: at most <see cref="_maxKnownPerTarget"/> (bucket, expiry) entries, so it is always tiny.</summary>
        private sealed class KnownTarget(string target)
        {
            public readonly string Target = target;
            public readonly List<(string Bucket, long Expires)> Buckets = [];
            public LinkedListNode<KnownTarget>? Node;
        }

        private readonly Dictionary<string, KnownTarget> _known = new();
        private readonly LinkedList<KnownTarget> _knownOrder = new();
        private readonly Lock _knownLock = new();

        /// <summary>How many targets have known-good pairs held right now.</summary>
        public int KnownTargetCount
        {
            get
            {
                lock (_knownLock)
                    return _known.Count;
            }
        }

        /// <summary>
        /// Remembers that this client address bucket signed in successfully against this target, for <paramref name="ttl"/>. A target keeps at most a few buckets: a known one is refreshed, a new one is added only while a slot is free (expired ones free theirs),
        /// and when too many targets are held the longest untouched one is dropped, so a new owner is always marked. The cost does not grow with the table: nothing here scans it.
        /// </summary>
        public void MarkKnown(string target, string bucket, TimeSpan ttl)
        {
            var now = time.GetUtcNow().UtcTicks;
            lock (_knownLock)
            {
                if (!_known.TryGetValue(target, out var entry))
                {
                    if (_known.Count >= _maxKnownTargets && _knownOrder.Last is { } oldest)
                    {
                        _knownOrder.RemoveLast();
                        _known.Remove(oldest.Value.Target);
                    }

                    entry = new KnownTarget(target);
                    entry.Node = _knownOrder.AddFirst(entry);
                    _known[target] = entry;
                }
                else
                {
                    Touch(entry);
                }

                var existing = entry.Buckets.Exists(b => b.Bucket == bucket && b.Expires > now);
                // Expired entries go first and free their slots; a bucket already held is refreshed and moved to the front; a new bucket never pushes out a live one, so it is simply not added when the list is full.
                entry.Buckets.RemoveAll(b => b.Bucket == bucket || b.Expires <= now);
                if (existing || entry.Buckets.Count < _maxKnownPerTarget)
                    entry.Buckets.Insert(0, (bucket, now + ttl.Ticks));
            }
        }

        public bool IsKnown(string target, string bucket)
        {
            var now = time.GetUtcNow().UtcTicks;
            lock (_knownLock)
            {
                if (!_known.TryGetValue(target, out var entry))
                    return false;

                Touch(entry);
                entry.Buckets.RemoveAll(b => b.Expires <= now);
                if (entry.Buckets.Count == 0)
                {
                    Drop(entry);
                    return false;
                }

                return entry.Buckets.Exists(b => b.Bucket == bucket);
            }
        }

        private void Touch(KnownTarget entry)
        {
            _knownOrder.Remove(entry.Node!);
            _knownOrder.AddFirst(entry.Node!);
        }

        private void Drop(KnownTarget entry)
        {
            _knownOrder.Remove(entry.Node!);
            _known.Remove(entry.Target);
        }

        private void SweepKnown(long now)
        {
            lock (_knownLock)
            {
                foreach (var entry in _known.Values.ToList())
                {
                    entry.Buckets.RemoveAll(b => b.Expires <= now);
                    if (entry.Buckets.Count == 0)
                        Drop(entry);
                }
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

            SweepKnown(now);
            foreach (var (key, bucket) in _buckets)
            {
                lock (bucket)
                {
                    bucket.Stamps.RemoveAll(s => Elapsed(s, now) >= bucket.Window);
                    if (bucket.Stamps.Count == 0 && bucket.NextAllowed <= now && bucket.Waiting == 0)
                        _buckets.TryRemove(key, out _);
                }
            }
        }
    }

    public enum SignInRouteKind
    {
        /// <summary>Checks a password or a long random token. Only failures count, a success gives the attempt back. Across addresses the target is slowed down, never locked.</summary>
        Secret,

        /// <summary>
        /// Checks a short code against a challenge (second factor, e-mail code). Like <see cref="Secret"/>, but across all addresses the target gets a hard cap too: a code is low-entropy, so many
        /// addresses guessing in parallel must not get more tries than one. The cap is on the challenge, which Toamaisutaa mints fresh for every sign-in (a second-factor challenge when the password
        /// is accepted, an e-mail challenge when the verification gate holds the sign-in), so the owner recovers by signing in again and an attacker's failures cannot lock the account itself.
        /// </summary>
        Code,

        /// <summary>Sends a mail. Every request counts.</summary>
        Mail,
    }

    /// <summary>One anonymous (or step-up) route that the per-address and the per-target limits both cover. <paramref name="Fields"/> are the JSON properties naming the target, in priority order, exactly as the handler binds them.</summary>
    public sealed record SignInRoute(string Path, SignInRouteKind Kind, string[] Fields, bool TargetIsSubject = false);

    /// <summary>
    /// The single list behind both the per-address limit (<see cref="RateLimitingExtensions.SignInIpLimiter"/>) and the per-target limit (<see cref="AccountAttemptMiddleware"/>),
    /// so a route cannot be added to one and forgotten in the other. <see cref="IpOnly"/> names the routes that deliberately have no per-target rule.
    /// </summary>
    public static class SignInRoutes
    {
        public static readonly IReadOnlyList<SignInRoute> All =
        [
            new("/auth/login", SignInRouteKind.Secret, ["identifier"]),
            new("/auth/2fa/verify", SignInRouteKind.Code, ["challenge"]),
            new("/auth/2fa/step-up/verify", SignInRouteKind.Code, [], TargetIsSubject: true),
            new("/auth/password/reset", SignInRouteKind.Secret, ["token"]),
            new("/auth/email/verify", SignInRouteKind.Secret, ["token"]),
            new("/auth/email/verify-code", SignInRouteKind.Code, ["challenge"]),
            new("/auth/external/exchange", SignInRouteKind.Secret, ["code"]),
            new("/auth/magic-link/verify", SignInRouteKind.Secret, ["token"]),
            new("/auth/register", SignInRouteKind.Mail, ["email", "userName"]),
            new("/auth/password/forgot", SignInRouteKind.Mail, ["email"]),
            new("/auth/email/resend-code", SignInRouteKind.Mail, ["challenge"]),
            new("/auth/magic-link", SignInRouteKind.Mail, ["email"]),
        ];

        /// <summary>A refresh token is a long random value, not a guessable secret, and names no account: only the per-address limit applies.</summary>
        public static readonly IReadOnlySet<string> IpOnly = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "/auth/refresh" };

        private static readonly Dictionary<string, SignInRoute> ByPath = All.ToDictionary(r => r.Path, StringComparer.OrdinalIgnoreCase);

        public static SignInRoute? Find(string? path) => path is not null && ByPath.TryGetValue(path.TrimEnd('/'), out var route) ? route : null;

        /// <summary>Every path the per-address sign-in limit covers.</summary>
        public static IEnumerable<string> IpLimitedPaths => All.Select(r => r.Path).Concat(IpOnly);
    }

    public enum TargetRead { Found, TooLarge, NotJson, Duplicate, Missing }

    /// <summary>
    /// Per-target limit on the sign-in routes, in two tiers so an attacker cannot lock the real owner out:
    /// per (target + client address) a hard limit, and per target across all addresses a serialized progressive delay that spaces attempts out and refuses only on a full queue (passwords and long tokens), a hard cap (short codes and challenges) or a higher hard limit (mail routes).
    /// A request whose target cannot be read unambiguously is refused (413/400): the limiter never skips a check the handler would still act on.
    /// The refusal is the same whether or not the target exists. Runs after the rate limiter, so a flood from one address is stopped before the body is read.
    /// </summary>
    public sealed class AccountAttemptMiddleware(RequestDelegate next, AccountAttemptTracker tracker, IOptions<RateLimitOptions> options)
    {
        public const int MaxBodyBytes = 8192;
        private const int MaxCapturedBytes = 65536;
        public static readonly TimeSpan KnownGoodLifetime = TimeSpan.FromDays(30);

        public async Task InvokeAsync(HttpContext context)
        {
            if (!HttpMethods.IsPost(context.Request.Method) || SignInRoutes.Find(context.Request.Path.Value) is not { } rule)
            {
                await next(context);
                return;
            }

            string target;
            if (rule.TargetIsSubject)
            {
                if ((context.User.FindFirst("sub")?.Value ?? context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value) is not { Length: > 0 } subject)
                {
                    await next(context);
                    return;
                }

                target = Hash(subject);
            }
            else
            {
                var (read, hash) = await ReadTargetAsync(context, rule.Fields);
                if (read != TargetRead.Found)
                {
                    context.Response.StatusCode = read == TargetRead.TooLarge ? StatusCodes.Status413PayloadTooLarge : StatusCodes.Status400BadRequest;
                    await context.Response.WriteAsJsonAsync(new { message = "The request could not be read." }, context.RequestAborted);
                    return;
                }

                target = hash!;
            }

            var limits = options.Value.SignIn;
            var window = TimeSpan.FromMinutes(Math.Max(1, limits.PerAccountWindowMinutes));
            var hour = TimeSpan.FromHours(1);
            var group = rule.Kind == SignInRouteKind.Mail ? "mail" : rule.Path.ToLowerInvariant();
            var client = RateLimitingExtensions.ClientKey(context.Connection.RemoteIpAddress);
            var localKey = $"{group}:{target}:{client}";
            var globalKey = $"{group}:{target}";

            if (tracker.TryReserve(localKey, limits.PerAccountAttempts, window, out var retryAfter) is not { } localStamp)
            {
                await RateLimitingExtensions.WriteRejectionAsync(context, retryAfter, context.RequestAborted);
                return;
            }

            long globalStamp;
            if (rule.Kind is SignInRouteKind.Mail or SignInRouteKind.Code)
            {
                // Reserved before the request runs, so N parallel requests cannot all pass below the cap; a successful check gives its slot back.
                var (max, span) = rule.Kind == SignInRouteKind.Mail ? (limits.MailPerTargetPerHour, hour) : (limits.CodeFailuresPerTarget, window);
                if (tracker.TryReserve(globalKey, max, span, out retryAfter) is not { } reserved)
                {
                    tracker.Refund(localKey, localStamp);
                    await RateLimitingExtensions.WriteRejectionAsync(context, retryAfter, context.RequestAborted);
                    return;
                }

                globalStamp = reserved;
            }
            else
            {
                // Passwords and long tokens: never refused on the strength of other addresses. Attempts are spaced out one after another and all served; only a full queue refuses,
                // and not the (target, address) pairs that signed in before, so an attacker's steady stream cannot lock the owner out of their usual device.
                var step = TimeSpan.FromMilliseconds(Math.Max(0, limits.DelayStepMilliseconds));
                var max = TimeSpan.FromSeconds(Math.Max(0, limits.DelayMaxSeconds));
                var known = tracker.IsKnown(globalKey, client);
                if (tracker.ReserveSlot(globalKey, hour, limits.AllAddressesFailuresPerHour, step, max, limits.DelayQueueLength, known, out var wait, out var queueFull) is not { } admitted)
                {
                    tracker.Refund(localKey, localStamp);
                    await RateLimitingExtensions.WriteRejectionAsync(context, wait, context.RequestAborted);
                    return;
                }

                globalStamp = admitted;
                if (wait > TimeSpan.Zero)
                {
                    try
                    {
                        await Task.Delay(wait, context.RequestAborted);
                    }
                    finally
                    {
                        tracker.Release(globalKey);
                    }
                }
            }

            // Only /auth/login can answer 200 without signing in (a two-factor or email challenge instead of tokens), so only its small response is buffered and looked at.
            var inspect = rule.Path == "/auth/login";
            var original = context.Response.Body;
            using var captured = inspect ? new MemoryStream() : null;
            if (captured is not null)
                context.Response.Body = captured;
            try
            {
                await next(context);
            }
            finally
            {
                if (captured is not null)
                    context.Response.Body = original;
            }

            var status = context.Response.StatusCode;
            var success = rule.Kind != SignInRouteKind.Mail && status is StatusCodes.Status200OK or StatusCodes.Status204NoContent;
            if (captured is not null)
            {
                var isChallenge = success && IsChallenge(captured);
                captured.Position = 0;
                await captured.CopyToAsync(original, context.RequestAborted);
                success &= !isChallenge;
            }

            if (success)
            {
                tracker.Refund(localKey, localStamp);
                tracker.Refund(globalKey, globalStamp);
                tracker.MarkKnown(globalKey, client, KnownGoodLifetime);
            }
        }

        /// <summary>A challenge response (two-factor or email verification) carries a <c>challenge</c> value to present at the next step instead of tokens: the password was right but nobody has signed in yet.</summary>
        private static bool IsChallenge(MemoryStream body)
        {
            if (body.Length == 0 || body.Length > MaxCapturedBytes)
                return false;
            try
            {
                using var json = JsonDocument.Parse(body.ToArray());
                return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.EnumerateObject().Any(p => p.Name.Equals("challenge", StringComparison.OrdinalIgnoreCase));
            }
            catch (JsonException)
            {
                return false;
            }
        }

        /// <summary>
        /// The canonical form of a target value, shared by the limiter and its tests. Toamaisutaa looks accounts up by <c>Trim().ToUpperInvariant()</c> (its <c>Normalizer</c>, which also refuses
        /// values like the long s that upper-case into another letter); the limiter starts from the same form and folds further, so every spelling that could reach one account lands in one bucket:
        /// compatibility forms (full-width letters, ligatures), the dotted and dotless i (U+0130, U+0131) and the sharp s (U+00DF, U+1E9E). Folding more than the lookup only ever merges buckets.
        /// </summary>
        public static string Canonical(string value) =>
            value.Trim().Replace('\u0130', 'I').Replace('\u0131', 'I').Replace("\u00DF", "SS").Replace("\u1E9E", "SS").Normalize(NormalizationForm.FormKC).ToUpperInvariant();

        public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Canonical(value))));

        private static async Task<(TargetRead Read, string? Hash)> ReadTargetAsync(HttpContext context, string[] fields)
        {
            var request = context.Request;
            if (request.ContentLength is > MaxBodyBytes)
                return (TargetRead.TooLarge, null);
            if (request.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) != true)
                return (TargetRead.NotJson, null);

            request.EnableBuffering();
            var buffer = new byte[MaxBodyBytes + 1];
            var read = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, context.RequestAborted);
            request.Body.Position = 0;
            return Extract(buffer.AsSpan(0, read), fields);
        }

        /// <summary>Reads the target out of a JSON body. Refuses anything ambiguous: a body that is too large, is not an object, repeats a property name (in any casing), or has a non-string target.</summary>
        public static (TargetRead Read, string? Hash) Extract(ReadOnlySpan<byte> body, string[] fields)
        {
            if (body.Length > MaxBodyBytes)
                return (TargetRead.TooLarge, null);

            try
            {
                using var document = JsonDocument.Parse(body.ToArray());
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    return (TargetRead.NotJson, null);

                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (!names.Add(property.Name))
                        return (TargetRead.Duplicate, null);
                }

                foreach (var field in fields)
                {
                    foreach (var property in document.RootElement.EnumerateObject())
                    {
                        if (!property.Name.Equals(field, StringComparison.OrdinalIgnoreCase) || property.Value.ValueKind == JsonValueKind.Null)
                            continue;
                        if (property.Value.ValueKind != JsonValueKind.String)
                            return (TargetRead.NotJson, null);
                        if (!string.IsNullOrWhiteSpace(property.Value.GetString()))
                            return (TargetRead.Found, Hash(property.Value.GetString()!));
                    }
                }

                return (TargetRead.Missing, null);
            }
            catch (JsonException)
            {
                return (TargetRead.NotJson, null);
            }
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
