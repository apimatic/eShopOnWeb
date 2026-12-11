using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

/// <summary>
/// Claim + mapping between an eShopOnWeb user and the customer record in the external billing
/// system (Maxio Advanced Billing). The primary key is the user reference, so a second concurrent
/// attempt to provision a billing customer for the same user is refused by the store itself.
/// </summary>
public class BillingCustomerLink : IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private BillingCustomerLink() { }
    #pragma warning restore CS8618

    public BillingCustomerLink(string userReference, DateTimeOffset now)
    {
        Guard.Against.NullOrWhiteSpace(userReference, nameof(userReference));
        UserReference = userReference;
        Status = BillingCustomerLinkStatus.Pending;
        CreatedAt = now;
        UpdatedAt = now;
    }

    /// <summary>Stable eShop user reference; also sent to Maxio as the customer <c>reference</c>.</summary>
    public string UserReference { get; private set; }

    public int? BillingCustomerId { get; private set; }

    public BillingCustomerLinkStatus Status { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Takes over a stale claim (bumps the concurrency token).</summary>
    public void Touch(DateTimeOffset now)
    {
        UpdatedAt = now;
    }

    public void MarkLinked(int billingCustomerId, DateTimeOffset now)
    {
        Guard.Against.NegativeOrZero(billingCustomerId, nameof(billingCustomerId));
        BillingCustomerId = billingCustomerId;
        Status = BillingCustomerLinkStatus.Linked;
        UpdatedAt = now;
    }
}

public enum BillingCustomerLinkStatus
{
    /// <summary>Claimed; the billing customer is being looked up or created.</summary>
    Pending = 0,
    /// <summary>The billing customer id is known.</summary>
    Linked = 1,
}
