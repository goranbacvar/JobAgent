namespace Hermes.Web.Controllers;

using Hermes.Core.Interfaces;
using Hermes.Infrastructure.Persistence;
using Hermes.Infrastructure.Services;
using Hermes.Web.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.IO;
using Stripe;
using Stripe.Checkout;

[ApiController]
[Route("api/[controller]")]
public class BillingController : ControllerBase
{
    private readonly AppDbContext _dbContext;
    private readonly IBillingService _billingService;
    private readonly HangfireSchedulerService _scheduler;
    private readonly IConfiguration _configuration;
    private readonly ILogger<BillingController> _logger;
    private readonly UserAccessService _userAccess;

    public BillingController(
        AppDbContext dbContext,
        IBillingService billingService,
        HangfireSchedulerService scheduler,
        IConfiguration configuration,
        ILogger<BillingController> logger,
        UserAccessService userAccess)
    {
        _dbContext = dbContext;
        _billingService = billingService;
        _scheduler = scheduler;
        _configuration = configuration;
        _logger = logger;
        _userAccess = userAccess;
    }

    [HttpGet("user/{userId:guid}")]
    public async Task<IActionResult> GetUserBilling(Guid userId)
    {
        var (allowed, _) = await _userAccess.CanAccessUserAsync(userId);
        if (!allowed) return Unauthorized(new { error = "Access denied." });

        var user = await _dbContext.UserSettings
            .Where(u => u.UserId == userId)
            .Select(u => new
            {
                u.UserId,
                u.Email,
                u.DisplayName,
                u.Role,
                u.BillingEnabled,
                u.BillingStatus,
                u.BillingAmountCents,
                u.BillingCurrency,
                u.NextBillingDateUtc,
                u.StripeCustomerId,
                u.StripePaymentMethodId,
                u.BillingFailureCount,
                u.LastBillingAttemptUtc,
                u.LastBillingFailureUtc
            })
            .FirstOrDefaultAsync();

        if (user is null)
        {
            return NotFound(new { error = "User not found." });
        }

        var hasSuccessfulPayment = await _dbContext.BillingPayments
            .AnyAsync(p => p.UserId == userId && p.Status == "succeeded");

        return Ok(new
        {
            user.UserId,
            user.Email,
            user.DisplayName,
            user.Role,
            user.BillingEnabled,
            user.BillingStatus,
            user.BillingAmountCents,
            user.BillingCurrency,
            user.NextBillingDateUtc,
            user.StripeCustomerId,
            user.StripePaymentMethodId,
            user.BillingFailureCount,
            user.LastBillingAttemptUtc,
            user.LastBillingFailureUtc,
            HasSuccessfulPayment = hasSuccessfulPayment
        });
    }

    [HttpGet("test-connection")]
    public IActionResult TestStripeConnection()
    {
        try
        {
            var secretKey = _configuration["Stripe:SecretKey"];
            if (string.IsNullOrWhiteSpace(secretKey))
            {
                return BadRequest(new { ok = false, error = "Stripe:SecretKey is not configured." });
            }

            if (secretKey.StartsWith("pk_", StringComparison.OrdinalIgnoreCase))
            {
                return BadRequest(new
                {
                    ok = false,
                    error = "Stripe:SecretKey is using a publishable key (pk_*). Use your Stripe secret key (sk_*)."
                });
            }

            if (!secretKey.StartsWith("sk_", StringComparison.OrdinalIgnoreCase))
            {
                return BadRequest(new
                {
                    ok = false,
                    error = "Stripe:SecretKey appears invalid. Server must use a secret key that starts with 'sk_'."
                });
            }

            StripeConfiguration.ApiKey = secretKey;
            var balance = new BalanceService().Get();

            return Ok(new
            {
                ok = true,
                message = "Stripe connection successful.",
                availableEntries = balance.Available?.Count ?? 0
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Stripe connection test failed");
            return StatusCode(500, new { ok = false, error = ex.Message });
        }
    }

    [HttpPost("create-checkout-session")]
    public async Task<IActionResult> CreateCheckoutSession([FromBody] CreateCheckoutSessionRequest request)
    {
        var user = await _dbContext.UserSettings.FirstOrDefaultAsync(u => u.UserId == request.UserId);
        if (user is null)
        {
            return NotFound(new { error = "User not found." });
        }

        var secretKey = _configuration["Stripe:SecretKey"];
        if (string.IsNullOrWhiteSpace(secretKey))
        {
            return BadRequest(new { error = "Stripe server secret key is not configured." });
        }

        if (secretKey.StartsWith("pk_", StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest(new { error = "Stripe key misconfiguration: use secret key (sk_*), not publishable key (pk_*)." });
        }

        if (!secretKey.StartsWith("sk_", StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest(new { error = "Stripe server secret key is not configured correctly." });
        }

        StripeConfiguration.ApiKey = secretKey;

        var origin = request.Origin?.TrimEnd('/') ?? $"{Request.Scheme}://{Request.Host}";
        var successUrl = request.SuccessUrl ?? $"{origin}/billing-setup?userId={request.UserId}&session_id={{CHECKOUT_SESSION_ID}}&success=1";
        var cancelUrl = request.CancelUrl ?? $"{origin}/billing-setup?userId={request.UserId}&canceled=1";

        var configuredPriceId = _configuration["Stripe:PriceId"];

        var lineItems = new List<SessionLineItemOptions>();
        if (!string.IsNullOrWhiteSpace(configuredPriceId))
        {
            lineItems.Add(new SessionLineItemOptions
            {
                Price = configuredPriceId,
                Quantity = 1
            });
        }
        else
        {
            lineItems.Add(new SessionLineItemOptions
            {
                Quantity = 1,
                PriceData = new SessionLineItemPriceDataOptions
                {
                    Currency = user.BillingCurrency,
                    UnitAmount = user.BillingAmountCents,
                    Recurring = new SessionLineItemPriceDataRecurringOptions
                    {
                        Interval = "month"
                    },
                    ProductData = new SessionLineItemPriceDataProductDataOptions
                    {
                        Name = "Hermes Monthly Subscription"
                    }
                }
            });
        }

        var options = new SessionCreateOptions
        {
            Mode = "subscription",
            ClientReferenceId = user.UserId.ToString(),
            SuccessUrl = successUrl,
            CancelUrl = cancelUrl,
            CustomerEmail = string.IsNullOrWhiteSpace(user.Email) ? null : user.Email,
            LineItems = lineItems,
            Metadata = new Dictionary<string, string>
            {
                ["userId"] = user.UserId.ToString(),
                ["billingType"] = "monthly_subscription"
            }
        };

        var session = await new SessionService().CreateAsync(options);

        return Ok(new
        {
            sessionId = session.Id,
            checkoutUrl = session.Url
        });
    }

    [HttpPost("confirm-checkout")]
    public async Task<IActionResult> ConfirmCheckout([FromBody] ConfirmCheckoutRequest request)
    {
        var user = await _dbContext.UserSettings.FirstOrDefaultAsync(u => u.UserId == request.UserId);
        if (user is null)
        {
            return NotFound(new { error = "User not found." });
        }

        var secretKey = _configuration["Stripe:SecretKey"];
        if (string.IsNullOrWhiteSpace(secretKey))
        {
            return BadRequest(new { error = "Stripe server secret key is not configured." });
        }

        if (secretKey.StartsWith("pk_", StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest(new { error = "Stripe key misconfiguration: use secret key (sk_*), not publishable key (pk_*)." });
        }

        if (!secretKey.StartsWith("sk_", StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest(new { error = "Stripe server secret key is not configured correctly." });
        }

        StripeConfiguration.ApiKey = secretKey;

        var session = await new SessionService().GetAsync(request.SessionId, new SessionGetOptions
        {
            Expand = new List<string> { "subscription.default_payment_method", "subscription.latest_invoice" }
        });

        if (!string.Equals(session.PaymentStatus, "paid", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(session.Status, "complete", StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest(new
            {
                error = "Checkout session is not completed/paid yet.",
                sessionStatus = session.Status,
                paymentStatus = session.PaymentStatus
            });
        }

        string? paymentMethodId = null;
        string? invoiceId = session.InvoiceId;

        if (!string.IsNullOrWhiteSpace(session.SubscriptionId))
        {
            var subscription = await new SubscriptionService().GetAsync(session.SubscriptionId, new SubscriptionGetOptions
            {
                Expand = new List<string> { "default_payment_method", "latest_invoice.payment_intent" }
            });

            if (subscription.DefaultPaymentMethod is PaymentMethod pm)
            {
                paymentMethodId = pm.Id;
            }

            invoiceId ??= subscription.LatestInvoiceId;
        }

        user.BillingEnabled = true;
        user.BillingStatus = "active";
        user.BillingFailureCount = 0;
        user.LastBillingFailureUtc = null;
        user.StripeCustomerId = session.CustomerId ?? user.StripeCustomerId;
        user.StripePaymentMethodId = paymentMethodId ?? user.StripePaymentMethodId;
        user.NextBillingDateUtc = DateTime.UtcNow.AddMonths(1);
        user.UpdatedAt = DateTime.UtcNow;

        _dbContext.BillingPayments.Add(new Hermes.Core.Entities.BillingPayment
        {
            UserId = user.UserId,
            ChargedAtUtc = DateTime.UtcNow,
            AmountCents = session.AmountTotal ?? user.BillingAmountCents,
            Currency = session.Currency ?? user.BillingCurrency,
            Status = "succeeded",
            StripeInvoiceId = invoiceId
        });

        await _dbContext.SaveChangesAsync();

        return Ok(new
        {
            ok = true,
            message = "Checkout confirmed and billing profile saved.",
            userId = user.UserId,
            customerId = user.StripeCustomerId,
            paymentMethodId = user.StripePaymentMethodId
        });
    }

    [HttpPost("configure")]
    public async Task<IActionResult> Configure([FromBody] ConfigureBillingRequest request)
    {
        var user = await _dbContext.UserSettings.FirstOrDefaultAsync(u => u.UserId == request.UserId);
        if (user is null)
        {
            return NotFound(new { error = "User not found." });
        }

        if (request.BillingAmountCents <= 0)
        {
            return BadRequest(new { error = "BillingAmountCents must be positive." });
        }

        if (string.IsNullOrWhiteSpace(request.StripeCustomerId) || string.IsNullOrWhiteSpace(request.StripePaymentMethodId))
        {
            return BadRequest(new { error = "StripeCustomerId and StripePaymentMethodId are required." });
        }

        user.BillingEnabled = request.BillingEnabled;
        user.StripeCustomerId = request.StripeCustomerId.Trim();
        user.StripePaymentMethodId = request.StripePaymentMethodId.Trim();
        user.BillingAmountCents = request.BillingAmountCents;
        user.BillingCurrency = string.IsNullOrWhiteSpace(request.BillingCurrency)
            ? "usd"
            : request.BillingCurrency.Trim().ToLowerInvariant();
        user.NextBillingDateUtc = request.NextBillingDateUtc ?? DateTime.UtcNow.Date.AddMonths(1);
        user.BillingStatus = request.BillingEnabled ? "active" : "inactive";
        if (!request.BillingEnabled)
        {
            user.BillingFailureCount = 0;
            user.LastBillingFailureUtc = null;
        }
        user.UpdatedAt = DateTime.UtcNow;

        await _dbContext.SaveChangesAsync();

        _logger.LogInformation("Configured recurring billing for user {UserId}", request.UserId);
        return Ok(new { message = "Billing configured.", userId = request.UserId });
    }

    [HttpGet("history/{userId:guid}")]
    public async Task<IActionResult> GetHistory(Guid userId, [FromQuery] int take = 50)
    {
        var size = Math.Clamp(take, 1, 200);

        var payments = await _dbContext.BillingPayments
            .Where(p => p.UserId == userId)
            .OrderByDescending(p => p.ChargedAtUtc)
            .Take(size)
            .Select(p => new
            {
                p.Id,
                p.ChargedAtUtc,
                p.AmountCents,
                p.Currency,
                p.Status,
                p.StripePaymentIntentId,
                p.StripeInvoiceId,
                p.FailureReason
            })
            .ToListAsync();

        return Ok(payments);
    }

    [HttpPost("webhook")]
    public async Task<IActionResult> Webhook(CancellationToken ct)
    {
        using var reader = new StreamReader(Request.Body);
        var payload = await reader.ReadToEndAsync(ct);
        var signature = Request.Headers["Stripe-Signature"].FirstOrDefault();

        await _billingService.ProcessWebhookEventAsync(payload, signature, ct);
        return Ok();
    }

    [HttpPost("run-now")]
    public IActionResult RunBillingNow()
    {
        _scheduler.TriggerBillingNow();
        return Ok(new { message = "Billing job triggered." });
    }

    [HttpGet("admin/overview")]
    public async Task<IActionResult> GetAdminOverview([FromQuery] int take = 100)
    {
        var usersTake = Math.Clamp(take, 1, 500);

        var users = await _dbContext.UserSettings
            .OrderByDescending(u => u.UpdatedAt)
            .Take(usersTake)
            .Select(u => new
            {
                u.UserId,
                u.DisplayName,
                u.Email,
                u.BillingEnabled,
                u.BillingStatus,
                u.BillingAmountCents,
                u.BillingCurrency,
                u.NextBillingDateUtc,
                u.BillingFailureCount,
                u.LastBillingAttemptUtc,
                u.LastBillingFailureUtc,
                u.StripeCustomerId
            })
            .ToListAsync();

        var recentPayments = await _dbContext.BillingPayments
            .OrderByDescending(p => p.ChargedAtUtc)
            .Take(300)
            .ToListAsync();

        var summary = new
        {
            totalUsers = users.Count,
            activeSubscriptions = users.Count(u => u.BillingEnabled && u.BillingStatus == "active"),
            pastDueSubscriptions = users.Count(u => u.BillingStatus == "past_due"),
            canceledSubscriptions = users.Count(u => u.BillingStatus == "canceled"),
            successfulPayments = recentPayments.Count(p => p.Status == "succeeded"),
            failedPayments = recentPayments.Count(p => p.Status == "failed")
        };

        return Ok(new { summary, users, recentPayments });
    }
}

public record ConfigureBillingRequest(
    Guid UserId,
    bool BillingEnabled,
    string StripeCustomerId,
    string StripePaymentMethodId,
    long BillingAmountCents,
    string? BillingCurrency,
    DateTime? NextBillingDateUtc);

public record CreateCheckoutSessionRequest(
    Guid UserId,
    string? Origin,
    string? SuccessUrl,
    string? CancelUrl);

public record ConfirmCheckoutRequest(
    Guid UserId,
    string SessionId);
