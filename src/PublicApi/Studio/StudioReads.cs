using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class Paging
{
    public const int PageSize = 200;
    public const int MaxPages = 25;

    /// <summary>Reads every page, never more than <paramref name="maxPages"/>; says so when it stopped at the cap.</summary>
    public static async Task<(List<T> Items, bool Truncated)> ReadAll<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> readPage,
        int pageSize = PageSize,
        int maxPages = MaxPages)
    {
        var items = new List<T>();
        var offset = 0;
        for (var page = 0; page < maxPages; page++)
        {
            var (batch, total) = await readPage(offset, pageSize);
            if (batch is null || batch.Count == 0)
            {
                return (items, false);
            }

            items.AddRange(batch);
            offset += batch.Count;
            if (total is not null ? offset >= total : batch.Count < pageSize)
            {
                return (items, false);
            }
        }

        return (items, true);
    }
}

/// <summary>Reads: classes, session start times and trainers.</summary>
public class StudioReads
{
    /// <summary>The longest span of days that a slot listing will expand.</summary>
    public const int MaxSlotSpanDays = 731;
    public const int DefaultClassDays = 7;

    private readonly MindbodyGateway _gateway;
    private readonly SiteClock _clock;
    private readonly CatalogContext _db;

    public StudioReads(MindbodyGateway gateway, SiteClock clock, CatalogContext db)
    {
        _gateway = gateway;
        _clock = clock;
        _db = db;
    }

    public static DateOnly ParseDate(string? value, string name)
    {
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            return date;
        }

        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var stamp))
        {
            return DateOnly.FromDateTime(stamp.DateTime);
        }

        throw StudioException.BadRequest($"'{name}' must be a date such as 2026-03-01.");
    }

    // ---- F1 classes ------------------------------------------------------------------------------------------

    public async Task<StudioClassListResponse> ListClassesAsync(string? userName, string? from, string? to, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var today = await _clock.TodayAsync(ct);
        var fromDate = string.IsNullOrWhiteSpace(from) ? today : ParseDate(from, "from");
        var toDate = string.IsNullOrWhiteSpace(to) ? fromDate.AddDays(DefaultClassDays) : ParseDate(to, "to");
        if (string.IsNullOrWhiteSpace(from) && !string.IsNullOrWhiteSpace(to))
        {
            fromDate = today;
        }

        if (toDate < fromDate)
        {
            throw StudioException.BadRequest("'to' must not be before 'from'.");
        }

        string? clientId = null;
        if (userName is not null)
        {
            clientId = await _db.StudioClients.AsNoTracking()
                .Where(c => c.UserName == userName && c.State == "Ready")
                .Select(c => c.ClientId)
                .FirstOrDefaultAsync(ct);
        }

        var start = SiteClock.FromWall(zone, fromDate.ToDateTime(TimeOnly.MinValue));
        var end = SiteClock.FromWall(zone, toDate.ToDateTime(new TimeOnly(23, 59, 59)));

        var (classes, truncated) = await Paging.ReadAll<Class>(async (offset, limit) =>
        {
            var page = await _gateway.Call((auth, c) => _gateway.Client.ClassApi.GetClasses(new()
            {
                SiteId = _gateway.SiteId,
                Authorization = auth,
                RequestStartDateTime = start,
                RequestEndDateTime = end,
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestClientId = clientId,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c), ct);
            return (page.Classes, page.PaginationResponse?.TotalResults);
        });

        var now = _clock.UtcNow;
        var result = new StudioClassListResponse { From = fromDate, To = toDate, Truncated = truncated };
        foreach (var cls in classes)
        {
            if (ClassRules.RefusalForShopper(cls, zone, now) is not null)
            {
                continue;
            }

            var startTime = SiteClock.FromWire(zone, cls.StartDateTime!.Value);
            var day = DateOnly.FromDateTime(startTime.DateTime);
            if (day < fromDate || day > toDate)
            {
                continue;
            }

            result.Classes.Add(ClassRules.ToDto(cls, zone));
        }

        result.Classes = result.Classes.OrderBy(c => c.StartTime).ThenBy(c => c.Id).ToList();
        return result;
    }

    // ---- F2 session times ------------------------------------------------------------------------------------

    public async Task<StudioSlotListResponse> ListSlotsAsync(int sessionTypeId, string? from, string? to, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
        {
            throw StudioException.BadRequest("'from' and 'to' are required.");
        }

        var fromDate = ParseDate(from, "from");
        var toDate = ParseDate(to, "to");
        if (toDate < fromDate)
        {
            throw StudioException.BadRequest("'to' must not be before 'from'.");
        }

        var days = toDate.DayNumber - fromDate.DayNumber + 1;
        if (days > MaxSlotSpanDays)
        {
            throw StudioException.BadRequest($"At most {MaxSlotSpanDays} days can be listed at once.");
        }

        var sessionType = await FindAppointmentSessionTypeAsync(sessionTypeId, onlineOnly: false, ct);
        var zone = await _clock.GetZoneAsync(ct);

        // The studio answers with the times of day a session can start (not with free trainers), the same every day.
        var first = await _gateway.Call((auth, c) => _gateway.Client.AppointmentApi.GetActiveSessionTimes(new()
        {
            SiteId = _gateway.SiteId,
            Authorization = auth,
            RequestSessionTypeIds = new[] { sessionTypeId },
            RequestLimit = Paging.PageSize,
            RequestOffset = 0,
        }, cancellationToken: c), ct);

        // SessionTypeActiveSessionTimes comes whole (it is not paged); the flat list is paged and used only as a fallback.
        var times = first.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes;
        var truncated = false;
        if (times is null)
        {
            var (all, cut) = await Paging.ReadAll<string>(async (offset, limit) =>
            {
                var page = offset == 0
                    ? first
                    : await _gateway.Call((auth, c) => _gateway.Client.AppointmentApi.GetActiveSessionTimes(new()
                    {
                        SiteId = _gateway.SiteId,
                        Authorization = auth,
                        RequestSessionTypeIds = new[] { sessionTypeId },
                        RequestLimit = limit,
                        RequestOffset = offset,
                    }, cancellationToken: c), ct);
                return (page.ActiveSessionTimes, page.PaginationResponse?.TotalResults);
            });
            times = all;
            truncated = cut;
        }

        var timesOfDay = new SortedSet<TimeOnly>();
        foreach (var text in times)
        {
            if (!TimeOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var tod))
            {
                throw new StudioException(502, "The studio returned a session time that could not be read.");
            }

            timesOfDay.Add(tod);
        }

        var length = TimeSpan.FromMinutes(sessionType.DefaultTimeLength ?? 60);
        var now = _clock.UtcNow;
        var response = new StudioSlotListResponse
        {
            SessionTypeId = sessionTypeId,
            SessionTypeName = sessionType.Name,
            From = fromDate,
            To = toDate,
            Truncated = truncated,
        };

        for (var day = fromDate; day <= toDate; day = day.AddDays(1))
        {
            foreach (var tod in timesOfDay)
            {
                var wall = day.ToDateTime(tod);
                if (zone.IsInvalidTime(wall))
                {
                    continue; // does not exist on this day (clocks went forward)
                }

                var start = SiteClock.FromWall(zone, wall);
                if (start <= now)
                {
                    continue; // a session cannot start in the past
                }

                response.Slots.Add(new StudioSlotDto
                {
                    StartTime = start,
                    EndTime = SiteClock.FromInstant(zone, start + length),
                });
            }
        }

        return response;
    }

    /// <summary>The session type must be one the studio offers online and must be a one-to-one (appointment) type.</summary>
    public async Task<SessionType> FindAppointmentSessionTypeAsync(int sessionTypeId, bool onlineOnly, CancellationToken ct)
    {
        var (types, truncated) = await Paging.ReadAll<SessionType>(async (offset, limit) =>
        {
            var page = await _gateway.Call((auth, c) => _gateway.Client.SiteApi.GetSessionTypes(new()
            {
                SiteId = _gateway.SiteId,
                Authorization = auth,
                RequestOnlineOnly = onlineOnly,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c), ct);
            return (page.SessionTypes, page.PaginationResponse?.TotalResults);
        });

        var found = types.FirstOrDefault(t => t.Id == sessionTypeId);
        if (found is null)
        {
            if (truncated)
            {
                throw new StudioException(503, "The list of session types could not be read completely. Please try again.");
            }

            throw StudioException.NotFound("That session type is not offered.");
        }

        if (found.Type is null || !found.Type.Is("Appointment"))
        {
            throw StudioException.BadRequest("That session type is not a one-to-one session.");
        }

        return found;
    }

    // ---- F5 trainers -----------------------------------------------------------------------------------------

    public async Task<StudioTrainerListResponse> ListTrainersAsync(CancellationToken ct)
    {
        var (staff, truncated) = await Paging.ReadAll<Staff>(async (offset, limit) =>
        {
            var page = await _gateway.Call((auth, c) => _gateway.Client.StaffApi.GetStaff(new()
            {
                SiteId = _gateway.SiteId,
                Authorization = auth,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c), ct);
            return (page.StaffMembers, page.PaginationResponse?.TotalResults);
        });

        var response = new StudioTrainerListResponse { Truncated = truncated };
        foreach (var s in staff)
        {
            if (s.Id is null || (s.ClassTeacher != true && s.AppointmentInstructor != true))
            {
                continue; // not a trainer (front desk logins, system users)
            }

            response.Trainers.Add(new StudioTrainerDto
            {
                Id = s.Id.Value,
                FirstName = s.FirstName,
                LastName = s.LastName,
                Name = s.Name,
                DisplayName = s.DisplayName,
                Email = s.Email,
                MobilePhone = s.MobilePhone,
                HomePhone = s.HomePhone,
                WorkPhone = s.WorkPhone,
                Address = s.Address,
                City = s.City,
                State = s.State,
                PostalCode = s.PostalCode,
                Country = s.Country,
                Bio = s.Bio,
                ImageUrl = s.ImageUrl,
                IsActive = s.Active == true,
                TeachesClasses = s.ClassTeacher == true,
                TakesAppointments = s.AppointmentInstructor == true,
            });
        }

        response.Trainers = response.Trainers.OrderBy(t => t.LastName).ThenBy(t => t.FirstName).ThenBy(t => t.Id).ToList();
        return response;
    }
}

public static class ClassRules
{
    /// <summary>Why a shopper cannot attend the class, or null when they can.</summary>
    public static string? RefusalForShopper(Class cls, TimeZoneInfo zone, DateTimeOffset now)
    {
        var common = CommonRefusal(cls, zone, now);
        if (common is not null)
        {
            return common;
        }

        if (cls.Active != true)
        {
            return "That class is not open for booking.";
        }

        if (cls.WebCapacity is not null && cls.WebBooked is not null && cls.WebBooked >= cls.WebCapacity)
        {
            return "That class is full for online booking.";
        }

        if (cls.IsAvailable == false)
        {
            return "That class cannot be booked right now.";
        }

        return null;
    }

    /// <summary>Why even the front desk cannot place someone in the class, or null.</summary>
    public static string? CommonRefusal(Class cls, TimeZoneInfo zone, DateTimeOffset now)
    {
        if (cls.Id is null || cls.StartDateTime is null || cls.EndDateTime is null)
        {
            return "That class is not available.";
        }

        if (cls.IsCanceled == true)
        {
            return "That class has been cancelled.";
        }

        if (SiteClock.FromWire(zone, cls.StartDateTime.Value) <= now)
        {
            return "That class has already started.";
        }

        if (cls.MaxCapacity is not null && cls.TotalBooked is not null && cls.TotalBooked >= cls.MaxCapacity)
        {
            return "That class is full.";
        }

        return null;
    }

    public static StudioClassDto ToDto(Class cls, TimeZoneInfo zone)
    {
        int? spots = null;
        if (cls.MaxCapacity is not null && cls.TotalBooked is not null)
        {
            spots = Math.Max(0, cls.MaxCapacity.Value - cls.TotalBooked.Value);
        }

        if (cls.WebCapacity is not null && cls.WebBooked is not null)
        {
            var web = Math.Max(0, cls.WebCapacity.Value - cls.WebBooked.Value);
            spots = spots is null ? web : Math.Min(spots.Value, web);
        }

        return new StudioClassDto
        {
            Id = cls.Id!.Value,
            Name = cls.ClassDescription?.Name,
            Description = cls.ClassDescription?.Description,
            StartTime = SiteClock.FromWire(zone, cls.StartDateTime!.Value),
            EndTime = SiteClock.FromWire(zone, cls.EndDateTime!.Value),
            LocationId = cls.Location?.Id,
            LocationName = cls.Location?.Name,
            TrainerName = cls.Staff?.DisplayName ?? cls.Staff?.Name,
            SpotsLeft = spots,
            WaitlistAvailable = cls.IsWaitlistAvailable == true,
        };
    }
}
