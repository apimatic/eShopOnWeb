using System;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// A claim this application owns for a studio (Mindbody) write: it is inserted before the SDK call so that a
/// second caller (a mobile-app retry, a double submit, another instance) is refused by the primary key.
/// </summary>
public class StudioClaim
{
    public const string KindClient = "client";
    public const string KindClass = "class";
    public const string KindAppointment = "appointment";

    public const string StatePending = "Pending";
    public const string StateDone = "Done";
    public const string StateCancelled = "Cancelled";
    public const string StateCancelling = "Cancelling";

    /// <summary>Primary key: client:{user}, class:{user}:{classId}, appointment:{user}:{sessionType|staff|start}.</summary>
    public string Key { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    /// <summary>The eShop user name (JWT name claim) the claim belongs to.</summary>
    public string Owner { get; set; } = string.Empty;
    public string State { get; set; } = StatePending;
    /// <summary>Mindbody id: client id, class visit id or appointment id. Null while pending.</summary>
    public string? MindbodyId { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    /// <summary>Concurrency token: a second writer of the same transition loses.</summary>
    public int Version { get; set; }
}
