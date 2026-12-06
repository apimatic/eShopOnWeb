using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on a billing operation. The primary key is the operation key, so the store refuses a second
/// concurrent claim on the same operation before it reaches Maxio.
/// </summary>
public class MaxioOperationClaim
{
    public string Key { get; set; } = string.Empty;
    public DateTimeOffset ClaimedAt { get; set; }
}
