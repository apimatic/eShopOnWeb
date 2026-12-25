using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class MaxioSubscriptionEnrollment
{
    [Key]
    [MaxLength(64)]
    public string EnrollmentKey { get; set; } = string.Empty;

    [Required]
    [MaxLength(450)]
    public string UserId { get; set; } = string.Empty;

    [Required]
    [MaxLength(255)]
    public string PlanHandle { get; set; } = string.Empty;

    [Required]
    [MaxLength(100)]
    public string SubscriptionReference { get; set; } = string.Empty;

    public int? CustomerId { get; set; }

    public int? SubscriptionId { get; set; }

    public MaxioWriteState State { get; set; } = MaxioWriteState.Pending;

    [ConcurrencyCheck]
    public Guid Version { get; set; } = Guid.NewGuid();
}
