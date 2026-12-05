using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// A claim on one studio write (client creation, booking, cancellation). The primary key is the
/// claim key, so the store itself refuses a second concurrent claim for the same write.
/// </summary>
public class StudioClaim
{
    [Key]
    [MaxLength(200)]
    public string Key { get; set; } = string.Empty;

    [MaxLength(450)]
    public string OwnerUserId { get; set; } = string.Empty;

    /// <summary>"Pending" while the Mindbody call is in flight, "Settled" once the result is recorded.</summary>
    [MaxLength(20)]
    public string Status { get; set; } = "Pending";

    /// <summary>The Mindbody id the write produced (client id, visit id, appointment id).</summary>
    [MaxLength(100)]
    public string? ResultId { get; set; }

    public string? ResultJson { get; set; }

    public DateTime LeaseUntilUtc { get; set; }

    [ConcurrencyCheck]
    public Guid Version { get; set; } = Guid.NewGuid();
}
