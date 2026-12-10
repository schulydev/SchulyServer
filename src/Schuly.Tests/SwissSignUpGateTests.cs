using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schuly.API.SignUp;
using Toamaisutaa.Abstractions;
using Toamaisutaa.AspNetCore;

namespace Schuly.Tests
{
    public class SwissSignUpGateTests
    {
        private static ServiceProvider Services(string switzerlandOnly)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["SignUp:SwitzerlandOnly"] = switzerlandOnly }).Build();
            var services = new ServiceCollection();
            services.Configure<ToamaisutaaExternalLoginOptions>(options => options.Providers["google"] = new ToamaisutaaExternalProviderOptions { AllowSignUp = true });
            services.AddSwissExternalSignUpLimit(configuration);
            return services.BuildServiceProvider();
        }

        private static async Task<ExternalSignUpDecision> Decide(IExternalSignUpGate gate, string ip)
        {
            var context = new DefaultHttpContext();
            context.Connection.RemoteIpAddress = IPAddress.Parse(ip);
            return await gate.DecideAsync(context, "apple", new ExternalUserProfile { Subject = "s" }, default);
        }

        [Test]
        [Arguments("85.0.0.1")]
        [Arguments("2a02:1200::1")]
        public async Task Provider_sign_up_from_a_Swiss_address_is_allowed(string ip)
        {
            var gate = Services("true").GetRequiredService<IExternalSignUpGate>();

            await Assert.That((await Decide(gate, ip)).Allowed).IsTrue();
        }

        [Test]
        [Arguments("80.187.0.1")]
        [Arguments("8.8.8.8")]
        [Arguments("172.18.0.5")]
        public async Task Provider_sign_up_from_another_address_is_refused_with_the_same_message(string ip)
        {
            var gate = Services("true").GetRequiredService<IExternalSignUpGate>();

            var decision = await Decide(gate, ip);

            await Assert.That(decision.Allowed).IsFalse();
            await Assert.That(decision.Message).IsEqualTo(SwissSignUpGate.Message);
        }

        [Test]
        public async Task Provider_sign_up_is_not_limited_when_the_flag_is_off()
        {
            var provider = Services("false");

            await Assert.That(provider.GetService<IExternalSignUpGate>()).IsNull();
            await Assert.That(provider.GetRequiredService<IOptions<ToamaisutaaExternalLoginOptions>>().Value.Providers["google"].AllowSignUp).IsTrue();
        }

        [Test]
        public async Task Provider_sign_up_keeps_the_provider_setting_when_the_flag_is_on()
        {
            var provider = Services("true");

            await Assert.That(provider.GetRequiredService<IOptions<ToamaisutaaExternalLoginOptions>>().Value.Providers["google"].AllowSignUp).IsTrue();
        }

        private const string Swiss = "85.0.0.1";
        private const string SwissV6 = "2a02:1200::1";
        private const string German = "80.187.0.1";

        private static async Task<(bool Passed, int Status)> Run(string method, string path, string ip)
        {
            var passed = false;
            var gate = new SwissSignUpGate(_ => { passed = true; return Task.CompletedTask; });
            var context = new DefaultHttpContext();
            context.Request.Method = method;
            context.Request.Path = path;
            context.Connection.RemoteIpAddress = IPAddress.Parse(ip);
            context.Response.Body = new MemoryStream();
            await gate.InvokeAsync(context);
            return (passed, context.Response.StatusCode);
        }

        [Test]
        [Arguments(Swiss)]
        [Arguments(SwissV6)]
        public async Task Swiss_address_can_register(string ip)
        {
            var (passed, _) = await Run("POST", "/auth/register", ip);
            await Assert.That(passed).IsTrue();
        }

        [Test]
        public async Task Swiss_address_mapped_to_ipv6_can_register()
        {
            var (passed, _) = await Run("POST", "/auth/register", $"::ffff:{Swiss}");
            await Assert.That(passed).IsTrue();
        }

        [Test]
        [Arguments(German)]
        [Arguments("8.8.8.8")]
        [Arguments("2001:4860:4860::8888")]
        [Arguments("172.18.0.5")]
        public async Task Other_address_cannot_register(string ip)
        {
            var (passed, status) = await Run("POST", "/AUTH/register", ip);
            await Assert.That(passed).IsFalse();
            await Assert.That(status).IsEqualTo(StatusCodes.Status403Forbidden);
        }

        [Test]
        [Arguments("POST", "/auth/login")]
        [Arguments("POST", "/auth/refresh")]
        [Arguments("GET", "/api/me")]
        public async Task Existing_accounts_keep_working_abroad(string method, string path)
        {
            var (passed, _) = await Run(method, path, German);
            await Assert.That(passed).IsTrue();
        }
    }
}
