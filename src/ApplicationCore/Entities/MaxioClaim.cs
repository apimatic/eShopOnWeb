using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Claim on a Maxio write, so two identical requests make one provider write.
/// The primary key is the claim key; inserting it is the claim.
/// </summary>
public class MaxioClaim
{
    public string Key { get; set; } = string.Empty;
    public bool Done { get; set; }
    public string? ResultJson { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}
