using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public class StudioNewClientRequest : BaseRequest
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Email { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }

    [JsonIgnore]
    public string Username { get; set; } = string.Empty;
}

public class StudioClassesRequest : BaseRequest
{
    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }

    [JsonIgnore]
    public string Username { get; set; } = string.Empty;

    [JsonIgnore]
    public string? ClientId { get; set; }
}

public class StudioSlotsRequest : BaseRequest
{
    public int SessionTypeId { get; set; }
    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }
}

public class StudioClassBookingRequest : StudioNewClientRequest
{
    public int ClassId { get; set; }
    public int? HomeLocationId { get; set; }
}

public class StudioAppointmentBookingRequest : StudioNewClientRequest
{
    public int SessionTypeId { get; set; }
    public long StaffId { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public int? LocationId { get; set; }
    public int? HomeLocationId { get; set; }
}

public class StudioAdminClassBookingRequest : BaseRequest
{
    public string ClientId { get; set; } = string.Empty;
    public int ClassId { get; set; }

    [JsonIgnore]
    public string AdminUsername { get; set; } = string.Empty;
}

public class StudioCancelBookingRequest : BaseRequest
{
    public string BookingId { get; set; } = string.Empty;

    [JsonIgnore]
    public string Username { get; set; } = string.Empty;
}
