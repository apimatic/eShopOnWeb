using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// Reserves one create attempt per site and subscription reference. Maxio owns the billing record.
public class SubscriptionEnrollment
{
    [MaxLength(64)]
    public required string Id { get; init; }

    public required long SiteId { get; init; }
    public required string Reference { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
}
