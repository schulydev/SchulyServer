using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Schuly.API.Extensions
{
    public static class RequestLimitsExtensions
    {
        /// <summary>A small default body limit for the whole API; the upload actions raise it for themselves with <c>[RequestSizeLimit]</c>. Everything else keeps Kestrel's defaults.</summary>
        public static IWebHostBuilder ConfigureSchulyKestrel(this IWebHostBuilder webHost, IConfiguration configuration)
        {
            var limits = configuration.GetSection(RateLimitOptions.SectionName).Get<RateLimitOptions>() ?? new RateLimitOptions();
            return webHost.ConfigureKestrel(options => Apply(options, limits));
        }

        /// <summary>Raises the body limit for the current request. Only possible before the body is read.</summary>
        public static void RaiseBodyLimit(HttpContext context, long bytes)
        {
            if (context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
                feature.MaxRequestBodySize = bytes;
        }

        public static void Apply(KestrelServerOptions options, RateLimitOptions limits)
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = limits.MaxRequestBodyBytes;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(Math.Max(1, limits.RequestHeadersTimeoutSeconds));
        }
    }
}
