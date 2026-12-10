using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// A short-lived claim taken before an out-of-process write. The string primary key makes a
/// second concurrent request fail at the store instead of reaching PayPal twice.
/// </summary>
public class PaymentOperationClaim
{
    public string Key { get; set; } = string.Empty;
    public string Status { get; set; } = "InProgress";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
