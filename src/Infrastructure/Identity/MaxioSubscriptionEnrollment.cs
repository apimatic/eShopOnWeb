using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// Durable idempotency record for an eShopOnWeb user's Maxio subscription per product.
/// </summary>
public class MaxioSubscriptionEnrollment
{
    public string EnrollmentKey { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public ApplicationUser User { get; set; } = null!;
    public string ProductHandle { get; set; } = string.Empty;
    public string RequestReference { get; set; } = string.Empty;
    public long MaxioCustomerId { get; set; }
    public long? MaxioSubscriptionId { get; set; }
    public Guid ConcurrencyVersion { get; set; } = Guid.NewGuid();
    public string Status { get; set; } = Pending;
    public string? LastError { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }

    public const string Pending = "pending";
    public const string Completed = "completed";
    public const string Failed = "failed";
}
