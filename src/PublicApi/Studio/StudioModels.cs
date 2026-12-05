using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What the studio asks of every new client; given with the first booking.</summary>
public class ClientDetails
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }

    public int? HomeLocationId { get; set; }
    public int? HomeLocation { set => HomeLocationId ??= value; }

    public string? StreetAddress { get; set; }
    public string? AddressLine1 { set => StreetAddress ??= value; }
    public string? Address { set => StreetAddress ??= value; }
    public string? Street { set => StreetAddress ??= value; }

    public string? City { get; set; }
    public string? State { get; set; }

    public string? PostalCode { get; set; }
    public string? Zip { set => PostalCode ??= value; }
    public string? ZipCode { set => PostalCode ??= value; }

    public string? BirthDate { get; set; }
    public string? DateOfBirth { set => BirthDate ??= value; }
    public string? Dob { set => BirthDate ??= value; }

    public string? MobilePhone { get; set; }
    public string? MobileNumber { set => MobilePhone ??= value; }
    public string? Mobile { set => MobilePhone ??= value; }
    public string? Phone { set => MobilePhone ??= value; }

    public string? Referral { get; set; }
    public string? ReferredBy { set => Referral ??= value; }
    public string? ReferralType { set => Referral ??= value; }
    public string? HowHeard { set => Referral ??= value; }
    public string? HowDidYouHear { set => Referral ??= value; }
}

public class BookClassRequest : ClientDetails
{
    public int? ClassId { get; set; }
}

public class BookAppointmentRequest : ClientDetails
{
    public int? SessionTypeId { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    public string? StartTime { get; set; }
}

public class AdminBookClassRequest : ClientDetails
{
    public string? Shopper { get; set; }
    public string? ShopperUserName { set => Shopper ??= value; }
    public string? UserName { set => Shopper ??= value; }
    public string? Email { set => Shopper ??= value; }
    public int? ClassId { get; set; }
}

public record StudioClassDto(int Id, string? Name, string StartTime, string EndTime, string? Staff, string? Location, int? SpotsLeft);

public record StudioSlotDto(string StartTime, string EndTime);

public record StudioTrainerDto(
    long? Id, string? FirstName, string? LastName, string? DisplayName, bool Active,
    bool ClassTeacher, bool AppointmentInstructor,
    string? Email, string? MobilePhone, string? HomePhone, string? WorkPhone,
    string? Address, string? City, string? State, string? PostalCode, string? Country,
    string? Bio, string? ImageUrl);

public record StudioBookingDto(long BookingId, string Kind, string Status, string StartTime, string EndTime, int? ClassId, int? SessionTypeId, long? StaffId, int? LocationId);

public record StudioCancellationDto(long BookingId, string Status);
