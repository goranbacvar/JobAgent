namespace Hermes.Core.Interfaces;

public interface IBillingService
{
    Task ProcessDueRecurringChargesAsync(CancellationToken ct = default);
    Task ProcessWebhookEventAsync(string payloadJson, string? stripeSignature, CancellationToken ct = default);
}
