using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public record StudioClassDto(int Id, string? Name, string? Description, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? LocationId, string? LocationName, string? TrainerName, bool IsFull, int? SpotsLeft);

public record StudioClassListDto(IReadOnlyList<StudioClassDto> Classes, DateOnly From, DateOnly To, int Total, bool IsComplete);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotListDto(int SessionTypeId, IReadOnlyList<StudioSlotDto> Slots);

public record StudioTrainerDto(long? Id, string? FirstName, string? LastName, string? DisplayName, string? Bio, string? ImageUrl,
    string? Email, string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State,
    string? PostalCode, string? Country);

public record StudioTrainerListDto(IReadOnlyList<StudioTrainerDto> Trainers, int Total, bool IsComplete, bool ContactDetailsMasked);

/// <summary>The reads: classes, session times and trainers.</summary>
public sealed class StudioReadService
{
    public const int DefaultDays = 7;
    public const int MaxSpanDays = 31;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    private readonly MindbodyGateway _gateway;
    private readonly StudioSiteContext _site;

    public StudioReadService(MindbodyGateway gateway, StudioSiteContext site)
    {
        _gateway = gateway;
        _site = site;
    }

    private static CancellationTokenSource WithBudget(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }

    /// <summary>Resolves the requested day range in the studio's own time zone ("today" is the studio's today).</summary>
    public static (DateOnly From, DateOnly To) ResolveRange(DateOnly? from, DateOnly? to, DateOnly today)
    {
        var f = from ?? today;
        var t = to ?? f.AddDays(DefaultDays);
        if (f > t) throw new StudioException(400, "'from' must not be after 'to'.");
        if (t.DayNumber - f.DayNumber + 1 > MaxSpanDays) throw new StudioException(400, $"The range can span at most {MaxSpanDays} days.");
        return (f, t);
    }

    public async Task<StudioClassListDto> GetClassesAsync(DateOnly? from, DateOnly? to, string? mindbodyClientId, CancellationToken requestCt)
    {
        using var cts = WithBudget(requestCt);
        try
        {
            var ct = cts.Token;
            var zone = await _site.GetZoneAsync(ct);
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);
            var (f, t) = ResolveRange(from, to, today);

            var walk = await Paging.WalkAsync<Class>(async (offset, c) =>
            {
                var p = await _gateway.ReadAsync((tok, ro, cc) => _gateway.Client.ClassApi.GetClasses(new GetClassesOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = tok,
                    RequestStartDateTime = StudioSiteContext.AttachSiteOffset(f.ToDateTime(TimeOnly.MinValue), zone),
                    RequestEndDateTime = StudioSiteContext.AttachSiteOffset(t.ToDateTime(TimeOnly.MinValue), zone),
                    RequestHideCanceledClasses = true,
                    RequestSchedulingWindow = true,
                    RequestClientId = mindbodyClientId,
                    RequestOffset = offset,
                }, ro, cc), c);
                return (p.Classes ?? [], p.PaginationResponse?.TotalResults ?? 0);
            }, ct);

            var now = DateTimeOffset.UtcNow;
            var list = walk.Items
                .Where(IsOfferedToShoppers)
                .Select(c => ToDto(c, zone))
                .Where(c => c is not null && c.EndTime > now
                    && DateOnly.FromDateTime(c.StartTime.DateTime) >= f && DateOnly.FromDateTime(c.StartTime.DateTime) <= t)
                .Select(c => c!)
                .OrderBy(c => c.StartTime)
                .ToList();
            return new StudioClassListDto(list, f, t, walk.Total, walk.IsComplete);
        }
        catch (OperationCanceledException) when (!requestCt.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio did not answer in time.");
        }
    }

    /// <summary>The classes a shopper can attend: shown to clients, not cancelled, open to online sign-up.</summary>
    public static bool IsOfferedToShoppers(Class c) =>
        c.Id is not null && c.StartDateTime is not null && c.EndDateTime is not null
        && c.Active == true && c.IsCanceled != true && c.WebCapacity != 0;

    public static StudioClassDto? ToDto(Class c, TimeZoneInfo zone)
    {
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) return null;
        var capacityLeft = c.WebCapacity is { } wc && c.WebBooked is { } wb ? wc - wb
            : c.MaxCapacity is { } mc && c.TotalBooked is { } tb ? mc - tb : (int?)null;
        return new StudioClassDto(c.Id.Value, c.ClassDescription?.Name, c.ClassDescription?.Description,
            StudioSiteContext.FromSiteTime(c.StartDateTime.Value, zone), StudioSiteContext.FromSiteTime(c.EndDateTime.Value, zone),
            c.Location?.Id, c.Location?.Name,
            // only the trainer's public name; contact details, visits and other clients are never projected
            c.Staff?.DisplayName ?? c.Staff?.Name,
            capacityLeft is <= 0, capacityLeft is { } l ? Math.Max(0, l) : null);
    }

    public async Task<StudioSlotListDto> GetSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken requestCt)
    {
        if (from > to) throw new StudioException(400, "'from' must not be after 'to'.");
        if (to.DayNumber - from.DayNumber + 1 > MaxSpanDays) throw new StudioException(400, $"The range can span at most {MaxSpanDays} days.");
        using var cts = WithBudget(requestCt);
        try
        {
            var ct = cts.Token;
            var zone = await _site.GetZoneAsync(ct);
            var type = await RequireSessionTypeAsync(sessionTypeId, ct);
            var length = type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value
                : throw new StudioException(502, "The studio did not say how long this session lasts.");
            var times = await GetGridAsync(sessionTypeId, ct);

            var slots = new List<StudioSlotDto>();
            for (var day = from; day <= to; day = day.AddDays(1))
            {
                foreach (var tod in times)
                {
                    var wall = day.ToDateTime(TimeOnly.FromTimeSpan(tod));
                    if (zone.IsInvalidTime(wall)) continue; // does not exist on the day clocks go forward
                    var start = StudioSiteContext.AttachSiteOffset(wall, zone);
                    slots.Add(new StudioSlotDto(start, start.AddMinutes(length)));
                }
            }
            return new StudioSlotListDto(sessionTypeId, slots);
        }
        catch (OperationCanceledException) when (!requestCt.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio did not answer in time.");
        }
    }

    public async Task<SessionType> RequireSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var types = await _site.GetSessionTypesAsync(ct);
        var type = types.FirstOrDefault(t => t.Id == sessionTypeId && t.Type is { } kind && kind.Is("Appointment"))
            ?? throw new StudioException(404, "The studio does not offer that one-to-one session type.");
        if (type.ResourceRequired == true)
            throw new StudioException(422, "That session type needs a room or resource and cannot be booked through the app.");
        return type;
    }

    /// <summary>The times of day a session of this type can start (the studio's grid; not trainer availability).</summary>
    public async Task<IReadOnlyList<TimeSpan>> GetGridAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await _gateway.ReadAsync((tok, ro, c) => _gateway.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = tok,
                RequestSessionTypeIds = [sessionTypeId],
            }, ro, c), ct);
        var forType = r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes;
        if (forType is null)
            throw new StudioException(404, "The studio has no session times for that session type.");
        var parsed = new List<TimeSpan>();
        foreach (var s in forType)
        {
            if (!TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var ts))
                throw new StudioException(502, "The studio returned a session time the app could not read.");
            parsed.Add(ts);
        }
        return parsed.Distinct().OrderBy(x => x).ToList();
    }

    public async Task<StudioTrainerListDto> GetTrainersAsync(CancellationToken requestCt)
    {
        using var cts = WithBudget(requestCt);
        try
        {
            var walk = await Paging.WalkAsync<Staff>(async (offset, c) =>
            {
                var p = await _gateway.ReadAsync((tok, ro, cc) => _gateway.Client.StaffApi.GetStaff(
                    new GetStaffOperationRequest { SiteId = _gateway.SiteId, Authorization = tok, RequestOffset = offset }, ro, cc), c);
                return (p.StaffMembers ?? [], p.PaginationResponse?.TotalResults ?? 0);
            }, cts.Token);
            var trainers = walk.Items.Where(s => s.AppointmentInstructor == true || s.ClassTeacher == true).ToList();
            // The studio silently drops contact fields when the staff account may not view them.
            var masked = trainers.Count > 0 && trainers.All(s =>
                string.IsNullOrEmpty(s.Email) && string.IsNullOrEmpty(s.MobilePhone) && string.IsNullOrEmpty(s.HomePhone) && string.IsNullOrEmpty(s.WorkPhone));
            var dtos = trainers.Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName ?? s.Name, s.Bio, s.ImageUrl,
                s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country)).ToList();
            return new StudioTrainerListDto(dtos, walk.Total, walk.IsComplete, masked);
        }
        catch (OperationCanceledException) when (!requestCt.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio did not answer in time.");
        }
    }
}
