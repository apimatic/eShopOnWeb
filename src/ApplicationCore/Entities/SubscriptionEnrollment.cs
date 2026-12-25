using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

public class SubscriptionEnrollment
{
    private DateTimeOffset _createdAt = DateTimeOffset.UtcNow;

    public string Id { get; set; } = null!;
    public string UserId { get; set; } = null!;
    public string ProductHandle { get; set; } = null!;
    public string Reference { get; set; } = null!;
    public string Status { get; set; } = "Pending";
    public DateTimeOffset CreatedAt
    {
        get => _createdAt;
        set => _createdAt = value.ToUniversalTime();
    }
    public int? SubscriptionId { get; set; }
}
