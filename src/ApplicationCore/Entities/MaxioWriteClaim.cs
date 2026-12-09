using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on one billing write. The primary key is the claim: inserting a second row with the same
/// key is refused by the store, so two identical requests produce one provider write.
/// </summary>
public class MaxioWriteClaim
{
    public string Key { get; set; } = string.Empty;
    public string Status { get; set; } = MaxioClaimStatus.InFlight;
    public string? ResultJson { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public static class MaxioClaimStatus
{
    public const string InFlight = "InFlight";
    public const string Done = "Done";
}
