using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class BillingWriteClaim
{
    [MaxLength(100)]
    public string Id { get; init; } = null!;

    public DateTimeOffset ClaimedAt { get; init; }

    public int? MaxioResourceId { get; set; }
}
