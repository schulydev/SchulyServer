using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Schuly.API.ApiKeys;
using Schuly.API.Controllers;
using Schuly.API.Extensions;
using Schuly.Infrastructure.Mcp;
using Schuly.Tests.Mcp;

namespace Schuly.Tests
{
    public class RateLimitHardeningTests
    {
        private sealed class Host(WebApplication app, TaskCompletionSource gate, int[] inFlight) : IAsyncDisposable
        {
            public async Task WaitForInFlight(int count)
            {
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (Volatile.Read(ref inFlight[0]) < count && DateTime.UtcNow < deadline)
                    await Task.Delay(10);
            }

            public HttpClient Http { get; } = app.GetTestClient();
            public TaskCompletionSource Gate { get; } = gate;
            public IServiceProvider Services => app.Services;

            public async ValueTask DisposeAsync()
            {
                Gate.TrySetResult();
                Http.Dispose();
                await app.DisposeAsync();
            }

            public Task<HttpResponseMessage> Send(HttpMethod method, string path, string? ip = "203.0.113.1", string? user = null, string? key = null, object? body = null)
            {
                var request = new HttpRequestMessage(method, path);
                if (ip is not null)
                    request.Headers.Add("X-Test-IP", ip);
                if (user is not null)
                    request.Headers.Add("X-Test-User", user);
                if (key is not null)
                    request.Headers.Add("X-Test-Key", key);
                if (body is not null)
                    request.Content = JsonContent.Create(body);
                return Http.SendAsync(request);
            }

            public Task<HttpResponseMessage> Get(string path, string? ip = "203.0.113.1", string? user = null, string? key = null) => Send(HttpMethod.Get, path, ip, user, key);

            public Task<HttpResponseMessage> Login(string identifier, string password = "wrong", string? ip = "203.0.113.1") => Send(HttpMethod.Post, "/auth/login", ip, body: new { identifier, password });
        }

        private static async Task<Host> StartAsync(params (string Key, string Value)[] settings)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
            builder.WebHost.UseTestServer();
            // High defaults so each test only meets the limit it sets.
            var values = new Dictionary<string, string?>
            {
                ["RateLimits:PerUserPerMinute"] = "10000", ["RateLimits:PerIpPerMinute"] = "10000",
                ["RateLimits:SignIn:PerIpPerMinute"] = "10000", ["RateLimits:SignIn:RefreshPerIpPerMinute"] = "10000", ["RateLimits:SignIn:PerAccountAttempts"] = "10000",
                ["RateLimits:Anonymous:CredentialPerIpPerMinute"] = "10000", ["RateLimits:Anonymous:DataPerIpPerMinute"] = "10000", ["RateLimits:Anonymous:DownloadPerIpPerMinute"] = "10000",
                ["RateLimits:Anonymous:GeneralPerIpPerMinute"] = "10000", ["RateLimits:Anonymous:ConcurrentPerIp"] = "10000",
                ["RateLimits:Expensive:ConcurrentPerUser"] = "10000",
                ["RateLimits:ApiKeys:PerKeyPerMinute"] = "10000", ["RateLimits:ApiKeys:PerKeyPerDay"] = "100000",
            };
            foreach (var (key, value) in settings)
                values[key] = value;
            builder.Configuration.AddInMemoryCollection(values);
            builder.Services.AddSchulyRateLimiting(builder.Configuration);
            builder.Services.AddRouting();

            var app = builder.Build();
            app.Use(async (context, next) =>
            {
                if (context.Request.Headers.TryGetValue("X-Test-IP", out var ip))
                    context.Connection.RemoteIpAddress = IPAddress.Parse(ip.ToString());
                var claims = new List<Claim>();
                if (context.Request.Headers.TryGetValue("X-Test-User", out var user))
                    claims.Add(new Claim("sub", user.ToString()));
                if (context.Request.Headers.TryGetValue("X-Test-Key", out var key))
                    claims.AddRange([new Claim("sub", "key-owner"), new Claim(ApiKeyAuthenticationHandler.AuthClaim, ApiKeyAuthenticationHandler.AuthKind), new Claim(ApiKeyAuthenticationHandler.KeyIdClaim, key.ToString())]);
                if (claims.Count > 0)
                    context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
                await next();
            });
            app.UseRouting();
            app.UseRateLimiter();
            app.UseSchulyAccountAttemptLimits();
            app.UseEndpoints(_ => { });

            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var inFlight = new int[1];
            app.MapPost("/auth/login", async (HttpContext c) =>
            {
                try
                {
                    var body = await c.Request.ReadFromJsonAsync<Dictionary<string, string>>();
                    return body?["password"] == "ok" ? Results.Ok() : Results.Unauthorized();
                }
                catch (Exception)
                {
                    return Results.Unauthorized();
                }
            });
            foreach (var path in new[] { "/auth/refresh", "/auth/register", "/auth/password/forgot", "/auth/2fa/verify", "/api/plugins/schulware/stateless/login", "/api/plugins/odaorg/stateless/data", "/api/plugins/newplugin/stateless/login", "/api/plugins/schulware/stateless/refresh" })
                app.MapPost(path, () => Results.Ok());
            foreach (var path in new[] { "/api/plugins/schulware/stateless/grades", "/api/plugins/schulware/stateless/documents/download", "/api/plugins/other/stateless/exams", "/api/app/school-systems", "/api/ping" })
                app.MapGet(path, () => Results.Ok());
            app.MapGet("/api/export", () => Results.Ok()).RequireRateLimiting(ExpensiveRateLimitPolicies.Export);
            app.MapGet("/api/sync", () => Results.Ok()).RequireRateLimiting(ExpensiveRateLimitPolicies.Sync);
            app.MapGet("/api/download", () => Results.Ok()).RequireRateLimiting(ExpensiveRateLimitPolicies.Download);
            app.MapPost("/api/keys", () => Results.Ok()).RequireRateLimiting(ExpensiveRateLimitPolicies.ApiKeyCreate);
            app.MapGet("/api/plugins/slow/stateless/wait", async () =>
            {
                Interlocked.Increment(ref inFlight[0]);
                await gate.Task;
                return Results.Ok();
            });
            app.MapGet("/api/heavy", async () =>
            {
                Interlocked.Increment(ref inFlight[0]);
                await gate.Task;
                return Results.Ok();
            }).WithMetadata(new HeavyRequestAttribute());
            await app.StartAsync();
            return new Host(app, gate, inFlight);
        }

        private static async Task AssertRejected(HttpResponseMessage response)
        {
            await Assert.That((int)response.StatusCode).IsEqualTo(429);
            await Assert.That(response.Headers.RetryAfter?.Delta is { } delta && delta >= TimeSpan.FromSeconds(1)).IsTrue();
            var body = await response.Content.ReadFromJsonAsync<Dictionary<string, string>>();
            await Assert.That(body!["message"]).IsNotEmpty();
        }

        [Test]
        public async Task Sign_in_is_capped_per_ip_and_other_addresses_are_unaffected()
        {
            await using var host = await StartAsync(("RateLimits:SignIn:PerIpPerMinute", "3"));

            for (var i = 0; i < 3; i++)
                await Assert.That((int)(await host.Login($"user{i}")).StatusCode).IsEqualTo(401);
            await AssertRejected(await host.Login("another"));
            await AssertRejected(await host.Send(HttpMethod.Post, "/auth/password/forgot", body: new { email = "a@example.com" }));
            await Assert.That((int)(await host.Login("another", ip: "203.0.113.2")).StatusCode).IsEqualTo(401);
            await Assert.That((int)(await host.Send(HttpMethod.Post, "/auth/refresh")).StatusCode).IsEqualTo(200);
        }

        [Test]
        public async Task Sign_in_counts_an_ipv6_client_as_its_64()
        {
            await using var host = await StartAsync(("RateLimits:SignIn:PerIpPerMinute", "1"));

            await Assert.That((int)(await host.Login("a", ip: "2001:db8:1:2::1")).StatusCode).IsEqualTo(401);
            await AssertRejected(await host.Login("b", ip: "2001:db8:1:2::2"));
            await Assert.That((int)(await host.Login("c", ip: "2001:db8:1:3::1")).StatusCode).IsEqualTo(401);
        }

        [Test]
        public async Task Refresh_has_its_own_looser_ip_limit()
        {
            await using var host = await StartAsync(("RateLimits:SignIn:RefreshPerIpPerMinute", "2"));

            await Assert.That((int)(await host.Send(HttpMethod.Post, "/auth/refresh")).StatusCode).IsEqualTo(200);
            await Assert.That((int)(await host.Send(HttpMethod.Post, "/auth/refresh")).StatusCode).IsEqualTo(200);
            await AssertRejected(await host.Send(HttpMethod.Post, "/auth/refresh"));
        }

        [Test]
        public async Task Failed_sign_ins_are_capped_per_account_across_addresses()
        {
            await using var host = await StartAsync(("RateLimits:SignIn:PerAccountAttempts", "3"));

            await Assert.That((int)(await host.Login("Victim@Example.com", ip: "198.51.100.1")).StatusCode).IsEqualTo(401);
            await Assert.That((int)(await host.Login("victim@example.com", ip: "198.51.100.2")).StatusCode).IsEqualTo(401);
            await Assert.That((int)(await host.Login("  VICTIM@example.com ", ip: "198.51.100.3")).StatusCode).IsEqualTo(401);
            await AssertRejected(await host.Login("victim@example.com", ip: "198.51.100.4"));
            await AssertRejected(await host.Login("victim@example.com", "ok", ip: "198.51.100.5"));
            await Assert.That((int)(await host.Login("someone-else@example.com", ip: "198.51.100.4")).StatusCode).IsEqualTo(401);
        }

        [Test]
        public async Task Account_limit_answers_the_same_for_accounts_that_do_not_exist()
        {
            await using var host = await StartAsync(("RateLimits:SignIn:PerAccountAttempts", "2"));

            for (var i = 0; i < 2; i++)
                await host.Login("nobody-here@example.com", ip: $"198.51.100.{i + 1}");
            var response = await host.Login("nobody-here@example.com", ip: "198.51.100.9");

            await AssertRejected(response);
            await Assert.That(await response.Content.ReadAsStringAsync()).DoesNotContain("exist");
        }

        [Test]
        public async Task Successful_sign_ins_do_not_use_up_the_account_limit()
        {
            await using var host = await StartAsync(("RateLimits:SignIn:PerAccountAttempts", "2"));

            for (var i = 0; i < 6; i++)
                await Assert.That((int)(await host.Login("student@example.com", "ok", ip: $"198.51.100.{i + 1}")).StatusCode).IsEqualTo(200);
            await Assert.That((int)(await host.Login("student@example.com", "wrong")).StatusCode).IsEqualTo(401);
        }

        [Test]
        public async Task Mail_sending_routes_count_every_request_per_address()
        {
            await using var host = await StartAsync(("RateLimits:SignIn:PerAccountAttempts", "2"));

            await Assert.That((int)(await host.Send(HttpMethod.Post, "/auth/password/forgot", "198.51.100.1", body: new { email = "a@example.com" })).StatusCode).IsEqualTo(200);
            await Assert.That((int)(await host.Send(HttpMethod.Post, "/auth/password/forgot", "198.51.100.2", body: new { email = "A@example.com" })).StatusCode).IsEqualTo(200);
            await AssertRejected(await host.Send(HttpMethod.Post, "/auth/password/forgot", "198.51.100.3", body: new { email = "a@example.com" }));
            await Assert.That((int)(await host.Send(HttpMethod.Post, "/auth/password/forgot", "198.51.100.3", body: new { email = "b@example.com" })).StatusCode).IsEqualTo(200);
        }

        [Test]
        public async Task Two_factor_codes_are_capped_per_challenge()
        {
            await using var host = await StartAsync(("RateLimits:SignIn:PerAccountAttempts", "2"));

            await Assert.That((int)(await host.Send(HttpMethod.Post, "/auth/2fa/verify", "198.51.100.1", body: new { challenge = "c1", code = "1" })).StatusCode).IsEqualTo(200);
            await Assert.That((int)(await host.Send(HttpMethod.Post, "/auth/2fa/verify", "198.51.100.2", body: new { challenge = "c1", code = "2" })).StatusCode).IsEqualTo(200);
            await Assert.That((int)(await host.Send(HttpMethod.Post, "/auth/2fa/verify", "198.51.100.3", body: new { challenge = "c1", code = "3" })).StatusCode).IsEqualTo(200);
        }

        [Test]
        public async Task A_body_that_is_not_json_or_has_no_target_falls_back_to_the_ip_limit_only()
        {
            await using var host = await StartAsync(("RateLimits:SignIn:PerAccountAttempts", "1"));

            for (var i = 0; i < 3; i++)
            {
                await Assert.That((int)(await host.Send(HttpMethod.Post, "/auth/login", body: new { password = "x" })).StatusCode).IsEqualTo(401);
                var raw = new HttpRequestMessage(HttpMethod.Post, "/auth/login") { Content = new StringContent("not json", System.Text.Encoding.UTF8, "text/plain") };
                await Assert.That((int)(await host.Http.SendAsync(raw)).StatusCode).IsNotEqualTo(429);
            }
        }

        [Test]
        public async Task Anonymous_credential_routes_are_matched_by_shape_for_every_plugin()
        {
            await using var host = await StartAsync(("RateLimits:Anonymous:CredentialPerIpPerMinute", "2"));

            await Assert.That((int)(await host.Send(HttpMethod.Post, "/api/plugins/schulware/stateless/login")).StatusCode).IsEqualTo(200);
            await Assert.That((int)(await host.Send(HttpMethod.Post, "/API/Plugins/OdaOrg/Stateless/Data/")).StatusCode).IsEqualTo(200);
            await AssertRejected(await host.Send(HttpMethod.Post, "/api/plugins/newplugin/stateless/login"));
            await Assert.That((int)(await host.Send(HttpMethod.Post, "/api/plugins/newplugin/stateless/login", "203.0.113.2")).StatusCode).IsEqualTo(200);
            await Assert.That((int)(await host.Send(HttpMethod.Post, "/api/plugins/schulware/stateless/refresh")).StatusCode).IsEqualTo(200);
            await Assert.That((int)(await host.Get("/api/plugins/schulware/stateless/grades")).StatusCode).IsEqualTo(200);
        }

        [Test]
        public async Task Anonymous_data_downloads_and_general_routes_have_their_own_limits()
        {
            await using var host = await StartAsync(("RateLimits:Anonymous:DataPerIpPerMinute", "2"), ("RateLimits:Anonymous:DownloadPerIpPerMinute", "1"), ("RateLimits:Anonymous:GeneralPerIpPerMinute", "1"));

            await Assert.That((int)(await host.Get("/api/plugins/schulware/stateless/grades")).StatusCode).IsEqualTo(200);
            await Assert.That((int)(await host.Get("/api/plugins/other/stateless/exams")).StatusCode).IsEqualTo(200);
            await AssertRejected(await host.Get("/api/plugins/schulware/stateless/grades"));
            await Assert.That((int)(await host.Get("/api/plugins/schulware/stateless/documents/download")).StatusCode).IsEqualTo(200);
            await AssertRejected(await host.Get("/api/plugins/schulware/stateless/documents/download"));
            await Assert.That((int)(await host.Get("/api/app/school-systems")).StatusCode).IsEqualTo(200);
            await AssertRejected(await host.Get("/api/app/school-systems"));
            await Assert.That((int)(await host.Get("/api/app/school-systems", "203.0.113.2")).StatusCode).IsEqualTo(200);
        }

        [Test]
        public async Task Anonymous_requests_in_flight_are_capped_per_ip()
        {
            await using var host = await StartAsync(("RateLimits:Anonymous:ConcurrentPerIp", "1"));

            var first = host.Get("/api/plugins/slow/stateless/wait");
            await host.WaitForInFlight(1);
            await AssertRejected(await host.Get("/api/plugins/slow/stateless/wait"));
            await Assert.That((int)(await host.Get("/api/ping")).StatusCode).IsEqualTo(200);
            host.Gate.SetResult();
            await Assert.That((int)(await first).StatusCode).IsEqualTo(200);
        }

        [Test]
        public async Task Expensive_endpoints_have_their_own_per_user_limits()
        {
            await using var host = await StartAsync(("RateLimits:Expensive:ExportPerHour", "2"), ("RateLimits:Expensive:SyncPerWindow", "1"), ("RateLimits:Expensive:DownloadsPerMinute", "1"), ("RateLimits:ApiKeys:CreatePerHour", "1"));

            await Assert.That((int)(await host.Get("/api/export", user: "a")).StatusCode).IsEqualTo(200);
            await Assert.That((int)(await host.Get("/api/export", user: "a")).StatusCode).IsEqualTo(200);
            await AssertRejected(await host.Get("/api/export", user: "a"));
            await Assert.That((int)(await host.Get("/api/export", user: "b")).StatusCode).IsEqualTo(200);
            await Assert.That((int)(await host.Get("/api/export", user: "a", ip: "203.0.113.9")).StatusCode).IsEqualTo(429);

            foreach (var path in new[] { "/api/sync", "/api/download" })
            {
                await Assert.That((int)(await host.Get(path, user: "a")).StatusCode).IsEqualTo(200);
                await AssertRejected(await host.Get(path, user: "a"));
                await Assert.That((int)(await host.Get(path, user: "b")).StatusCode).IsEqualTo(200);
            }

            await Assert.That((int)(await host.Send(HttpMethod.Post, "/api/keys", user: "a")).StatusCode).IsEqualTo(200);
            await AssertRejected(await host.Send(HttpMethod.Post, "/api/keys", user: "a"));
        }

        [Test]
        public async Task Heavy_endpoints_limit_concurrent_requests_per_user()
        {
            await using var host = await StartAsync(("RateLimits:Expensive:ConcurrentPerUser", "2"));

            var first = host.Get("/api/heavy", user: "a");
            var second = host.Get("/api/heavy", user: "a");
            await host.WaitForInFlight(2);
            await AssertRejected(await host.Get("/api/heavy", user: "a"));
            host.Gate.SetResult();
            await Assert.That((int)(await first).StatusCode).IsEqualTo(200);
            await Assert.That((int)(await second).StatusCode).IsEqualTo(200);
            await Assert.That((int)(await host.Get("/api/heavy", user: "a")).StatusCode).IsEqualTo(200);
        }

        [Test]
        public async Task Heavy_concurrency_is_separate_per_user()
        {
            await using var host = await StartAsync(("RateLimits:Expensive:ConcurrentPerUser", "1"));

            var first = host.Get("/api/heavy", user: "a");
            await host.WaitForInFlight(1);
            var other = host.Get("/api/heavy", user: "b");
            await host.WaitForInFlight(2);
            host.Gate.SetResult();

            await Assert.That((int)(await first).StatusCode).IsEqualTo(200);
            await Assert.That((int)(await other).StatusCode).IsEqualTo(200);
        }

        [Test]
        public async Task Ip_ceiling_counts_every_account_from_one_address()
        {
            await using var host = await StartAsync(("RateLimits:PerIpPerMinute", "4"));

            for (var i = 0; i < 4; i++)
                await Assert.That((int)(await host.Get("/api/ping", user: $"user{i}")).StatusCode).IsEqualTo(200);
            await AssertRejected(await host.Get("/api/ping", user: "user99"));
            await AssertRejected(await host.Get("/api/ping", key: "some-key"));
            await Assert.That((int)(await host.Get("/api/ping", ip: "203.0.113.2", user: "user0")).StatusCode).IsEqualTo(200);
        }

        [Test]
        public async Task Ip_ceiling_does_not_apply_to_loopback()
        {
            await using var host = await StartAsync(("RateLimits:PerIpPerMinute", "1"));

            for (var i = 0; i < 5; i++)
                await Assert.That((int)(await host.Get("/api/ping", ip: "127.0.0.1", user: "helply")).StatusCode).IsEqualTo(200);
        }

        [Test]
        public async Task Per_user_limit_is_per_user_and_unauthenticated_clients_fall_back_to_their_ip()
        {
            await using var host = await StartAsync(("RateLimits:PerUserPerMinute", "3"));

            for (var i = 0; i < 3; i++)
                await Assert.That((int)(await host.Get("/api/ping", user: "a")).StatusCode).IsEqualTo(200);
            await AssertRejected(await host.Get("/api/ping", user: "a", ip: "203.0.113.50"));
            await Assert.That((int)(await host.Get("/api/ping", user: "b")).StatusCode).IsEqualTo(200);
            for (var i = 0; i < 3; i++)
                await Assert.That((int)(await host.Get("/api/ping", ip: "203.0.113.60")).StatusCode).IsEqualTo(200);
            await AssertRejected(await host.Get("/api/ping", ip: "203.0.113.60"));
        }

        [Test]
        public async Task Api_keys_have_a_daily_quota_per_key()
        {
            await using var host = await StartAsync(("RateLimits:ApiKeys:PerKeyPerDay", "3"));

            for (var i = 0; i < 3; i++)
                await Assert.That((int)(await host.Get("/api/ping", key: "k1")).StatusCode).IsEqualTo(200);
            await AssertRejected(await host.Get("/api/ping", key: "k1"));
            await Assert.That((int)(await host.Get("/api/ping", key: "k2")).StatusCode).IsEqualTo(200);
        }

        [Test]
        public async Task Api_keys_keep_their_per_minute_limit()
        {
            await using var host = await StartAsync(("RateLimits:ApiKeys:PerKeyPerMinute", "2"));

            await host.Get("/api/ping", key: "k1");
            await host.Get("/api/ping", key: "k1");
            await AssertRejected(await host.Get("/api/ping", key: "k1"));
            await Assert.That((int)(await host.Get("/api/ping", key: "k2")).StatusCode).IsEqualTo(200);
        }

        [Test]
        public async Task A_full_app_refresh_stays_well_within_the_default_limits()
        {
            await using var host = await StartAsync(
                ("RateLimits:PerUserPerMinute", "600"), ("RateLimits:PerIpPerMinute", "1200"), ("RateLimits:SignIn:PerIpPerMinute", "10"), ("RateLimits:SignIn:RefreshPerIpPerMinute", "60"),
                ("RateLimits:SignIn:PerAccountAttempts", "5"), ("RateLimits:Anonymous:DataPerIpPerMinute", "60"), ("RateLimits:Anonymous:CredentialPerIpPerMinute", "10"),
                ("RateLimits:Anonymous:GeneralPerIpPerMinute", "120"), ("RateLimits:Expensive:DownloadsPerMinute", "60"), ("RateLimits:Expensive:ConcurrentPerUser", "4"));

            await Assert.That((int)(await host.Login("student@example.com", "ok")).StatusCode).IsEqualTo(200);
            for (var refresh = 0; refresh < 5; refresh++)
            {
                await Assert.That((int)(await host.Send(HttpMethod.Post, "/auth/refresh")).StatusCode).IsEqualTo(200);
                await Assert.That((int)(await host.Get("/api/app/school-systems")).StatusCode).IsEqualTo(200);
                for (var i = 0; i < 10; i++)
                    await Assert.That((int)(await host.Get(i % 2 == 0 ? "/api/ping" : "/api/download", user: "student")).StatusCode).IsEqualTo(200);
            }

            // One private-mode refresh: a login and a handful of data reads.
            await Assert.That((int)(await host.Send(HttpMethod.Post, "/api/plugins/schulware/stateless/login")).StatusCode).IsEqualTo(200);
            for (var i = 0; i < 8; i++)
                await Assert.That((int)(await host.Get("/api/plugins/schulware/stateless/grades")).StatusCode).IsEqualTo(200);
        }

        [Test]
        public async Task Expensive_controller_actions_carry_their_policy_and_heavy_marker()
        {
            static void Check(Type controller, string action, string? policy, bool heavy)
            {
                var method = controller.GetMethod(action)!;
                var enabled = method.GetCustomAttribute<EnableRateLimitingAttribute>()?.PolicyName;
                if (enabled != policy)
                    throw new InvalidOperationException($"{controller.Name}.{action} has policy '{enabled}', expected '{policy}'.");
                if ((method.GetCustomAttribute<HeavyRequestAttribute>() is not null) != heavy)
                    throw new InvalidOperationException($"{controller.Name}.{action} heavy marker should be {heavy}.");
            }

            Check(typeof(AuthController), nameof(AuthController.ExportCurrentUser), ExpensiveRateLimitPolicies.Export, true);
            Check(typeof(AuthController), nameof(AuthController.Sync), ExpensiveRateLimitPolicies.Sync, true);
            Check(typeof(StudentDocumentsController), nameof(StudentDocumentsController.Download), ExpensiveRateLimitPolicies.Download, true);
            Check(typeof(StudentDocumentsController), nameof(StudentDocumentsController.Upload), ExpensiveRateLimitPolicies.Upload, true);
            Check(typeof(McpController), nameof(McpController.CreateApiKey), ExpensiveRateLimitPolicies.ApiKeyCreate, false);
            Check(typeof(HelplyController), nameof(HelplyController.SendMessage), null, true);
            Check(typeof(HelplyController), nameof(HelplyController.DownloadAttachment), ExpensiveRateLimitPolicies.Download, true);
        }

        [Test]
        public async Task Defaults_match_the_documented_limits()
        {
            var limits = new RateLimitOptions();

            await Assert.That(limits.PerUserPerMinute).IsEqualTo(600);
            await Assert.That(limits.PerIpPerMinute).IsEqualTo(1200);
            await Assert.That(limits.SignIn.PerIpPerMinute).IsEqualTo(10);
            await Assert.That(limits.SignIn.PerAccountAttempts).IsEqualTo(5);
            await Assert.That(limits.SignIn.PerAccountWindowMinutes).IsEqualTo(15);
            await Assert.That(limits.Anonymous.CredentialPerIpPerMinute).IsEqualTo(10);
            await Assert.That(limits.Anonymous.DataPerIpPerMinute).IsEqualTo(60);
            await Assert.That(limits.Anonymous.DownloadPerIpPerMinute).IsEqualTo(30);
            await Assert.That(limits.Expensive.ExportPerHour).IsEqualTo(3);
            await Assert.That(limits.Expensive.SyncPerWindow).IsEqualTo(6);
            await Assert.That(limits.Expensive.DownloadsPerMinute).IsEqualTo(60);
            await Assert.That(limits.Expensive.ConcurrentPerUser).IsEqualTo(4);
            await Assert.That(limits.ApiKeys.PerKeyPerMinute).IsEqualTo(120);
            await Assert.That(limits.ApiKeys.PerKeyPerDay).IsEqualTo(10_000);
            await Assert.That(limits.ApiKeys.CreatePerHour).IsEqualTo(10);
            await Assert.That(new McpOAuthOptions().MaxApiKeysPerUser).IsEqualTo(10);
        }

        [Test]
        public async Task Kestrel_gets_a_small_body_limit_and_a_header_timeout()
        {
            var options = new KestrelServerOptions();

            RequestLimitsExtensions.Apply(options, new RateLimitOptions());

            await Assert.That(options.Limits.MaxRequestBodySize).IsEqualTo(1_048_576);
            await Assert.That(options.Limits.RequestHeadersTimeout).IsEqualTo(TimeSpan.FromSeconds(15));
            await Assert.That(options.AddServerHeader).IsFalse();
        }

        [Test]
        public async Task Upload_actions_ask_for_their_own_larger_body_limit()
        {
            var upload = typeof(StudentDocumentsController).GetMethod(nameof(StudentDocumentsController.Upload))!.GetCustomAttribute<RequestSizeLimitAttribute>();
            var avatar = typeof(MeController).GetMethod(nameof(MeController.SetAvatar))!.GetCustomAttribute<RequestSizeLimitAttribute>();

            await Assert.That(upload).IsNotNull();
            await Assert.That(avatar).IsNotNull();
        }

        [Test]
        public async Task Account_attempts_expire_with_the_window()
        {
            var time = new MutableTimeProvider(DateTimeOffset.UtcNow);
            var tracker = new AccountAttemptTracker(time);
            var window = TimeSpan.FromMinutes(15);

            await Assert.That(tracker.TryReserve("k", 2, window, out _)).IsNotNull();
            await Assert.That(tracker.TryReserve("k", 2, window, out _)).IsNotNull();
            await Assert.That(tracker.TryReserve("k", 2, window, out var wait)).IsNull();
            await Assert.That(wait > TimeSpan.Zero && wait <= window).IsTrue();
            time.Advance(window + TimeSpan.FromSeconds(1));
            await Assert.That(tracker.TryReserve("k", 2, window, out _)).IsNotNull();
        }
    }
}
