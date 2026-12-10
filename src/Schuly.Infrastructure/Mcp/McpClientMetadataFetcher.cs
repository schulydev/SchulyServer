using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Schuly.Infrastructure.Mcp
{
    /// <summary>What a client's metadata document said, after validation. Names and URLs are untrusted display text.</summary>
    public record McpClientMetadata(string ClientId, string ClientName, IReadOnlyList<string> RedirectUris, string? ClientUri, string? LogoUri, DateTime FetchedAt, DateTime ExpiresAt);

    /// <summary>
    /// OAuth Client ID Metadata Documents: the <c>client_id</c> is an https URL, and the document served there is the client's registration. The URL is attacker
    /// controlled, so every fetch goes through <see cref="SsrfGuard"/>, never follows redirects, and is bounded in time, size and rate.
    /// </summary>
    public sealed class McpClientMetadataFetcher : IDisposable
    {
        public const int MaxClientIdBytes = 2048;
        public const int MaxDocumentBytes = 64 * 1024;
        public const int MaxLogoBytes = 128 * 1024;
        public const int MaxRedirectUris = 10;
        public const int MaxNameLength = 200;
        public const int MaxUrlLength = 2000;
        public static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(5);
        public static readonly TimeSpan MinCacheTime = TimeSpan.FromMinutes(5);
        public static readonly TimeSpan MaxCacheTime = TimeSpan.FromHours(24);
        public static readonly TimeSpan DefaultCacheTime = TimeSpan.FromHours(1);

        private const int MaxCacheEntries = 2000;
        /// <summary>How long past its expiry a copy may still be served when a refresh is not possible.</summary>
        public static readonly TimeSpan StaleRetention = TimeSpan.FromHours(24);
        private static readonly string[] DisallowedHostSuffixes = [".local", ".localhost", ".internal", ".localdomain", ".lan", ".home.arpa", ".corp", ".intranet"];
        private static readonly string[] CredentialQueryNames = ["secret", "token", "password", "passwd", "key", "code", "sig", "signature", "auth", "credential", "session"];

        private readonly HttpClient _http;
        private readonly IOptions<McpOAuthOptions> _options;
        private readonly TimeProvider _time;
        private readonly IHttpContextAccessor? _accessor;
        private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.Ordinal);
        private readonly RateWindow _perIp = new();
        private readonly RateWindow _perClient = new();
        private readonly RateWindow _hostFailures = new();

        /// <param name="handler">Tests only: replaces the guarded socket handler with a fake one. Null in production.</param>
        public McpClientMetadataFetcher(IOptions<McpOAuthOptions> options, TimeProvider time, IHttpContextAccessor? accessor = null, HttpMessageHandler? handler = null)
        {
            _options = options;
            _time = time;
            _accessor = accessor;
            _http = new HttpClient(handler ?? CreateGuardedHandler(), disposeHandler: true) { Timeout = FetchTimeout };
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("Schuly-MCP-OAuth/1.0");
        }

        public static HttpMessageHandler CreateGuardedHandler(Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null)
        {
            resolve ??= SsrfGuard.SystemResolve;
            return new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false,
                UseCookies = false,
                AutomaticDecompression = DecompressionMethods.None,
                ConnectTimeout = FetchTimeout,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                MaxResponseHeadersLength = 16,
                ConnectCallback = (context, ct) => SsrfGuard.ConnectAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, resolve, ct),
            };
        }

        private DateTime Now => _time.GetUtcNow().UtcDateTime;

        /// <summary>A client_id must be an https URL with a path, no fragment, no credentials, on a public-looking DNS name at the default port.</summary>
        public static Uri? ParseClientId(string? clientId)
        {
            if (string.IsNullOrEmpty(clientId) || Encoding.UTF8.GetByteCount(clientId) > MaxClientIdBytes || clientId.Contains('#'))
                return null;
            if (!Uri.TryCreate(clientId, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                return null;
            if (uri.AbsolutePath.Length <= 1)
                return null;
            // Dot segments are normalized away by Uri, so they have to be refused on the raw string.
            var rawPath = clientId[(clientId.IndexOf("://", StringComparison.Ordinal) + 3)..];
            rawPath = rawPath[Math.Max(0, rawPath.IndexOf('/'))..];
            var pathOnly = rawPath.Split('?')[0];
            if (pathOnly.Split('/').Any(s => s is "." or ".." || s.Equals("%2e", StringComparison.OrdinalIgnoreCase) || s.Equals("%2e%2e", StringComparison.OrdinalIgnoreCase)))
                return null;
            if (!IsPlausiblePublicUrl(uri))
                return null;
            if (!string.IsNullOrEmpty(uri.Query))
            {
                foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var name = Uri.UnescapeDataString(pair.Split('=')[0]).ToLowerInvariant();
                    if (CredentialQueryNames.Any(name.Contains))
                        return null;
                }
            }
            return uri;
        }

        private static bool IsPlausiblePublicUrl(Uri uri)
        {
            if (uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo) || uri.Port != 443)
                return false;
            // Decimal, octal and hex IPv4 forms (https://2130706433/) are normalized by Uri to an IP host type, so one check covers them all.
            if (uri.HostNameType is not UriHostNameType.Dns)
                return false;
            // Look-alike hosts (Cyrillic 'а' for 'a') are refused outright: only plain ASCII names, and no punycode labels, can be client_ids.
            if (uri.Host.Any(c => c > 127) || uri.IdnHost.Split('.').Any(l => l.StartsWith("xn--", StringComparison.OrdinalIgnoreCase)))
                return false;
            var host = uri.Host.TrimEnd('.').ToLowerInvariant();
            if (!host.Contains('.') || host == "localhost" || DisallowedHostSuffixes.Any(host.EndsWith))
                return false;
            return !IPAddress.TryParse(host, out _);
        }

        /// <param name="hasStoredSnapshot">Asked only when the host's failure budget would otherwise refuse the fetch: a client a user already approved is exempt from it.</param>
        public async Task<(McpClientMetadata? Metadata, OAuthError? Error)> ResolveAsync(string? clientId, Func<CancellationToken, Task<bool>>? hasStoredSnapshot = null, CancellationToken ct = default)
        {
            var uri = ParseClientId(clientId);
            if (uri is null)
                return (null, new OAuthError("invalid_client", "client_id must be an https URL with a path (a client ID metadata document), without fragment or credentials."));

            _cache.TryGetValue(clientId!, out var cached);
            if (cached is not null && cached.Metadata.ExpiresAt > Now)
                return (cached.Metadata, null);
            // An expired copy is still the last good answer: it is served when the document cannot be refreshed right now.
            var stale = cached is not null && cached.Metadata.ExpiresAt + StaleRetention > Now ? cached.Metadata : null;

            if (!await AllowFetchAsync(clientId!, uri.Host, stale is not null, hasStoredSnapshot, ct))
                return stale is not null ? (stale, null) : (null, new FetchError("temporarily_unavailable", "Too many client lookups. Try again in a minute.", Upstream: false));

            try
            {
                var document = await GetAsync(uri, "application/json", MaxDocumentBytes, ct);
                if (!IsJson(document.ContentType))
                    throw new ClientMetadataException("The client metadata document must be served as application/json.");

                var metadata = Parse(clientId!, document.Body, document.CacheLifetime);
                Store(metadata);
                return (metadata, null);
            }
            catch (ClientMetadataException ex)
            {
                // A server that answers 5xx or 429 is having a bad moment; one that answers with a bad document or 404 is saying no. Only the first
                // counts against the host: anyone can make a 404 or a bad document appear on any path of any host.
                if (ex.Transient)
                    _hostFailures.TryAcquire(uri.Host.ToLowerInvariant(), int.MaxValue, Now);
                if (ex.Transient && stale is not null)
                    return (stale, null);
                return (null, ex.Transient ? Unavailable() : Invalid(ex.Message));
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or IOException or System.Net.Sockets.SocketException && !ct.IsCancellationRequested)
            {
                if (ex is HttpRequestException { InnerException: SsrfBlockedException } || ex is SsrfBlockedException)
                    return (null, Invalid("The client metadata URL points to a non-public address."));
                _hostFailures.TryAcquire(uri.Host.ToLowerInvariant(), int.MaxValue, Now);
                return stale is not null ? (stale, null) : (null, Unavailable());
            }
        }

        /// <summary>The client's logo as a data URI, so the user's browser never contacts the client's host. Null when there is none or it is not a plain image.</summary>
        public async Task<string?> GetLogoDataUriAsync(McpClientMetadata metadata, CancellationToken ct = default)
        {
            if (metadata.LogoUri is null || !_cache.TryGetValue(metadata.ClientId, out var entry))
                return null;
            if (entry.LogoTried)
                return entry.LogoDataUri;

            string? dataUri = null;
            if (Uri.TryCreate(metadata.LogoUri, UriKind.Absolute, out var logo) && IsPlausiblePublicUrl(logo) && await AllowFetchAsync(metadata.LogoUri, logo.Host, false, null, ct))
            {
                try
                {
                    var image = await GetAsync(logo, "image/png,image/jpeg,image/webp,image/gif", MaxLogoBytes, ct);
                    if (SniffImage(image.Body) is { } mime)
                        dataUri = $"data:{mime};base64,{Convert.ToBase64String(image.Body)}";
                }
                catch (Exception ex) when (ex is ClientMetadataException or HttpRequestException or TaskCanceledException or IOException)
                {
                    if (ex is not ClientMetadataException { Transient: false } && ex is not HttpRequestException { InnerException: SsrfBlockedException })
                        _hostFailures.TryAcquire(logo.Host.ToLowerInvariant(), int.MaxValue, Now);
                    // A missing logo is never fatal: the consent screen simply shows none.
                }
            }

            entry.LogoDataUri = dataUri;
            entry.LogoTried = true;
            return dataUri;
        }

        private void Store(McpClientMetadata metadata)
        {
            if (_cache.Count >= MaxCacheEntries)
            {
                foreach (var key in _cache.Where(p => p.Value.Metadata.ExpiresAt + StaleRetention <= Now).Select(p => p.Key).ToList())
                    _cache.TryRemove(key, out _);
                if (_cache.Count >= MaxCacheEntries)
                    foreach (var key in _cache.OrderBy(p => p.Value.Metadata.FetchedAt).Take(MaxCacheEntries / 10).Select(p => p.Key).ToList())
                        _cache.TryRemove(key, out _);
            }
            _cache[metadata.ClientId] = new CacheEntry(metadata);
        }

        /// <summary>
        /// Cache misses are limited per caller address and per client_id URL, never per host: a flood of made-up paths on a popular host must not lock out the
        /// real clients there. A host only gets a budget for fetches that failed upstream (5xx, 429, network, timeout), and a client that already has a good copy or a stored snapshot is exempt from it.
        /// </summary>
        private async Task<bool> AllowFetchAsync(string key, string host, bool hasGoodCopy, Func<CancellationToken, Task<bool>>? hasStoredSnapshot, CancellationToken ct)
        {
            var ip = _accessor?.HttpContext?.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var options = _options.Value;
            var allowed = _perIp.TryAcquire(ip, options.MaxMetadataFetchesPerIpPerMinute, Now) & _perClient.TryAcquire(key, options.MaxMetadataFetchesPerClientPerMinute, Now);
            if (!allowed)
                return false;
            if (hasGoodCopy || !_hostFailures.IsOver(host.ToLowerInvariant(), options.MaxMetadataFailuresPerHostPerMinute, Now))
                return true;
            return hasStoredSnapshot is not null && await hasStoredSnapshot(ct);
        }

        private async Task<Fetched> GetAsync(Uri uri, string accept, int maxBytes, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(FetchTimeout);

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.ParseAdd(accept);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);

            if ((int)response.StatusCode is >= 300 and < 400)
                throw new ClientMetadataException("The client metadata URL redirects. Redirects are not followed; serve the document at the client_id URL itself.");
            if (!response.IsSuccessStatusCode)
                throw new ClientMetadataException($"The client metadata URL answered {(int)response.StatusCode}.", transient: (int)response.StatusCode is 429 or >= 500);
            if (response.Content.Headers.ContentLength > maxBytes)
                throw new ClientMetadataException($"The response is larger than {maxBytes / 1024} KB.");

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(chunk, timeout.Token)) > 0)
            {
                if (buffer.Length + read > maxBytes)
                    throw new ClientMetadataException($"The response is larger than {maxBytes / 1024} KB.");
                buffer.Write(chunk, 0, read);
            }

            var control = response.Headers.CacheControl;
            var lifetime = control?.NoStore == true || control?.NoCache == true ? MinCacheTime : control?.MaxAge ?? DefaultCacheTime;
            lifetime = lifetime < MinCacheTime ? MinCacheTime : lifetime > MaxCacheTime ? MaxCacheTime : lifetime;
            return new Fetched(buffer.ToArray(), response.Content.Headers.ContentType?.MediaType, lifetime);
        }

        private McpClientMetadata Parse(string clientId, byte[] body, TimeSpan lifetime)
        {
            JsonDocument json;
            try
            {
                json = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
            }
            catch (JsonException)
            {
                throw new ClientMetadataException("The client metadata document is not valid JSON.");
            }

            using (json)
            {
                var root = json.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    throw new ClientMetadataException("The client metadata document must be a JSON object.");

                if (Str(root, "client_id") != clientId)
                    throw new ClientMetadataException("client_id in the document must equal the URL it was fetched from.");
                if (root.TryGetProperty("client_secret", out _) || root.TryGetProperty("client_secret_expires_at", out _))
                    throw new ClientMetadataException("Clients of this server are public: the document must not contain a client_secret.");
                if (root.TryGetProperty("token_endpoint_auth_method", out var method) && !(method.ValueKind == JsonValueKind.String && method.GetString() == McpOAuthService.AuthMethodNone))
                    throw new ClientMetadataException("token_endpoint_auth_method must be \"none\".");

                if (!root.TryGetProperty("redirect_uris", out var uris) || uris.ValueKind != JsonValueKind.Array || uris.GetArrayLength() is 0 or > MaxRedirectUris)
                    throw new ClientMetadataException($"redirect_uris must list between 1 and {MaxRedirectUris} URIs.");
                var redirects = new List<string>();
                foreach (var item in uris.EnumerateArray())
                {
                    var value = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                    if (!RedirectUris.IsAllowedForRegistration(value))
                        throw new ClientMetadataException("A redirect URI is not allowed. Use https, a private-use scheme, or http on a loopback address.");
                    redirects.Add(value!);
                }

                var host = new Uri(clientId).Host;
                var name = Clean(Str(root, "client_name"), MaxNameLength);
                var clientUri = HttpsOrNull(Str(root, "client_uri"));
                var logoUri = HttpsOrNull(Str(root, "logo_uri"));
                var now = Now;
                return new McpClientMetadata(clientId, string.IsNullOrWhiteSpace(name) ? host : name, redirects.Distinct(StringComparer.Ordinal).ToList(), clientUri, logoUri, now, now.Add(lifetime));
            }
        }

        private static string? Str(JsonElement root, string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        private static string? HttpsOrNull(string? value)
        {
            if (value is null || value.Length > MaxUrlLength || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo))
                return null;
            return value;
        }

        /// <summary>Removes control and bidirectional-override characters (they can reorder what the user reads), collapses whitespace, truncates.</summary>
        public static string Clean(string? value, int max)
        {
            if (value is null)
                return "";
            var builder = new StringBuilder();
            foreach (var c in value)
            {
                if (char.IsControl(c) && !char.IsWhiteSpace(c))
                    continue;
                if (c is >= '‪' and <= '‮' or >= '⁦' and <= '⁩' or '‎' or '‏' or '؜' or '​' or '﻿')
                    continue;
                builder.Append(char.IsWhiteSpace(c) ? ' ' : c);
            }
            var text = string.Join(' ', builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
            return text.Length <= max ? text : text[..max];
        }

        private static bool IsJson(string? mediaType) => mediaType is not null && (mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase) || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase));

        private static OAuthError Invalid(string description) => new("invalid_client", description);

        private static OAuthError Unavailable() => new FetchError("temporarily_unavailable", "The client metadata document could not be fetched right now. Try again in a minute.", Upstream: true);

        private static string? SniffImage(byte[] b)
        {
            if (b.Length > 12 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47)
                return "image/png";
            if (b.Length > 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF)
                return "image/jpeg";
            if (b.Length > 6 && b[0] == 'G' && b[1] == 'I' && b[2] == 'F' && b[3] == '8')
                return "image/gif";
            if (b.Length > 12 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F' && b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P')
                return "image/webp";
            return null;
        }

        public void Dispose() => _http.Dispose();

        private sealed record Fetched(byte[] Body, string? ContentType, TimeSpan CacheLifetime);

        private sealed class ClientMetadataException(string message, bool transient = false) : Exception(message)
        {
            public bool Transient { get; } = transient;
        }

        private sealed class CacheEntry(McpClientMetadata metadata)
        {
            public McpClientMetadata Metadata { get; } = metadata;
            public string? LogoDataUri { get; set; }
            public bool LogoTried { get; set; }
        }

        /// <summary>A fixed one-minute window per key, in memory. Good enough: it only has to blunt floods, and a restart forgiving everyone is harmless.</summary>
        private sealed class RateWindow
        {
            private readonly Dictionary<string, (DateTime Start, int Count)> _windows = new();
            private readonly object _gate = new();

            public bool IsOver(string key, int limit, DateTime now)
            {
                lock (_gate)
                    return _windows.TryGetValue(key, out var w) && now - w.Start <= TimeSpan.FromMinutes(1) && w.Count >= limit;
            }

            public bool TryAcquire(string key, int limit, DateTime now)
            {
                lock (_gate)
                {
                    if (_windows.Count > 10_000)
                        foreach (var stale in _windows.Where(w => now - w.Value.Start > TimeSpan.FromMinutes(1)).Select(w => w.Key).ToList())
                            _windows.Remove(stale);

                    var (start, count) = _windows.TryGetValue(key, out var w) && now - w.Start <= TimeSpan.FromMinutes(1) ? w : (now, 0);
                    if (count >= limit)
                        return false;
                    _windows[key] = (start, count + 1);
                    return true;
                }
            }
        }
    }
}
