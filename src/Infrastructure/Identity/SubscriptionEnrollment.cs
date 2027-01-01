using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class SubscriptionEnrollment
{
    public int Id { get; set; }

    public string UserId { get; set; } = string.Empty;

    public string ProductHandle { get; set; } = string.Empty;

    public string MaxioReference { get; set; } = string.Empty;

    public int? MaxioSubscriptionId { get; set; }

    public string Status { get; set; } = EnrollmentStatus.Pending;

    public DateTime LeaseExpiresAtUtc { get; set; }

    public string ConcurrencyToken { get; set; } = Guid.NewGuid().ToString("N");
}

public static class EnrollmentStatus
{
    public const string Pending = "pending";
    public const string Complete = "complete";
}
