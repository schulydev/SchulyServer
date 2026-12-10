using System.Globalization;
using System.Net;
using MailKit.Net.Smtp;
using Microsoft.Extensions.Options;
using MimeKit;
using Schuly.Infrastructure.Services;
using Toamaisutaa.Email.Smtp;

namespace Schuly.API.Email
{
    /// <summary>The "a new API key was created" mail to the account's own address. Same connection pattern as <see cref="SmtpInactivityWarningSender"/>; does nothing when SMTP is not configured.</summary>
    public sealed class SmtpApiKeyCreatedNotifier(IOptions<ToamaisutaaSmtpEmailOptions> options) : IApiKeyCreatedNotifier
    {
        public async Task SendAsync(string email, string keyName, DateTime? expiresAt, CancellationToken cancellationToken)
        {
            var settings = options.Value;
            if (string.IsNullOrWhiteSpace(settings.Host) || string.IsNullOrWhiteSpace(email))
                return;

            var message = Build(settings, email, keyName, expiresAt);
            using var client = new SmtpClient { Timeout = (int)settings.Timeout.TotalMilliseconds };
            if (settings.SkipCertificateVerification)
                client.ServerCertificateValidationCallback = (_, _, _, _) => true;

            await client.ConnectAsync(settings.Host, settings.Port, SmtpInactivityWarningSender.SocketOptions(settings.Security, settings.Port), cancellationToken);
            if (!string.IsNullOrWhiteSpace(settings.User))
                await client.AuthenticateAsync(settings.User, settings.Password ?? string.Empty, cancellationToken);
            await client.SendAsync(message, cancellationToken);
            await client.DisconnectAsync(true, cancellationToken);
        }

        public static MimeMessage Build(ToamaisutaaSmtpEmailOptions settings, string email, string keyName, DateTime? expiresAt)
        {
            var expiry = expiresAt is { } at ? $" It expires on {at.ToString("d MMMM yyyy", CultureInfo.InvariantCulture)}." : string.Empty;
            var signIn = SmtpInactivityWarningSender.SignInLink(settings);
            const string title = "A new Schuly API key was created";
            var intro = $"An API key named \"{keyName}\" was created on your Schuly account. It can read the school data you allowed it, through the REST API and MCP.{expiry} If this was you, there is nothing to do. If not, sign in and revoke it on the MCP page.";
            const string footer = "The key itself is never sent by email.";

            var body = new BodyBuilder
            {
                TextBody = SchulyEmailVerificationEmailTemplate.Text(title, intro, signIn, footer),
                HtmlBody = SchulyEmailVerificationEmailTemplate.Html($"{new Uri(signIn).GetLeftPart(UriPartial.Authority)}/email-logo.png", "A new API key was created on your account.", title, WebUtility.HtmlEncode(intro), SchulyEmailVerificationEmailTemplate.Button(signIn, "Open Schuly"), "The key itself is never sent by email."),
            };

            var message = new MimeMessage();
            message.From.Add(new MailboxAddress(settings.FromDisplayName ?? string.Empty, settings.From));
            message.To.Add(new MailboxAddress(string.Empty, email));
            message.Subject = title;
            message.Body = body.ToMessageBody();
            return message;
        }
    }
}
