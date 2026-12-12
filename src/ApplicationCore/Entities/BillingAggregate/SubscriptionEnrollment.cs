using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

public enum SubscriptionEnrollmentStatus
{
    /// <summary>Claimed: a request is creating the subscription.</summary>
    Pending = 0,

    /// <summary>The subscription exists in the billing system; its id is recorded.</summary>
    Active = 1,

    /// <summary>
    /// The create call may or may not have landed. Settled by looking the subscription up by
    /// <see cref="SubscriptionEnrollment.EnrollmentReference"/> before anything else is attempted.
    /// </summary>
    Unknown = 2,
}

/// <summary>
/// One shopper's enrollment in one plan. The primary key is (customer reference, plan handle), so
/// inserting this row is the claim that stops a double-click creating two subscriptions.
/// </summary>
public class SubscriptionEnrollment
{
#pragma warning disable CS8618 // Required by Entity Framework
    private SubscriptionEnrollment() { }
#pragma warning restore CS8618

    public SubscriptionEnrollment(string customerReference, string productHandle, DateTimeOffset claimedAt)
    {
        EnrollmentKey = BuildKey(customerReference, productHandle);
        CustomerReference = customerReference;
        ProductHandle = productHandle;
        EnrollmentReference = NewReference();
        Status = SubscriptionEnrollmentStatus.Pending;
        ClaimedAt = claimedAt;
        Version = Guid.NewGuid();
    }

    public static string BuildKey(string customerReference, string productHandle) => $"{customerReference}|{productHandle}";

    public string EnrollmentKey { get; private set; }
    public string CustomerReference { get; private set; }
    public string ProductHandle { get; private set; }

    /// <summary>Sent as the subscription's reference on create; the key used to find it again.</summary>
    public string EnrollmentReference { get; private set; }

    public int? BillingSubscriptionId { get; private set; }
    public SubscriptionEnrollmentStatus Status { get; private set; }
    public DateTimeOffset ClaimedAt { get; private set; }

    /// <summary>Concurrency token: every state change rotates it, so two racing takeovers cannot both win.</summary>
    public Guid Version { get; private set; }

    public void MarkActive(int billingSubscriptionId)
    {
        BillingSubscriptionId = billingSubscriptionId;
        Status = SubscriptionEnrollmentStatus.Active;
        Version = Guid.NewGuid();
    }

    public void MarkUnknown()
    {
        Status = SubscriptionEnrollmentStatus.Unknown;
        Version = Guid.NewGuid();
    }

    /// <summary>Takes the enrollment over for a fresh create attempt with a new reference.</summary>
    public void Reclaim(DateTimeOffset claimedAt)
    {
        EnrollmentReference = NewReference();
        BillingSubscriptionId = null;
        Status = SubscriptionEnrollmentStatus.Pending;
        ClaimedAt = claimedAt;
        Version = Guid.NewGuid();
    }

    private static string NewReference() => $"eshop-sub-{Guid.NewGuid():N}";
}
