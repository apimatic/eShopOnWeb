using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public class StudioClassDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string StartTime { get; set; } = "";
    public string EndTime { get; set; } = "";
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }
    public string? Instructor { get; set; }
    public int? SpotsLeft { get; set; }
}

public class StudioClassListResponse
{
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public List<StudioClassDto> Classes { get; set; } = new();
    /// <summary>True when the answer stops short of the requested range; ask again from <see cref="NextFrom"/>.</summary>
    public bool Truncated { get; set; }
    public string? NextFrom { get; set; }
}

public class StudioSlotDto
{
    public string StartTime { get; set; } = "";
    public string EndTime { get; set; } = "";
}

public class StudioSlotListResponse
{
    public int SessionTypeId { get; set; }
    public string? SessionTypeName { get; set; }
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public List<StudioSlotDto> Slots { get; set; } = new();
    public bool Truncated { get; set; }
    public string? NextFrom { get; set; }
}

public class StudioTrainerDto
{
    public long Id { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Name { get; set; }
    public string? DisplayName { get; set; }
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
    public bool? Active { get; set; }
    public bool? IsAppointmentInstructor { get; set; }
    public bool? IsClassTeacher { get; set; }
}

public class StudioTrainerListResponse
{
    public List<StudioTrainerDto> Trainers { get; set; } = new();
    public int Total { get; set; }
    public bool Truncated { get; set; }
}

/// <summary>The answer to a booking; stored on the claim and replayed to a repeated request.</summary>
public class StudioBookingResult
{
    public long BookingId { get; set; }
    public string Type { get; set; } = "";
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    public string StartTime { get; set; } = "";
    public string EndTime { get; set; } = "";
}

public class StudioCancelResult
{
    public long BookingId { get; set; }
    public string Type { get; set; } = "";
    public string Status { get; set; } = "cancelled";
    /// <summary>True when the booking was cancelled inside the studio's late-cancel window.</summary>
    public bool LateCancelled { get; set; }
}

public class StudioClientRef
{
    public string Id { get; set; } = "";
    public long? UniqueId { get; set; }
}

/// <summary>What the studio asks of a new client; only needed with a shopper's first booking.</summary>
public class StudioProfile
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
    public string? InvalidBirthDate { get; set; }

    public List<string> Missing()
    {
        var m = new List<string>();
        if (HomeLocationId is null) m.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(StreetAddress)) m.Add("streetAddress");
        if (string.IsNullOrWhiteSpace(City)) m.Add("city");
        if (string.IsNullOrWhiteSpace(State)) m.Add("state");
        if (string.IsNullOrWhiteSpace(PostalCode)) m.Add("postalCode");
        if (DateOfBirth is null) m.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(MobilePhone)) m.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(ReferredBy)) m.Add("referredBy");
        return m;
    }
}

/// <summary>Reads a request body leniently: property names are matched case-insensitively, with the aliases a client may use.</summary>
public class StudioBody
{
    private readonly JsonElement _root;
    private readonly bool _isObject;

    public StudioBody(JsonElement? root)
    {
        _root = root ?? default;
        _isObject = root is { ValueKind: JsonValueKind.Object };
    }

    public bool IsObject => _isObject;

    private JsonElement? Find(string[] names)
    {
        if (!_isObject) return null;
        foreach (var name in names)
            foreach (var p in _root.EnumerateObject())
                if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind != JsonValueKind.Null)
                    return p.Value;
        return null;
    }

    public string? Str(params string[] names)
    {
        var v = Find(names);
        if (v is null) return null;
        return v.Value.ValueKind switch
        {
            JsonValueKind.String => v.Value.GetString(),
            JsonValueKind.Number => v.Value.GetRawText(),
            _ => null,
        };
    }

    /// <summary>An integer property. Returns false when present but not an integer.</summary>
    public bool TryInt(out long? value, params string[] names)
    {
        value = null;
        var s = Str(names);
        if (s is null) return true;
        if (long.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) { value = n; return true; }
        return false;
    }

    public StudioProfile Profile()
    {
        var p = new StudioProfile
        {
            FirstName = Str("firstName", "givenName"),
            LastName = Str("lastName", "familyName", "surname"),
            StreetAddress = Str("streetAddress", "street", "addressLine1", "address"),
            City = Str("city"),
            State = Str("state", "stateProvince", "stateCode"),
            PostalCode = Str("postalCode", "zip", "zipCode", "postcode"),
            MobilePhone = Str("mobilePhone", "mobileNumber", "mobile", "phone"),
            ReferredBy = Str("referredBy", "howDidYouHear", "howHeard", "referralSource", "howDidYouHearAboutUs"),
        };
        if (TryInt(out var loc, "homeLocationId", "homeLocation")) p.HomeLocationId = loc is null ? null : (int)loc;
        var dob = Str("dateOfBirth", "birthDate", "birthdate", "dob");
        if (dob is not null)
        {
            if (DateOnly.TryParse(dob, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) p.DateOfBirth = d;
            else if (DateTimeOffset.TryParse(dob, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto)) p.DateOfBirth = DateOnly.FromDateTime(dto.DateTime);
            else p.InvalidBirthDate = dob;
        }
        return p;
    }
}
