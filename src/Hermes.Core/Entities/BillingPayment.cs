namespace Hermes.Core.Entities;

public class BillingPayment
{
    public long Id { get; set; }
    public Guid UserId { get; set; }

    public DateTime ChargedAtUtc { get; set; } = DateTime.UtcNow;
    public long AmountCents { get; set; }
    public string Currency { get; set; } = "usd";

    public string Status { get; set; } = "pending";
    public string? StripePaymentIntentId { get; set; }
    public string? StripeInvoiceId { get; set; }
    public string? FailureReason { get; set; }

    // Navigation
    public UserSettings? User { get; set; }
}
