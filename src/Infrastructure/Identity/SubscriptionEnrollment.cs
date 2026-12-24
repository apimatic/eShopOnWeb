using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// An outbound write reservation, not a local copy of Maxio billing state.
public class SubscriptionEnrollment
{
    [Key, MaxLength(64)]
    public required string Reference { get; init; }
    public DateTimeOffset RequestedAt { get; init; } = DateTimeOffset.UtcNow;
}
