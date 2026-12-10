using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Schuly.Domain;
using Schuly.Infrastructure;
using Schuly.Infrastructure.Mcp;
using Toamaisutaa.Abstractions;

namespace Schuly.Tests.Mcp
{
    public sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;

        public void Advance(TimeSpan by) => Now += by;
    }

    public static class McpTestSupport
    {
        public const string Resource = "https://app.schuly.test/mcp";
        public const string Issuer = "https://app.schuly.test";
        public const string Redirect = "https://claude.ai/api/mcp/auth_callback";

        private static readonly ConditionalWeakTable<McpOAuthService, CimdHandler> Handlers = new();

        public static (McpOAuthService OAuth, McpApiKeyService Keys, MutableTimeProvider Time) Services(SchulyDbContext db, McpOAuthOptions? options = null)
        {
            var time = new MutableTimeProvider(DateTimeOffset.UtcNow);
            var opts = Options.Create(options ?? new McpOAuthOptions());
            var handler = new CimdHandler();
            var oauth = new McpOAuthService(db, opts, time, new McpClientMetadataFetcher(opts, time, null, handler));
            Handlers.Add(oauth, handler);
            return (oauth, new McpApiKeyService(db, oauth, opts, time), time);
        }

        public static CimdHandler HandlerOf(McpOAuthService oauth) => Handlers.TryGetValue(oauth, out var handler) ? handler : throw new InvalidOperationException("Create the service with Services().");

        /// <summary>An application user backed by a Toamaisutaa account, so security stamp and disabled checks have something to read.</summary>
        public static (ApplicationUser User, ToamaisutaaUser Account) NewUser(SchulyDbContext db)
        {
            var account = new ToamaisutaaUser { Id = Guid.NewGuid(), UserName = "student" + Guid.NewGuid().ToString("N")[..6], Email = "student@schuly.test", SecurityStamp = Guid.NewGuid().ToString("N"), CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
            var user = new ApplicationUser { Id = Guid.NewGuid(), ExternalId = account.Id.ToString(), Email = "student@schuly.test" };
            db.Set<ToamaisutaaUser>().Add(account);
            db.ApplicationUsers.Add(user);
            db.SaveChanges();
            return (user, account);
        }

        /// <summary>Serves a fresh client ID metadata document for an app and returns its client_id URL.</summary>
        public static Task<string> RegisterAsync(McpOAuthService oauth, params string[] redirects) => Task.FromResult(HandlerOf(oauth).AddClient("Claude", redirects.Length == 0 ? [Redirect] : redirects));

        public static AuthorizationRequest Request(string clientId, string challenge, string redirect = Redirect, string? scope = null, string method = "S256") =>
            new("code", clientId, redirect, scope, "state-123", challenge, method, Resource);

        public const string Verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk-long-enough-verifier";
    }

    /// <summary>Stands in for the internet: serves client metadata documents (and anything else a test adds) without any network.</summary>
    public sealed class CimdHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, Func<HttpRequestMessage, HttpResponseMessage>> _routes = new(StringComparer.Ordinal);
        private int _counter;

        public List<string> Requests { get; } = [];

        public string AddClient(string name, string[] redirects, Action<Dictionary<string, object?>>? tweak = null, string? clientId = null)
        {
            clientId ??= $"https://app{Interlocked.Increment(ref _counter)}-{Guid.NewGuid():N}.example/oauth/client.json";
            var document = new Dictionary<string, object?> { ["client_id"] = clientId, ["client_name"] = name, ["redirect_uris"] = redirects, ["token_endpoint_auth_method"] = "none" };
            tweak?.Invoke(document);
            Serve(clientId, JsonSerializer.Serialize(document));
            return clientId;
        }

        public void Serve(string url, string body, string contentType = "application/json", HttpStatusCode status = HttpStatusCode.OK, Action<HttpResponseMessage>? configure = null) =>
            _routes[url] = _ =>
            {
                var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, contentType) };
                configure?.Invoke(response);
                return response;
            };

        public void ServeBytes(string url, byte[] body, string contentType) =>
            _routes[url] = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) { Headers = { { "Content-Type", contentType } } } };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            Requests.Add(url);
            return Task.FromResult(_routes.TryGetValue(url, out var route) ? route(request) : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
