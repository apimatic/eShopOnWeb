using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public record StudioClientDetails(
    int HomeLocationId, string? FirstName, string? LastName, string? AddressLine1, string? City,
    string? State, string? PostalCode, DateOnly? BirthDate, string? MobilePhone, string? ReferredBy);

public record StudioClassInfo(int ClassId, string? Name, string? Description, DateTimeOffset StartTime,
    DateTimeOffset EndTime, int? LocationId, string? LocationName, string? TrainerName, int? SpotsLeft,
    bool IsWaitlistAvailable);

public record StudioClassList(IReadOnlyList<StudioClassInfo> Classes, bool Complete, int? TotalResults);

public record StudioSlot(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioTrainer(long? Id, string? FirstName, string? LastName, string? DisplayName, bool Active,
    string? Bio, string? ImageUrl, string? Email, string? HomePhone, string? MobilePhone, string? WorkPhone,
    string? Address, string? City, string? State, string? PostalCode, string? Country);

public record StudioTrainerList(IReadOnlyList<StudioTrainer> Trainers, bool Complete, int? TotalResults);

public record StudioBookingResult(Guid BookingId, string Kind, string? Title, DateTimeOffset StartTime,
    DateTimeOffset EndTime, string? TrainerName, bool Created);

public interface IStudioService
{
    Task<StudioClassList> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct);
    Task<IReadOnlyList<StudioSlot>> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct);
    Task<StudioBookingResult> BookClassAsync(string userName, int classId, StudioClientDetails? client, CancellationToken ct);
    Task<StudioBookingResult> BookAppointmentAsync(string userName, int sessionTypeId, DateTimeOffset startTime, long? staffId, StudioClientDetails? client, CancellationToken ct);
    Task CancelAsync(string userName, Guid bookingId, bool appointment, CancellationToken ct);
    Task<StudioTrainerList> ListTrainersAsync(CancellationToken ct);
    Task<StudioBookingResult> BookClassForShopperAsync(string shopperUserName, int classId, CancellationToken ct);
}
