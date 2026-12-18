using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

public class BillingCustomer : BaseEntity, IAggregateRoot
{
    public string UserId { get; private set; } = string.Empty;
    public long MaxioCustomerId { get; private set; }
    public string? MaxioReference { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    private BillingCustomer()
    {
    }

    public BillingCustomer(string userId, long maxioCustomerId, string? maxioReference)
    {
        UserId = userId;
        MaxioCustomerId = maxioCustomerId;
        MaxioReference = maxioReference;
        CreatedAt = DateTimeOffset.UtcNow;
        UpdatedAt = CreatedAt;
    }

    public void UpdateMaxioCustomer(long maxioCustomerId, string? maxioReference)
    {
        MaxioCustomerId = maxioCustomerId;
        MaxioReference = maxioReference;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
