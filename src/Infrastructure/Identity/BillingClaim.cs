using System;
using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// An insert reserves a provider write. A null result may still be in flight
/// or awaiting reconciliation, so it must never authorize another write.
/// </summary>
[Index(nameof(Site), nameof(ProviderId), nameof(NextCheck))]
public sealed class BillingClaim
{
    [MaxLength(64)]
    public required string Id { get; init; }
    [MaxLength(64)]
    public required string Site { get; init; }
    public required string CustomerReference { get; init; }
    public string? ProductHandle { get; init; }
    public DateTimeOffset NextCheck { get; set; }
    public int? ProviderId { get; set; }
}
