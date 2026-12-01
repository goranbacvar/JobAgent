namespace Hermes.Infrastructure.Services;

using Hermes.Core.Entities;
using Hermes.Core.Interfaces;
using Hermes.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Stripe;

public class StripeBillingService : IBillingService
{
    private readonly AppDbContext _dbContext;
    private readonly IConfiguration _configuration;
    private readonly ILogger<StripeBillingService> _logger;
    private readonly PaymentIntentService _paymentIntentService;

    public StripeBillingService(
        AppDbContext dbContext,
        IConfiguration configuration,
        ILogger<StripeBillingService> logger)
    {
        _dbContext = dbContext;
        _configuration = configuration;
        _logger = logger;

        var apiKey = configuration["Stripe:SecretKey"];
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            _logger.LogWarning("Stripe secret key is not configured. Billing charges will fail until configured.");
        }

        StripeConfiguration.ApiKey = apiKey;
        _paymentIntentService = new PaymentIntentService();
    }

    public async Task ProcessDueRecurringChargesAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;

        var dueUsers = await _dbContext.UserSettings
            .Where(u => u.BillingEnabled
                        && u.NextBillingDateUtc != null
                        && u.NextBillingDateUtc <= now
                        && !string.IsNullOrEmpty(u.StripeCustomerId)
                        && !string.IsNullOrEmpty(u.StripePaymentMethodId)
                        && u.BillingAmountCents > 0)
            .ToListAsync(ct);

        if (dueUsers.Count == 0)
        {
            _logger.LogInformation("No due recurring billing charges found.");
            return;
        }

        foreach (var user in dueUsers)
        {
            var payment = new BillingPayment
            {
                UserId = user.UserId,
                ChargedAtUtc = now,
                AmountCents = user.BillingAmountCents,
                Currency = user.BillingCurrency,
                Status = "pending"
            };

            _dbContext.BillingPayments.Add(payment);
            user.LastBillingAttemptUtc = now;

            try
            {
                var intent = await _paymentIntentService.CreateAsync(new PaymentIntentCreateOptions
                {
                    Amount = user.BillingAmountCents,
                    Currency = user.BillingCurrency,
                    Customer = user.StripeCustomerId,
                    PaymentMethod = user.StripePaymentMethodId,
                    Confirm = true,
                    OffSession = true,
                    Description = $"Hermes monthly subscription for user {user.UserId}",
                    AutomaticPaymentMethods = new PaymentIntentAutomaticPaymentMethodsOptions
                    {
                        Enabled = true,
                        AllowRedirects = "never"
                    },
                    Metadata = new Dictionary<string, string>
                    {
                        ["userId"] = user.UserId.ToString(),
                        ["billingType"] = "monthly_subscription"
                    }
                }, cancellationToken: ct);

                payment.StripePaymentIntentId = intent.Id;
                payment.Status = intent.Status switch
                {
                    "succeeded" => "succeeded",
                    "processing" => "processing",
                    _ => "failed"
                };

                if (payment.Status == "succeeded" || payment.Status == "processing")
                {
                    user.NextBillingDateUtc = now.AddMonths(1);
                    user.BillingFailureCount = 0;
                    user.BillingStatus = "active";
                    user.UpdatedAt = now;
                }
                else
                {
                    ApplyRetryPolicyOnFailure(user, now);
                    payment.FailureReason = intent.LastPaymentError?.Message
                        ?? $"PaymentIntent status: {intent.Status}";
                }
            }
            catch (Exception ex)
            {
                payment.Status = "failed";
                payment.FailureReason = ex.Message;
                ApplyRetryPolicyOnFailure(user, now);
                _logger.LogError(ex, "Recurring charge failed for user {UserId}", user.UserId);
            }
        }

        await _dbContext.SaveChangesAsync(ct);
        _logger.LogInformation("Processed recurring billing for {Count} due users", dueUsers.Count);
    }

    public async Task ProcessWebhookEventAsync(string payloadJson, string? stripeSignature, CancellationToken ct = default)
    {
        Event stripeEvent;

        var webhookSecret = _configuration["Stripe:WebhookSecret"];
        if (!string.IsNullOrWhiteSpace(webhookSecret) && !string.IsNullOrWhiteSpace(stripeSignature))
        {
            stripeEvent = EventUtility.ConstructEvent(payloadJson, stripeSignature, webhookSecret);
        }
        else
        {
            stripeEvent = EventUtility.ParseEvent(payloadJson);
        }

        if (stripeEvent.Type is not ("payment_intent.succeeded" or "payment_intent.payment_failed"))
        {
            return;
        }

        if (stripeEvent.Data.Object is not PaymentIntent intent)
        {
            return;
        }

        var userIdValue = intent.Metadata != null && intent.Metadata.TryGetValue("userId", out var uid)
            ? uid
            : null;

        if (!Guid.TryParse(userIdValue, out var userId))
        {
            _logger.LogWarning("Stripe webhook event {EventType} missing valid userId metadata", stripeEvent.Type);
            return;
        }

        var user = await _dbContext.UserSettings.FirstOrDefaultAsync(u => u.UserId == userId, ct);
        if (user is null)
        {
            return;
        }

        var payment = await _dbContext.BillingPayments
            .OrderByDescending(p => p.ChargedAtUtc)
            .FirstOrDefaultAsync(p => p.StripePaymentIntentId == intent.Id, ct);

        if (payment is null)
        {
            payment = new BillingPayment
            {
                UserId = user.UserId,
                ChargedAtUtc = DateTime.UtcNow,
                AmountCents = intent.Amount,
                Currency = intent.Currency,
                StripePaymentIntentId = intent.Id,
                Status = "pending"
            };
            _dbContext.BillingPayments.Add(payment);
        }

        if (stripeEvent.Type == "payment_intent.succeeded")
        {
            payment.Status = "succeeded";
            payment.FailureReason = null;
            user.BillingFailureCount = 0;
            user.BillingStatus = "active";
            user.LastBillingFailureUtc = null;
            user.NextBillingDateUtc ??= DateTime.UtcNow.AddMonths(1);
        }
        else if (stripeEvent.Type == "payment_intent.payment_failed")
        {
            payment.Status = "failed";
            payment.FailureReason = intent.LastPaymentError?.Message ?? "Payment failed";
            ApplyRetryPolicyOnFailure(user, DateTime.UtcNow);
        }

        user.UpdatedAt = DateTime.UtcNow;
        await _dbContext.SaveChangesAsync(ct);
    }

    private static void ApplyRetryPolicyOnFailure(UserSettings user, DateTime now)
    {
        user.BillingFailureCount += 1;
        user.LastBillingFailureUtc = now;

        if (user.BillingFailureCount <= 3)
        {
            // Dunning retry schedule: 3d, 7d, 14d
            var retryDays = user.BillingFailureCount switch
            {
                1 => 3,
                2 => 7,
                _ => 14
            };

            user.BillingStatus = "past_due";
            user.NextBillingDateUtc = now.AddDays(retryDays);
        }
        else
        {
            // Pause after max retries
            user.BillingStatus = "canceled";
            user.BillingEnabled = false;
        }

        user.UpdatedAt = now;
    }
}
