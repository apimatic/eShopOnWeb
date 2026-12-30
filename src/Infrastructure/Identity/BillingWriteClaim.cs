using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class BillingWriteClaim
{
    [Key, MaxLength(64)]
    public required string Key { get; init; }

    [MaxLength(80)]
    public required string Reference { get; init; }

    public required DateTimeOffset ClaimedAt { get; init; }

    public int? ProviderId { get; set; }
}
