using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class BillingReservation
{
    public required string Id { get; init; }
    public required string Reference { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public int? ProviderId { get; set; }
}
