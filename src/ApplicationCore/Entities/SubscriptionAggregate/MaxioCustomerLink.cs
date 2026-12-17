using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public class MaxioCustomerLink
{
#pragma warning disable CS8618 // Required by Entity Framework
    private MaxioCustomerLink() { }
#pragma warning restore CS8618

    public MaxioCustomerLink(string userId, string reference, DateTimeOffset createdAt)
    {
        UserId = userId;
        Reference = reference;
        Status = MaxioClaimStatus.Pending;
        CreatedAt = createdAt;
        UpdatedAt = createdAt;
    }

    public string UserId { get; private set; }
    public string Reference { get; private set; }
    public int? MaxioCustomerId { get; private set; }
    public MaxioClaimStatus Status { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public void MarkCompleted(int maxioCustomerId, DateTimeOffset now)
    {
        MaxioCustomerId = maxioCustomerId;
        Status = MaxioClaimStatus.Completed;
        UpdatedAt = now;
    }

    public void MarkUnknown(DateTimeOffset now)
    {
        Status = MaxioClaimStatus.Unknown;
        UpdatedAt = now;
    }
}
