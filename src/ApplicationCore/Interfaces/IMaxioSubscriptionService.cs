using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.Result;
using Microsoft.eShopWeb.ApplicationCore.Services;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing backed by Maxio Advanced Billing.
/// Additive parallel capability — independent of the Catalog/Basket/Order one-time commerce flow.
/// Failures are returned as <see cref="Result"/>: Invalid = the caller's request was rejected
/// (HTTP 400), NotFound = the configured product family or customer does not exist (404),
/// Error = the billing system did not produce a definite answer (mapped by the endpoint to 502/503).
/// </summary>
public interface IMaxioSubscriptionService
{
    /// <summary>Lists the subscription plans offered under the configured product family.</summary>
    Task<Result<SubscriptionPlanList>> ListSubscriptionPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>Lists the subscriptions of the Maxio customer for the given eShopOnWeb user.</summary>
    Task<Result<IReadOnlyList<CustomerSubscriptionInfo>>> GetMySubscriptionsAsync(string username, CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for the user and enrolls them in the given plan
    /// (default plan when <paramref name="productHandle"/> is null/blank). Idempotent per user:
    /// a repeated call for a user who already holds a claim returns the existing subscription
    /// instead of creating another customer or subscription.
    /// </summary>
    Task<Result<CustomerSubscriptionInfo>> SubscribeAsync(string username, string? productHandle, CancellationToken cancellationToken = default);
}