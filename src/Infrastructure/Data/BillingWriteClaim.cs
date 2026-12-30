using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Data;

public sealed class BillingWriteClaim
{
    [Key, MaxLength(64)]
    public required string Key { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public int? ProviderId { get; set; }
}
