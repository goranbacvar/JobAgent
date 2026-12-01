namespace Hermes.Core.Interfaces;

/// <summary>
/// Sends alert notifications to the system support team.
/// </summary>
public interface IAlertService
{
    /// <summary>
    /// Sends an alert to the support email address.
    /// </summary>
    Task SendAlertAsync(string subject, string body, CancellationToken ct = default);
}
