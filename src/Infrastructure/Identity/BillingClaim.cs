using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// Inserting this row reserves one remote write. A null ProviderId means that the
// write is in flight or unconfirmed, never permission to send another POST.
public sealed class BillingClaim
{
    public required string Reference { get; init; }
    public required string Site { get; init; }
    public required string UserId { get; init; }
    public string? ProductHandle { get; init; }
    public int? ProviderId { get; set; }
    public DateTimeOffset CheckAfter { get; set; }
}
