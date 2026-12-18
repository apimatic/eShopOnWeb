using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

public class MaxioCustomerLink : BaseEntity, IAggregateRoot
{
    public string UserId { get; private set; }
    public string CustomerReference { get; private set; }
    public long MaxioCustomerId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

#pragma warning disable CS8618 // Required by Entity Framework
    private MaxioCustomerLink() { }
#pragma warning restore CS8618

    public MaxioCustomerLink(string userId, string customerReference, long maxioCustomerId)
    {
        Guard.Against.NullOrEmpty(userId, nameof(userId));
        Guard.Against.NullOrEmpty(customerReference, nameof(customerReference));
        Guard.Against.NegativeOrZero(maxioCustomerId, nameof(maxioCustomerId));

        UserId = userId;
        CustomerReference = customerReference;
        MaxioCustomerId = maxioCustomerId;
        CreatedAt = DateTimeOffset.UtcNow;
        UpdatedAt = CreatedAt;
    }

    public void UpdateCustomerId(long maxioCustomerId)
    {
        Guard.Against.NegativeOrZero(maxioCustomerId, nameof(maxioCustomerId));
        MaxioCustomerId = maxioCustomerId;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void Touch()
    {
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
