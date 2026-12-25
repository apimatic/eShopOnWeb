using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// Durable fence for an outbound create; Maxio, not this row, holds the subscription state.
public sealed class SubscriptionEnrollment
{
    [MaxLength(128)]
    public string Id { get; init; } = null!;
    public DateTimeOffset ReservedAt { get; init; }
}
