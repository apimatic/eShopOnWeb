using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Everything the studio endpoints do against Mindbody.</summary>
public partial class StudioService
{
    /// <summary>Total time one inbound request may spend, including claim waits.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);
    private const int PageSize = 200;
    private const int PageCap = 20;
    private const int MaxRangeDays = 31;

    private readonly MindbodyPublicApiClient _client;
    private readonly StudioTokenProvider _tokens;
    private readonly StudioClock _clock;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly MindbodySettings _settings;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyPublicApiClient client, StudioTokenProvider tokens, StudioClock clock, CatalogContext db,
        UserManager<ApplicationUser> users, IOptions<MindbodySettings> settings, ILogger<StudioService> logger)
    {
        _client = client;
        _tokens = tokens;
        _clock = clock;
        _db = db;
        _users = users;
        _settings = settings.Value;
        _logger = logger;
    }

    private string Site => _settings.SiteId!;

    // ---------------------------------------------------------------- plumbing

    /// <summary>Runs one inbound request under the total budget; maps every failure at this one boundary.</summary>
    private async Task<T> Run<T>(CancellationToken requestAborted, Func<CancellationToken, Task<T>> body)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio did not answer in time.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var mapped = StudioErrors.Map(ex);
            if (mapped.StatusCode >= 500)
                _logger.LogError(ex, "Studio request failed with {Status}", mapped.StatusCode);
            else
                _logger.LogWarning("Studio request refused with {Status}: {Reason}", mapped.StatusCode, mapped.Message);
            if (ReferenceEquals(mapped, ex)) throw;
            throw mapped;
        }
    }

    /// <summary>One provider call with the staff token; a refused token is replaced and the call made once more.</summary>
    private async Task<T> Call<T>(Func<string, Task<T>> call, CancellationToken ct)
    {
        string? rejected = null;
        for (var attempt = 0; ; attempt++)
        {
            var token = await _tokens.GetAsync(ct, rejected);
            try
            {
                return await call(token);
            }
            catch (Exception ex) when (attempt == 0 && StudioErrors.IsUnauthorized(ex))
            {
                rejected = token;
            }
        }
    }

    /// <summary>
    /// A write. When the connection fails after the provider may have acted, the outcome is settled by
    /// re-reading before returning: found = it landed, otherwise a retry is safe.
    /// </summary>
    private async Task<T> Write<T>(Func<string, Task<T>> write, Func<CancellationToken, Task<T?>> settle, CancellationToken ct)
        where T : class
    {
        try
        {
            return await Call(write, ct);
        }
        catch (Exception ex) when (ex is SdkConnectionException || ex is ResponseDeserializationException { StatusCode: >= System.Net.HttpStatusCode.OK and < System.Net.HttpStatusCode.MultipleChoices })
        {
            // the provider may have acted and we cannot read its answer: settle by re-reading before returning
            using var fresh = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            T? found = null;
            try { found = await settle(fresh.Token); }
            catch (Exception settleEx) { _logger.LogWarning(settleEx, "Could not re-read after an uncertain studio write"); }
            if (found is not null) return found;
            throw new StudioException(ex is SdkTimeoutException ? 504 : 503,
                "The studio did not confirm the request; it is safe to try again.", ex);
        }
    }

    private async Task<(List<T> Items, bool Complete, int Total)> Walk<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, PaginationResponse? Page)>> fetch, int pageCap = PageCap)
    {
        var all = new List<T>();
        var offset = 0;
        var total = 0;
        for (var pages = 0; ; pages++)
        {
            if (pages >= pageCap) return (all, false, Math.Max(total, all.Count));
            var (items, page) = await fetch(PageSize, offset);
            var got = items?.Count ?? 0;
            if (items is not null) all.AddRange(items);
            total = page?.TotalResults ?? all.Count;
            var step = page?.PageSize is > 0 ? page.PageSize.Value : got;
            offset += step;
            if (got == 0 || step == 0 || offset >= total) return (all, true, total);
        }
    }

    private static string ClientKey(string identity) => identity.Trim().ToLowerInvariant();

    private static string ProviderClientIdFor(string key) =>
        "eshop" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..20].ToLowerInvariant();

    private static DateTimeOffset DayStart(DateTime day, TimeZoneInfo zone) => StudioClock.FromWall(day.Date, zone);

    private static DateTimeOffset DayEnd(DateTime day, TimeZoneInfo zone) => StudioClock.FromWall(day.Date.AddDays(1).AddSeconds(-1), zone);

    // ---------------------------------------------------------------- feature 1: classes

    public Task<StudioClassesResponse> ListClasses(DateOnly? from, DateOnly? to, CancellationToken ct) => Run(ct, async t =>
    {
        var zone = await _clock.GetZoneAsync(t);
        var now = _clock.Now(zone);
        var today = DateOnly.FromDateTime(now.DateTime);
        var start = from ?? today;
        var end = to ?? (from is null ? today.AddDays(7) : start.AddDays(7));
        if (end < start) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber >= MaxRangeDays)
            throw StudioException.BadRequest($"The range may cover at most {MaxRangeDays} days.");

        var from0 = start.ToDateTime(TimeOnly.MinValue);
        var to0 = end.ToDateTime(TimeOnly.MinValue);
        var (classes, complete, total) = await Walk<Class>(async (limit, offset) =>
        {
            var r = await Call(token => _client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                RequestStartDateTime = DayStart(from0, zone),
                RequestEndDateTime = DayEnd(to0, zone),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = limit,
                RequestOffset = offset
            }, cancellationToken: t), t);
            return (r.Classes, r.PaginationResponse);
        });

        var result = new List<StudioClassDto>();
        foreach (var c in classes)
        {
            if (!Attendable(c, zone, now)) continue;
            var s = StudioClock.FromWall(c.StartDateTime!.Value, zone);
            var day = DateOnly.FromDateTime(s.DateTime);
            if (day < start || day > end) continue; // the provider compares dates only
            result.Add(ToDto(c, zone));
        }
        result.Sort((a, b) => string.CompareOrdinal(a.StartTime, b.StartTime));
        return new StudioClassesResponse(result, start.ToString("yyyy-MM-dd"), end.ToString("yyyy-MM-dd"), complete, total);
    });

    /// <summary>A class a shopper can attend: scheduled, not canceled, offered, and not over.</summary>
    private static bool Attendable(Class c, TimeZoneInfo zone, DateTimeOffset now)
    {
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) return false;
        if (c.Active != true || c.IsCanceled == true) return false;
        if (c.ClassDescription?.Active == false) return false;
        if (c.IsAvailable == false) return false;
        return StudioClock.FromWall(c.EndDateTime.Value, zone) > now;
    }

    private static StudioClassDto ToDto(Class c, TimeZoneInfo zone)
    {
        var s = StudioClock.FromWall(c.StartDateTime!.Value, zone);
        var e = StudioClock.FromWall(c.EndDateTime!.Value, zone);
        var st = c.Staff;
        TrainerSummary? trainer = st is null
            ? null
            : new TrainerSummary(st.Id, st.DisplayName ?? st.Name ?? JoinName(st.FirstName, st.LastName), st.Bio, st.ImageUrl);
        return new StudioClassDto(c.Id, c.ClassDescription?.Name, c.ClassDescription?.Description,
            StudioClock.Iso(s), StudioClock.Iso(e), c.Location?.Id, c.Location?.Name, trainer, c.MaxCapacity, c.TotalBooked);
    }

    private static string? JoinName(string? first, string? last)
    {
        var n = $"{first} {last}".Trim();
        return n.Length == 0 ? null : n;
    }

    // ---------------------------------------------------------------- feature 2: session times

    public Task<StudioSlotsResponse> ListSlots(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct) => Run(ct, async t =>
    {
        if (to < from) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber >= MaxRangeDays)
            throw StudioException.BadRequest($"The range may cover at most {MaxRangeDays} days.");

        var zone = await _clock.GetZoneAsync(t);
        var type = await FindSessionType(sessionTypeId, t);
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : 60);

        var times = await ActiveTimes(sessionTypeId, t);
        var slots = new List<StudioSlotDto>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var tod in times)
            {
                var wall = day.ToDateTime(TimeOnly.MinValue) + tod;
                if (zone.IsInvalidTime(wall)) continue;
                var s = StudioClock.FromWall(wall, zone);
                slots.Add(new StudioSlotDto(StudioClock.Iso(s), StudioClock.Iso(s + length)));
            }
        }
        return new StudioSlotsResponse(sessionTypeId, slots);
    });

    private async Task<SessionType> FindSessionType(int id, CancellationToken t)
    {
        var (types, complete, _) = await Walk<SessionType>(async (limit, offset) =>
        {
            var r = await Call(token => _client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                RequestLimit = limit,
                RequestOffset = offset
            }, cancellationToken: t), t);
            return (r.SessionTypes, r.PaginationResponse);
        });
        var found = types.FirstOrDefault(x => x.Id == id && (x.Type is null || x.Type.Is("Appointment")));
        if (found is null)
        {
            if (!complete) throw new StudioException(503, "The session types could not be fully read; try again.");
            throw StudioException.NotFound($"Session type {id} is not offered for booking.");
        }
        return found;
    }

    private async Task<List<TimeSpan>> ActiveTimes(int sessionTypeId, CancellationToken t)
    {
        var r = await Call(token => _client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = Site,
            Authorization = token,
            RequestSessionTypeIds = [sessionTypeId]
        }, cancellationToken: t), t);

        var raw = r.SessionTypeActiveSessionTimes?.FirstOrDefault(x => x.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                  ?? r.ActiveSessionTimes ?? [];
        var list = new List<TimeSpan>();
        foreach (var s in raw)
            if (TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var ts)) list.Add(ts);
        return list.Distinct().OrderBy(x => x).ToList();
    }

    // ---------------------------------------------------------------- feature 5: trainers

    public Task<StudioTrainersResponse> ListTrainers(CancellationToken ct) => Run(ct, async t =>
    {
        var (staff, complete, total) = await Walk<Staff>(async (limit, offset) =>
        {
            var r = await Call(token => _client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                RequestLimit = limit,
                RequestOffset = offset
            }, cancellationToken: t), t);
            return (r.StaffMembers, r.PaginationResponse);
        });
        var dtos = staff.Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.Name ?? JoinName(s.FirstName, s.LastName),
            s.DisplayName, s.Bio, s.ImageUrl, s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State,
            s.PostalCode, s.Country)).ToList();
        return new StudioTrainersResponse(dtos, complete, total);
    });
}
