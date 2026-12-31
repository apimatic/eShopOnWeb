using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// Records permission to issue one Maxio create request for this enrollment.
// Maxio remains the source for the actual subscription and its billing state.
public sealed class SubscriptionEnrollment
{
    public SubscriptionEnrollment(string id, string reference, DateTimeOffset createdAt)
    {
        Id = id;
        Reference = reference;
        CreatedAt = createdAt;
    }

    public string Id { get; private set; }
    public string Reference { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}
