using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// An in-flight claim on a Maxio write. The primary key (<see cref="ClaimKey"/>) is what
/// rejects a second concurrent caller: the claim is inserted before the Maxio call is made.
/// </summary>
public class MaxioWriteClaim
{
    public string ClaimKey { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
}
