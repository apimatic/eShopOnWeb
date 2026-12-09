using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Studio class a shopper can attend. Times are ISO-8601 date-times with the site's UTC offset.</summary>
public record StudioClassDto(int ClassId, string? Name, string StartTime, string EndTime, int? LocationId, string? LocationName, string? Trainer, int? SpotsLeft);

public record StudioClassListDto(string From, string To, List<StudioClassDto> Classes, bool IsComplete, string? NextFrom);

public record StudioSlotDto(string StartTime, string EndTime);

public record StudioSlotListDto(int SessionTypeId, string From, string To, List<StudioSlotDto> Slots);

public record StudioBookingDto(long BookingId, string Kind, int? ClassId, string StartTime, string EndTime, string Status);

public record StudioCancelDto(long BookingId, string Kind, string Status);

public record StudioTrainerDto(
    long? Id, string? FirstName, string? LastName, string? DisplayName, string? Email, string? MobilePhone,
    string? HomePhone, string? WorkPhone, string? Address, string? City, string? State, string? PostalCode,
    string? Country, string? Bio, string? ImageUrl, bool Active, bool ClassTeacher, bool AppointmentInstructor);

public record StudioTrainerListDto(List<StudioTrainerDto> Trainers, bool IsComplete);

/// <summary>Details the studio asks of every new client. Only needed with a shopper's first booking.</summary>
public class StudioClientDetails
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public System.DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferralSource { get; set; }
}
