using System.Net;
using Toamaisutaa.Abstractions;
using Toamaisutaa.AspNetCore;

namespace Schuly.API.SignUp
{
    public static class SwissSignUpExtensions
    {
        public static bool SwitzerlandOnly(this IConfiguration configuration) => configuration.GetValue<bool>("SignUp:SwitzerlandOnly");

        /// <summary>Makes provider sign-ups follow the same network rule as password sign-ups when <c>SignUp:SwitzerlandOnly</c> is on.</summary>
        public static IServiceCollection AddSwissExternalSignUpLimit(this IServiceCollection services, IConfiguration configuration)
        {
            if (configuration.SwitzerlandOnly())
                services.AddSingleton<IExternalSignUpGate, SwissExternalSignUpGate>();

            return services;
        }
    }

    /// <summary>Asked by the library right before a new account is created from a provider sign-in. Returning users and linking never reach it, so existing accounts sign in from anywhere.</summary>
    public sealed class SwissExternalSignUpGate : IExternalSignUpGate
    {
        public ValueTask<ExternalSignUpDecision> DecideAsync(HttpContext context, string providerKey, ExternalUserProfile profile, CancellationToken cancellationToken) =>
            ValueTask.FromResult(SwissSignUpGate.IsSwiss(context.Connection.RemoteIpAddress) ? ExternalSignUpDecision.Allow() : ExternalSignUpDecision.Deny(SwissSignUpGate.Message));
    }

    /// <summary>
    /// Refuses new password sign-ups from outside Swiss networks when <c>SignUp:SwitzerlandOnly</c> is on. Signing in is never checked, so existing accounts
    /// keep working abroad. The address is only compared and is not stored or logged.
    /// </summary>
    // ponytail: registry data shows where a network is registered, not where the user is, and the list ages until the next release. Run scripts/update-swiss-networks.sh before a release.
    public sealed class SwissSignUpGate(RequestDelegate next)
    {
        public const string Message = "New Schuly accounts can only be created from a network in Switzerland. Connect from Switzerland and try again.";

        // ponytail: a linear scan, fine for how rarely people register.
        private static readonly Lazy<IPNetwork[]> Networks = new(LoadNetworks);

        public async Task InvokeAsync(HttpContext context)
        {
            if (HttpMethods.IsPost(context.Request.Method) && context.Request.Path.Equals("/auth/register", StringComparison.OrdinalIgnoreCase) && !IsSwiss(context.Connection.RemoteIpAddress))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new { errors = new[] { Message } }, context.RequestAborted);
                return;
            }

            await next(context);
        }

        // A private address means the proxy settings are wrong, so it is refused rather than waved through.
        public static bool IsSwiss(IPAddress? address)
        {
            if (address is null) return false;
            var ip = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
            return Networks.Value.Any(network => network.Contains(ip));
        }

        private static IPNetwork[] LoadNetworks()
        {
            using var stream = typeof(SwissSignUpGate).Assembly.GetManifestResourceStream("swiss-networks.txt") ?? throw new InvalidOperationException("swiss-networks.txt is not embedded.");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(IPNetwork.Parse).ToArray();
        }
    }
}
