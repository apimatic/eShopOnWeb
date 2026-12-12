using System;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>Time limits of the subscribe flow. Defaults suit an interactive HTTP request.</summary>
public class SubscriptionServiceOptions
{
    /// <summary>
    /// Total budget for all billing-provider calls made while serving one request. Linked to the request's own
    /// cancellation. (Each provider attempt is separately bounded by the billing client's per-attempt timeout.)
    /// </summary>
    public TimeSpan RequestBudget { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a Pending claim or an Unknown outcome is left alone before it is treated as abandoned / settled
    /// as "not created". Must exceed <see cref="RequestBudget"/> plus the settle re-read, so a claim whose request
    /// is still running is never released under it.
    /// </summary>
    public TimeSpan ClaimLease { get; set; } = TimeSpan.FromMinutes(2);
}
