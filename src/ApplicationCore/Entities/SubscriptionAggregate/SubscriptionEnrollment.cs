using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// A shopper's enrollment in a product family's subscription plans. Its primary key is
/// (customer reference, product family): a shopper holds at most one subscription per product family, so a
/// double-click or a retried request can never create a second one. Changing plan is a separate capability.
/// </summary>
public class SubscriptionEnrollment : BillingClaim, IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private SubscriptionEnrollment() { }
    #pragma warning restore CS8618

    public SubscriptionEnrollment(string customerReference, string productFamilyHandle, int billingCustomerId, string planHandle, DateTimeOffset now, TimeSpan lease)
    {
        CustomerReference = Guard.Against.NullOrWhiteSpace(customerReference, nameof(customerReference));
        ProductFamilyHandle = Guard.Against.NullOrWhiteSpace(productFamilyHandle, nameof(productFamilyHandle));
        PlanHandle = Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));
        BillingCustomerId = billingCustomerId;
        EnrollmentKey = KeyFor(customerReference, productFamilyHandle);
        SubscriptionReference = ReferenceFor(billingCustomerId, productFamilyHandle);
        StartPending(now, lease);
    }

    public static string KeyFor(string customerReference, string productFamilyHandle) => $"{customerReference}|{productFamilyHandle}";

    /// <summary>
    /// The reference sent to the billing system with the subscription. Deterministic (derived from the billing
    /// customer id, which is unique per site, and the product family) so that after a lost response, a crash or
    /// a restart the subscription is found again by reference instead of being created twice.
    /// </summary>
    public static string ReferenceFor(int billingCustomerId, string productFamilyHandle) => $"eshop-sub:{billingCustomerId}:{productFamilyHandle}";

    public string EnrollmentKey { get; private set; }
    public string CustomerReference { get; private set; }
    public string ProductFamilyHandle { get; private set; }
    public int BillingCustomerId { get; private set; }

    /// <summary>The plan requested by the request that currently owns (or completed) the claim.</summary>
    public string PlanHandle { get; private set; }

    public string SubscriptionReference { get; private set; }

    /// <summary>The billing system's subscription id, once confirmed.</summary>
    public int? BillingSubscriptionId { get; private set; }

    /// <summary>Takes over an abandoned/unsettled claim on behalf of a new request for <paramref name="planHandle"/>.</summary>
    public bool TryTakeOver(string planHandle, DateTimeOffset now, TimeSpan lease)
    {
        if (!TryTakeOver(now, lease))
        {
            return false;
        }

        PlanHandle = Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));
        return true;
    }

    public void MarkSubscribed(int billingSubscriptionId, string? planHandle, DateTimeOffset now)
    {
        BillingSubscriptionId = billingSubscriptionId;
        if (!string.IsNullOrWhiteSpace(planHandle))
        {
            PlanHandle = planHandle;
        }
        Complete(now);
    }
}
