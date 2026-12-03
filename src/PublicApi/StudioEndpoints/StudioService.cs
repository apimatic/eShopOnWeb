using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The studio features. Every studio call goes through <see cref="StudioGateway"/>.</summary>
public partial class StudioService
{
    public const int MaxRangeDays = 31;
    private const int DefaultRangeDays = 7;
    private const int ListPageCap = 10;
    private const int LookupPageCap = 5;
    private const int ClassSearchDays = 180;
    private const string AppointmentType = "Appointment";

    private readonly StudioGateway _gateway;
    private readonly SiteClock _clock;
    private readonly StudioClaimStore _claims;
    private readonly UserManager<ApplicationUser> _users;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioService> _logger;

    public StudioService(StudioGateway gateway, SiteClock clock, StudioClaimStore claims,
        UserManager<ApplicationUser> users, TimeProvider time, ILogger<StudioService> logger)
    {
        _gateway = gateway;
        _clock = clock;
        _claims = claims;
        _users = users;
        _time = time;
        _logger = logger;
    }

    private string SiteId => _gateway.SiteId;

    // ======================================================================================
    // 1. Classes
    // ======================================================================================

    public async Task<StudioClassListResponse> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var today = DateOnly.FromDateTime(await _clock.NowAsync(ct));
        var (start, end) = ResolveRange(from, to, today, DefaultRangeDays);
        var nowWall = await _clock.NowAsync(ct);

        var (classes, total, complete) = await _gateway.ReadAllAsync(
            (token, offset, limit, c) => _gateway.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = SiteId,
                Authorization = token,
                RequestStartDateTime = SiteClock.Wire(start.ToDateTime(TimeOnly.MinValue)),
                RequestEndDateTime = SiteClock.Wire(end.ToDateTime(TimeOnly.MinValue)),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c),
            page => (page.Classes, page.PaginationResponse?.TotalResults),
            ListPageCap, ct);

        var response = new StudioClassListResponse
        {
            From = start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            To = end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            TotalResults = total,
            IsComplete = complete,
        };
        foreach (var c in classes.Where(c => IsAttendable(c, nowWall)).OrderBy(c => c.StartDateTime!.Value.DateTime).ThenBy(c => c.Id))
            response.Classes.Add(ToDto(zone, c));
        return response;
    }

    /// <summary>A class a shopper can attend: shown to clients, not cancelled, not started, with a place left.</summary>
    private static bool IsAttendable(Class c, DateTime nowWall)
    {
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) return false;
        if (c.Active != true || c.IsCanceled == true) return false;
        if (c.StartDateTime.Value.DateTime <= nowWall) return false;
        return !IsFull(c);
    }

    private static bool IsFull(Class c)
    {
        var capacity = c.WebCapacity is > 0 ? c.WebCapacity : c.MaxCapacity;
        var booked = c.WebCapacity is > 0 ? c.WebBooked : c.TotalBooked;
        return capacity is not null && booked is not null && booked >= capacity;
    }

    private static StudioClassDto ToDto(TimeZoneInfo zone, Class c) => new()
    {
        Id = c.Id!.Value,
        Name = c.ClassDescription?.Name,
        StartTime = SiteClock.Format(SiteClock.FromSdk(zone, c.StartDateTime!.Value)),
        EndTime = SiteClock.Format(SiteClock.FromSdk(zone, c.EndDateTime!.Value)),
        LocationId = c.Location?.Id,
        LocationName = c.Location?.Name,
        // the trainer's display name only: the staff record also holds private contact data
        Trainer = c.Staff?.DisplayName ?? c.Staff?.FirstName,
        Capacity = c.WebCapacity is > 0 ? c.WebCapacity : c.MaxCapacity,
        Booked = c.WebCapacity is > 0 ? c.WebBooked : c.TotalBooked,
    };

    private static (DateOnly Start, DateOnly End) ResolveRange(DateOnly? from, DateOnly? to, DateOnly today, int defaultDays)
    {
        var start = from ?? today;
        var end = to ?? (from is null ? today.AddDays(defaultDays) : start.AddDays(defaultDays));
        if (end < start)
            throw new StudioException(400, "'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber > MaxRangeDays)
            throw new StudioException(400, $"The range can span at most {MaxRangeDays} days.");
        return (start, end);
    }

    // ======================================================================================
    // 2. Session times
    // ======================================================================================

    public async Task<StudioSlotListResponse> ListSlotsAsync(int sessionTypeId, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        if (sessionTypeId <= 0)
            throw new StudioException(400, "A session type is required.");
        if (from is null || to is null)
            throw new StudioException(400, "Both 'from' and 'to' dates are required.");
        var (start, end) = ResolveRange(from, to, from.Value, 0);

        var sessionType = await GetAppointmentSessionTypeAsync(sessionTypeId, ct);
        var grid = await GetGridAsync(sessionTypeId, ct);
        var minutes = sessionType.DefaultTimeLength ?? sessionType.StaffTimeLength;
        if (minutes is null or <= 0)
            throw new StudioException(422, "That session type has no set length, so its times cannot be listed.");

        var zone = await _clock.GetZoneAsync(ct);
        var response = new StudioSlotListResponse { SessionTypeId = sessionTypeId, SessionTypeName = sessionType.Name };
        for (var day = start; day <= end; day = day.AddDays(1))
        {
            foreach (var time in grid)
            {
                var begin = SiteClock.At(zone, day.ToDateTime(TimeOnly.FromTimeSpan(time)));
                var finish = SiteClock.At(zone, begin.DateTime.AddMinutes(minutes.Value));
                response.Slots.Add(new StudioSlotDto { StartTime = SiteClock.Format(begin), EndTime = SiteClock.Format(finish) });
            }
        }
        return response;
    }

    /// <summary>The session type must be an appointment type the studio offers online.</summary>
    private async Task<SessionType> GetAppointmentSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var (types, _, complete) = await _gateway.ReadAllAsync(
            (token, offset, limit, c) => _gateway.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = SiteId, Authorization = token, RequestOnlineOnly = true, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: c),
            page => (page.SessionTypes, page.PaginationResponse?.TotalResults),
            LookupPageCap, ct);

        var match = types.FirstOrDefault(t => t.Id == sessionTypeId);
        if (match is null)
        {
            if (!complete)
                throw new StudioException(503, "The list of session types could not be read in full, try again.");
            throw new StudioException(404, "That session type is not offered.");
        }
        if (match.Type?.Value != AppointmentType)
            throw new StudioException(400, "That is not a one-to-one session type.");
        return match;
    }

    /// <summary>The studio's daily grid of start times for a session type (not trainer availability).</summary>
    private async Task<List<TimeSpan>> GetGridAsync(int sessionTypeId, CancellationToken ct)
    {
        var response = await _gateway.ReadAsync((token, c) => _gateway.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = SiteId, Authorization = token, RequestSessionTypeIds = [sessionTypeId],
            }, cancellationToken: c), ct);

        var raw = response.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                  ?? response.ActiveSessionTimes ?? [];
        var times = new SortedSet<TimeSpan>();
        foreach (var text in raw)
        {
            if (TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var t) && t >= TimeSpan.Zero && t < TimeSpan.FromDays(1))
                times.Add(t);
            else if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                times.Add(dt.TimeOfDay);
            else
                _logger.LogWarning("Studio session time '{Value}' was not understood and was skipped", text);
        }
        return times.ToList();
    }

    // ======================================================================================
    // 6. Trainers
    // ======================================================================================

    public async Task<StudioTrainerListResponse> ListTrainersAsync(CancellationToken ct)
    {
        var (staff, total, complete) = await _gateway.ReadAllAsync(
            (token, offset, limit, c) => _gateway.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = SiteId, Authorization = token, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: c),
            page => (page.StaffMembers, page.PaginationResponse?.TotalResults),
            ListPageCap, ct);

        var response = new StudioTrainerListResponse { TotalResults = total, IsComplete = complete };
        // a trainer teaches classes or takes one-to-one sessions; the staff record's pay and
        // employment fields are private and are never copied across
        foreach (var s in staff.Where(s => s.Id is not null && s.Active != false && (s.ClassTeacher == true || s.AppointmentInstructor == true)))
        {
            response.Trainers.Add(new StudioTrainerDto
            {
                Id = s.Id!.Value, FirstName = s.FirstName, LastName = s.LastName, DisplayName = s.DisplayName ?? s.Name,
                Email = s.Email, HomePhone = s.HomePhone, MobilePhone = s.MobilePhone, WorkPhone = s.WorkPhone,
                Address = s.Address, City = s.City, State = s.State, PostalCode = s.PostalCode, Country = s.Country,
                Bio = s.Bio, ImageUrl = s.ImageUrl,
            });
        }
        return response;
    }

    // ======================================================================================
    // shared helpers
    // ======================================================================================

    public static string NormalizeIdentity(string? identity)
    {
        if (string.IsNullOrWhiteSpace(identity))
            throw new StudioException(401, "The caller's identity is missing from the token.");
        return identity.Trim().ToLowerInvariant();
    }

    private static string Hex(string text, int chars) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant()[..chars];

    /// <summary>A short settle token with its own deadline, for re-reads after an unknown outcome.</summary>
    private static CancellationTokenSource SettleBudget() => new(TimeSpan.FromSeconds(8));

    [GeneratedRegex(@"(Z|[+-]\d{2}:?\d{2})$", RegexOptions.IgnoreCase)]
    private static partial Regex OffsetSuffix();
}
