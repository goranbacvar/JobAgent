using System.Net;
using System.Net.Mail;
using Hermes.Core.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Hermes.Infrastructure.Services;

/// <summary>
/// Sends email alerts to the system support team via SMTP.
/// </summary>
public class AlertService : IAlertService
{
    private readonly IConfiguration _configuration;
    private readonly ILogger<AlertService> _logger;

    public AlertService(IConfiguration configuration, ILogger<AlertService> logger)
    {
        _configuration = configuration;
        _logger = logger;
    }

    public async Task SendAlertAsync(string subject, string body, CancellationToken ct = default)
    {
        try
        {
            var smtpHost = _configuration["Alerting:Smtp:Host"];
            var smtpPortStr = _configuration["Alerting:Smtp:Port"];
            var smtpUsername = _configuration["Alerting:Smtp:Username"];
            var smtpPassword = _configuration["Alerting:Smtp:Password"];
            var fromAddress = _configuration["Alerting:Smtp:From"];
            var toAddress = _configuration["Alerting:To"];

            if (string.IsNullOrWhiteSpace(smtpHost) || string.IsNullOrWhiteSpace(toAddress))
            {
                _logger.LogWarning("Alerting SMTP not configured. Would send alert: {Subject}", subject);
                return;
            }

            var port = int.TryParse(smtpPortStr, out var p) ? p : 587;

            using var message = new MailMessage
            {
                From = new MailAddress(fromAddress ?? "noreply@agenticplatform.one"),
                Subject = subject,
                Body = body,
                IsBodyHtml = false
            };
            message.To.Add(toAddress);

            using var client = new SmtpClient(smtpHost, port)
            {
                EnableSsl = port == 587,
                Credentials = !string.IsNullOrWhiteSpace(smtpUsername)
                    ? new NetworkCredential(smtpUsername, smtpPassword)
                    : null,
                UseDefaultCredentials = string.IsNullOrWhiteSpace(smtpUsername)
            };

            await client.SendMailAsync(message, ct);

            _logger.LogInformation("Alert sent: {Subject}", subject);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send alert email: {Subject}", subject);
        }
    }
}
