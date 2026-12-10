using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>What the studio asks of every new client, given with the first booking.</summary>
public class NewClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }

    public List<string> Missing()
    {
        var missing = new List<string>();
        if (HomeLocationId is null) missing.Add("homeLocationId");
        foreach (var f in new[] { "FirstName", "LastName", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone", "ReferredBy" })
        {
            if (IsMissing(f)) missing.Add(char.ToLowerInvariant(f[0]) + f[1..]);
        }

        return missing;
    }

    /// <summary>Whether a field (named as the studio lists required fields, any case) is absent.</summary>
    public bool IsMissing(string field) => field.Replace("_", "").ToLowerInvariant() switch
    {
        "firstname" => string.IsNullOrWhiteSpace(FirstName),
        "lastname" => string.IsNullOrWhiteSpace(LastName),
        "addressline1" or "address" => string.IsNullOrWhiteSpace(AddressLine1),
        "city" => string.IsNullOrWhiteSpace(City),
        "state" => string.IsNullOrWhiteSpace(State),
        "postalcode" => string.IsNullOrWhiteSpace(PostalCode),
        "birthdate" => BirthDate is null,
        "mobilephone" => string.IsNullOrWhiteSpace(MobilePhone),
        "referredby" => string.IsNullOrWhiteSpace(ReferredBy),
        "homelocation" => HomeLocationId is null,
        _ => false, // a field this app has no source for is the studio's to refuse
    };
}

public class BookClassRequest : NewClientDetails
{
    public int ClassId { get; set; }
}

public class BookAppointmentRequest : NewClientDetails
{
    public int? SessionTypeId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public long? StaffId { get; set; }
}

public class AdminBookClassRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

public class StudioClassDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }
    public string? Trainer { get; set; }
    public int? SpacesLeft { get; set; }
}

public class ClassListResponse
{
    public List<StudioClassDto> Classes { get; set; } = new();
    public bool Truncated { get; set; }
    public int? NextOffset { get; set; }
}

public class SlotDto
{
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public class SlotListResponse
{
    public int SessionTypeId { get; set; }
    public List<SlotDto> Slots { get; set; } = new();
}

public class BookingResponse
{
    public string BookingId { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
}

public class TrainerDto
{
    public long? Id { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? DisplayName { get; set; }
    public string? Email { get; set; }
    public string? MobilePhone { get; set; }
    public string? HomePhone { get; set; }
    public string? WorkPhone { get; set; }
    public string? Address { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? Country { get; set; }
    public string? Bio { get; set; }
    public string? ImageUrl { get; set; }
    public bool? Active { get; set; }
    public bool? ClassTeacher { get; set; }
    public bool? AppointmentInstructor { get; set; }
}

public class TrainerListResponse
{
    public List<TrainerDto> Trainers { get; set; } = new();
    public bool Truncated { get; set; }
    public int? NextOffset { get; set; }
}
