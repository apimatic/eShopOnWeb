using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

/// <summary>
/// Links an eShopOnWeb user to their customer record in the billing system.
/// The primary key is the deterministic customer reference, so inserting this row is also the
/// claim that stops two concurrent requests from creating two billing customers.
/// </summary>
public class BillingCustomerLink : IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private BillingCustomerLink() { }

    public BillingCustomerLink(string customerReference, string userName, DateTimeOffset now)
    {
        Guard.Against.NullOrWhiteSpace(customerReference, nameof(customerReference));
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));

        CustomerReference = customerReference;
        UserName = userName;
        Status = BillingClaimStatus.Pending;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public string CustomerReference { get; private set; }
    public string UserName { get; private set; }
    public BillingClaimStatus Status { get; private set; }
    public int? BillingCustomerId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public void MarkCreated(int billingCustomerId, DateTimeOffset now)
    {
        BillingCustomerId = billingCustomerId;
        Status = BillingClaimStatus.Created;
        UpdatedAt = now;
    }

    public void MarkUnknown(DateTimeOffset now)
    {
        Status = BillingClaimStatus.Unknown;
        UpdatedAt = now;
    }
}
