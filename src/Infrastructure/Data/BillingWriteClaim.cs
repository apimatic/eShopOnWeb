using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Data;

public sealed class BillingWriteClaim
{
    public int SiteId { get; init; }

    [MaxLength(200)]
    public required string Reference { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public int? ProviderId { get; set; }
}
