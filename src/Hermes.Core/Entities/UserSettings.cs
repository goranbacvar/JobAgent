namespace Hermes.Core.Entities;

public class UserSettings
{
    public Guid UserId { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public bool NotificationsEnabled { get; set; } = true;
    public int MaxConcurrentAgents { get; set; } = 1;
    public string? GoogleId { get; set; }
    public string? GoogleProfileImageUrl { get; set; }
    public string? FacebookId { get; set; }
    public string? FacebookProfileImageUrl { get; set; }

    // Billing / Stripe
    public bool BillingEnabled { get; set; } = false;
    public string? StripeCustomerId { get; set; }
    public string? StripePaymentMethodId { get; set; }
    public long BillingAmountCents { get; set; } = 1990;
    public string BillingCurrency { get; set; } = "usd";
    public DateTime? NextBillingDateUtc { get; set; }
    public int BillingFailureCount { get; set; } = 0;
    public string BillingStatus { get; set; } = "inactive";
    public DateTime? LastBillingAttemptUtc { get; set; }
    public DateTime? LastBillingFailureUtc { get; set; }

    public string Role { get; set; } = "user";

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    // Navigation property
    public AgentProfile? AgentProfile { get; set; }
    public ICollection<BillingPayment> BillingPayments { get; set; } = new List<BillingPayment>();
}
