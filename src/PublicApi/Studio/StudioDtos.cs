using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public record StudioClassDto(int Id, string Name, string? Description, int? LocationId, string? LocationName,
    int? TrainerId, string? TrainerName, int? SpotsLeft, string StartTime, string EndTime);

public record StudioClassListResponse(IReadOnlyList<StudioClassDto> Classes, bool Truncated, int TotalResults);

public record StudioSlotDto(string StartTime, string EndTime);

public record StudioSlotListResponse(int SessionTypeId, string SessionTypeName, IReadOnlyList<StudioSlotDto> Slots);

public record StudioBookingResponse(long BookingId, string Kind, int TargetId, string StartTime, string EndTime);

public record StudioTrainerDto(long? Id, string? FirstName, string? LastName, string? DisplayName, string? Email,
    string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State,
    string? PostalCode, string? Country, string? Bio, string? ImageUrl, bool? ClassTeacher, bool? AppointmentInstructor);

public record StudioTrainerListResponse(IReadOnlyList<StudioTrainerDto> Trainers, bool Truncated, int TotalResults);

/// <summary>The details the studio asks of every new client; given with the first booking only.</summary>
public class StudioNewClientDetails : BaseRequest
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}
