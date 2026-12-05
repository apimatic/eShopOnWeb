using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The first-booking details the studio asks of every new client.</summary>
public class ClientDetails
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>yyyy-MM-dd</summary>
    public string? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

public class ClassBookingRequest
{
    public int? ClassId { get; set; }
    public ClientDetails? Client { get; set; }
}

public class AppointmentBookingRequest
{
    public int? SessionTypeId { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    /// <summary>ISO-8601 date-time with UTC offset.</summary>
    public string? StartTime { get; set; }
    public ClientDetails? Client { get; set; }
}

public class AdminClassBookingRequest
{
    public string? ShopperUserName { get; set; }
    public int? ClassId { get; set; }
}

public class StudioService
{
    private const int PageSize = 100;
    private const int MaxClassPages = 50;
    private const int MaxLookupPages = 20;
    private const int MaxSpanDays = 366;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly StudioGateway _gw;
    private readonly SiteClock _clock;
    private readonly ClaimStore _claims;
    private readonly ILogger<StudioService> _log;

    public StudioService(StudioGateway gw, SiteClock clock, ClaimStore claims, ILogger<StudioService> log)
    {
        _gw = gw; _clock = clock; _claims = claims; _log = log;
    }

    private static string Ser(object o) => JsonSerializer.Serialize(o, Json);
    private static StudioException Bad(string message) => new(400, message);
    private static StudioException Unprocessable(string message) => new(422, message);
    private static StudioException NotFound(string message) => new(404, message);

    private Task<TimeZoneInfo> ZoneAsync(CancellationToken ct) => _gw.ReadAsync((c, site, tok, t) => _clock.ZoneAsync(tok, t), ct);

    private static DateTime SiteNow(TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime;

    // ----------------------------------------------------------------- input parsing

    /// <summary>A date (whole site-local day) or a date-time with offset; an offset-less date-time is ambiguous.</summary>
    private static (DateTime Wall, bool WholeDay) ParseBound(string text, string name, TimeZoneInfo zone)
    {
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            return (d.ToDateTime(TimeOnly.MinValue), true);
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto) && HasOffset(text))
            return (TimeZoneInfo.ConvertTime(dto, zone).DateTime, false);
        throw Bad($"'{name}' must be a date (yyyy-MM-dd) or an ISO-8601 date-time with a UTC offset.");
    }

    private static bool HasOffset(string s) =>
        s.EndsWith("Z", StringComparison.OrdinalIgnoreCase) || System.Text.RegularExpressions.Regex.IsMatch(s, @"[+-]\d{2}:?\d{2}$");

    private static (DateTime From, DateTime To, bool WholeDays) ParseRange(string? from, string? to, TimeZoneInfo zone)
    {
        var today = SiteNow(zone).Date;
        DateTime f = today, t; bool whole = true;
        if (!string.IsNullOrWhiteSpace(from)) { var p = ParseBound(from, "from", zone); f = p.Wall; whole = p.WholeDay; }
        if (!string.IsNullOrWhiteSpace(to))
        {
            var p = ParseBound(to, "to", zone); t = p.Wall;
            if (p.WholeDay) t = t.Date.AddDays(1).AddTicks(-1);     // whole last day
        }
        else t = f.Date.AddDays(8).AddTicks(-1);                    // that day and the following 7
        if (string.IsNullOrWhiteSpace(from) && string.IsNullOrWhiteSpace(to)) { f = today; t = today.AddDays(8).AddTicks(-1); }
        if (t < f) throw Bad("'to' must not be before 'from'.");
        if ((t.Date - f.Date).TotalDays + 1 > MaxSpanDays) throw Bad($"The range may cover at most {MaxSpanDays} days.");
        return (f, t, whole);
    }

    private static string Lower(string s) => s.Trim().ToLowerInvariant();

    private static string RequireEmail(string? username)
    {
        if (string.IsNullOrWhiteSpace(username)) throw new StudioException(401, "Sign in to use the studio.");
        try { var a = new MailAddress(username.Trim()); if (a.Address.Equals(username.Trim(), StringComparison.OrdinalIgnoreCase)) return username.Trim(); }
        catch (FormatException) { }
        throw Unprocessable("Your account name is not an email address, so the studio cannot create a client for it.");
    }

    // ----------------------------------------------------------------- F1 classes

    public sealed record ClassDto(int Id, string? Name, string StartTime, string EndTime, int? LocationId, string? LocationName,
        long? TrainerId, string? TrainerName, int? SpacesLeft);

    public async Task<object> ListClassesAsync(string? from, string? to, CancellationToken ct)
    {
        var zone = await ZoneAsync(ct);
        var (f, t, _) = ParseRange(from, to, zone);
        var now = SiteNow(zone);
        var (classes, truncated) = await FetchClassesAsync(zone, f.Date, t.Date, null, 31, ct);
        var list = classes
            .Where(c => Attendable(c, now))
            .Where(c => { var s = c.StartDateTime!.Value.DateTime; return s >= f && s <= t; })
            .OrderBy(c => c.StartDateTime!.Value.DateTime)
            .Select(c => ToDto(c, zone))
            .ToList();
        return new { items = list, truncated, from = SiteClock.Iso(SiteClock.FromLocal(f, zone)), to = SiteClock.Iso(SiteClock.FromLocal(t.Date.AddDays(1), zone)) };
    }

    private static bool Attendable(Class c, DateTime siteNow)
    {
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) return false;
        if (c.IsCanceled == true || c.Active == false) return false;
        if (c.StartDateTime.Value.DateTime <= siteNow) return false;
        return !IsFull(c);
    }

    private static bool IsFull(Class c)
    {
        if (c.WebCapacity is > 0) return (c.WebBooked ?? 0) >= c.WebCapacity;
        if (c.MaxCapacity is > 0) return (c.TotalBooked ?? 0) >= c.MaxCapacity;
        return false;
    }

    private static ClassDto ToDto(Class c, TimeZoneInfo zone)
    {
        int? left = c.WebCapacity is > 0 ? c.WebCapacity - (c.WebBooked ?? 0) : c.MaxCapacity is > 0 ? c.MaxCapacity - (c.TotalBooked ?? 0) : null;
        var trainer = c.Staff;
        var trainerName = trainer is null ? null : !string.IsNullOrWhiteSpace(trainer.DisplayName) ? trainer.DisplayName : trainer.Name;
        return new ClassDto(c.Id!.Value, c.ClassDescription?.Name,
            SiteClock.Iso(SiteClock.ToSite(c.StartDateTime!.Value, zone)), SiteClock.Iso(SiteClock.ToSite(c.EndDateTime!.Value, zone)),
            c.Location?.Id, c.Location?.Name, trainer?.Id, trainerName, left);
    }

    private async Task<(List<Class> Classes, bool Truncated)> FetchClassesAsync(TimeZoneInfo zone, DateTime fromDay, DateTime toDay,
        IReadOnlyList<int>? classIds, int chunkDays, CancellationToken ct)
    {
        var all = new List<Class>();
        var truncated = false;
        for (var start = fromDay.Date; start <= toDay.Date; start = start.AddDays(chunkDays))
        {
            var end = start.AddDays(chunkDays - 1) > toDay.Date ? toDay.Date : start.AddDays(chunkDays - 1);
            var offset = 0;
            for (var page = 0; ; page++)
            {
                if (page >= MaxClassPages) { truncated = true; break; }
                var o = offset;
                var s = start; var e = end;
                var r = await _gw.ReadAsync((c, site, tok, t) => c.ClassApi.GetClasses(new GetClassesOperationRequest
                {
                    SiteId = site,
                    Authorization = tok,
                    RequestStartDateTime = SiteClock.Param(s, zone),
                    RequestEndDateTime = SiteClock.Param(e, zone),
                    RequestHideCanceledClasses = true,
                    RequestSchedulingWindow = true,
                    RequestClassIds = classIds,
                    RequestLimit = PageSize,
                    RequestOffset = o,
                }, cancellationToken: t), ct);
                var items = r.Classes ?? [];
                all.AddRange(items);
                offset += items.Count;
                var total = r.PaginationResponse?.TotalResults;
                if (items.Count == 0 || (total is not null && offset >= total)) break;
            }
        }
        return (all, truncated);
    }

    // ----------------------------------------------------------------- F2 session times

    public async Task<object> ListSlotsAsync(int? sessionType, string? from, string? to, CancellationToken ct)
    {
        if (sessionType is null) throw Bad("'sessionType' is required.");
        var zone = await ZoneAsync(ct);
        var (f, t, _) = ParseRange(from, to, zone);
        var type = await FindSessionTypeAsync(sessionType.Value, ct)
                   ?? throw NotFound("Unknown session type.");
        var length = type.DefaultTimeLength ?? 0;
        if (length <= 0) throw Unprocessable("The session type has no default length.");

        var r = await _gw.ReadAsync((c, site, tok, tt) => c.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = site,
            Authorization = tok,
            RequestSessionTypeIds = [sessionType.Value],
        }, cancellationToken: tt), ct);
        var times = r.SessionTypeActiveSessionTimes?.FirstOrDefault(x => x.SessionTypeId == sessionType)?.ActiveSessionTimes ?? [];
        var clock = new List<TimeSpan>();
        foreach (var s in times)
            clock.Add(ParseClock(s) ?? throw new StudioException(502, "The studio returned a session time that could not be read."));
        clock.Sort();

        var slots = new List<object>();
        for (var day = f.Date; day <= t.Date; day = day.AddDays(1))
            foreach (var tod in clock.Distinct())
            {
                var wall = day + tod;
                if (zone.IsInvalidTime(wall)) continue;
                var start = SiteClock.FromLocal(wall, zone);
                var end = SiteClock.FromLocal(wall.AddMinutes(length), zone);
                slots.Add(new { startTime = SiteClock.Iso(start), endTime = SiteClock.Iso(end) });
            }
        return new { sessionTypeId = sessionType, items = slots };
    }

    private static TimeSpan? ParseClock(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var ts) && ts >= TimeSpan.Zero && ts < TimeSpan.FromDays(1)) return ts;
        if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto)) return dto.DateTime.TimeOfDay;
        return null;
    }

    private async Task<SessionType?> FindSessionTypeAsync(int id, CancellationToken ct)
    {
        var offset = 0;
        for (var page = 0; page < MaxLookupPages; page++)
        {
            var o = offset;
            var r = await _gw.ReadAsync((c, site, tok, t) => c.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = site, Authorization = tok, RequestOnlineOnly = true, RequestLimit = PageSize, RequestOffset = o,
            }, cancellationToken: t), ct);
            var items = r.SessionTypes ?? [];
            var hit = items.FirstOrDefault(x => x.Id == id);
            if (hit is not null) return hit;
            offset += items.Count;
            if (items.Count == 0 || (r.PaginationResponse?.TotalResults is { } total && offset >= total)) return null;
        }
        throw new StudioException(502, "The studio's session types could not be read completely.");
    }

    // ----------------------------------------------------------------- clients

    private async Task<string?> FindClientIdAsync(string email, CancellationToken ct)
    {
        var matches = new List<ClientWithSuspensionInfo>();
        var offset = 0;
        for (var page = 0; ; page++)
        {
            if (page >= MaxLookupPages) throw new StudioException(502, "The studio's client list could not be searched completely.");
            var o = offset;
            var r = await _gw.ReadAsync((c, site, tok, t) => c.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = site, Authorization = tok, RequestSearchText = email, RequestIncludeInactive = true, RequestLimit = PageSize, RequestOffset = o,
            }, cancellationToken: t), ct);
            var items = r.Clients ?? [];
            matches.AddRange(items.Where(x => string.Equals(x.Email?.Trim(), email.Trim(), StringComparison.OrdinalIgnoreCase)));
            offset += items.Count;
            if (items.Count == 0 || (r.PaginationResponse?.TotalResults is { } total && offset >= total)) break;
        }
        if (matches.Count > 1) _log.LogWarning("More than one studio client matches one account; using the active one with the lowest id.");
        return matches.Where(m => !string.IsNullOrEmpty(m.Id))
            .OrderBy(m => m.Active == false ? 1 : 0).ThenBy(m => m.UniqueId ?? long.MaxValue)
            .Select(m => m.Id).FirstOrDefault();
    }

    private static readonly string[] CollectedFields =
        ["FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone", "ReferredBy", "HomeLocation"];

    private async Task<string> ResolveClientAsync(string username, ClientDetails? d, bool allowCreate, CancellationToken ct)
    {
        var zone = await ZoneAsync(ct);
        var email = RequireEmail(username);
        var existing = await FindClientIdAsync(email, ct);
        if (existing is not null) return existing;
        if (!allowCreate)
            throw Unprocessable("The shopper is not a studio client yet; they must make a first booking themselves.");

        var missing = new List<string>();
        void Need(string name, bool ok) { if (!ok) missing.Add(name); }
        Need("firstName", !string.IsNullOrWhiteSpace(d?.FirstName));
        Need("lastName", !string.IsNullOrWhiteSpace(d?.LastName));
        Need("homeLocationId", d?.HomeLocationId is > 0);
        Need("addressLine1", !string.IsNullOrWhiteSpace(d?.AddressLine1));
        Need("city", !string.IsNullOrWhiteSpace(d?.City));
        Need("state", !string.IsNullOrWhiteSpace(d?.State));
        Need("postalCode", !string.IsNullOrWhiteSpace(d?.PostalCode));
        Need("birthDate", !string.IsNullOrWhiteSpace(d?.BirthDate));
        Need("mobilePhone", !string.IsNullOrWhiteSpace(d?.MobilePhone));
        Need("referredBy", !string.IsNullOrWhiteSpace(d?.ReferredBy));
        if (missing.Count > 0)
            throw Unprocessable("A first booking needs these details in 'client': " + string.Join(", ", missing) + ".");
        if (!DateOnly.TryParseExact(d!.BirthDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dob) || dob >= DateOnly.FromDateTime(DateTime.UtcNow))
            throw Unprocessable("'client.birthDate' must be a past date as yyyy-MM-dd.");

        await ValidateNewClientAsync(d, ct);

        var key = $"client:{_gw.SiteId}:{Lower(email)}";
        var json = await _claims.RunAsync(key, "client", username, async (takeover, t) =>
        {
            var again = await FindClientIdAsync(email, t);
            if (again is not null) return (Ser(new { clientId = again }), again);
            try
            {
                var r = await _gw.WriteAsync((c, site, tok, tt) => c.ClientApi.AddClient(new AddClientOperationRequest
                {
                    SiteId = site,
                    Authorization = tok,
                    Body = new AddClientRequest
                    {
                        FirstName = d.FirstName!.Trim(),
                        LastName = d.LastName!.Trim(),
                        Email = email,
                        AddressLine1 = d.AddressLine1!.Trim(),
                        City = d.City!.Trim(),
                        State = d.State!.Trim(),
                        PostalCode = d.PostalCode!.Trim(),
                        BirthDate = SiteClock.BodyWall(dob.ToDateTime(TimeOnly.MinValue)),
                        MobilePhone = d.MobilePhone!.Trim(),
                        ReferredBy = d.ReferredBy!.Trim(),
                        HomeLocation = new Location { Id = d.HomeLocationId },
                    },
                }, GatewayNoRetry, tt), t);
                var id = r.Client?.Id;
                if (string.IsNullOrEmpty(id))
                    throw new StudioException(502, "The studio did not return the new client.");
                return (Ser(new { clientId = id }), id);
            }
            catch (Exception ex) when (ex is UnknownOutcomeException or StudioException { Status: 422 })
            {
                // the create may have landed, or lost a race to another create: what the shopper needs may exist now
                var found = await FindClientIdAsync(email, t);
                if (found is not null) return (Ser(new { clientId = found }), found);
                throw;
            }
        }, ct);
        return JsonDocument.Parse(json).RootElement.GetProperty("clientId").GetString()!;
    }

    private static MindbodyPublicApi.Core.RequestOptions GatewayNoRetry => StudioGateway.NoRetry;

    private async Task ValidateNewClientAsync(ClientDetails d, CancellationToken ct)
    {
        // home location must be a studio location
        var found = false;
        var offset = 0;
        for (var page = 0; page < MaxLookupPages && !found; page++)
        {
            var o = offset;
            var r = await _gw.ReadAsync((c, site, tok, t) => c.SiteApi.GetLocations(new GetLocationsOperationRequest
            { SiteId = site, Authorization = tok, RequestLimit = PageSize, RequestOffset = o }, cancellationToken: t), ct);
            var items = r.Locations ?? [];
            found = items.Any(l => l.Id == d.HomeLocationId);
            offset += items.Count;
            if (items.Count == 0 || (r.PaginationResponse?.TotalResults is { } total && offset >= total)) break;
        }
        if (!found) throw Unprocessable("'client.homeLocationId' is not one of the studio's locations.");

        var refs = await _gw.ReadAsync((c, site, tok, t) => c.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        { SiteId = site, Authorization = tok, RequestIncludeInactive = false }, cancellationToken: t), ct);
        var types = refs.ReferralTypes ?? [];
        var canonical = types.FirstOrDefault(x => string.Equals(x, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (canonical is null)
            throw Unprocessable("'client.referredBy' must be one of: " + string.Join(", ", types) + ".");
        d.ReferredBy = canonical;

        var req = await _gw.ReadAsync((c, site, tok, t) => c.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
        { SiteId = site, Authorization = tok }, cancellationToken: t), ct);
        var extra = (req.RequiredClientFields ?? [])
            .Where(n => !CollectedFields.Contains(n, StringComparer.OrdinalIgnoreCase)).ToList();
        if (extra.Count > 0)
            throw Unprocessable("The studio also requires of new clients: " + string.Join(", ", extra) + ", which this app does not collect.");
    }

    // ----------------------------------------------------------------- F3 / F6 class booking

    private async Task<Class> FetchClassByIdAsync(int classId, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = SiteNow(zone).Date;
        var (list, _) = await FetchClassesAsync(zone, today, today.AddDays(MaxSpanDays - 1), [classId], MaxSpanDays, ct);
        return list.FirstOrDefault(c => c.Id == classId) ?? throw NotFound("Class not found.");
    }

    public async Task<string> BookClassAsync(string? username, ClassBookingRequest req, CancellationToken ct)
    {
        var email = RequireEmail(username);
        if (req.ClassId is null or <= 0) throw Bad("'classId' is required.");
        var zone = await ZoneAsync(ct);
        var cls = await FetchClassByIdAsync(req.ClassId.Value, zone, ct);
        if (!Attendable(cls, SiteNow(zone)))
            throw Unprocessable(cls.IsCanceled == true ? "The class is cancelled." : IsFull(cls) ? "The class is full." : "The class is not available to book.");
        var clientId = await ResolveClientAsync(username!, req.Client, true, ct);
        return await BookClassCoreAsync(email, clientId, cls, zone, ct);
    }

    public async Task<string> BookClassForShopperAsync(AdminClassBookingRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.ShopperUserName)) throw Bad("'shopperUserName' is required.");
        if (req.ClassId is null or <= 0) throw Bad("'classId' is required.");
        var email = RequireEmail(req.ShopperUserName);
        var zone = await ZoneAsync(ct);
        var clientId = await ResolveClientAsync(email, null, false, ct);
        var cls = await FetchClassByIdAsync(req.ClassId.Value, zone, ct);
        if (cls.IsCanceled == true) throw Unprocessable("The class is cancelled.");
        if (IsFull(cls)) throw Unprocessable("The class is full.");
        return await BookClassCoreAsync(email, clientId, cls, zone, ct);
    }

    private async Task<string> BookClassCoreAsync(string email, string clientId, Class cls, TimeZoneInfo zone, CancellationToken ct)
    {
        var classId = cls.Id!.Value;
        var start = SiteClock.Iso(SiteClock.ToSite(cls.StartDateTime!.Value, zone));
        var end = SiteClock.Iso(SiteClock.ToSite(cls.EndDateTime!.Value, zone));
        var day = cls.StartDateTime!.Value.DateTime.Date;
        string Result(long id) => Ser(new { bookingId = id, classId, startTime = start, endTime = end, status = "booked" });

        var key = $"class:{_gw.SiteId}:{Lower(email)}:{classId}";
        return await _claims.RunAsync(key, "class", email, async (takeover, t) =>
        {
            // already in the class (an earlier call, or the front desk): that booking is the answer; also settles an unknown outcome
            var existing = await FindVisitAsync(clientId, day, x => x.ClassId == classId && !IsCancelled(x.AppointmentStatus), t);
            if (existing?.Id is { } eid) return (Result(eid), eid.ToString(CultureInfo.InvariantCulture));
            try
            {
                var r = await _gw.WriteAsync((c, site, tok, tt) => c.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = site,
                    Authorization = tok,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, SendEmail = false },
                }, GatewayNoRetry, tt), t);
                if (r.Visit?.WaitlistEntryId is not null) throw Unprocessable("The class is full.");
                var id = r.Visit?.Id ?? throw new StudioException(502, "The studio did not confirm the booking.");
                return (Result(id), id.ToString(CultureInfo.InvariantCulture));
            }
            catch (Exception ex) when (ex is UnknownOutcomeException or StudioException { Status: 422 })
            {
                // "already booked" is success: answer with the booking that exists
                var v = await FindVisitAsync(clientId, day, x => x.ClassId == classId && !IsCancelled(x.AppointmentStatus), t);
                if (v?.Id is { } vid) return (Result(vid), vid.ToString(CultureInfo.InvariantCulture));
                throw;
            }
        }, ct);
    }

    private static bool IsCancelled(MindbodyPublicApi.Models.Enums.AppointmentStatus? s) =>
        s is not null && s.ToString().Contains("ancel", StringComparison.OrdinalIgnoreCase);

    private async Task<Visit?> FindVisitAsync(string clientId, DateTime aroundDay, Func<Visit, bool> match, CancellationToken ct, bool wide = false)
    {
        var zone = await ZoneAsync(ct);
        var from = wide ? aroundDay.AddDays(-1) : aroundDay.AddDays(-1);
        var to = wide ? aroundDay.AddDays(365) : aroundDay.AddDays(1);
        var offset = 0;
        for (var page = 0; ; page++)
        {
            if (page >= MaxLookupPages) throw new StudioException(502, "The studio's visits could not be searched completely.");
            var o = offset;
            var r = await _gw.ReadAsync((c, site, tok, t) => c.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = site, Authorization = tok, RequestClientId = clientId,
                RequestStartDate = SiteClock.Param(from, zone), RequestEndDate = SiteClock.Param(to, zone),
                RequestLimit = PageSize, RequestOffset = o,
            }, cancellationToken: t), ct);
            var items = r.Visits ?? [];
            var hit = items.FirstOrDefault(match);
            if (hit is not null) return hit;
            offset += items.Count;
            if (items.Count == 0 || (r.PaginationResponse?.TotalResults is { } total && offset >= total)) return null;
        }
    }

    // ----------------------------------------------------------------- F3 appointment booking

    public async Task<string> BookAppointmentAsync(string? username, AppointmentBookingRequest req, CancellationToken ct)
    {
        var email = RequireEmail(username);
        if (req.SessionTypeId is null or <= 0) throw Bad("'sessionTypeId' is required.");
        if (req.StaffId is null or <= 0) throw Bad("'staffId' is required.");
        if (req.LocationId is null or <= 0) throw Bad("'locationId' is required.");
        if (string.IsNullOrWhiteSpace(req.StartTime) || !HasOffset(req.StartTime) ||
            !DateTimeOffset.TryParse(req.StartTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var startInstant))
            throw Bad("'startTime' must be an ISO-8601 date-time with a UTC offset.");

        var zone = await ZoneAsync(ct);
        var wall = TimeZoneInfo.ConvertTime(startInstant, zone).DateTime;
        if (wall <= SiteNow(zone)) throw Unprocessable("The session time is in the past.");
        var type = await FindSessionTypeAsync(req.SessionTypeId.Value, ct) ?? throw NotFound("Unknown session type.");
        var length = type.DefaultTimeLength ?? 0;
        if (length <= 0) throw Unprocessable("The session type has no default length.");

        var avail = await FindAvailabilityAsync(req.SessionTypeId.Value, req.StaffId.Value, req.LocationId.Value, wall, ct)
                    ?? throw new StudioException(409, "That time is not bookable with that trainer at that location.");

        var clientId = await ResolveClientAsync(username!, req.Client, true, ct);
        var sessionTypeId = req.SessionTypeId.Value; var staffId = req.StaffId.Value; var locationId = req.LocationId.Value;
        var endWall = wall.AddMinutes(length);
        var start = SiteClock.Iso(SiteClock.FromLocal(wall, zone));
        var end = SiteClock.Iso(SiteClock.FromLocal(endWall, zone));
        string Result(long id) => Ser(new { bookingId = id, sessionTypeId, staffId, locationId, startTime = start, endTime = end, status = "booked" });

        var key = $"appt:{_gw.SiteId}:{Lower(email)}:{sessionTypeId}:{staffId}:{startInstant.UtcTicks}";
        var reference = "eshop-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..24].ToLowerInvariant();
        var resources = avail.ResourceAvailabilities;
        _ = resources;

        async Task<Appointment?> ExistingAsync(CancellationToken t)
        {
            var r = await _gw.ReadAsync((c, site, tok, tt) => c.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = site, Authorization = tok, RequestClientId = clientId, RequestStaffIds = [staffId],
                RequestStartDate = SiteClock.Param(wall.Date, zone), RequestEndDate = SiteClock.Param(wall.Date, zone),
                RequestLimit = PageSize,
            }, cancellationToken: tt), t);
            return (r.Appointments ?? []).FirstOrDefault(a =>
                !(a.Status is not null && a.Status.ToString().Contains("ancel", StringComparison.OrdinalIgnoreCase)) &&
                (a.PartnerExternalId == reference || (a.StartDateTime?.DateTime == wall && a.SessionTypeId == sessionTypeId)));
        }

        return await _claims.RunAsync(key, "appt", email, async (takeover, t) =>
        {
            if (takeover && await ExistingAsync(t) is { Id: { } eid }) return (Result(eid), eid.ToString(CultureInfo.InvariantCulture));
            try
            {
                var r = await _gw.WriteAsync((c, site, tok, tt) => c.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    SiteId = site,
                    Authorization = tok,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = locationId,
                        SessionTypeId = sessionTypeId,
                        StaffId = staffId,
                        StartDateTime = SiteClock.BodyWall(wall),
                        EndDateTime = SiteClock.BodyWall(endWall),
                        PartnerExternalId = reference,
                        SendEmail = false,
                    },
                }, GatewayNoRetry, tt), t);
                var id = r.Appointment?.Id ?? throw new StudioException(502, "The studio did not confirm the booking.");
                return (Result(id), id.ToString(CultureInfo.InvariantCulture));
            }
            catch (Exception ex) when (ex is UnknownOutcomeException or StudioException { Status: 422 })
            {
                if (await ExistingAsync(t) is { Id: { } id }) return (Result(id), id.ToString(CultureInfo.InvariantCulture));
                throw;
            }
        }, ct);
    }

    private async Task<Availability?> FindAvailabilityAsync(int sessionTypeId, long staffId, int locationId, DateTime wall, CancellationToken ct)
    {
        var zone = await ZoneAsync(ct);
        var offset = 0;
        for (var page = 0; page < MaxLookupPages; page++)
        {
            var o = offset;
            var r = await _gw.ReadAsync((c, site, tok, t) => c.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = site, Authorization = tok,
                RequestSessionTypeIds = [sessionTypeId], RequestLocationIds = [locationId], RequestStaffIds = [staffId],
                RequestStartDate = SiteClock.Param(wall.Date, zone), RequestEndDate = SiteClock.Param(wall.Date, zone),
                RequestIgnoreDefaultSessionLength = true, RequestIncludeResourceAvailability = true,
                RequestLimit = PageSize, RequestOffset = o,
            }, cancellationToken: t), ct);
            var items = r.Availabilities ?? [];
            // availability times arrive with the site's offset (the SDK reads them as instants)
            DateTime Local(DateTimeOffset v) => TimeZoneInfo.ConvertTime(v, zone).DateTime;
            var hit = items.FirstOrDefault(a => a.Staff?.Id == staffId && a.Location?.Id == locationId && a.StartDateTime is not null
                && Local(a.StartDateTime.Value) <= wall && wall <= Local((a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime).Value));
            if (hit is not null) return hit;
            offset += items.Count;
            if (items.Count == 0 || (r.PaginationResponse?.TotalResults is { } total && offset >= total)) return null;
        }
        throw new StudioException(502, "The studio's availability could not be read completely.");
    }

    // ----------------------------------------------------------------- F4 cancel

    public Task<string> CancelClassBookingAsync(string? username, long bookingId, CancellationToken ct) =>
        CancelAsync(username, bookingId, "class", ct);

    public Task<string> CancelAppointmentBookingAsync(string? username, long bookingId, CancellationToken ct) =>
        CancelAsync(username, bookingId, "appt", ct);

    private async Task<string> CancelAsync(string? username, long bookingId, string kind, CancellationToken ct)
    {
        var email = RequireEmail(username);
        if (bookingId is <= 0 or > int.MaxValue) throw NotFound("Booking not found.");
        string Result() => Ser(new { bookingId, status = "cancelled" });
        var cancelKey = $"cancel-{kind}:{_gw.SiteId}:{bookingId}";

        var prior = await _claims.ReadAsync(cancelKey, ct);
        if (prior is { State: StudioClaim.Done, ResultJson: not null })
        {
            if (string.Equals(prior.Owner, email, StringComparison.OrdinalIgnoreCase)) return prior.ResultJson;
            throw NotFound("Booking not found.");
        }

        var clientId = await FindClientIdAsync(email, ct) ?? throw NotFound("Booking not found.");
        var zone = await ZoneAsync(ct);
        var today = SiteNow(zone).Date;

        int classId = 0;
        if (kind == "class")
        {
            var v = await FindVisitAsync(clientId, today.AddDays(1), x => x.Id == bookingId && x.ClientId == clientId && x.ClassId is not null, ct, wide: true)
                    ?? throw NotFound("Booking not found.");
            if (IsCancelled(v.AppointmentStatus)) return Result();
            classId = v.ClassId!.Value;
        }
        else
        {
            var a = await FindAppointmentAsync(clientId, bookingId, today, ct) ?? throw NotFound("Booking not found.");
            if (a.Status is not null && a.Status.ToString().Contains("ancel", StringComparison.OrdinalIgnoreCase)) return Result();
        }

        async Task<bool> GoneAsync(CancellationToken t)
        {
            if (kind == "class")
            {
                var v = await FindVisitAsync(clientId, today.AddDays(1), x => x.Id == bookingId, t, wide: true);
                return v is null || IsCancelled(v.AppointmentStatus);
            }
            var a = await FindAppointmentAsync(clientId, bookingId, today, t);
            return a is null || (a.Status is not null && a.Status.ToString().Contains("ancel", StringComparison.OrdinalIgnoreCase));
        }

        var json = await _claims.RunAsync(cancelKey, "cancel-" + kind, email, async (takeover, t) =>
        {
            if (takeover && await GoneAsync(t)) return (Result(), bookingId.ToString(CultureInfo.InvariantCulture));
            try
            {
                if (kind == "class")
                    await _gw.WriteAsync((c, site, tok, tt) => c.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                    {
                        SiteId = site, Authorization = tok,
                        Body = new RemoveClientFromClassRequest { ClassId = classId, ClientId = clientId, VisitId = (int)bookingId, SendEmail = false },
                    }, GatewayNoRetry, tt), t);
                else
                    await _gw.WriteAsync((c, site, tok, tt) => c.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                    {
                        SiteId = site, Authorization = tok,
                        Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel", SendEmail = false },
                    }, GatewayNoRetry, tt), t);
            }
            catch (Exception ex) when (ex is UnknownOutcomeException or StudioException { Status: 422 })
            {
                if (!await GoneAsync(t)) throw;
            }
            return (Result(), bookingId.ToString(CultureInfo.InvariantCulture));
        }, ct);

        // the shopper can book that class/slot again
        var booking = await _claims.FindByProviderAsync(kind, bookingId.ToString(CultureInfo.InvariantCulture), ct);
        if (booking is not null) await _claims.ReleaseAsync(booking.Key);
        return json;
    }

    private async Task<Appointment?> FindAppointmentAsync(string clientId, long bookingId, DateTime today, CancellationToken ct)
    {
        var zone = await ZoneAsync(ct);
        var offset = 0;
        for (var page = 0; page < MaxLookupPages; page++)
        {
            var o = offset;
            var r = await _gw.ReadAsync((c, site, tok, t) => c.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = site, Authorization = tok, RequestAppointmentIds = [(int)bookingId], RequestClientId = clientId,
                RequestStartDate = SiteClock.Param(today.AddDays(-1), zone), RequestEndDate = SiteClock.Param(today.AddDays(365), zone),
                RequestLimit = PageSize, RequestOffset = o,
            }, cancellationToken: t), ct);
            var items = r.Appointments ?? [];
            var hit = items.FirstOrDefault(a => a.Id == bookingId && a.ClientId == clientId);
            if (hit is not null) return hit;
            offset += items.Count;
            if (items.Count == 0 || (r.PaginationResponse?.TotalResults is { } total && offset >= total)) return null;
        }
        throw new StudioException(502, "The studio's appointments could not be searched completely.");
    }

    // ----------------------------------------------------------------- F5 trainers

    public async Task<object> ListTrainersAsync(int? limit, int? offset, bool includeInactive, CancellationToken ct)
    {
        var lim = limit ?? 50;
        var off = offset ?? 0;
        if (lim is < 1 or > PageSize) throw Bad($"'limit' must be between 1 and {PageSize}.");
        if (off < 0) throw Bad("'offset' must not be negative.");
        var r = await _gw.ReadAsync((c, site, tok, t) => c.StaffApi.GetStaff(new GetStaffOperationRequest
        {
            SiteId = site, Authorization = tok, RequestLimit = lim, RequestOffset = off, RequestIncludeInactive = includeInactive,
        }, cancellationToken: t), ct);
        var staff = r.StaffMembers ?? [];
        if (staff.Count > 0 && staff.All(s => string.IsNullOrWhiteSpace(s.Email) && string.IsNullOrWhiteSpace(s.MobilePhone)
                && string.IsNullOrWhiteSpace(s.HomePhone) && string.IsNullOrWhiteSpace(s.WorkPhone) && string.IsNullOrWhiteSpace(s.Address)))
            _log.LogWarning("No trainer on this page carries contact details; the studio staff account may lack permission to view them.");
        var total = r.PaginationResponse?.TotalResults ?? (off + staff.Count);
        var items = staff.Select(s => new
        {
            id = s.Id,
            firstName = s.FirstName,
            lastName = s.LastName,
            displayName = !string.IsNullOrWhiteSpace(s.DisplayName) ? s.DisplayName : $"{s.FirstName} {s.LastName}".Trim(),
            email = s.Email,
            homePhone = s.HomePhone,
            mobilePhone = s.MobilePhone,
            workPhone = s.WorkPhone,
            address = s.Address,
            city = s.City,
            state = s.State,
            postalCode = s.PostalCode,
            country = s.Country,
            bio = s.Bio,
            imageUrl = s.ImageUrl,
            active = s.Active,
            isClassTeacher = s.ClassTeacher,
            isAppointmentInstructor = s.AppointmentInstructor,
        }).ToList();
        return new { items, limit = lim, offset = off, totalResults = total, hasMore = off + staff.Count < total };
    }
}
