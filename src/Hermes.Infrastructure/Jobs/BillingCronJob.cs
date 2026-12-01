namespace Hermes.Infrastructure.Jobs;

using Hermes.Core.Interfaces;
using Microsoft.Extensions.Logging;

public class BillingCronJob
{
    private readonly IBillingService _billingService;
    private readonly ILogger<BillingCronJob> _logger;

    public BillingCronJob(
        IBillingService billingService,
        ILogger<BillingCronJob> logger)
    {
        _billingService = billingService;
        _logger = logger;
    }

    public async Task RunMonthlyBilling()
    {
        _logger.LogInformation("Monthly billing job started");
        await _billingService.ProcessDueRecurringChargesAsync();
        _logger.LogInformation("Monthly billing job completed");
    }
}
