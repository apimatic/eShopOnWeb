using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class MaxioCustomerLink
{
    public string UserId { get; set; } = string.Empty;
    public int? MaxioCustomerId { get; set; }
    public string Status { get; set; } = MaxioBillingClaimStatus.Pending;
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
    public DateTimeOffset UpdatedAt { get; set; }
}

public static class MaxioBillingClaimStatus
{
    public const string Pending = "Pending";
    public const string Submitted = "Submitted";
    public const string OutcomeUnknown = "OutcomeUnknown";
    public const string Completed = "Completed";
}
