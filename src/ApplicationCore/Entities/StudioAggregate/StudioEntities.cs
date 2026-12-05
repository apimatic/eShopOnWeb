using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

public enum StudioLinkState { Creating = 0, Active = 1 }
public enum StudioClaimState { Pending = 0, Confirmed = 1, Unknown = 2 }
public enum StudioBookingKind { Class = 0, Appointment = 1 }
public enum StudioBookingState { Pending = 0, Confirmed = 1, Cancelled = 2, Unknown = 3 }

/// <summary>Maps an eShop user to its studio client. PK = UserId, so the row is the claim for client creation.</summary>
public class StudioClientLink
{
    public string UserId { get; set; } = "";
    public string MindbodyClientId { get; set; } = "";
    public long? MindbodyUniqueId { get; set; }
    public int HomeLocationId { get; set; }
    public StudioLinkState State { get; set; }
    public DateTime CreatedUtc { get; set; }
}

/// <summary>One studio client can be owned by one eShop user. PK = MindbodyClientId.</summary>
public class StudioClientOwner
{
    public string MindbodyClientId { get; set; } = "";
    public string UserId { get; set; } = "";
}

/// <summary>Claim for one active booking per shopper per target. PK = (UserId, TargetKey).</summary>
public class StudioBookingClaim
{
    public string UserId { get; set; } = "";
    public string TargetKey { get; set; } = "";
    public Guid BookingId { get; set; }
    public StudioClaimState State { get; set; }
    public DateTime CreatedUtc { get; set; }
}

/// <summary>Ownership and cancel handle. Holds no personal details.</summary>
public class StudioBooking
{
    public Guid BookingId { get; set; }
    public string UserId { get; set; } = "";
    public StudioBookingKind Kind { get; set; }
    public string MindbodyClientId { get; set; } = "";
    public int? ClassId { get; set; }
    public long? VisitId { get; set; }
    public long? AppointmentId { get; set; }
    public int? SessionTypeId { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    public string? Title { get; set; }
    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }
    public StudioBookingState State { get; set; }
    public DateTime CreatedUtc { get; set; }
}
