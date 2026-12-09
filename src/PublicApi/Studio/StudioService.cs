using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Studio features on top of Mindbody: reads, client creation, bookings and cancellations.</summary>
public partial class StudioService
{
    private const int PageSize = 100;
    private const int MaxPages = 50;
    private const int MaxSlotDays = 366;
    private const int ClassLookupDaysAhead = 180;

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodyGateway _gateway;
    private readonly SiteClock _clock;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyPublicApiClient client, MindbodyGateway gateway, SiteClock clock,
        CatalogContext db, UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _client = client;
        _gateway = gateway;
        _clock = clock;
        _db = db;
        _users = users;
        _logger = logger;
    }

    private string Site => _gateway.SiteId;

    private Task<TimeZoneInfo> ZoneAsync(CancellationToken ct) => _gateway.GuardAsync(_clock.ZoneAsync, ct);

    // ---------------------------------------------------------------- paged reads

    private async Task<(List<T> Items, bool Truncated)> WalkAsync<T>(
        Func<string, int, CancellationToken, Task<(IReadOnlyList<T>? Items, PaginationResponse? Page)>> readPage,
        CancellationToken ct)
    {
        var all = new List<T>();
        var offset = 0;
        for (var pages = 0; pages < MaxPages; pages++)
        {
            var current = offset;
            var (items, page) = await _gateway.ReadAsync((token, c) => readPage(token, current, c), ct);
            if (items is null || items.Count == 0)
                return (all, false);

            all.AddRange(items);
            offset += items.Count;
            if (page?.TotalResults is int total ? offset >= total : items.Count < PageSize)
                return (all, false);
        }
        return (all, true);
    }

    /// <summary>A walk whose answer must be complete: a cut-short list cannot be validated against.</summary>
    private async Task<List<T>> WalkAllAsync<T>(
        Func<string, int, CancellationToken, Task<(IReadOnlyList<T>? Items, PaginationResponse? Page)>> readPage,
        CancellationToken ct)
    {
        var (items, truncated) = await WalkAsync(readPage, ct);
        if (truncated)
            throw new StudioException(502, "The studio's data is too large to check right now.");
        return items;
    }

    // ---------------------------------------------------------------- classes

    public async Task<ListStudioClassesResponse> ListClassesAsync(Guid correlationId, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var zone = await ZoneAsync(ct);
        var start = from ?? SiteClock.Today(zone);
        var end = to ?? start.AddDays(7);
        if (end < start)
            throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber > MaxSlotDays)
            throw StudioException.BadRequest($"The range may span at most {MaxSlotDays} days.");

        var windowStart = SiteClock.StartOfDay(zone, start);
        var windowEnd = SiteClock.StartOfDay(zone, end.AddDays(1));
        var now = DateTimeOffset.UtcNow;

        var (classes, truncated) = await WalkAsync<MindbodyPublicApi.Models.Class>(async (token, offset, c) =>
        {
            var r = await _client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                RequestStartDateTime = windowStart,
                RequestEndDateTime = SiteClock.StartOfDay(zone, end),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = PageSize,
                RequestOffset = offset
            }, cancellationToken: c);
            return (r.Classes, r.PaginationResponse);
        }, ct);

        var response = new ListStudioClassesResponse(correlationId) { From = start, To = end, Truncated = truncated };
        foreach (var c in classes)
        {
            if (!IsVisible(c) || c.StartDateTime is null || c.EndDateTime is null) continue;
            var dto = ToDto(zone, c);
            // Only what can still be attended, inside the requested days.
            if (dto.EndTime <= now || dto.StartTime < windowStart || dto.StartTime >= windowEnd) continue;
            response.Classes.Add(dto);
        }
        response.Classes = response.Classes.OrderBy(c => c.StartTime).ThenBy(c => c.Id).ToList();
        return response;
    }

    private static bool IsVisible(MindbodyPublicApi.Models.Class c)
        => c.IsCanceled != true && c.Active == true;

    private static StudioClassDto ToDto(TimeZoneInfo zone, MindbodyPublicApi.Models.Class c)
    {
        var capacity = c.MaxCapacity;
        int? left = capacity is null ? null : Math.Max(0, capacity.Value - (c.TotalBooked ?? 0));
        return new StudioClassDto
        {
            Id = c.Id ?? 0,
            Name = c.ClassDescription?.Name,
            Description = c.ClassDescription?.Description,
            StartTime = SiteClock.FromOffsetless(zone, c.StartDateTime!.Value),
            EndTime = SiteClock.FromOffsetless(zone, c.EndDateTime!.Value),
            LocationId = c.Location?.Id,
            LocationName = c.Location?.Name,
            Trainer = c.Staff?.DisplayName ?? c.Staff?.Name,
            Capacity = capacity,
            SpacesLeft = left,
            IsFull = left == 0
        };
    }

    /// <summary>Finds one class of the timetable (cancelled ones are not found).</summary>
    private async Task<MindbodyPublicApi.Models.Class> FindClassAsync(int classId, string? mindbodyClientId, bool staff, CancellationToken ct)
    {
        var zone = await ZoneAsync(ct);
        var today = SiteClock.Today(zone);
        var found = await WalkAllAsync<MindbodyPublicApi.Models.Class>(async (token, offset, c) =>
        {
            var r = await _client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                // The studio applies its date window even when class ids are given.
                RequestStartDateTime = SiteClock.StartOfDay(zone, today.AddDays(-1)),
                RequestEndDateTime = SiteClock.StartOfDay(zone, today.AddDays(ClassLookupDaysAhead)),
                RequestClassIds = [classId],
                RequestClientId = mindbodyClientId,
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = !staff,   // the front desk may book outside the online window
                RequestLimit = PageSize,
                RequestOffset = offset
            }, cancellationToken: c);
            return (r.Classes, r.PaginationResponse);
        }, ct);

        var cls = found.FirstOrDefault(c => c.Id == classId);
        if (cls is null || cls.IsCanceled == true)
            throw StudioException.NotFound("There is no such class on the timetable.");
        return cls;
    }

    // ---------------------------------------------------------------- session times

    public async Task<ListSessionSlotsResponse> ListSlotsAsync(Guid correlationId, int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (to < from)
            throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber + 1 > MaxSlotDays)
            throw StudioException.BadRequest($"The range may span at most {MaxSlotDays} days.");

        var zone = await ZoneAsync(ct);
        var type = await FindSessionTypeAsync(sessionTypeId, ct);
        var length = SessionLength(type);
        var times = await GridAsync(sessionTypeId, ct);

        var response = new ListSessionSlotsResponse(correlationId) { SessionTypeId = sessionTypeId, SessionTypeName = type.Name };
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var time in times)
            {
                var wall = day.ToDateTime(time);
                if (zone.IsInvalidTime(wall)) continue; // this time does not exist on a spring-forward day
                var start = SiteClock.FromWallClock(zone, wall);
                response.Slots.Add(new SessionSlotDto { StartTime = start, EndTime = start.AddMinutes(length) });
            }
        }
        return response;
    }

    private async Task<MindbodyPublicApi.Models.SessionType> FindSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var all = await WalkAllAsync<MindbodyPublicApi.Models.SessionType>(async (token, offset, c) =>
        {
            var r = await _client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                RequestOnlineOnly = true,
                RequestLimit = PageSize,
                RequestOffset = offset
            }, cancellationToken: c);
            return (r.SessionTypes, r.PaginationResponse);
        }, ct);

        var type = all.FirstOrDefault(t => t.Id == sessionTypeId);
        if (type is null || type.Type is null || !type.Type.Is("Appointment"))
            throw StudioException.NotFound("There is no such one-to-one session type.");
        return type;
    }

    private static int SessionLength(MindbodyPublicApi.Models.SessionType type)
    {
        var minutes = type.DefaultTimeLength ?? type.StaffTimeLength;
        if (minutes is not > 0)
            throw new StudioException(409, "This session type has no set length.");
        return minutes.Value;
    }

    /// <summary>The times of day a session of this type can start on any day.</summary>
    private async Task<List<TimeOnly>> GridAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await _gateway.ReadAsync((token, c) => _client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = Site,
            Authorization = token,
            RequestSessionTypeIds = [sessionTypeId]
        }, cancellationToken: c), ct);

        var raw = r.SessionTypeActiveSessionTimes?.Where(s => s.SessionTypeId == sessionTypeId)
            .SelectMany(s => s.ActiveSessionTimes ?? []) ?? [];
        var times = new SortedSet<TimeOnly>();
        foreach (var text in raw)
        {
            if (TimeOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
                times.Add(new TimeOnly(t.Hour, t.Minute));
            else if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                times.Add(new TimeOnly(dt.Hour, dt.Minute));
            else
                _logger.LogError("Unreadable session time from the studio: {Value}", text);
        }
        return times.ToList();
    }

    // ---------------------------------------------------------------- trainers

    public async Task<ListTrainersResponse> ListTrainersAsync(Guid correlationId, CancellationToken ct)
    {
        var (staff, truncated) = await WalkAsync<MindbodyPublicApi.Models.Staff>(async (token, offset, c) =>
        {
            var r = await _client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                RequestIncludeInactive = true,
                RequestLimit = PageSize,
                RequestOffset = offset
            }, cancellationToken: c);
            return (r.StaffMembers, r.PaginationResponse);
        }, ct);

        return new ListTrainersResponse(correlationId)
        {
            Truncated = truncated,
            Trainers = staff.Where(s => s.Id is not null).Select(s => new TrainerDto
            {
                Id = s.Id!.Value,
                FirstName = s.FirstName,
                LastName = s.LastName,
                Name = s.Name,
                DisplayName = s.DisplayName,
                Email = s.Email,
                HomePhone = s.HomePhone,
                MobilePhone = s.MobilePhone,
                WorkPhone = s.WorkPhone,
                Address = s.Address,
                City = s.City,
                State = s.State,
                PostalCode = s.PostalCode,
                Country = s.Country,
                Bio = s.Bio,
                ImageUrl = s.ImageUrl,
                Active = s.Active == true
            }).ToList()
        };
    }
}
