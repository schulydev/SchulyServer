using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Options;
using Schuly.Infrastructure.Mcp;
using static Schuly.Tests.Mcp.McpTestSupport;

namespace Schuly.Tests.Mcp
{
    public class McpClientMetadataTests
    {
        private const string Id = "https://client.example/oauth/client.json";

        private static (McpClientMetadataFetcher Fetcher, CimdHandler Handler, MutableTimeProvider Time) Create(McpOAuthOptions? options = null)
        {
            var time = new MutableTimeProvider(DateTimeOffset.UtcNow);
            var handler = new CimdHandler();
            return (new McpClientMetadataFetcher(Options.Create(options ?? new McpOAuthOptions()), time, null, handler), handler, time);
        }

        [Test]
        [Arguments("http://client.example/oauth/client.json")]
        [Arguments("https://client.example")]
        [Arguments("https://client.example/")]
        [Arguments("https://client.example/a#frag")]
        [Arguments("https://user:pw@client.example/a")]
        [Arguments("https://client.example/a?token=abc")]
        [Arguments("https://client.example/a?api_key=abc")]
        [Arguments("https://client.example/a/../b")]
        [Arguments("https://client.example:8443/a")]
        [Arguments("https://127.0.0.1/a")]
        [Arguments("https://2130706433/a")]
        [Arguments("https://0x7f000001/a")]
        [Arguments("https://0177.0.0.1/a")]
        [Arguments("https://[::1]/a")]
        [Arguments("https://[::ffff:10.0.0.1]/a")]
        [Arguments("https://169.254.169.254/latest/meta-data")]
        [Arguments("https://localhost/a")]
        [Arguments("https://intranet/a")]
        [Arguments("https://printer.local/a")]
        [Arguments("mcp_legacyregisteredid")]
        [Arguments("")]
        public async Task Unsafe_or_malformed_client_ids_are_refused_before_any_request(string clientId)
        {
            var (fetcher, handler, _) = Create();

            var (metadata, error) = await fetcher.ResolveAsync(clientId);

            await Assert.That(metadata).IsNull();
            await Assert.That(error!.Error).IsEqualTo("invalid_client");
            await Assert.That(handler.Requests).IsEmpty();
        }

        [Test]
        [Arguments("127.0.0.1", false)]
        [Arguments("10.1.2.3", false)]
        [Arguments("172.16.0.1", false)]
        [Arguments("172.31.255.255", false)]
        [Arguments("192.168.1.1", false)]
        [Arguments("169.254.169.254", false)]
        [Arguments("100.64.0.1", false)]
        [Arguments("0.0.0.0", false)]
        [Arguments("224.0.0.1", false)]
        [Arguments("255.255.255.255", false)]
        [Arguments("198.18.0.1", false)]
        [Arguments("::", false)]
        [Arguments("::1", false)]
        [Arguments("fc00::1", false)]
        [Arguments("fd12:3456::1", false)]
        [Arguments("fe80::1", false)]
        [Arguments("ff02::1", false)]
        [Arguments("::ffff:127.0.0.1", false)]
        [Arguments("::ffff:10.0.0.1", false)]
        [Arguments("::ffff:169.254.169.254", false)]
        [Arguments("2002:7f00:0001::1", false)]
        [Arguments("2001:db8::1", false)]
        [Arguments("8.8.8.8", true)]
        [Arguments("172.32.0.1", true)]
        [Arguments("100.128.0.1", true)]
        [Arguments("93.184.216.34", true)]
        [Arguments("::ffff:8.8.8.8", true)]
        [Arguments("2606:4700:4700::1111", true)]
        public async Task Only_public_addresses_pass_the_guard(string address, bool expected)
        {
            await Assert.That(SsrfGuard.IsPublicAddress(IPAddress.Parse(address))).IsEqualTo(expected);
        }

        [Test]
        public async Task A_hostname_that_resolves_to_a_private_address_is_refused_at_connect_time()
        {
            Task<IPAddress[]> Resolve(string host, CancellationToken ct) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34"), IPAddress.Parse("10.0.0.5") });

            await Assert.That(async () => await SsrfGuard.ConnectAsync("rebind.example", 443, Resolve, CancellationToken.None)).Throws<SsrfBlockedException>();
            await Assert.That(async () => await SsrfGuard.ConnectAsync("169.254.169.254", 80, (_, _) => Task.FromResult(Array.Empty<IPAddress>()), CancellationToken.None)).Throws<SsrfBlockedException>();
        }

        [Test]
        public async Task The_real_handler_cannot_reach_loopback_even_through_a_fake_dns_answer()
        {
            using var client = new HttpClient(McpClientMetadataFetcher.CreateGuardedHandler((_, _) => Task.FromResult(new[] { IPAddress.Loopback })));

            await Assert.That(async () => await client.GetAsync("https://client.example/oauth/client.json")).Throws<HttpRequestException>();
        }

        [Test]
        public async Task A_valid_document_is_accepted_cleaned_and_cached()
        {
            var (fetcher, handler, time) = Create();
            handler.AddClient("  Claude‮  \n Code ", ["https://claude.ai/api/mcp/auth_callback", "http://127.0.0.1:33418/cb", "cursor://anysphere.cursor-mcp/oauth/callback"], d =>
            {
                d["client_uri"] = "https://claude.ai";
                d["logo_uri"] = "http://insecure.example/logo.png";
            }, Id);

            var (first, error) = await fetcher.ResolveAsync(Id);
            var (second, _) = await fetcher.ResolveAsync(Id);

            await Assert.That(error).IsNull();
            await Assert.That(first!.ClientName).IsEqualTo("Claude Code");
            await Assert.That(first.RedirectUris.Count).IsEqualTo(3);
            await Assert.That(first.ClientUri).IsEqualTo("https://claude.ai");
            await Assert.That(first.LogoUri).IsNull();
            await Assert.That(second).IsSameReferenceAs(first);
            await Assert.That(handler.Requests.Count).IsEqualTo(1);

            // Default lifetime is an hour; after that the document is fetched again.
            time.Advance(TimeSpan.FromMinutes(61));
            await fetcher.ResolveAsync(Id);
            await Assert.That(handler.Requests.Count).IsEqualTo(2);
        }

        [Test]
        public async Task Cache_control_max_age_is_honored_within_five_minutes_and_a_day()
        {
            var (fetcher, handler, _) = Create();
            string Document(string url) => $$"""{"client_id":"{{url}}","redirect_uris":["https://c.example/cb"]}""";
            var short1 = "https://short.example/c.json";
            var long1 = "https://long.example/c.json";
            handler.Serve(short1, Document(short1), configure: r => r.Headers.CacheControl = new CacheControlHeaderValue { MaxAge = TimeSpan.FromSeconds(1) });
            handler.Serve(long1, Document(long1), configure: r => r.Headers.CacheControl = new CacheControlHeaderValue { MaxAge = TimeSpan.FromDays(30) });

            var (a, _) = await fetcher.ResolveAsync(short1);
            var (b, _) = await fetcher.ResolveAsync(long1);

            await Assert.That(a!.ExpiresAt - a.FetchedAt).IsEqualTo(TimeSpan.FromMinutes(5));
            await Assert.That(b!.ExpiresAt - b.FetchedAt).IsEqualTo(TimeSpan.FromHours(24));
        }

        [Test]
        public async Task A_name_is_truncated_and_falls_back_to_the_host()
        {
            var (fetcher, handler, _) = Create();
            handler.AddClient(new string('x', 500), ["https://c.example/cb"], clientId: Id);
            var nameless = handler.AddClient("", ["https://c.example/cb"], clientId: "https://nameless.example/c.json");

            var (long1, _) = await fetcher.ResolveAsync(Id);
            var (none, _) = await fetcher.ResolveAsync(nameless);

            await Assert.That(long1!.ClientName.Length).IsEqualTo(McpClientMetadataFetcher.MaxNameLength);
            await Assert.That(none!.ClientName).IsEqualTo("nameless.example");
        }

        [Test]
        public async Task Redirects_are_never_followed()
        {
            var (fetcher, handler, _) = Create();
            handler.Serve(Id, "", status: HttpStatusCode.Redirect, configure: r => r.Headers.Location = new Uri("https://169.254.169.254/latest/meta-data"));

            var (metadata, error) = await fetcher.ResolveAsync(Id);

            await Assert.That(metadata).IsNull();
            await Assert.That(error!.Description).Contains("redirect");
            await Assert.That(handler.Requests.Count).IsEqualTo(1);
        }

        [Test]
        public async Task An_oversized_document_is_refused()
        {
            var (fetcher, handler, _) = Create();
            handler.Serve(Id, $$"""{"client_id":"{{Id}}","redirect_uris":["https://c.example/cb"],"pad":"{{new string('a', 70 * 1024)}}"}""");

            var (metadata, error) = await fetcher.ResolveAsync(Id);

            await Assert.That(metadata).IsNull();
            await Assert.That(error!.Description).Contains("larger");
        }

        [Test]
        public async Task A_document_that_is_not_json_is_refused()
        {
            var (fetcher, handler, _) = Create();
            handler.Serve(Id, $$"""{"client_id":"{{Id}}","redirect_uris":["https://c.example/cb"]}""", contentType: "text/html");
            var broken = "https://broken.example/c.json";
            handler.Serve(broken, "{not json");

            await Assert.That((await fetcher.ResolveAsync(Id)).Error!.Description).Contains("application/json");
            await Assert.That((await fetcher.ResolveAsync(broken)).Error!.Description).Contains("JSON");
        }

        [Test]
        public async Task A_missing_or_failing_document_is_refused()
        {
            var (fetcher, handler, _) = Create();
            handler.Serve("https://error.example/c.json", "", status: HttpStatusCode.InternalServerError);

            await Assert.That((await fetcher.ResolveAsync("https://missing.example/c.json")).Error!.Error).IsEqualTo("invalid_client");
            await Assert.That((await fetcher.ResolveAsync("https://error.example/c.json")).Error!.Error).IsEqualTo("invalid_client");
        }

        [Test]
        public async Task A_client_id_that_differs_from_the_url_is_refused()
        {
            var (fetcher, handler, _) = Create();
            handler.Serve(Id, """{"client_id":"https://evil.example/c.json","redirect_uris":["https://c.example/cb"]}""");

            var (metadata, error) = await fetcher.ResolveAsync(Id);

            await Assert.That(metadata).IsNull();
            await Assert.That(error!.Description).Contains("client_id");
        }

        [Test]
        [Arguments("""["http://example.com/cb"]""")]
        [Arguments("""["javascript:alert(1)"]""")]
        [Arguments("""["https://c.example/cb#frag"]""")]
        [Arguments("""["file:///etc/passwd"]""")]
        [Arguments("""["https://user:pw@c.example/cb"]""")]
        [Arguments("""[]""")]
        [Arguments("""[1]""")]
        [Arguments(""""https://c.example/cb"""")]
        [Arguments("""["https://a.example/1","https://a.example/2","https://a.example/3","https://a.example/4","https://a.example/5","https://a.example/6","https://a.example/7","https://a.example/8","https://a.example/9","https://a.example/10","https://a.example/11"]""")]
        public async Task Bad_redirect_uris_are_refused(string redirectUris)
        {
            var (fetcher, handler, _) = Create();
            handler.Serve(Id, $$"""{"client_id":"{{Id}}","redirect_uris":{{redirectUris}}}""");

            await Assert.That((await fetcher.ResolveAsync(Id)).Metadata).IsNull();
        }

        [Test]
        public async Task A_missing_redirect_uris_member_is_refused()
        {
            var (fetcher, handler, _) = Create();
            handler.Serve(Id, $$"""{"client_id":"{{Id}}"}""");

            await Assert.That((await fetcher.ResolveAsync(Id)).Metadata).IsNull();
        }

        [Test]
        [Arguments(""","client_secret":"hunter2" """)]
        [Arguments(""","client_secret_expires_at":0""")]
        [Arguments(""","token_endpoint_auth_method":"client_secret_basic" """)]
        [Arguments(""","token_endpoint_auth_method":"private_key_jwt" """)]
        public async Task Confidential_clients_are_refused(string extra)
        {
            var (fetcher, handler, _) = Create();
            handler.Serve(Id, $$"""{"client_id":"{{Id}}","redirect_uris":["https://c.example/cb"]{{extra}}}""");

            await Assert.That((await fetcher.ResolveAsync(Id)).Metadata).IsNull();
        }

        [Test]
        public async Task Fetches_are_rate_limited_per_ip_and_per_host_but_cache_hits_are_free()
        {
            var (fetcher, handler, _) = Create(new McpOAuthOptions { MaxMetadataFetchesPerIpPerMinute = 3, MaxMetadataFetchesPerHostPerMinute = 2 });
            for (var i = 0; i < 2; i++)
                handler.AddClient("c", ["https://c.example/cb"], clientId: $"https://same.example/{i}.json");
            handler.AddClient("c", ["https://c.example/cb"], clientId: "https://same.example/over.json");
            handler.AddClient("c", ["https://c.example/cb"], clientId: "https://other.example/a.json");
            handler.AddClient("c", ["https://c.example/cb"], clientId: "https://third.example/a.json");

            await fetcher.ResolveAsync("https://same.example/0.json");
            await fetcher.ResolveAsync("https://same.example/0.json");
            await fetcher.ResolveAsync("https://same.example/1.json");
            var perHost = await fetcher.ResolveAsync("https://same.example/over.json");
            // The refused attempt above still spent the caller's budget: this is the third lookup of the minute.
            await fetcher.ResolveAsync("https://other.example/a.json");
            var perIp = await fetcher.ResolveAsync("https://third.example/a.json");

            await Assert.That(perHost.Error!.Error).IsEqualTo("temporarily_unavailable");
            await Assert.That(perIp.Error!.Error).IsEqualTo("temporarily_unavailable");
        }

        [Test]
        public async Task A_logo_is_fetched_by_the_server_and_returned_as_a_data_uri_only_for_real_images()
        {
            var (fetcher, handler, _) = Create();
            var logo = "https://client.example/logo.png";
            handler.AddClient("Client", ["https://c.example/cb"], d => d["logo_uri"] = logo, Id);
            handler.ServeBytes(logo, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0, 1, 2], "image/png");
            var (metadata, _) = await fetcher.ResolveAsync(Id);

            var uri = await fetcher.GetLogoDataUriAsync(metadata!);
            await fetcher.GetLogoDataUriAsync(metadata!);

            await Assert.That(uri!).StartsWith("data:image/png;base64,");
            await Assert.That(handler.Requests.Count(r => r == logo)).IsEqualTo(1);

            var html = "https://client2.example/logo.png";
            var second = handler.AddClient("Client", ["https://c.example/cb"], d => d["logo_uri"] = html, "https://client2.example/c.json");
            handler.ServeBytes(html, Encoding.UTF8.GetBytes("<script>alert(1)</script>"), "image/png");
            var (other, _) = await fetcher.ResolveAsync(second);
            await Assert.That(await fetcher.GetLogoDataUriAsync(other!)).IsNull();
        }

        [Test]
        public async Task Authorization_requests_resolve_the_client_and_approval_stores_a_snapshot()
        {
            using var db = Schuly.Tests.TestHelpers.TestDb.NewContext(nameof(Authorization_requests_resolve_the_client_and_approval_stores_a_snapshot));
            var (oauth, _, _) = Services(db);
            var (user, _) = NewUser(db);
            var clientId = HandlerOf(oauth).AddClient("Claude", [Redirect], d => d["client_uri"] = "https://claude.ai");

            var check = await oauth.CheckAuthorizationRequestAsync(Request(clientId, Pkce.ChallengeFor(Verifier)), Resource);
            await Assert.That(check.Status).IsEqualTo(AuthorizationRequestStatus.Valid);
            await Assert.That(check.ClientName).IsEqualTo("Claude");
            await Assert.That(db.McpOAuthClients.Any()).IsFalse();

            await oauth.ApproveAsync(user.Id, Request(clientId, Pkce.ChallengeFor(Verifier)), Resource, Schuly.Domain.Mcp.McpPermissionSet.ReadOnly());
            var stored = db.McpOAuthClients.Single();
            await Assert.That(stored.ClientId).IsEqualTo(clientId);
            await Assert.That(stored.ClientUri).IsEqualTo("https://claude.ai");
            await Assert.That(stored.MetadataExpiresAt).IsNotNull();
        }
    }
}
