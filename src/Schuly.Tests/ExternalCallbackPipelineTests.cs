using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Schuly.API.Extensions;
using Schuly.Infrastructure;

namespace Schuly.Tests
{
    public class ExternalCallbackPipelineTests
    {
        private static async Task<WebApplication> StartAsync(string clientId = "ch.example.web")
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
            builder.WebHost.UseTestServer();
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LocalLogin:SigningKey"] = Convert.ToBase64String(new byte[32]),
                ["TwoFactor:EncryptionKey"] = Convert.ToBase64String(new byte[32]),
                ["ExternalLogin:Providers:apple:DisplayName"] = "Apple",
                ["ExternalLogin:Providers:apple:Authority"] = "https://appleid.apple.com",
                ["ExternalLogin:Providers:apple:ClientId"] = clientId,
                ["ExternalLogin:Providers:apple:ResponseMode"] = "FormPost",
                ["ExternalLogin:Providers:apple:AllowSignUp"] = "true",
                ["ExternalLogin:Providers:apple:Apple:TeamId"] = "ABCDE12345",
                ["ExternalLogin:Providers:apple:Apple:KeyId"] = "FGHIJ67890",
                ["ExternalLogin:Providers:apple:Apple:PrivateKey"] = key.ExportPkcs8PrivateKeyPem().ReplaceLineEndings("\\n"),
                ["ExternalLogin:AllowedReturnUrls:0"] = "https://schuly.test/login",
                ["Email:Smtp:Host"] = "localhost",
                ["Email:Smtp:From"] = "noreply@schuly.test",
                ["Email:Smtp:PasswordResetLinkTemplate"] = "https://schuly.test/reset-password?token={token}",
                ["Email:Smtp:EmailVerificationLinkTemplate"] = "https://schuly.test/verify-email?token={token}",
                ["RateLimits:SignIn:PerIpPerMinute"] = "1",
                ["RateLimits:PerIpPerMinute"] = "1000",
            });
            builder.Services.AddDbContext<SchulyDbContext>(o => o.UseInMemoryDatabase(Guid.NewGuid().ToString()));
            builder.Services.AddSchulyAuthentication(builder.Configuration);
            builder.Services.AddSchulyAuthorization(builder.Configuration);
            builder.Services.AddSchulyRateLimiting(builder.Configuration);

            var app = builder.Build();
            app.UseMiddleware<WebTokenCookies>();
            app.UseAuthentication();
            app.UseRateLimiter();
            app.UseSchulyAccountAttemptLimits();
            app.UseAuthorization();
            app.MapSchulyAuthEndpoints();
            await app.StartAsync();
            return app;
        }

        private static HttpRequestMessage ApplePost(string state) => new(HttpMethod.Post, "/auth/external/apple/callback")
        {
            Headers = { { "Origin", "https://appleid.apple.com" } },
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["state"] = state, ["code"] = "c", ["user"] = "{\"name\":{\"firstName\":\"A\",\"lastName\":\"B\"}}" }),
        };

        [Test]
        public async Task Apples_cross_site_form_post_reaches_the_sign_in_library()
        {
            await using var app = await StartAsync();
            using var client = app.GetTestClient();

            // Nobody started this sign-in, so the library answers 400 itself. A 401/403 (auth, CSRF), 415 or 429 would mean our pipeline stopped it first.
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var response = await client.SendAsync(ApplePost("unknown-state"));
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
                await Assert.That(await response.Content.ReadAsStringAsync()).Contains("invalid_request");
            }
        }

        [Test]
        public async Task Apple_left_unconfigured_is_off_and_does_not_stop_startup()
        {
            await using var app = await StartAsync(clientId: "");

            var options = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Toamaisutaa.Abstractions.ToamaisutaaExternalLoginOptions>>().Value;

            await Assert.That(options.Providers).IsEmpty();
        }

        [Test]
        public async Task The_callback_no_longer_answers_get_for_a_form_post_provider()
        {
            await using var app = await StartAsync();
            using var client = app.GetTestClient();

            var response = await client.GetAsync("/auth/external/apple/callback?state=x&code=y");

            await Assert.That(response.StatusCode).IsNotEqualTo(HttpStatusCode.Unauthorized);
            await Assert.That(response.StatusCode).IsNotEqualTo(HttpStatusCode.Forbidden);
        }
    }
}
