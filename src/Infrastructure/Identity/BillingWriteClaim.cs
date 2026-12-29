using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class BillingWriteClaim
{
    public string Key { get; set; } = null!;
    public DateTimeOffset StartedAt { get; set; }
    public int? ProviderId { get; set; }
}
