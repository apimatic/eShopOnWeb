using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Data;

public sealed class BillingWriteClaim
{
    [MaxLength(64)]
    public string Id { get; init; } = null!;

    [MaxLength(80)]
    public string Reference { get; init; } = null!;

    public DateTimeOffset CreatedAt { get; init; }

    public int? ProviderId { get; set; }
}
