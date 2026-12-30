using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// The primary key reserves one write across requests and application instances.
// A null ProviderId means the outcome still needs to be confirmed with Maxio.
public sealed class BillingClaim
{
    [MaxLength(64)]
    public required string Id { get; init; }
    [MaxLength(450)]
    public required string UserId { get; init; }
    public required string Reference { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public int? ProviderId { get; set; }
}
