using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

/// <summary>
/// A claim on one billing write. The primary key (ClaimKey) is what refuses a second concurrent request
/// for the same thing; ResultJson holds the answer the first request produced so that a repeat can replay it.
/// </summary>
public class BillingClaim
{
    public string ClaimKey { get; set; } = string.Empty;
    public string Status { get; set; } = ClaimStatus.Pending;
    public int ResultStatus { get; set; }
    public string? ResultJson { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

public static class ClaimStatus
{
    public const string Pending = "Pending";
    public const string Done = "Done";
}
