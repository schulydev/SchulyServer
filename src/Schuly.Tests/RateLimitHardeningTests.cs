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
        private sealed record BoundLogin(string Identifier, string? Password);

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

            public Task<HttpResponseMessage> Send(HttpMethod method, string path, string? ip = "203.0.113.1", string? user = null, string? key = null, object? body = null, bool ok = false, bool challenge = false)
            {
                
                var request = new HttpRequestMessage(method, path);
                if (ip is not null)
                    request.Headers.Add("X-Test-IP", ip);
                if (ok)
                    request.Headers.Add("X-Test-Ok", "1");
                if (challenge)
                    request.Headers.Add("X-Test-Challenge", "1");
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
                ["RateLimits:SignIn:PerIpPerMinute"] = "10000", ["RateLimits:SignIn:RefreshPerIpPerMinute"] = "10000", ["RateLimits:SignIn:PerAccountAttempts"] = "10000", ["RateLimits:SignIn:AllAddressesFailuresPerHour"] = "10000", ["RateLimits:SignIn:MailPerTargetPerHour"] = "10000", ["RateLimits:SignIn:CodeFailuresPerTarget"] = "10000",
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
                    if (c.Request.Headers.ContainsKey("X-Test-Challenge"))
                        return Results.Json(new { two_factor_required = true, challenge = "c1", expires_in = 300 });
                    return body?["password"] == "ok" || c.Request.Headers.ContainsKey("X-Test-Ok") ? Results.Ok() : Results.Unauthorized();
                }
                catch (Exception)
                {
                    return Results.Unauthorized();
                }
            });
            foreach (var route in SignInRoutes.All.Where(r => r.Path != "/auth/login"))
                app.MapPost(route.Path, (HttpContext c) => c.Request.Headers.ContainsKey("X-Test-Ok") || route.Kind == SignInRouteKind.Mail ? Results.Ok() : Results.Unauthorized());
            app.MapPost("/bind/login", (BoundLogin login) => login.Identifier);
            foreach (var path in new[] { "/auth/refresh", "/api/plugins/schulware/stateless/login", "/api/plugins/odaorg/stateless/data", "/api/plugins/newplugin/stateless/login", "/api/plugins/schulware/stateless/refresh" })
                app.MapPost(path, () => Results.Ok());
            foreach (var path in new[] { "/api/plugins/schulware/stateless/grades", "/api/plugins/schulware/stateless/documents/download", "/api/plugins/other/stateless/exams", "/api/app/school-systems", "/api/ping" })
                app.MapGet(path, () => Results.Ok());
            app.MapGet("/api/export", () => Results.Ok()).RequireRateLimiting(ExpensiveRateLimitPolicies.Export);
            app.MapGet("/api/sync", () => Results.Ok()).RequireRateLimiting(ExpensiveRateLimitPolicies.Sync);
            app.MapGet("/api/download", () => Results.Ok()).RequireRateLimiting(ExpensiveRateLimitPolicies.Download);
            app.MapPost("/api/keys", () => Results.Ok()).RequireRateLimiting(ExpensiveRateLimitPolicies.ApiKeyCreate);
            app.MapGet("/api/plugins/schulware/stateless/{what}", async (string what) =>
            {
                await Task.Delay(50);
                return Results.Ok();
            });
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
        public async Task Failed_sign_ins_are_capped_per_account_and_address_but_not_for_the_owner_elsewhere()
        {
            await using var host = await StartAsync(("RateLimits:SignIn:PerAccountAttempts", "3"));

            await Assert.That((int)(await host.Login("Victim@Example.com", ip: "198.51.100.1")).StatusCode).IsEqualTo(401);
            await Assert.That((int)(await host.Login("victim@example.com", ip: "198.51.100.1")).StatusCode).IsEqualTo(401);
            await Assert.That((int)(await host.Login("  VICTIM@example.com ", ip: "198.51.100.1")).StatusCode).IsEqualTo(401);
            await AssertRejected(await host.Login("victim@example.com", ip: "198.51.100.1"));
            await AssertRejected(await host.Login("victim@example.com", "ok", ip: "198.51.100.1"));
            // The attacker's failures do not lock the owner out on their own device or network.
            await Assert.That((int)(await host.Login("victim@example.com", "ok", ip: "198.51.100.4")).StatusCode).IsEqualTo(200);
            await Assert.That((int)(await host.Login("someone-else@example.com", ip: "198.51.100.1")).StatusCode).IsEqualTo(401);
        }

        [Test]
        public async Task Failures_across_addresses_space_attempts_out_but_serve_every_one()
        {
            await using var host = await StartAsync(("RateLimits:SignIn:AllAddressesFailuresPerHour", "1"), ("RateLimits:SignIn:DelayStepMilliseconds", "400"), ("RateLimits:SignIn:DelayMaxSeconds", "1"));

            await host.Login("victim@example.com", ip: "198.51.100.1");
            await host.Login("victim@example.com", ip: "198.51.100.2");
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var third = await host.Login("victim@example.com", ip: "198.51.100.3");
            var fourth = await host.Login("victim@example.com", "ok", ip: "198.51.100.4");

            await Assert.That((int)third.StatusCode).IsEqualTo(401);
            await Assert.That((int)fourth.StatusCode).IsEqualTo(200);
            await Assert.That(timer.Elapsed >= TimeSpan.FromMilliseconds(700)).IsTrue();
        }

        [Test]
        public async Task Parallel_attempts_on_one_account_are_spaced_out()
        {
            await using var host = await StartAsync(("RateLimits:SignIn:AllAddressesFailuresPerHour", "1"), ("RateLimits:SignIn:DelayStepMilliseconds", "300"), ("RateLimits:SignIn:DelayMaxSeconds", "1"));
            var timer = System.Diagnostics.Stopwatch.StartNew();

            // Slots: now, now, +300 ms (excess 1 after the second), then 600, 900 ... the fifth cannot finish before about 1.2 s.
            var done = await Task.WhenAll(Enumerable.Range(1, 5).Select(async i =>
            {
                var response = await host.Login("victim@example.com", ip: $"198.51.100.{i}");
                return (response.StatusCode, timer.Elapsed);
            }));

            await Assert.That(done.All(d => (int)d.StatusCode == 401)).IsTrue();
            await Assert.That(done.Max(d => d.Elapsed) >= TimeSpan.FromMilliseconds(1000)).IsTrue();
            await Assert.That(done.Count(d => d.Elapsed >= TimeSpan.FromMilliseconds(250))).IsGreaterThanOrEqualTo(3);
        }

        [Test]
        public async Task A_full_queue_refuses_unknown_addresses_but_never_the_owners_usual_one()
        {
            await using var host = await StartAsync(("RateLimits:SignIn:AllAddressesFailuresPerHour", "1"), ("RateLimits:SignIn:DelayStepMilliseconds", "2000"), ("RateLimits:SignIn:DelayMaxSeconds", "2"), ("RateLimits:SignIn:DelayQueueLength", "3"));

            // The owner signs in once from home; that pair is now known.
            await Assert.That((int)(await host.Login("victim@example.com", "ok", ip: "192.0.2.10")).StatusCode).IsEqualTo(200);

            // An attacker floods the target from many addresses: the queue fills and the rest is refused.
            var flood = Enumerable.Range(1, 12).Select(i => host.Login("victim@example.com", ip: $"198.51.100.{i}")).ToList();
            await Task.Delay(300);

            // Meanwhile the owner at home still gets through, immediately; a stranger is refused.
            var owner = await host.Login("victim@example.com", "ok", ip: "192.0.2.10");
            var stranger = await host.Login("victim@example.com", "ok", ip: "192.0.2.99");

            await Assert.That((int)owner.StatusCode).IsEqualTo(200);
            await AssertRejected(stranger);
            var results = await Task.WhenAll(flood);
            await Assert.That(results.Count(r => (int)r.StatusCode == 429)).IsGreaterThan(0);
            await Assert.That(results.Count(r => (int)r.StatusCode == 401)).IsGreaterThanOrEqualTo(3);
        }

        [Test]
        public async Task A_steady_stream_of_failures_does_not_lock_the_owner_out()
        {
            await using var host = await StartAsync(("RateLimits:SignIn:AllAddressesFailuresPerHour", "1"), ("RateLimits:SignIn:DelayStepMilliseconds", "200"), ("RateLimits:SignIn:DelayMaxSeconds", "1"), ("RateLimits:SignIn:DelayQueueLength", "2"));
            await Assert.That((int)(await host.Login("victim@example.com", "ok", ip: "192.0.2.10")).StatusCode).IsEqualTo(200);

            using var stop = new CancellationTokenSource();
            var attacker = Task.Run(async () =>
            {
                for (var i = 1; !stop.IsCancellationRequested; i++)
                    _ = host.Login("victim@example.com", ip: $"198.51.{i % 200}.{i % 250 + 1}");
                await Task.CompletedTask;
            });
            await Task.Delay(500);

            for (var i = 0; i < 5; i++)
                await Assert.That((int)(await host.Login("victim@example.com", "ok", ip: "192.0.2.10")).StatusCode).IsEqualTo(200);
            stop.Cancel();
            await attacker;
        }

        [Test]
        public async Task Short_codes_have_a_hard_cap_across_all_addresses()
        {
            await using var host = await StartAsync(("RateLimits:SignIn:CodeFailuresPerTarget", "3"));
            var body = new { challenge = "challenge-1", code = "000000" };

            foreach (var path in new[] { "/auth/2fa/verify", "/auth/email/verify-code" })
            {
                for (var i = 1; i <= 3; i++)
                    await Assert.That((int)(await host.Send(HttpMethod.Post, path, $"198.51.100.{i}", body: body)).StatusCode).IsEqualTo(401);
                await AssertRejected(await host.Send(HttpMethod.Post, path, "198.51.100.4", body: body));
                // Even the right code is refused for the spent challenge; the owner signs in again and gets a new one.
                await AssertRejected(await host.Send(HttpMethod.Post, path, "198.51.100.5", body: body, ok: true));
                await Assert.That((int)(await host.Send(HttpMethod.Post, path, "198.51.100.5", body: new { challenge = "challenge-2", code = "000000" })).StatusCode).IsEqualTo(401);
            }
        }

        [Test]
        public async Task Parallel_code_guesses_from_many_addresses_cannot_exceed_the_cap()
        {
            await using var host = await StartAsync(("RateLimits:SignIn:CodeFailuresPerTarget", "5"));
            var body = new { challenge = "challenge-1", code = "000000" };

            var responses = await Task.WhenAll(Enumerable.Range(1, 60).Select(i => host.Send(HttpMethod.Post, "/auth/2fa/verify", $"198.51.{i}.1", body: body)));

            await Assert.That(responses.Count(r => (int)r.StatusCode == 401)).IsEqualTo(5);
            await Assert.That(responses.Count(r => (int)r.StatusCode == 429)).IsEqualTo(55);
        }

        [Test]
        public async Task Successful_code_checks_give_their_slot_back()
        {
            await using var host = await StartAsync(("RateLimits:SignIn:CodeFailuresPerTarget", "2"));
            var body = new { challenge = "challenge-1", code = "123456" };

            for (var i = 0; i < 6; i++)
                await Assert.That((int)(await host.Send(HttpMethod.Post, "/auth/2fa/verify", $"198.51.100.{i + 1}", body: body, ok: true)).StatusCode).IsEqualTo(200);
            await Assert.That((int)(await host.Send(HttpMethod.Post, "/auth/2fa/verify", body: body)).StatusCode).IsEqualTo(401);
        }

        [Test]
        public async Task The_step_up_code_is_capped_across_addresses_per_signed_in_user()
        {
            await using var host = await StartAsync(("RateLimits:SignIn:CodeFailuresPerTarget", "2"));
            var body = new { challenge = "c", code = "1" };

            await Assert.That((int)(await host.Send(HttpMethod.Post, "/auth/2fa/step-up/verify", "198.51.100.1", user: "u1", body: body)).StatusCode).IsEqualTo(401);
            await Assert.That((int)(await host.Send(HttpMethod.Post, "/auth/2fa/step-up/verify", "198.51.100.2", user: "u1", body: body)).StatusCode).IsEqualTo(401);
            await AssertRejected(await host.Send(HttpMethod.Post, "/auth/2fa/step-up/verify", "198.51.100.3", user: "u1", body: body));
            await Assert.That((int)(await host.Send(HttpMethod.Post, "/auth/2fa/step-up/verify", "198.51.100.3", user: "u2", body: body)).StatusCode).IsEqualTo(401);
        }

        [Test]
        public async Task Every_code_route_is_a_code_kind()
        {
            string[] codeRoutes = ["/auth/2fa/verify", "/auth/2fa/step-up/verify", "/auth/email/verify-code"];

            foreach (var route in SignInRoutes.All)
                await Assert.That(route.Kind == SignInRouteKind.Code).IsEqualTo(codeRoutes.Contains(route.Path));
        }

        [Test]
        public async Task Spellings_that_reach_one_account_share_one_bucket()
        {
            string[][] groups =
            [
                ["Victim@Example.com", "victim@example.com", "  VICTIM@EXAMPLE.COM ", "\uFF56ictim@example.com"],
                ["istanbul@example.com", "ISTANBUL@example.com", "\u0130stanbul@example.com", "\u0131stanbul@example.com", "\u0130STANBUL@example.com"],
                ["strasse@example.com", "Stra\u00DFe@example.com", "STRA\u1E9EE@example.com", "STRASSE@EXAMPLE.COM"],
            ];

            foreach (var group in groups)
            {
                foreach (var variant in group)
                    await Assert.That(AccountAttemptMiddleware.Hash(variant)).IsEqualTo(AccountAttemptMiddleware.Hash(group[0]));
            }

            await Assert.That(AccountAttemptMiddleware.Hash("victim@example.com")).IsNotEqualTo(AccountAttemptMiddleware.Hash("istanbul@example.com"));

            await using var host = await StartAsync(("RateLimits:SignIn:PerAccountAttempts", "3"));
            await Assert.That((int)(await host.Login("istanbul@example.com")).StatusCode).IsEqualTo(401);
            await Assert.That((int)(await host.Login("\u0130STANBUL@example.com")).StatusCode).IsEqualTo(401);
            await Assert.That((int)(await host.Login("\u0131stanbul@example.com")).StatusCode).IsEqualTo(401);
            await AssertRejected(await host.Login("\u0130stanbul@example.com"));
        }

        [Test]
        public async Task Account_limit_answers_the_same_for_accounts_that_do_not_exist()
        {
            await using var host = await StartAsync(("RateLimits:SignIn:PerAccountAttempts", "2"));

            for (var i = 0; i < 2; i++)
                await host.Login("nobody-here@example.com");
            var response = await host.Login("nobody-here@example.com");

            await AssertRejected(response);
            await Assert.That(await response.Content.ReadAsStringAsync()).DoesNotContain("exist");
        }

        [Test]
        public async Task Successful_sign_ins_do_not_use_up_the_account_limit()
        {
            await using var host = await StartAsync(("RateLimits:SignIn:PerAccountAttempts", "2"), ("RateLimits:SignIn:AllAddressesFailuresPerHour", "2"), ("RateLimits:SignIn:DelayStepMilliseconds", "3000"));

            for (var i = 0; i < 6; i++)
                await Assert.That((int)(await host.Login("student@example.com", "ok")).StatusCode).IsEqualTo(200);
            await Assert.That((int)(await host.Login("student@example.com", "wrong")).StatusCode).IsEqualTo(401);
        }

        [Test]
        public async Task Mail_routes_count_every_request_per_target_and_address_and_per_target_overall()
        {
            await using var host = await StartAsync(("RateLimits:SignIn:PerAccountAttempts", "2"), ("RateLimits:SignIn:MailPerTargetPerHour", "4"));

            await Assert.That((int)(await host.Send(HttpMethod.Post, "/auth/password/forgot", "198.51.100.1", body: new { email = "a@example.com" })).StatusCode).IsEqualTo(200);
            await Assert.That((int)(await host.Send(HttpMethod.Post, "/auth/password/forgot", "198.51.100.1", body: new { email = "A@example.com" })).StatusCode).IsEqualTo(200);
            await AssertRejected(await host.Send(HttpMethod.Post, "/auth/password/forgot", "198.51.100.1", body: new { email = "a@example.com" }));
            // The owner can still ask from their own address.
            await Assert.That((int)(await host.Send(HttpMethod.Post, "/auth/password/forgot", "198.51.100.2", body: new { email = "a@example.com" })).StatusCode).IsEqualTo(200);
            await Assert.That((int)(await host.Send(HttpMethod.Post, "/auth/register", "198.51.100.3", body: new { userName = "x", email = "a@example.com", password = "p" })).StatusCode).IsEqualTo(200);
            // Across addresses the overall ceiling is a hard limit for mail routes.
            await AssertRejected(await host.Send(HttpMethod.Post, "/auth/password/forgot", "198.51.100.4", body: new { email = "a@example.com" }));
            await Assert.That((int)(await host.Send(HttpMethod.Post, "/auth/password/forgot", "198.51.100.4", body: new { email = "b@example.com" })).StatusCode).IsEqualTo(200);
        }

        [Test]
        public async Task Every_secret_checking_route_is_limited_per_target()
        {
            await using var host = await StartAsync(("RateLimits:SignIn:PerAccountAttempts", "2"));
            var bodies = new Dictionary<string, object>
            {
                ["/auth/2fa/verify"] = new { challenge = "c1", code = "1" },
                ["/auth/password/reset"] = new { token = "t1", newPassword = "x" },
                ["/auth/email/verify"] = new { token = "t1" },
                ["/auth/email/verify-code"] = new { challenge = "c1", code = "1" },
                ["/auth/external/exchange"] = new { code = "c1", codeVerifier = "v" },
                ["/auth/magic-link/verify"] = new { token = "t1" },
                ["/auth/login"] = new { identifier = "a", password = "x" },
            };

            foreach (var (path, body) in bodies)
            {
                await Assert.That((int)(await host.Send(HttpMethod.Post, path, body: body)).StatusCode).IsEqualTo(401);
                await Assert.That((int)(await host.Send(HttpMethod.Post, path, body: body)).StatusCode).IsEqualTo(401);
                await AssertRejected(await host.Send(HttpMethod.Post, path, body: body));
                await Assert.That((int)(await host.Send(HttpMethod.Post, path, "203.0.113.77", body: body, ok: true)).StatusCode).IsEqualTo(200);
            }
        }

        [Test]
        public async Task Step_up_verification_is_limited_per_signed_in_user()
        {
            await using var host = await StartAsync(("RateLimits:SignIn:PerAccountAttempts", "2"));
            var body = new { challenge = "c", code = "1" };

            await Assert.That((int)(await host.Send(HttpMethod.Post, "/auth/2fa/step-up/verify", user: "u1", body: body)).StatusCode).IsEqualTo(401);
            await Assert.That((int)(await host.Send(HttpMethod.Post, "/auth/2fa/step-up/verify", user: "u1", body: body)).StatusCode).IsEqualTo(401);
            await AssertRejected(await host.Send(HttpMethod.Post, "/auth/2fa/step-up/verify", user: "u1", body: body));
            await Assert.That((int)(await host.Send(HttpMethod.Post, "/auth/2fa/step-up/verify", user: "u2", body: body)).StatusCode).IsEqualTo(401);
        }

        [Test]
        public async Task Every_ip_limited_sign_in_route_has_a_per_target_rule_or_is_explicitly_exempt()
        {
            var exempt = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "/auth/refresh" };

            foreach (var path in SignInRoutes.IpLimitedPaths)
            {
                if (exempt.Contains(path))
                    continue;
                var rule = SignInRoutes.Find(path);
                await Assert.That(rule).IsNotNull();
                await Assert.That(rule!.TargetIsSubject || rule.Fields.Length > 0).IsTrue();
            }

            await Assert.That(SignInRoutes.IpLimitedPaths.Count(p => !exempt.Contains(p))).IsEqualTo(SignInRoutes.All.Count);
        }

        [Test]
        public async Task Ip_limit_covers_every_route_in_the_registry()
        {
            await using var host = await StartAsync(("RateLimits:SignIn:PerIpPerMinute", "1"));

            foreach (var route in SignInRoutes.All)
            {
                var body = new { identifier = "a", email = "a@example.com", challenge = "c", token = "t", code = "c", userName = "u" };
                await host.Send(HttpMethod.Post, route.Path, "198.51.100.200", user: "u", body: body, ok: true);
                await AssertRejected(await host.Send(HttpMethod.Post, route.Path, "198.51.100.200", user: "u", body: body, ok: true));
                await host.Send(HttpMethod.Post, route.Path, "198.51.100.201", user: "u", body: body, ok: true);
                await host.Send(HttpMethod.Post, route.Path, "198.51.100.202", user: "u", body: body, ok: true);
            }
        }

        [Test]
        public async Task Unreadable_bodies_on_limited_routes_are_refused_not_skipped()
        {
            await using var host = await StartAsync();
            Task<HttpResponseMessage> Post(HttpContent content)
            {
                var request = new HttpRequestMessage(HttpMethod.Post, "/auth/login") { Content = content };
                return host.Http.SendAsync(request);
            }

            StringContent Json(string json) => new(json, System.Text.Encoding.UTF8, "application/json");

            await Assert.That((int)(await Post(new StringContent("identifier=a", System.Text.Encoding.UTF8, "text/plain"))).StatusCode).IsEqualTo(400);
            await Assert.That((int)(await Post(Json("{not json"))).StatusCode).IsEqualTo(400);
            await Assert.That((int)(await Post(Json("[\"identifier\"]"))).StatusCode).IsEqualTo(400);
            await Assert.That((int)(await Post(Json("{\"password\":\"x\"}"))).StatusCode).IsEqualTo(400);
            await Assert.That((int)(await Post(Json("{\"identifier\":42}"))).StatusCode).IsEqualTo(400);
            await Assert.That((int)(await Post(Json("{\"identifier\":\"a\",\"Identifier\":\"b\"}"))).StatusCode).IsEqualTo(400);
            await Assert.That((int)(await Post(Json("{\"identifier\":\"a\",\"x\":\"" + new string('x', 9000) + "\"}"))).StatusCode).IsEqualTo(413);
            await Assert.That((int)(await Post(Json("{\"identifier\":\"a\",\"password\":\"ok\"}"))).StatusCode).IsEqualTo(200);
        }

        [Test]
        public async Task The_limiter_reads_the_same_identifier_the_handler_binds()
        {
            await using var host = await StartAsync();
            string[] bodies =
            [
                "{\"identifier\":\"Student@Example.com\"}",
                "{\"IDENTIFIER\":\"  student@example.com  \"}",
                "{\"identifier\":\"\\u0053tudent@Example.com\",\"password\":\"p\"}",
                "{\"password\":\"p\",\"Identifier\":\"STUDENT@EXAMPLE.COM\"}",
            ];

            foreach (var json in bodies)
            {
                var response = await host.Http.PostAsync("/bind/login", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));
                var bound = await response.Content.ReadAsStringAsync();
                var (read, hash) = AccountAttemptMiddleware.Extract(System.Text.Encoding.UTF8.GetBytes(json), ["identifier"]);

                await Assert.That(read).IsEqualTo(TargetRead.Found);
                await Assert.That(hash).IsEqualTo(AccountAttemptMiddleware.Hash(bound));
            }

            // A body the binder would resolve by letting the last duplicate win is refused instead.
            var duplicate = "{\"identifier\":\"victim@example.com\",\"Identifier\":\"me@example.com\"}";
            await Assert.That(AccountAttemptMiddleware.Extract(System.Text.Encoding.UTF8.GetBytes(duplicate), ["identifier"]).Read).IsEqualTo(TargetRead.Duplicate);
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
            await using var host = await StartAsync(("RateLimits:Anonymous:ConcurrentPerIp", "1"), ("RateLimits:Anonymous:QueuePerIp", "0"));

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
                ("RateLimits:PerUserPerMinute", "600"), ("RateLimits:PerIpPerMinute", "1200"), ("RateLimits:SignIn:PerIpPerMinute", "30"), ("RateLimits:SignIn:RefreshPerIpPerMinute", "60"),
                ("RateLimits:SignIn:PerAccountAttempts", "5"), ("RateLimits:Anonymous:DataPerIpPerMinute", "600"), ("RateLimits:Anonymous:CredentialPerIpPerMinute", "30"),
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
        public async Task A_private_mode_refresh_from_a_shared_school_ip_is_never_rejected()
        {
            // Defaults throughout; the endpoint holds each request for a moment so the seven calls really overlap.
            await using var host = await StartAsync(("RateLimits:Anonymous:ConcurrentPerIp", "32"), ("RateLimits:Anonymous:QueuePerIp", "32"), ("RateLimits:Anonymous:DataPerIpPerMinute", "600"), ("RateLimits:Anonymous:DownloadPerIpPerMinute", "120"));
            host.Gate.SetResult();
            string[] reads = ["userinfo", "grades", "absences", "exams", "agenda", "reports", "documents"];

            for (var round = 0; round < 3; round++)
            {
                var calls = reads.Select(r => host.Get($"/api/plugins/schulware/stateless/{r}")).Concat(reads.Select(r => host.Get($"/api/plugins/schulware/stateless/{r}", user: "second-student"))).ToList();
                foreach (var response in await Task.WhenAll(calls))
                    await Assert.That((int)response.StatusCode).IsEqualTo(200);
            }
        }

        private sealed class BodyLimitFeature : Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature
        {
            public bool IsReadOnly => false;
            public long? MaxRequestBodySize { get; set; } = 1_048_576;
        }

        [Test]
        public async Task The_mcp_endpoint_raises_its_own_body_limit()
        {
            var context = new DefaultHttpContext();
            var feature = new BodyLimitFeature();
            context.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>(feature);

            RequestLimitsExtensions.RaiseBodyLimit(context, new RateLimitOptions().McpMaxRequestBodyBytes);

            await Assert.That(feature.MaxRequestBodySize).IsEqualTo(10_485_760);
        }

        private sealed class StubMcpAuthentication(Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions> options, Microsoft.Extensions.Logging.ILoggerFactory logger, System.Text.Encodings.Web.UrlEncoder encoder)
            : Microsoft.AspNetCore.Authentication.AuthenticationHandler<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions>(options, logger, encoder)
        {
            protected override Task<Microsoft.AspNetCore.Authentication.AuthenticateResult> HandleAuthenticateAsync()
            {
                if (!Request.Headers.ContainsKey("X-Test-Auth"))
                    return Task.FromResult(Microsoft.AspNetCore.Authentication.AuthenticateResult.NoResult());
                var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "student")], "test"));
                return Task.FromResult(Microsoft.AspNetCore.Authentication.AuthenticateResult.Success(new Microsoft.AspNetCore.Authentication.AuthenticationTicket(principal, Schuly.API.Mcp.McpTokenAuthenticationHandler.SchemeName)));
            }
        }

        [Test]
        public async Task The_mcp_body_limit_is_raised_only_after_authentication()
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Mcp:PublicUrl"] = "http://localhost" });
            builder.WebHost.ConfigureSchulyKestrel(builder.Configuration);
            builder.Services.AddSchulyRateLimiting(builder.Configuration);
            builder.Services.AddHttpContextAccessor();
            builder.Services.Configure<McpOAuthOptions>(builder.Configuration.GetSection("Mcp"));
            builder.Services.AddSingleton<McpPublicUrls>();
            builder.Services.AddSingleton<Schuly.API.Mcp.McpAuthFailureTracker>();
            builder.Services.AddAuthentication().AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, StubMcpAuthentication>(Schuly.API.Mcp.McpTokenAuthenticationHandler.SchemeName, _ => { });
            await using var app = builder.Build();
            app.UseMiddleware<Schuly.API.Mcp.McpRequestGuard>();
            app.MapPost("/mcp", async (HttpContext c) =>
            {
                var buffer = new MemoryStream();
                await c.Request.Body.CopyToAsync(buffer);
                return Results.Ok(buffer.Length);
            });
            await app.StartAsync();
            var address = app.Urls.First();
            using var http = new HttpClient { BaseAddress = new Uri(address) };

            async Task<HttpStatusCode> Post(int bytes, bool authenticated)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new ByteArrayContent(new byte[bytes]) };
                if (authenticated)
                    request.Headers.Add("X-Test-Auth", "1");
                using var response = await http.SendAsync(request);
                return response.StatusCode;
            }

            await Assert.That(await Post(2 * 1024 * 1024, authenticated: false)).IsEqualTo(HttpStatusCode.RequestEntityTooLarge);
            await Assert.That(await Post(2 * 1024 * 1024, authenticated: true)).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(await Post(1024, authenticated: false)).IsEqualTo(HttpStatusCode.OK);
        }

        [Test]
        public async Task Stateless_requests_over_the_concurrency_cap_wait_instead_of_failing()
        {
            await using var host = await StartAsync(("RateLimits:Anonymous:ConcurrentPerIp", "2"), ("RateLimits:Anonymous:QueuePerIp", "2"));

            var running = new[] { host.Get("/api/plugins/slow/stateless/wait"), host.Get("/api/plugins/slow/stateless/wait") };
            await host.WaitForInFlight(2);
            var queued = new[] { host.Get("/api/plugins/slow/stateless/wait"), host.Get("/api/plugins/slow/stateless/wait") };
            await Task.Delay(300);
            await AssertRejected(await host.Get("/api/plugins/slow/stateless/wait"));
            host.Gate.SetResult();

            foreach (var response in await Task.WhenAll(running.Concat(queued)))
                await Assert.That((int)response.StatusCode).IsEqualTo(200);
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
            await Assert.That(limits.SignIn.PerIpPerMinute).IsEqualTo(30);
            await Assert.That(limits.SignIn.PerAccountAttempts).IsEqualTo(5);
            await Assert.That(limits.SignIn.PerAccountWindowMinutes).IsEqualTo(15);
            await Assert.That(limits.SignIn.AllAddressesFailuresPerHour).IsEqualTo(30);
            await Assert.That(limits.SignIn.DelayMaxSeconds).IsEqualTo(5);
            await Assert.That(limits.SignIn.MailPerTargetPerHour).IsEqualTo(20);
            await Assert.That(limits.SignIn.CodeFailuresPerTarget).IsEqualTo(10);
            await Assert.That(limits.Anonymous.CredentialPerIpPerMinute).IsEqualTo(30);
            await Assert.That(limits.Anonymous.DataPerIpPerMinute).IsEqualTo(600);
            await Assert.That(limits.Anonymous.DownloadPerIpPerMinute).IsEqualTo(120);
            await Assert.That(limits.Anonymous.ConcurrentPerIp).IsEqualTo(32);
            await Assert.That(limits.Anonymous.QueuePerIp).IsEqualTo(32);
            await Assert.That(limits.McpMaxRequestBodyBytes).IsEqualTo(10_485_760);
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

        [Test]
        public async Task Known_good_full_list_keeps_existing_entries_and_refreshes_a_repeat()
        {
            var time = new MutableTimeProvider(DateTimeOffset.UtcNow);
            var tracker = new AccountAttemptTracker(time, maxKnownPerTarget: 3);
            var ttl = TimeSpan.FromDays(30);
            foreach (var ip in new[] { "a", "b", "c" })
                tracker.MarkKnown("t", ip, ttl);

            tracker.MarkKnown("t", "d", ttl);
            await Assert.That(tracker.IsKnown("t", "d")).IsFalse();
            foreach (var ip in new[] { "a", "b", "c" })
                await Assert.That(tracker.IsKnown("t", ip)).IsTrue();

            // A repeat success refreshes its own expiry.
            time.Advance(TimeSpan.FromDays(20));
            tracker.MarkKnown("t", "a", ttl);
            time.Advance(TimeSpan.FromDays(15));
            await Assert.That(tracker.IsKnown("t", "a")).IsTrue();
            await Assert.That(tracker.IsKnown("t", "b")).IsFalse();
        }

        [Test]
        public async Task Known_good_expired_entries_free_a_slot()
        {
            var time = new MutableTimeProvider(DateTimeOffset.UtcNow);
            var tracker = new AccountAttemptTracker(time, maxKnownPerTarget: 2);
            tracker.MarkKnown("t", "old", TimeSpan.FromDays(1));
            tracker.MarkKnown("t", "keep", TimeSpan.FromDays(30));
            tracker.MarkKnown("t", "new", TimeSpan.FromDays(30));
            await Assert.That(tracker.IsKnown("t", "new")).IsFalse();

            time.Advance(TimeSpan.FromDays(2));
            tracker.MarkKnown("t", "new", TimeSpan.FromDays(30));

            await Assert.That(tracker.IsKnown("t", "old")).IsFalse();
            await Assert.That(tracker.IsKnown("t", "keep")).IsTrue();
            await Assert.That(tracker.IsKnown("t", "new")).IsTrue();
        }

        [Test]
        public async Task A_two_factor_challenge_does_not_mark_known()
        {
            await using var host = await StartAsync();
            var tracker = host.Services.GetRequiredService<AccountAttemptTracker>();
            var target = $"/auth/login:{AccountAttemptMiddleware.Hash("victim@example.com")}";
            var client = RateLimitingExtensions.ClientKey(IPAddress.Parse("192.0.2.10"));

            var challenge = await host.Send(HttpMethod.Post, "/auth/login", "192.0.2.10", body: new { identifier = "victim@example.com", password = "ok" }, challenge: true);
            await Assert.That((int)challenge.StatusCode).IsEqualTo(200);
            await Assert.That(await challenge.Content.ReadAsStringAsync()).Contains("two_factor_required");
            await Assert.That(tracker.IsKnown(target, client)).IsFalse();

            await host.Login("victim@example.com", "ok", ip: "192.0.2.10");
            await Assert.That(tracker.IsKnown(target, client)).IsTrue();
        }

        [Test]
        public async Task Known_good_evicts_the_oldest_target_and_still_marks_the_new_one()
        {
            var time = new MutableTimeProvider(DateTimeOffset.UtcNow);
            var tracker = new AccountAttemptTracker(time, maxKnownTargets: 2);
            var ttl = TimeSpan.FromDays(30);
            tracker.MarkKnown("t1", "ip", ttl);
            tracker.MarkKnown("t2", "ip", ttl);
            await Assert.That(tracker.IsKnown("t1", "ip")).IsTrue();
            tracker.MarkKnown("t3", "ip", ttl);

            await Assert.That(tracker.KnownTargetCount).IsEqualTo(2);
            await Assert.That(tracker.IsKnown("t2", "ip")).IsFalse();
            await Assert.That(tracker.IsKnown("t1", "ip")).IsTrue();
            await Assert.That(tracker.IsKnown("t3", "ip")).IsTrue();
        }

        [Test]
        public async Task Known_good_insert_does_not_scan_the_table_and_expiry_runs_in_the_sweep()
        {
            var time = new MutableTimeProvider(DateTimeOffset.UtcNow);
            var tracker = new AccountAttemptTracker(time, maxKnownTargets: 50);
            for (var i = 0; i < 50; i++)
                tracker.MarkKnown($"t{i}", "ip", TimeSpan.FromMinutes(1));

            time.Advance(TimeSpan.FromMinutes(5));
            tracker.MarkKnown("fresh", "ip", TimeSpan.FromDays(30));

            // A full scan on the request path would have dropped the 49 expired targets; only the one evicted for room is gone.
            await Assert.That(tracker.KnownTargetCount).IsEqualTo(50);
            await Assert.That(tracker.IsKnown("fresh", "ip")).IsTrue();

            tracker.TryReserve("k", 1, TimeSpan.FromMinutes(1), out _);
            await Assert.That(tracker.KnownTargetCount).IsEqualTo(1);
        }
    }
}
