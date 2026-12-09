using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public class StudioClassDto
{
    public int ClassId { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    /// <summary>ISO-8601 date-time with the studio's UTC offset.</summary>
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }
    public string? Trainer { get; set; }
    public int? SpotsRemaining { get; set; }
    public bool WaitlistAvailable { get; set; }
}

public class StudioSlotDto
{
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public class StudioTrainerDto
{
    public long Id { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? DisplayName { get; set; }
    public bool Active { get; set; }
    public string? Email { get; set; }
    public string? HomePhone { get; set; }
    public string? MobilePhone { get; set; }
    public string? WorkPhone { get; set; }
    public string? Address { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? Country { get; set; }
    public string? Bio { get; set; }
    public string? ImageUrl { get; set; }
}

public class StudioBookingDto
{
    /// <summary>The id to use when cancelling.</summary>
    public long? BookingId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public string? Description { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
    public string Status { get; set; } = string.Empty;
}

/// <summary>What the studio asks of every new client, given with the shopper's first booking.</summary>
public class NewStudioClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? HowHeard { get; set; }
    /// <summary>Optional: defaults to the parts of the account's e-mail name.</summary>
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
}

/// <summary>A list that may have been cut short.</summary>
public class StudioListResponse<T> : BaseResponse
{
    public StudioListResponse(Guid correlationId) : base(correlationId) { }
    public List<T> Items { get; set; } = new();
    /// <summary>True when the list is incomplete (a cap or the time budget stopped it).</summary>
    public bool Truncated { get; set; }
}
