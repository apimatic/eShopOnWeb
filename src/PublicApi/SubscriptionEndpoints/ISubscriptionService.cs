using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Orchestrates the Maxio-backed subscription capability: listing plans, subscribing the
/// current user (idempotently), and listing the current user's subscriptions.
/// </summary>
public interface ISubscriptionService
{
    /// <summary>Returns the available subscription plans (and family components).</summary>
    Task<ListSubscriptionPlansResponse> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for the current user and subscribes them to a plan.
    /// Idempotent: repeated calls for the same user+plan return the existing subscription
    /// rather than creating duplicates.
    /// </summary>
    Task<SubscriptionDto> SubscribeAsync(SubscribeRequest request, CancellationToken cancellationToken = default);

    /// <summary>Returns the current user's subscriptions from Maxio.</summary>
    Task<MySubscriptionsResponse> GetMySubscriptionsAsync(CancellationToken cancellationToken = default);
}

/// <summary>Thrown when the requested plan handle does not exist in the configured product family.</summary>
public class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string productHandle)
        : base($"Subscription plan '{productHandle}' was not found in the configured product family.")
    {
        ProductHandle = productHandle;
    }

    public string ProductHandle { get; }
}

/// <summary>Thrown when the caller cannot be resolved from the request (no authenticated identity).</summary>
public class UnauthenticatedException : Exception
{
    public UnauthenticatedException()
        : base("The current user could not be resolved from the request identity.")
    {
    }
}