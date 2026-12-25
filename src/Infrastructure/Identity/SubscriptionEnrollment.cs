using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A durable write reservation, not a local copy of the subscription or its state.
public sealed class SubscriptionEnrollment
{
    [Key, MaxLength(64)]
    public string Id { get; set; } = null!;
    public DateTimeOffset CreatedAt { get; set; }
}
