using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Maps an eShop user to the studio client created for them. The primary key (the eShop user name) is the claim
/// that stops the same shopper being created twice, even when requests race.
/// </summary>
public class StudioClient
{
    public string UserName { get; set; } = string.Empty;
    public string NewId { get; set; } = string.Empty;
    public string? ClientId { get; set; }
    public int HomeLocationId { get; set; }
    /// <summary>Pending | Ready</summary>
    public string State { get; set; } = "Pending";
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
}

/// <summary>One booking per shopper and target; the composite primary key refuses the second claim.</summary>
public class StudioBookingClaim
{
    public string UserName { get; set; } = string.Empty;
    public string TargetKey { get; set; } = string.Empty;
    /// <summary>class | appointment</summary>
    public string Kind { get; set; } = string.Empty;
    /// <summary>Pending | Booked</summary>
    public string State { get; set; } = "Pending";
    public long? MindbodyBookingId { get; set; }
    public int TargetId { get; set; }
    public string? ClientId { get; set; }
    public string? ResponseJson { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
}

/// <summary>One cancellation per booking; kept as a tombstone so a retried DELETE is still answered with success.</summary>
public class StudioCancelClaim
{
    public string Key { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    /// <summary>Pending | Done</summary>
    public string State { get; set; } = "Pending";
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
}
