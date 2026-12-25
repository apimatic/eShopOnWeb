using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class MaxioCustomerLink
{
    [Key]
    [MaxLength(450)]
    public string UserId { get; set; } = string.Empty;

    [Required]
    [MaxLength(100)]
    public string CustomerReference { get; set; } = string.Empty;

    public int? CustomerId { get; set; }

    public MaxioWriteState State { get; set; } = MaxioWriteState.Pending;

    [ConcurrencyCheck]
    public Guid Version { get; set; } = Guid.NewGuid();
}

public enum MaxioWriteState
{
    Pending = 0,
    Creating = 1,
    Unknown = 2,
    Complete = 3
}
