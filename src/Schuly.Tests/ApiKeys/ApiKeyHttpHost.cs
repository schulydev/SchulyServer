using System.Net.Http.Headers;
using Mediator;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Schuly.API.ApiKeys;
using Schuly.API.Extensions;
using Schuly.API.Mcp;
using Schuly.Domain.Mcp;
using Schuly.Infrastructure;
using Schuly.Infrastructure.Mcp;
using Schuly.Tests.Mcp;

namespace Schuly.Tests.ApiKeys
{
    /// <summary>
    /// /api in process with the real controllers (answered by an empty mediator), wired like Program.cs: the API scheme that routes keys and JWTs, the rate limiter,
    /// authorization and the key access middleware. Two probe endpoints carry the access attribute so principal and write scopes can be looked at directly.
    /// </summary>
    public sealed class ApiKeyHttpHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public HttpClient Http { get; }
        public IServiceProvider Services => _app.Services;

        private ApiKeyHttpHost(WebApplication app)
        {
            _app = app;
            Http = app.GetTestClient();
        }

        public static async Task<ApiKeyHttpHost> StartAsync(string databaseName, int keyLimitPerMinute = 120, Action<IServiceCollection>? configureServices = null)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Mcp:PublicUrl"] = "http://localhost" });

            builder.Services.AddDbContext<SchulyDbContext>(o => o.UseInMemoryDatabase(databaseName));
            builder.Services.AddHttpContextAccessor();
            builder.Services.AddHttpClient();
            builder.Services.AddScoped<IMediator, EmptyMediator>();
            builder.Services.AddControllers().AddApplicationPart(typeof(ApiKeyAccessAttribute).Assembly);
            builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
            {
                o.MapInboundClaims = false;
                o.TokenValidationParameters = new TokenValidationParameters { ValidateIssuer = false, ValidateAudience = false, IssuerSigningKey = new SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes(McpHttpHost.JwtKey)) };
            });
            builder.Services.AddAuthorization(o => o.FallbackPolicy = new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
            builder.Services.AddSchulyMcp(builder.Configuration);
            builder.Services.AddSchulyApiKeys();
            builder.Services.AddSchulyOpenApi(builder.Configuration);
            builder.Services.AddRateLimiter(o =>
            {
                o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                o.GlobalLimiter = ApiKeyExtensions.KeyLimiter(keyLimitPerMinute);
            });
            builder.Services.AddOptions<RateLimiterOptions>().Configure(o => o.AddSchulyPolicies(new RateLimitOptions()));
            configureServices?.Invoke(builder.Services);

            var app = builder.Build();
            app.UseAuthentication();
            app.UseRateLimiter();
            app.UseAuthorization();
            app.UseSchulyApiKeyAccess();
            app.MapControllers();
            app.MapGet("/api/ping", (HttpContext c) => c.User.FindFirst("sub")?.Value ?? "none");
            app.MapGet("/api/test/whoami", (HttpContext c) => Results.Json(new { sub = c.User.FindFirst("sub")?.Value, auth = c.User.FindFirst("schuly_auth")?.Value, roles = c.User.FindAll(System.Security.Claims.ClaimTypes.Role).Count(), scopes = c.User.FindAll("scope").Select(x => x.Value).ToArray() }))
                .WithMetadata(new ApiKeyAccessAttribute(McpArea.Grades, McpAccessLevel.Read));
            app.MapPost("/api/test/write", () => "written").WithMetadata(new ApiKeyAccessAttribute(McpArea.Absences, McpAccessLevel.ReadWrite));
            app.MapOpenApi().AllowAnonymous();
            await app.StartAsync();
            return new ApiKeyHttpHost(app);
        }

        public async Task<T> ScopedAsync<T>(Func<IServiceProvider, Task<T>> use)
        {
            await using var scope = _app.Services.CreateAsyncScope();
            return await use(scope.ServiceProvider);
        }

        public async Task<(Guid UserId, string ExternalId)> NewUserAsync() => await ScopedAsync(sp =>
        {
            var db = sp.GetRequiredService<SchulyDbContext>();
            var (user, _) = McpTestSupport.NewUser(db);
            return Task.FromResult((user.Id, user.ExternalId));
        });

        public async Task<(string Secret, Guid KeyId)> NewKeyAsync(Guid userId, McpPermissionSet? permissions = null) => await ScopedAsync(async sp =>
        {
            var created = (await sp.GetRequiredService<McpApiKeyService>().CreateAsync(userId, "test", permissions, null)).Key!;
            return (created.Secret, created.Key.Id);
        });

        public Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? bearer)
        {
            var request = new HttpRequestMessage(method, path);
            if (bearer is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            return Http.SendAsync(request);
        }

        public Task<HttpResponseMessage> GetAsync(string path, string? bearer) => SendAsync(HttpMethod.Get, path, bearer);

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await _app.DisposeAsync();
        }
    }
}
