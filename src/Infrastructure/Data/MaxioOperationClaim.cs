using System;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// A durable claim taken before a Maxio write. The composite primary key (Operation, Key) makes the
/// store refuse a second claim for the same operation.
/// </summary>
public class MaxioOperationClaim
{
    public string Operation { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
    public string State { get; set; } = "InFlight"; // InFlight | Unknown
    public DateTimeOffset CreatedAt { get; set; }
}
