using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class MaxioSubscriptionClaim
{
    [Key, Required, MaxLength(80)]
    public string Reference { get; set; } = string.Empty;

    [Required, MaxLength(450)]
    public string UserId { get; set; } = string.Empty;

    [Required, MaxLength(255)]
    public string PlanHandle { get; set; } = string.Empty;

    public int? MaxioSubscriptionId { get; set; }

    [Required, MaxLength(32)]
    public string Status { get; set; } = "Pending";

    public DateTimeOffset CreatedAtUtc { get; set; }
}
