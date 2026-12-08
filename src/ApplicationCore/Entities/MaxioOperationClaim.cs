using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on an in-flight Maxio write. The primary key (<see cref="Key"/>) is what refuses a second concurrent caller.
/// </summary>
public class MaxioOperationClaim
{
    public string Key { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
}
