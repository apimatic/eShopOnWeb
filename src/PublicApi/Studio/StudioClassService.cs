using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public class StudioClassDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public string StartTime { get; set; } = "";
    public string EndTime { get; set; } = "";
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }
    public string? InstructorName { get; set; }
    public int? SpotsLeft { get; set; }
}

public class StudioClassListDto
{
    public List<StudioClassDto> Classes { get; set; } = new();
    /// <summary>True when the answer was cut short; ask again from <see cref="NextFrom"/>.</summary>
    public bool Truncated { get; set; }
    public string? NextFrom { get; set; }
}

public class StudioBookingDto
{
    public long BookingId { get; set; }
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    public string? ClientId { get; set; }
    public string StartTime { get; set; } = "";
    public string EndTime { get; set; } = "";
}

public class StudioClassService
{
    private const int PageSize = 100;
    private const int MaxCalls = 20;
    private const int MaxClasses = 500;
    private const int MaxDays = 62;

    private readonly StudioMindbody _mb;
    private readonly StudioClientService _clients;
    private readonly StudioClaims _claims;
    private readonly ILogger<StudioClassService> _logger;

    public StudioClassService(StudioMindbody mb, StudioClientService clients, StudioClaims claims, ILogger<StudioClassService> logger)
    {
        _mb = mb;
        _clients = clients;
        _claims = claims;
        _logger = logger;
    }

    // ---- list ----------------------------------------------------------------------------------

    public async Task<StudioClassListDto> ListAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var zone = await _mb.ZoneAsync(ct);
        var today = await _mb.TodayAsync(ct);
        var start = from ?? today;
        var end = to ?? start.AddDays(7);
        if (from is null && to is not null) start = today;
        if (start > end) throw StudioException.BadRequest("from must not be after to");

        var result = new StudioClassListDto();
        var lastDay = end;
        if (end.DayNumber - start.DayNumber > MaxDays)
        {
            lastDay = start.AddDays(MaxDays);
            result.Truncated = true;
            result.NextFrom = lastDay.AddDays(1).ToString("yyyy-MM-dd");
        }

        var now = _mb.UtcNow;
        var seen = new List<Class>();
        var calls = 0;
        var offset = 0;
        while (true)
        {
            if (calls++ >= MaxCalls) { MarkCut(result, seen, zone); break; }
            var o = offset;
            var page = await _mb.ReadAsync((tok, t) => _mb.Client.ClassApi.GetClasses(
                new MindbodyPublicApi.Requests.ClassApi.GetClassesOperationRequest
                {
                    SiteId = _mb.SiteId, Authorization = tok,
                    RequestStartDateTime = StudioMindbody.DateParam(start, zone),
                    RequestEndDateTime = StudioMindbody.DateParam(lastDay, zone),
                    RequestHideCanceledClasses = true,
                    RequestSchedulingWindow = true,
                    RequestLimit = PageSize, RequestOffset = o,
                }, cancellationToken: t), ct);
            var items = page.Classes ?? [];
            seen.AddRange(items);
            offset += PageSize;
            var total = page.PaginationResponse?.TotalResults ?? 0;
            if (items.Count == 0 || offset >= total) break;
        }

        foreach (var c in seen.OrderBy(c => c.StartDateTime))
        {
            if (!IsAttendable(c, zone, now)) continue;
            if (result.Classes.Count >= MaxClasses)
            {
                result.Truncated = true;
                result.NextFrom = StudioMindbody.FromSiteWallClock(c.StartDateTime!.Value, zone).ToString("yyyy-MM-dd");
                break;
            }
            result.Classes.Add(ToDto(c, zone));
        }
        return result;
    }

    private static void MarkCut(StudioClassListDto result, List<Class> seen, TimeZoneInfo zone)
    {
        result.Truncated = true;
        var last = seen.Where(c => c.StartDateTime is not null).Select(c => c.StartDateTime!.Value).DefaultIfEmpty().Max();
        // everything up to the last class read is covered; continue from its day
        result.NextFrom = last == default ? result.NextFrom : StudioMindbody.FromSiteWallClock(last, zone).ToString("yyyy-MM-dd");
    }

    /// <summary>What a shopper may attend: on the online schedule, not cancelled, still ahead, bookable now, with room.</summary>
    public static bool IsAttendable(Class c, TimeZoneInfo zone, DateTimeOffset now)
    {
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) return false;
        if (c.Active != true || c.IsCanceled == true) return false;
        if (StudioMindbody.FromSiteWallClock(c.StartDateTime.Value, zone) <= now) return false;
        if (c.WebCapacity is not null && c.WebCapacity <= 0) return false;
        if (c.WebCapacity is not null && c.WebBooked is not null && c.WebBooked >= c.WebCapacity) return false;
        if (c.BookingWindow is { } w)
        {
            if (w.StartDateTime is { } ws && StudioMindbody.FromSiteWallClock(ws, zone) > now) return false;
            if (w.EndDateTime is { } we && StudioMindbody.FromSiteWallClock(we, zone) < now) return false;
        }
        return true;
    }

    private static bool AdminCanBook(Class c, TimeZoneInfo zone, DateTimeOffset now)
    {
        if (c.Id is null || c.StartDateTime is null) return false;
        if (c.IsCanceled == true) return false;
        if (StudioMindbody.FromSiteWallClock(c.StartDateTime.Value, zone) <= now) return false;
        if (c.MaxCapacity is not null && c.TotalBooked is not null && c.TotalBooked >= c.MaxCapacity) return false;
        return true;
    }

    private static StudioClassDto ToDto(Class c, TimeZoneInfo zone) => new()
    {
        Id = c.Id!.Value,
        Name = c.ClassDescription?.Name,
        Description = c.ClassDescription?.Description,
        StartTime = StudioMindbody.Iso(StudioMindbody.FromSiteWallClock(c.StartDateTime!.Value, zone)),
        EndTime = StudioMindbody.Iso(StudioMindbody.FromSiteWallClock(c.EndDateTime!.Value, zone)),
        LocationId = c.Location?.Id,
        LocationName = c.Location?.Name,
        InstructorName = c.Staff?.DisplayName ?? c.Staff?.Name,
        SpotsLeft = c.WebCapacity is not null && c.WebBooked is not null ? Math.Max(0, c.WebCapacity.Value - c.WebBooked.Value) : null,
    };

    private async Task<Class> LoadClassAsync(int classId, CancellationToken ct)
    {
        var zone = await _mb.ZoneAsync(ct);
        var today = await _mb.TodayAsync(ct);
        var r = await _mb.ReadAsync((tok, t) => _mb.Client.ClassApi.GetClasses(
            new MindbodyPublicApi.Requests.ClassApi.GetClassesOperationRequest
            {
                SiteId = _mb.SiteId, Authorization = tok,
                RequestClassIds = [classId],
                RequestStartDateTime = StudioMindbody.DateParam(today.AddDays(-1), zone),
                RequestEndDateTime = StudioMindbody.DateParam(today.AddDays(366), zone),
                RequestSchedulingWindow = true,
            }, cancellationToken: t), ct);
        return r.Classes?.FirstOrDefault(c => c.Id == classId)
            ?? throw StudioException.NotFound($"there is no class {classId} in the timetable");
    }

    // ---- book ----------------------------------------------------------------------------------

    /// <summary>Books <paramref name="buyerId"/> into a class: as the shopper (visible classes only) or for them (any class).</summary>
    public async Task<StudioBookingDto> BookAsync(string buyerId, int classId, StudioProfile? profile, bool asAdmin, CancellationToken ct)
    {
        var zone = await _mb.ZoneAsync(ct);
        var cls = await LoadClassAsync(classId, ct);
        var key = $"class:{buyerId}:{classId}";

        var existing = await _claims.GetAsync(key, ct);
        if (existing is null)
        {
            var ok = asAdmin ? AdminCanBook(cls, zone, _mb.UtcNow) : IsAttendable(cls, zone, _mb.UtcNow);
            // A request sent again may find the class full because its first copy took the last place:
            // such a request is answered with that booking (below), not refused.
            if (!ok && await _claims.GetAsync(key, ct) is null)
                throw StudioException.Unprocessable(Why(cls, zone, asAdmin));
        }

        var link = await _clients.FindOrCreateAsync(buyerId, profile, ct);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (await _claims.TryClaimAsync(key, buyerId, "class", ct))
                return await BookClaimedAsync(key, link, cls, zone, ct);

            var settled = await _claims.AwaitSettledAsync(key, ct);
            if (settled is null) continue;   // refused: take the claim and decide for ourselves
            if (settled.MindbodyBookingId is { } id && await StillBookedAsync(link, cls, id, zone, ct))
                return Dto(id, cls, link, zone);
            await _claims.ReleaseAsync(key);  // booked before, since cancelled elsewhere: book afresh
        }
        throw StudioException.Conflict("the same booking is still in progress; it has not failed, ask again shortly");
    }

    private async Task<StudioBookingDto> BookClaimedAsync(string key, StudioClientLink link, Class cls, TimeZoneInfo zone, CancellationToken ct)
    {
        AddClientToClassResponse response;
        try
        {
            response = await _mb.CallRawAsync((tok, t) => _mb.Client.ClassApi.AddClientToClass(
                new MindbodyPublicApi.Requests.ClassApi.AddClientToClassOperationRequest
                {
                    SiteId = _mb.SiteId, Authorization = tok,
                    Body = new AddClientToClassRequest { ClientId = link.MindbodyClientId!, ClassId = cls.Id!.Value },
                }, cancellationToken: t), ct);
        }
        catch (Exception ex) when (ex is ApiException || StudioMindbody.IsAmbiguous(ex))
        {
            if (!StudioMindbody.IsAmbiguous(ex))
            {
                await _claims.ReleaseAsync(key);   // refused: nothing happened
                throw _mb.Translate(ex);
            }
            // The connection failed after the place may have been taken: settle it by looking.
            var found = await FindVisitAsync(link, cls, zone);
            if (found is { } known)
            {
                await _claims.CompleteAsync(key, known, null);
                return Dto(known, cls, link, zone);
            }
            if (found is null && _lastReadWorked)
            {
                await _claims.ReleaseAsync(key);   // the re-read shows no trace: safe to ask again
                throw _mb.Translate(ex);
            }
            await _claims.MarkUnknownAsync(key);
            throw StudioException.Conflict("the booking may have gone through and is being checked; ask again shortly");
        }
        catch (Exception ex) when (ex is not StudioException)
        {
            await _claims.ReleaseAsync(key);
            throw _mb.Translate(ex);
        }
        catch
        {
            await _claims.ReleaseAsync(key);
            throw;
        }

        var visitId = response.Visit?.Id;
        if (visitId is null)
        {
            await _claims.ReleaseAsync(key);
            throw new StudioException(502, "the studio did not return the booking");
        }
        await _claims.CompleteAsync(key, visitId, null);
        _logger.LogInformation("Booked class {ClassId} (visit {VisitId})", cls.Id, visitId);
        return Dto(visitId.Value, cls, link, zone);
    }

    private bool _lastReadWorked;

    /// <summary>The visit that booked this client into this class, from Mindbody's own record.</summary>
    private async Task<long?> FindVisitAsync(StudioClientLink link, Class cls, TimeZoneInfo zone)
    {
        _lastReadWorked = false;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var day = DateOnly.FromDateTime(StudioMindbody.FromSiteWallClock(cls.StartDateTime!.Value, zone).DateTime);
            var visits = await _mb.ReadAsync((tok, t) => _mb.Client.ClientApi.GetClientVisits(
                new MindbodyPublicApi.Requests.ClientApi.GetClientVisitsOperationRequest
                {
                    SiteId = _mb.SiteId, Authorization = tok, RequestClientId = link.MindbodyClientId,
                    RequestStartDate = StudioMindbody.DateParam(day.AddDays(-1), zone),
                    RequestEndDate = StudioMindbody.DateParam(day.AddDays(1), zone),
                }, cancellationToken: t), cts.Token);
            _lastReadWorked = true;
            return visits.Visits?.FirstOrDefault(v => v.ClassId == cls.Id && !IsCancelled(v))?.Id;
        }
        catch (Exception ex) when (ex is StudioException or OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<bool> StillBookedAsync(StudioClientLink link, Class cls, long visitId, TimeZoneInfo zone, CancellationToken ct)
    {
        // A claim only vouches for a recent request: after a while check the studio still holds the place.
        var found = await FindVisitAsync(link, cls, zone);
        return found == visitId || !_lastReadWorked;
    }

    private static bool IsCancelled(Visit v) =>
        v.LateCancelled == true || (v.AppointmentStatus is { } s && (s.Is("Cancelled") || s.Is("LateCancelled")));

    private static StudioBookingDto Dto(long id, Class cls, StudioClientLink link, TimeZoneInfo zone) => new()
    {
        BookingId = id,
        ClassId = cls.Id,
        ClientId = link.MindbodyClientId,
        LocationId = cls.Location?.Id,
        StartTime = StudioMindbody.Iso(StudioMindbody.FromSiteWallClock(cls.StartDateTime!.Value, zone)),
        EndTime = StudioMindbody.Iso(StudioMindbody.FromSiteWallClock(cls.EndDateTime!.Value, zone)),
    };

    private static string Why(Class c, TimeZoneInfo zone, bool admin)
    {
        if (c.IsCanceled == true) return "that class has been cancelled";
        if (c.StartDateTime is { } s && StudioMindbody.FromSiteWallClock(s, zone) <= DateTimeOffset.UtcNow) return "that class has already started";
        if (admin) return "that class is full";
        if (c.Active != true) return "that class is not open to shoppers";
        return "that class is full or not open for booking";
    }

    // ---- cancel --------------------------------------------------------------------------------

    public async Task CancelAsync(string buyerId, long bookingId, CancellationToken ct)
    {
        var key = $"cancel-class:{buyerId}:{bookingId}";
        var done = await _claims.GetAsync(key, ct);
        if (done is not null)
        {
            if (done.State != StudioBookingClaim.Done) await _claims.AwaitSettledAsync(key, ct);
            return;   // cancelled already (by this very request, sent again): the same success
        }

        var link = await _clients.RequireLinkAsync(buyerId, ct);
        var visit = await FindOwnVisitAsync(link, bookingId, ct)
            ?? throw StudioException.NotFound("no such class booking for this shopper");
        if (IsCancelled(visit)) return;

        if (!await _claims.TryClaimAsync(key, buyerId, "cancel-class", ct))
        {
            if (await _claims.AwaitSettledAsync(key, ct) is not null) return;
            if (!await _claims.TryClaimAsync(key, buyerId, "cancel-class", ct))
                throw StudioException.Conflict("the same cancellation is still in progress; it has not failed, ask again shortly");
        }

        try
        {
            await _mb.CallRawAsync((tok, t) => _mb.Client.ClassApi.RemoveClientFromClass(
                new MindbodyPublicApi.Requests.ClassApi.RemoveClientFromClassOperationRequest
                {
                    SiteId = _mb.SiteId, Authorization = tok,
                    Body = new RemoveClientFromClassRequest
                    {
                        ClassId = visit.ClassId ?? throw new StudioException(502, "the studio did not say which class this booking is for"),
                        ClientId = link.MindbodyClientId,
                        VisitId = checked((int)bookingId),
                    },
                }, cancellationToken: t), ct);
        }
        catch (Exception ex) when (StudioMindbody.IsAmbiguous(ex))
        {
            // the connection failed: the cancel may have happened. Look.
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                var again = await FindOwnVisitAsync(link, bookingId, cts.Token);
                if (again is null || IsCancelled(again))
                {
                    await _claims.CompleteAsync(key, bookingId, null);
                    await _claims.ReleaseByBookingAsync(buyerId, "class", bookingId);
                    return;
                }
                await _claims.ReleaseAsync(key);
            }
            catch (Exception) { await _claims.MarkUnknownAsync(key); throw StudioException.Conflict("the cancellation is being checked; ask again shortly"); }
            throw _mb.Translate(ex);
        }
        catch (Exception ex)
        {
            await _claims.ReleaseAsync(key);
            throw _mb.Translate(ex);
        }

        await _claims.CompleteAsync(key, bookingId, null);
        await _claims.ReleaseByBookingAsync(buyerId, "class", bookingId);
    }

    private async Task<Visit?> FindOwnVisitAsync(StudioClientLink link, long bookingId, CancellationToken ct)
    {
        var zone = await _mb.ZoneAsync(ct);
        var today = await _mb.TodayAsync(ct);
        for (var page = 0; page < 10; page++)
        {
            var offset = page * PageSize;
            var r = await _mb.ReadAsync((tok, t) => _mb.Client.ClientApi.GetClientVisits(
                new MindbodyPublicApi.Requests.ClientApi.GetClientVisitsOperationRequest
                {
                    SiteId = _mb.SiteId, Authorization = tok, RequestClientId = link.MindbodyClientId,
                    RequestStartDate = StudioMindbody.DateParam(today.AddDays(-1), zone),
                    RequestEndDate = StudioMindbody.DateParam(today.AddDays(366), zone),
                    RequestLimit = PageSize, RequestOffset = offset,
                }, cancellationToken: t), ct);
            var hit = r.Visits?.FirstOrDefault(v => v.Id == bookingId && v.ClassId is not null && v.ClientId == link.MindbodyClientId);
            if (hit is not null) return hit;
            if ((r.Visits?.Count ?? 0) < PageSize) break;
        }
        return null;
    }
}
