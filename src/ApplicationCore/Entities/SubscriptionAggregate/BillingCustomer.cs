using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public enum BillingCustomerStatus
{
    Pending = 0,
    Completed = 1,
    Unknown = 2
}

/// <summary>
/// App-owned claim and mapping between an eShopOnWeb user and a Maxio customer.
/// The primary key is the user id, so inserting the claim is the atomic
/// duplicate guard for concurrent subscribe requests.
/// </summary>
public class BillingCustomer
{
    private BillingCustomer() { } // Required by Entity Framework

    public BillingCustomer(string userId, string reference)
    {
        UserId = userId;
        Reference = reference;
        Status = BillingCustomerStatus.Pending;
        CreatedAtUtc = DateTimeOffset.UtcNow;
        UpdatedAtUtc = CreatedAtUtc;
    }

    public string UserId { get; private set; } = string.Empty;
    public string Reference { get; private set; } = string.Empty;
    public int? MaxioCustomerId { get; private set; }
    public BillingCustomerStatus Status { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public void Complete(int maxioCustomerId)
    {
        MaxioCustomerId = maxioCustomerId;
        Status = BillingCustomerStatus.Completed;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
    }

    public void MarkUnknown()
    {
        Status = BillingCustomerStatus.Unknown;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
    }
}