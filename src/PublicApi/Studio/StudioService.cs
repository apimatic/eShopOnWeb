using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Mail;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using AppointmentReq = MindbodyPublicApi.Requests.AppointmentApi;
using ClassReq = MindbodyPublicApi.Requests.ClassApi;
using ClientReq = MindbodyPublicApi.Requests.ClientApi;
using SiteReq = MindbodyPublicApi.Requests.SiteApi;
using StaffReq = MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Studio bookings on top of Mindbody. Every public method runs inside one total time budget, answers with
/// data or throws <see cref="StudioException"/> (a 4xx/5xx with a reason), and never lets a repeated request
/// from the mobile app create a second client or a second booking.
/// </summary>
public class StudioService
{
    private const int PageSize = 100;
    private const int MaxPages = 10;
    private const int MaxClassDays = 31;
    private const int MaxSlotDays = 400;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(2);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly MindbodyGateway _mb;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _log;

    public StudioService(MindbodyGateway mb, CatalogContext db, UserManager<ApplicationUser> users,
        ILogger<StudioService> log)
    {
        _mb = mb;
        _db = db;
        _users = users;
        _log = log;
    }

    // ------------------------------------------------------------------ budget

    /// <summary>One deadline for everything a request does against Mindbody (the only total bound).</summary>
    private async Task<T> Bounded<T>(CancellationToken requestAborted, Func<CancellationToken, Task<T>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio system did not answer in time; please try again.");
        }
        catch (SdkException ex)
        {
            var translated = _mb.Translate(ex);
            if (ReferenceEquals(translated, ex)) throw;
            throw translated;
        }
    }

    private Task<T> Read<T>(Func<Task<T>> call, CancellationToken ct) => _mb.Guard(call, ct);

    // ------------------------------------------------------------------ time

    private static DateTimeOffset AtSite(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        TimeSpan offset;
        if (zone.IsAmbiguousTime(wall)) offset = zone.GetAmbiguousTimeOffsets(wall).Max();
        else offset = zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    /// <summary>Mindbody class and availability times are the studio's wall clock, sent with no offset.</summary>
    private static DateTimeOffset FromWire(DateTimeOffset value, TimeZoneInfo zone) => AtSite(value.DateTime, zone);

    /// <summary>
    /// A date sent as a Mindbody query parameter. The provider converts an offset date-time to its own zone, so a
    /// date at +00:00 lands on the previous day; a date at the studio's own offset keeps its day.
    /// </summary>
    private DateTimeOffset QDate(DateTime date) => AtSite(date.Date, _mb.LoadedZone);

    private static DateTime SiteToday(TimeZoneInfo zone, TimeProvider time) =>
        TimeZoneInfo.ConvertTime(time.GetUtcNow(), zone).Date;

    private static DateOnly ParseDate(string? text, string name)
    {
        if (!DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) &&
            !(DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto) &&
              (d = DateOnly.FromDateTime(dto.DateTime)) == d))
            throw new StudioException(400, $"'{name}' must be a date such as 2026-12-31.");
        return d;
    }

    // ------------------------------------------------------------------ 1. classes

    public Task<ClassListDto> ListClassesAsync(string? from, string? to, CancellationToken aborted) =>
        Bounded(aborted, async ct =>
        {
            var zone = await _mb.GetSiteZoneAsync(ct);
            var today = DateOnly.FromDateTime(SiteToday(zone, _mb.Time));
            var start = from is null ? today : ParseDate(from, "from");
            var end = to is null ? (from is null ? today.AddDays(7) : start.AddDays(7)) : ParseDate(to, "to");
            if (end < start) throw new StudioException(400, "'to' must not be before 'from'.");
            if (end.DayNumber - start.DayNumber + 1 > MaxClassDays)
                throw new StudioException(400, $"A class list covers at most {MaxClassDays} days.");

            var windowStart = start.ToDateTime(TimeOnly.MinValue);
            var windowEnd = end.AddDays(1).ToDateTime(TimeOnly.MinValue);
            var nowSite = TimeZoneInfo.ConvertTime(_mb.Time.GetUtcNow(), zone);

            var (classes, truncated, next) = await ReadPages(
                (limit, offset) => Read(() => _mb.WithToken(token => _mb.Client.ClassApi.GetClasses(
                    new ClassReq.GetClassesOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = token,
                        RequestStartDateTime = QDate(windowStart),
                        RequestEndDateTime = QDate(end.ToDateTime(TimeOnly.MinValue)), // dates only; times are filtered below
                        RequestHideCanceledClasses = true,
                        RequestSchedulingWindow = true,
                        RequestLimit = limit,
                        RequestOffset = offset,
                    }, MindbodyGateway.ReadOptions, ct), ct), ct),
                p => p.Classes, p => p.PaginationResponse?.TotalResults);

            var result = new List<ClassDto>();
            foreach (var c in classes)
            {
                if (!IsAttendable(c)) continue;
                var s = c.StartDateTime!.Value.DateTime;
                if (s < windowStart || s >= windowEnd) continue;
                var startAt = FromWire(c.StartDateTime.Value, zone);
                var endAt = FromWire(c.EndDateTime!.Value, zone);
                if (endAt <= nowSite) continue;
                result.Add(ToDto(c, startAt, endAt));
            }
            return new ClassListDto(result.OrderBy(c => c.StartTime).ToList(), truncated, next);
        });

    /// <summary>A class a shopper can attend: shown to clients, not cancelled, not full, with usable times.</summary>
    private static bool IsAttendable(Class c)
    {
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) return false;
        if (c.Active != true || c.IsCanceled == true) return false;
        if (c.MaxCapacity is int max && c.TotalBooked is int booked && booked >= max) return false;
        if (c.WebCapacity is int web && web > 0 && c.WebBooked is int webBooked && webBooked >= web) return false;
        return true;
    }

    private static ClassDto ToDto(Class c, DateTimeOffset start, DateTimeOffset end)
    {
        var staff = c.Staff;
        var instructor = staff?.DisplayName ?? staff?.Name ??
                         string.Join(' ', new[] { staff?.FirstName, staff?.LastName }.Where(x => !string.IsNullOrWhiteSpace(x)));
        return new ClassDto(c.Id!.Value, c.ClassDescription?.Name, c.Location?.Id, c.Location?.Name,
            string.IsNullOrWhiteSpace(instructor) ? null : instructor, start, end);
    }

    // ------------------------------------------------------------------ 2. slots

    public Task<SlotListDto> ListSlotsAsync(int? sessionTypeId, string? from, string? to, CancellationToken aborted) =>
        Bounded(aborted, async ct =>
        {
            if (sessionTypeId is null) throw new StudioException(400, "'sessionTypeId' is required.");
            if (from is null || to is null) throw new StudioException(400, "'from' and 'to' dates are required.");
            var start = ParseDate(from, "from");
            var end = ParseDate(to, "to");
            if (end < start) throw new StudioException(400, "'to' must not be before 'from'.");
            if (end.DayNumber - start.DayNumber + 1 > MaxSlotDays)
                throw new StudioException(400, $"A slot list covers at most {MaxSlotDays} days.");

            var zone = await _mb.GetSiteZoneAsync(ct);
            var type = await GetAppointmentType(sessionTypeId.Value, ct);
            var length = type.DefaultTimeLength ?? type.StaffTimeLength;
            if (length is null or <= 0)
                throw new StudioException(422, "This session type has no default length, so its session times cannot be given.");
            var starts = await GetGrid(sessionTypeId.Value, ct);

            var slots = new List<SlotDto>();
            for (var day = start; day <= end; day = day.AddDays(1))
            {
                foreach (var tod in starts)
                {
                    var wall = day.ToDateTime(tod);
                    if (zone.IsInvalidTime(wall)) continue; // does not exist on the day the clocks jump
                    var s = AtSite(wall, zone);
                    var e = TimeZoneInfo.ConvertTime(s.AddMinutes(length.Value), zone);
                    slots.Add(new SlotDto(s, new DateTimeOffset(e.DateTime, e.Offset)));
                }
            }
            return new SlotListDto(sessionTypeId.Value, slots);
        });

    private async Task<SessionType> GetAppointmentType(int sessionTypeId, CancellationToken ct)
    {
        var (types, _, _) = await ReadPages(
            (limit, offset) => Read(() => _mb.WithToken(token => _mb.Client.SiteApi.GetSessionTypes(
                new SiteReq.GetSessionTypesOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    RequestOnlineOnly = true,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, MindbodyGateway.ReadOptions, ct), ct), ct),
            p => p.SessionTypes, p => p.PaginationResponse?.TotalResults);
        var type = types.FirstOrDefault(t => t.Id == sessionTypeId && t.Type == MindbodyPublicApi.Models.Enums.Type1.Appointment);
        return type ?? throw new StudioException(404, $"Session type {sessionTypeId} is not a one-to-one session the studio offers.");
    }

    private async Task<IReadOnlyList<TimeOnly>> GetGrid(int sessionTypeId, CancellationToken ct)
    {
        var response = await Read(() => _mb.WithToken(token => _mb.Client.AppointmentApi.GetActiveSessionTimes(
            new AppointmentReq.GetActiveSessionTimesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId],
            }, MindbodyGateway.ReadOptions, ct), ct), ct);
        var entry = response.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId);
        var result = new List<TimeOnly>();
        foreach (var text in entry?.ActiveSessionTimes ?? [])
        {
            if (!TimeOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
                throw new StudioException(502, "The studio system returned a session time that could not be read.");
            result.Add(t);
        }
        return result.Distinct().OrderBy(t => t).ToList();
    }

    // ------------------------------------------------------------------ paging

    private static async Task<(List<TItem> Items, bool Truncated, int? NextOffset)> ReadPages<TPage, TItem>(
        Func<int, int, Task<TPage>> fetch, Func<TPage, IReadOnlyList<TItem>?> items, Func<TPage, int?> total)
    {
        var all = new List<TItem>();
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var response = await fetch(PageSize, offset);
            var batch = items(response) ?? [];
            all.AddRange(batch);
            offset += batch.Count;
            var totalResults = total(response);
            var done = batch.Count < PageSize || (totalResults is int t && offset >= t);
            if (done) return (all, false, null);
        }
        return (all, true, offset);
    }

    // ------------------------------------------------------------------ 5. trainers

    public Task<TrainerListDto> ListTrainersAsync(CancellationToken aborted) =>
        Bounded(aborted, async ct =>
        {
            var (staff, truncated, next) = await ReadPages(
                (limit, offset) => Read(() => _mb.WithToken(token => _mb.Client.StaffApi.GetStaff(
                    new StaffReq.GetStaffOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = token,
                        RequestLimit = limit,
                        RequestOffset = offset,
                    }, MindbodyGateway.ReadOptions, ct), ct), ct),
                p => p.StaffMembers, p => p.PaginationResponse?.TotalResults);
            var trainers = staff.Select(s => new TrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName ?? s.Name,
                s.ImageUrl, s.Bio, s.Active, s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address, s.City,
                s.State, s.PostalCode, s.Country)).ToList();
            return new TrainerListDto(trainers, truncated, next);
        });

    // ------------------------------------------------------------------ studio client

    private async Task<string> EmailOf(string username)
    {
        var user = await _users.FindByNameAsync(username);
        var email = user?.Email ?? user?.UserName ?? username;
        try { _ = new MailAddress(email); }
        catch (FormatException) { throw new StudioException(400, "Your account has no valid email address, which the studio needs."); }
        return email;
    }

    private async Task<StudioClient?> FindClientRow(string username, CancellationToken ct) =>
        await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.Username == username, ct);

    /// <summary>
    /// The shopper's studio client: created once, at the first booking. The primary key on the username is the
    /// claim, so two simultaneous first bookings (an app retry) cannot both create it.
    /// </summary>
    private async Task<string> EnsureClient(string username, NewClientDetails? details, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 18; attempt++)
        {
            var row = await FindClientRow(username, ct);
            if (row is { State: StudioClient.Ready } && !string.IsNullOrEmpty(row.MindbodyClientId))
                return row.MindbodyClientId!;

            if (row is null)
            {
                var email = await EmailOf(username);
                await ValidateNewClient(details, ct);
                var claim = new StudioClient { Username = username, State = StudioClient.Creating, ClaimedAtUtc = _mb.Time.GetUtcNow().UtcDateTime };
                _db.StudioClients.Add(claim);
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (Exception ex) when (IsDuplicate(ex))
                {
                    _db.Entry(claim).State = EntityState.Detached;
                    continue; // another request holds the claim: read it on the next pass
                }
                return await CreateClient(claim, email, details!, ct);
            }

            // Creating: wait for the other request; settle it ourselves when its claim is stale.
            var age = _mb.Time.GetUtcNow().UtcDateTime - row.ClaimedAtUtc;
            if (age > StaleClaim)
            {
                var email = await EmailOf(username);
                var tracked = await _db.StudioClients.FirstAsync(c => c.Username == username, ct);
                var found = await FindDuplicate(email, details?.FirstName, details?.LastName, username, ct);
                if (found is not null) { Complete(tracked, found); await _db.SaveChangesAsync(ct); return found; }
                await ValidateNewClient(details, ct);
                tracked.ClaimedAtUtc = _mb.Time.GetUtcNow().UtcDateTime;
                await _db.SaveChangesAsync(ct);
                return await CreateClient(tracked, email, details!, ct);
            }
            await Task.Delay(TimeSpan.FromMilliseconds(750), ct);
        }
        throw new StudioException(409, "Your studio profile is being created; please try again in a moment.");
    }

    private static void Complete(StudioClient row, string clientId)
    {
        row.State = StudioClient.Ready;
        row.MindbodyClientId = clientId;
    }

    private static string DerivedFirst(string email) => email.Split('@')[0];

    private async Task ValidateNewClient(NewClientDetails? d, CancellationToken ct)
    {
        var missing = new List<string>();
        if (d is null) d = new NewClientDetails();
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d.AddressLine1)) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
        if (d.DateOfBirth is null) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(d.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d.HowHeard)) missing.Add("howHeard");
        if (missing.Count > 0)
            throw new StudioException(400, "This is your first studio booking, so the studio also needs: " + string.Join(", ", missing) + ".");

        if (d.DateOfBirth!.Value > DateOnly.FromDateTime(_mb.Time.GetUtcNow().UtcDateTime))
            throw new StudioException(400, "'dateOfBirth' cannot be in the future.");

        var (locations, _, _) = await ReadPages(
            (limit, offset) => Read(() => _mb.WithToken(token => _mb.Client.SiteApi.GetLocations(
                new SiteReq.GetLocationsOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, MindbodyGateway.ReadOptions, ct), ct), ct),
            p => p.Locations, p => p.PaginationResponse?.TotalResults);
        if (locations.All(l => l.Id != d.HomeLocationId))
            throw new StudioException(400, $"Location {d.HomeLocationId} is not one of the studio's locations.");

        var referrals = await Read(() => _mb.WithToken(token => _mb.Client.ClientApi.GetClientReferralTypes(
            new ClientReq.GetClientReferralTypesOperationRequest { SiteId = _mb.SiteId, Authorization = token },
            MindbodyGateway.ReadOptions, ct), ct), ct);
        var match = referrals.ReferralTypes?.FirstOrDefault(r => string.Equals(r, d.HowHeard, StringComparison.OrdinalIgnoreCase));
        if (match is null)
            throw new StudioException(400, "'howHeard' must be one of: " + string.Join(", ", referrals.ReferralTypes ?? []) + ".");
        d.HowHeard = match;

        var required = await Read(() => _mb.WithToken(token => _mb.Client.ClientApi.GetRequiredClientFields(
            new ClientReq.GetRequiredClientFieldsRequest { SiteId = _mb.SiteId, Authorization = token },
            MindbodyGateway.ReadOptions, ct), ct), ct);
        var supplied = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate",
            "MobilePhone", "ReferredBy", "HomeLocation",
        };
        var unmet = (required.RequiredClientFields ?? []).Where(f => !supplied.Contains(f)).ToList();
        if (unmet.Count > 0)
            throw new StudioException(422, "The studio requires client fields this app cannot collect: " + string.Join(", ", unmet) + ".");
    }

    private AddClientRequestShim Shim(string email, NewClientDetails d) => new(
        d.FirstName?.Trim() is { Length: > 0 } f ? f : DerivedFirst(email),
        d.LastName?.Trim() is { Length: > 0 } l ? l : "Shopper", email);

    private record AddClientRequestShim(string First, string Last, string Email);

    private AddClientRequest BuildAddClient(string email, NewClientDetails d, bool reactivate)
    {
        var names = Shim(email, d);
        return new AddClientRequest
        {
            FirstName = names.First,
            LastName = names.Last,
            Email = email,
            AddressLine1 = d.AddressLine1,
            City = d.City,
            State = d.State,
            PostalCode = d.PostalCode,
            BirthDate = new DateTimeOffset(d.DateOfBirth!.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
            MobilePhone = d.MobilePhone,
            ReferredBy = d.HowHeard,
            HomeLocation = new Location { Id = d.HomeLocationId },
            ReactivateInactiveClient = reactivate ? true : null,
        };
    }

    private async Task<string?> FindDuplicate(string email, string? first, string? last, string username, CancellationToken ct)
    {
        var names = Shim(email, new NewClientDetails { FirstName = first, LastName = last });
        var response = await Read(() => _mb.WithToken(token => _mb.Client.ClientApi.GetClientDuplicates(
            new ClientReq.GetClientDuplicatesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestFirstName = names.First,
                RequestLastName = names.Last,
                RequestEmail = email,
            }, MindbodyGateway.ReadOptions, ct), ct), ct);
        return response.ClientDuplicates?.FirstOrDefault(c => !string.IsNullOrEmpty(c.Id))?.Id;
    }

    /// <summary>claim (StudioClient row) -> AddClient -> record the id. Refusals and unknown outcomes are settled here.</summary>
    private async Task<string> CreateClient(StudioClient claim, string email, NewClientDetails details, CancellationToken ct)
    {
        string clientId;
        try
        {
            clientId = await AddClientOnce(email, details, false, ct);
        }
        catch (SdkException ex)
        {
            var refused = ex is ApiException { StatusCode: >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError and not HttpStatusCode.Unauthorized };
            string? found = null;
            try { found = await FindDuplicate(email, details.FirstName, details.LastName, claim.Username, ct); }
            catch (SdkException) { /* the re-read failed too: outcome stays unknown */ }

            if (found is not null)
            {
                // REFUSAL REMEDY / UNKNOWN OUTCOME: the client exists (made by this or an earlier request) -> adopt it.
                _log.LogWarning("Studio client already exists at Mindbody; adopting it ({Kind}).", refused ? "refusal" : "unknown outcome");
                clientId = found;
            }
            else if (refused)
            {
                try
                {
                    // REFUSAL REMEDY: the match may be an inactive client; ask for it to be reactivated, once.
                    clientId = await AddClientOnce(email, details, true, ct);
                }
                catch (SdkException retryEx)
                {
                    await ReleaseClientClaim(claim, ct);
                    throw _mb.Translate(retryEx);
                }
            }
            else
            {
                // Unknown outcome and nothing found: the claim stays 'Creating'; a retry settles it.
                throw new StudioException(ex is SdkTimeoutException ? 504 : 503,
                    "The studio system did not confirm your profile yet; please try again in a moment.", ex);
            }
        }
        Complete(claim, clientId);
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Studio client created or adopted for a shopper.");
        return clientId;
    }

    private async Task<string> AddClientOnce(string email, NewClientDetails d, bool reactivate, CancellationToken ct)
    {
        var response = await _mb.WithToken(token => _mb.Client.ClientApi.AddClient(
            new ClientReq.AddClientOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                Body = BuildAddClient(email, d, reactivate),
            }, MindbodyGateway.WriteOptions, ct), ct);
        var id = response.Client?.Id;
        if (string.IsNullOrEmpty(id))
            throw new StudioException(502, "The studio system did not return the new client.");
        return id;
    }

    private async Task ReleaseClientClaim(StudioClient claim, CancellationToken ct)
    {
        _db.StudioClients.Remove(claim);
        await _db.SaveChangesAsync(ct);
    }

    // ------------------------------------------------------------------ booking claims

    private BookingDto? ReadResult(StudioBooking row) =>
        string.IsNullOrEmpty(row.Result) ? null : JsonSerializer.Deserialize<BookingDto>(row.Result, Json);

    // DbUpdateException on a relational store; the in-memory provider (tests) raises ArgumentException/InvalidOperationException.
    private static bool IsDuplicate(Exception ex) => ex is DbUpdateException or InvalidOperationException or ArgumentException;

    /// <summary>
    /// claim -> (SDK call by the caller) -> record. Returns either the claimed row to proceed with, or the
    /// earlier result when this request is a repeat of one that already completed.
    /// </summary>
    private async Task<(StudioBooking Row, BookingDto? Done)> Claim(string username, string kind, string reference,
        Func<CancellationToken, Task<BookingDto?>> settle, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 12; attempt++)
        {
            var claim = new StudioBooking
            {
                Username = username, Kind = kind, Reference = reference, State = StudioBooking.Pending,
                ClaimId = Guid.NewGuid(), ClaimedAtUtc = _mb.Time.GetUtcNow().UtcDateTime,
            };
            _db.StudioBookings.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct);
                return (claim, null);
            }
            catch (Exception ex) when (IsDuplicate(ex))
            {
                _db.Entry(claim).State = EntityState.Detached;
            }

            var existing = await _db.StudioBookings.FirstOrDefaultAsync(
                b => b.Username == username && b.Kind == kind && b.Reference == reference, ct);
            if (existing is null) continue;
            await _db.Entry(existing).ReloadAsync(ct);

            if (existing.State == StudioBooking.Booked && ReadResult(existing) is { } done)
                return (existing, done); // an app retry: the same success again

            var age = _mb.Time.GetUtcNow().UtcDateTime - existing.ClaimedAtUtc;
            if (existing.State == StudioBooking.Pending && age <= StaleClaim && attempt < 8)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(750), ct);
                _db.Entry(existing).State = EntityState.Detached;
                continue;
            }

            if (existing.State == StudioBooking.Pending)
            {
                // Stale or still unresolved: settle by looking at Mindbody before anything is sent again.
                var found = await settle(ct);
                if (found is not null)
                {
                    Booked(existing, found);
                    await _db.SaveChangesAsync(ct);
                    return (existing, found);
                }
            }

            // Cancelled, or Pending that Mindbody does not know: re-open the claim (the ClaimId is a concurrency token).
            existing.State = StudioBooking.Pending;
            existing.ClaimId = Guid.NewGuid();
            existing.ClaimedAtUtc = _mb.Time.GetUtcNow().UtcDateTime;
            existing.Result = null;
            existing.MindbodyBookingId = null;
            try
            {
                await _db.SaveChangesAsync(ct);
                return (existing, null);
            }
            catch (DbUpdateConcurrencyException)
            {
                _db.Entry(existing).State = EntityState.Detached;
            }
        }
        throw new StudioException(409, "A booking request for this is already in progress; please try again in a moment.");
    }

    private static void Booked(StudioBooking row, BookingDto dto)
    {
        row.State = StudioBooking.Booked;
        row.MindbodyBookingId = dto.BookingId;
        row.Result = JsonSerializer.Serialize(dto, Json);
    }

    private async Task Release(StudioBooking row, CancellationToken ct)
    {
        _db.StudioBookings.Remove(row);
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>The shared write ladder: send, then settle refusals and unknown outcomes before answering.</summary>
    private async Task<BookingDto> ExecuteWrite(StudioBooking row, Func<Task<BookingDto>> write,
        Func<Task<BookingDto?>> reread, Func<ApiException, Task<BookingDto?>>? remedy, CancellationToken ct)
    {
        BookingDto dto;
        try
        {
            dto = await write();
        }
        catch (SdkException ex)
        {
            if (ex is ApiException { StatusCode: >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError and not HttpStatusCode.Unauthorized } api)
            {
                // A 4xx: the provider may be saying "already done" or "missing prerequisite". Look before refusing.
                BookingDto? found = null;
                try { found = await reread(); } catch (SdkException) { }
                if (found is null && remedy is not null)
                {
                    try { found = await remedy(api); }
                    catch (Exception remedyEx) when (remedyEx is SdkException or StudioException) { await Release(row, ct); throw _mb.Translate(remedyEx); }
                }
                if (found is null)
                {
                    await Release(row, ct);
                    throw _mb.Translate(ex);
                }
                dto = found;
            }
            else
            {
                // Transport failure, 5xx, unreadable 2xx, or an unusable token: the write may have landed.
                BookingDto? found = null;
                try { found = await reread(); } catch (SdkException) { }
                if (found is null)
                {
                    _log.LogError(ex, "Booking outcome unknown; the claim stays pending for the next request to settle.");
                    throw new StudioException(ex is SdkTimeoutException ? 504 : 503,
                        "The studio system did not confirm the booking yet; please try again in a moment.", ex);
                }
                dto = found;
            }
        }
        Booked(row, dto);
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Booking {Kind} recorded as {BookingId}.", row.Kind, dto.BookingId);
        return dto;
    }

    // ------------------------------------------------------------------ classes: find

    private async Task<(Class Class, TimeZoneInfo Zone)> FindClass(int classId, bool shopperView, CancellationToken ct)
    {
        var zone = await _mb.GetSiteZoneAsync(ct);
        var today = SiteToday(zone, _mb.Time);
        var from = shopperView ? today : today.AddDays(-1);
        var to = today.AddDays(shopperView ? MaxClassDays : 180);
        var (classes, _, _) = await ReadPages(
            (limit, offset) => Read(() => _mb.WithToken(token => _mb.Client.ClassApi.GetClasses(
                new ClassReq.GetClassesOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    RequestClassIds = [classId],
                    RequestStartDateTime = QDate(from),
                    RequestEndDateTime = QDate(to),
                    RequestHideCanceledClasses = true,
                    RequestSchedulingWindow = shopperView ? true : null,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, MindbodyGateway.ReadOptions, ct), ct), ct),
            p => p.Classes, p => p.PaginationResponse?.TotalResults);
        var found = classes.FirstOrDefault(c => c.Id == classId);
        if (found is null || found.IsCanceled == true || found.StartDateTime is null || found.EndDateTime is null)
            throw new StudioException(404, $"Class {classId} is not in the studio's timetable.");
        if (shopperView)
        {
            if (!IsAttendable(found))
                throw new StudioException(409, $"Class {classId} cannot be booked: it is not open to shoppers or has no free place.");
            if (FromWire(found.EndDateTime.Value, zone) <= TimeZoneInfo.ConvertTime(_mb.Time.GetUtcNow(), zone))
                throw new StudioException(409, $"Class {classId} has already finished.");
        }
        return (found, zone);
    }

    // ------------------------------------------------------------------ 3b. book a class

    public Task<BookingDto> BookClassAsync(string username, ClassBookingBody body, CancellationToken aborted) =>
        Bounded(aborted, async ct =>
        {
            if (body.ClassId is null) throw new StudioException(400, "'classId' is required.");
            var clientId = await EnsureClient(username, body, ct);
            var (cls, zone) = await FindClass(body.ClassId.Value, true, ct);
            return await PlaceInClass(username, clientId, cls, zone, body, ct);
        });

    // ------------------------------------------------------------------ 6. admin books a class

    public Task<BookingDto> BookClassForShopperAsync(string shopper, int classId, CancellationToken aborted) =>
        Bounded(aborted, async ct =>
        {
            var row = await FindClientRow(shopper, ct);
            if (row is not { State: StudioClient.Ready } || string.IsNullOrEmpty(row.MindbodyClientId))
                throw new StudioException(409, $"'{shopper}' has no studio client yet; they must make a first booking themselves.");
            var (cls, zone) = await FindClass(classId, false, ct);
            return await PlaceInClass(shopper, row.MindbodyClientId!, cls, zone, null, ct);
        });

    private async Task<BookingDto> PlaceInClass(string username, string clientId, Class cls, TimeZoneInfo zone,
        NewClientDetails? details, CancellationToken ct)
    {
        var classId = cls.Id!.Value;
        var start = FromWire(cls.StartDateTime!.Value, zone);
        var end = FromWire(cls.EndDateTime!.Value, zone);

        async Task<BookingDto?> Reread()
        {
            var schedule = await ReadSchedule(clientId, start.Date.AddDays(-1), start.Date.AddDays(1), ct);
            var visit = schedule.Items.FirstOrDefault(v => v.ClassId == classId && v.Id is not null && v.LateCancelled != true);
            return visit is null ? null : new BookingDto(visit.Id!.Value, StudioBooking.KindClass, classId, null, start, end, visit.WaitlistInfo is not null);
        }

        var (row, done) = await Claim(username, StudioBooking.KindClass, classId.ToString(CultureInfo.InvariantCulture),
            c => Reread(), ct);
        if (done is not null) return done;

        return await ExecuteWrite(row, async () =>
        {
            var response = await SendAddToClass(clientId, classId, ct);
            var visit = response.Visit;
            if (visit?.Id is null) throw new StudioException(502, "The studio system did not return the booking.");
            return new BookingDto(visit.Id.Value, StudioBooking.KindClass, classId, null, start, end, visit.WaitlistEntryId is not null);
        }, Reread, async api =>
        {
            // REFUSAL REMEDY: the studio client was removed at Mindbody -> find or recreate it, then send once more.
            var (code, message) = MindbodyGateway.ReadError(api);
            if (!(code?.Contains("ClientNotFound", StringComparison.OrdinalIgnoreCase) == true ||
                  message.Contains("client", StringComparison.OrdinalIgnoreCase) && message.Contains("not found", StringComparison.OrdinalIgnoreCase)))
                return null;
            var fresh = await RecreateClient(username, details, ct);
            var response = await SendAddToClass(fresh, classId, ct);
            if (response.Visit?.Id is null) return null;
            return new BookingDto(response.Visit.Id.Value, StudioBooking.KindClass, classId, null, start, end, response.Visit.WaitlistEntryId is not null);
        }, ct);
    }

    private Task<AddClientToClassResponse> SendAddToClass(string clientId, int classId, CancellationToken ct) =>
        _mb.WithToken(token => _mb.Client.ClassApi.AddClientToClass(new ClassReq.AddClientToClassOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = token,
            Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId },
        }, MindbodyGateway.WriteOptions, ct), ct);

    private async Task<string> RecreateClient(string username, NewClientDetails? details, CancellationToken ct)
    {
        var tracked = await _db.StudioClients.FirstOrDefaultAsync(c => c.Username == username, ct);
        if (tracked is not null) { _db.StudioClients.Remove(tracked); await _db.SaveChangesAsync(ct); }
        var email = await EmailOf(username);
        var found = await FindDuplicate(email, details?.FirstName, details?.LastName, username, ct);
        if (found is not null)
        {
            _db.StudioClients.Add(new StudioClient { Username = username, State = StudioClient.Ready, MindbodyClientId = found, ClaimedAtUtc = _mb.Time.GetUtcNow().UtcDateTime });
            await _db.SaveChangesAsync(ct);
            return found;
        }
        return await EnsureClient(username, details, ct);
    }

    // ------------------------------------------------------------------ schedule reads

    private async Task<(List<VisitWithWaitlistInfo> Items, bool Truncated)> ReadSchedule(string clientId,
        DateTime from, DateTime to, CancellationToken ct)
    {
        var (items, truncated, _) = await ReadPages(
            (limit, offset) => Read(() => _mb.WithToken(token => _mb.Client.ClientApi.GetClientSchedule(
                new ClientReq.GetClientScheduleOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    RequestClientId = clientId,
                    RequestStartDate = QDate(from.Date),
                    RequestEndDate = QDate(to.Date),
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, MindbodyGateway.ReadOptions, ct), ct), ct),
            p => p.Visits, p => p.PaginationResponse?.TotalResults);
        return (items, truncated);
    }

    // ------------------------------------------------------------------ 3c. book an appointment

    public Task<BookingDto> BookAppointmentAsync(string username, AppointmentBookingBody body, CancellationToken aborted) =>
        Bounded(aborted, async ct =>
        {
            if (body.SessionTypeId is null) throw new StudioException(400, "'sessionTypeId' is required.");
            if (body.StartTime is null) throw new StudioException(400, "'startTime' is required (ISO-8601 with offset).");
            var clientId = await EnsureClient(username, body, ct);

            var zone = await _mb.GetSiteZoneAsync(ct);
            var type = await GetAppointmentType(body.SessionTypeId.Value, ct);
            var length = type.DefaultTimeLength ?? type.StaffTimeLength;
            if (length is null or <= 0)
                throw new StudioException(422, "This session type has no default length and cannot be booked online.");

            var startSite = TimeZoneInfo.ConvertTime(body.StartTime.Value, zone);
            var wall = startSite.DateTime;
            if (startSite <= TimeZoneInfo.ConvertTime(_mb.Time.GetUtcNow(), zone))
                throw new StudioException(409, "That start time has already passed.");
            var grid = await GetGrid(type.Id!.Value, ct);
            if (!grid.Contains(TimeOnly.FromDateTime(wall)))
                throw new StudioException(400, "That is not a start time the studio offers for this session type.");

            var candidates = await PickTrainers(type, wall, body, ct);
            var (staffId, locationId, resourceNeeded) = candidates[0];
            var endSite = TimeZoneInfo.ConvertTime(startSite.AddMinutes(length.Value), zone);
            var startUtc = startSite.UtcDateTime;
            var reference = string.Create(CultureInfo.InvariantCulture, $"{type.Id}@{startUtc.Ticks}");

            async Task<BookingDto?> Reread(Guid? claimId)
            {
                var day = wall.Date;
                var response = await Read(() => _mb.WithToken(token => _mb.Client.AppointmentApi.GetStaffAppointments(
                    new AppointmentReq.GetStaffAppointmentsOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = token,
                        RequestClientId = clientId,
                        RequestStartDate = QDate(day.AddDays(-1)),
                        RequestEndDate = QDate(day.AddDays(1)),
                        RequestLimit = PageSize,
                    }, MindbodyGateway.ReadOptions, ct), ct), ct);
                var match = response.Appointments?.FirstOrDefault(a =>
                    a.Id is not null && !IsCancelled(a) && a.ClientId == clientId &&
                    ((claimId is not null && a.PartnerExternalId == claimId.Value.ToString()) ||
                     (a.SessionTypeId == type.Id && a.StartDateTime?.DateTime == wall)));
                return match is null ? null
                    : new BookingDto(match.Id!.Value, StudioBooking.KindAppointment, null, type.Id, startSite, new DateTimeOffset(endSite.DateTime, endSite.Offset), false);
            }

            var (row, done) = await Claim(username, StudioBooking.KindAppointment, reference, c => Reread(null), ct);
            if (done is not null) return done;

            async Task<AddAppointmentResponse> Send(IReadOnlyList<int>? resources, long staff, int location) =>
                await _mb.WithToken(token => _mb.Client.AppointmentApi.AddAppointment(
                    new AppointmentReq.AddAppointmentOperationRequest
                    {
                        SiteId = _mb.SiteId,
                        Authorization = token,
                        Body = new AddAppointmentRequest
                        {
                            ClientId = clientId,
                            LocationId = location,
                            SessionTypeId = type.Id,
                            StaffId = staff,
                            // Mindbody reads the UTC clock of a body time as the studio's wall clock.
                            StartDateTime = new DateTimeOffset(wall, TimeSpan.Zero),
                            EndDateTime = new DateTimeOffset(endSite.DateTime, TimeSpan.Zero),
                            PartnerExternalId = row.ClaimId.ToString(),
                            ResourceIds = resources,
                        },
                    }, MindbodyGateway.WriteOptions, ct), ct);

            BookingDto ToBooking(AddAppointmentResponse r) =>
                r.Appointment?.Id is { } id
                    ? new BookingDto(id, StudioBooking.KindAppointment, null, type.Id, startSite, new DateTimeOffset(endSite.DateTime, endSite.Offset), false)
                    : throw new StudioException(502, "The studio system did not return the booking.");

            return await ExecuteWrite(row, async () => ToBooking(await Send(resourceNeeded, staffId, locationId)),
                () => Reread(row.ClaimId), async api =>
                {
                    var (code, message) = MindbodyGateway.ReadError(api);
                    if (message.Contains("resource", StringComparison.OrdinalIgnoreCase))
                    {
                        // REFUSAL REMEDY: a resource is required; take a free one and send once more.
                        var free = await FreeResource(type.Id!.Value, staffId, locationId, wall, ct);
                        return free is null ? null : ToBooking(await Send([free.Value], staffId, locationId));
                    }
                    if ((code?.Contains("ClientNotFound", StringComparison.OrdinalIgnoreCase) == true) ||
                        (message.Contains("client", StringComparison.OrdinalIgnoreCase) && message.Contains("not found", StringComparison.OrdinalIgnoreCase)))
                    {
                        // REFUSAL REMEDY: the client record is gone -> recreate/adopt, then send once more with the new id.
                        var fresh = await RecreateClient(username, body, ct);
                        clientId = fresh;
                        return ToBooking(await Send(resourceNeeded, staffId, locationId));
                    }
                    if (message.Contains("not available", StringComparison.OrdinalIgnoreCase))
                    {
                        // REFUSAL REMEDY: the trainer is busy at the provider; offer the time to the next free trainer, once each.
                        foreach (var next in candidates.Skip(1))
                        {
                            try { return ToBooking(await Send(next.Resources, next.StaffId, next.LocationId)); }
                            catch (ApiException busy) when (busy.StatusCode is >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError and not HttpStatusCode.Unauthorized) { }
                        }
                        throw new StudioException(409, body.StaffId is null ? "No trainer is free at that time." : "That trainer is not free at that time.");
                    }
                    return null;
                }, ct);
        });

    private static bool IsCancelled(Appointment a) =>
        a.Status == MindbodyPublicApi.Models.Enums.Status.Cancelled || a.Status == MindbodyPublicApi.Models.Enums.Status.LateCancelled;

    private async Task<List<(long StaffId, int LocationId, IReadOnlyList<int>? Resources)>> PickTrainers(SessionType type,
        DateTime wall, AppointmentBookingBody body, CancellationToken ct)
    {
        var (items, _, _) = await ReadPages(
            (limit, offset) => Read(() => _mb.WithToken(token => _mb.Client.AppointmentApi.GetBookableItems(
                new AppointmentReq.GetBookableItemsOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    RequestSessionTypeIds = [type.Id!.Value],
                    RequestStartDate = QDate(wall.Date),
                    RequestEndDate = QDate(wall.Date),
                    RequestStaffIds = body.StaffId is { } s ? [s] : null,
                    RequestLocationIds = body.LocationId is { } l ? [l] : null,
                    RequestIncludeResourceAvailability = type.ResourceRequired == true ? true : null,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, MindbodyGateway.ReadOptions, ct), ct), ct),
            p => p.Availabilities, p => p.PaginationResponse?.TotalResults);

        var found = new List<(long StaffId, int LocationId, IReadOnlyList<int>? Resources)>();
        foreach (var a in items)
        {
            if (a.Staff?.Id is null || a.Location?.Id is null || a.StartDateTime is null) continue;
            var s = a.StartDateTime.Value.DateTime;
            var lastStart = a.BookableEndDateTime?.DateTime ?? a.EndDateTime?.DateTime ?? s;
            if (wall < s || wall > lastStart) continue;
            IReadOnlyList<int>? resources = null;
            if (type.ResourceRequired == true)
            {
                var free = a.ResourceAvailabilities?.FirstOrDefault(r => r.ResourceId is not null &&
                    (r.StartDateTime is null || r.StartDateTime.Value.DateTime <= wall) &&
                    (r.EndDateTime is null || r.EndDateTime.Value.DateTime > wall));
                if (free?.ResourceId is null) continue;
                resources = [free.ResourceId.Value];
            }
            if (found.All(c => c.StaffId != a.Staff.Id.Value)) found.Add((a.Staff.Id.Value, a.Location.Id.Value, resources));
        }
        if (found.Count > 0) return found;
        throw new StudioException(409, body.StaffId is null
            ? "No trainer is free at that time."
            : "That trainer is not free at that time.");
    }

    private async Task<int?> FreeResource(int sessionTypeId, long staffId, int locationId, DateTime wall, CancellationToken ct)
    {
        var response = await Read(() => _mb.WithToken(token => _mb.Client.AppointmentApi.GetBookableItems(
            new AppointmentReq.GetBookableItemsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId],
                RequestStartDate = QDate(wall.Date),
                RequestEndDate = QDate(wall.Date),
                RequestStaffIds = [staffId],
                RequestLocationIds = [locationId],
                RequestIncludeResourceAvailability = true,
                RequestLimit = PageSize,
            }, MindbodyGateway.ReadOptions, ct), ct), ct);
        return response.Availabilities?
            .SelectMany(a => a.ResourceAvailabilities ?? [])
            .FirstOrDefault(r => r.ResourceId is not null &&
                                 (r.StartDateTime is null || r.StartDateTime.Value.DateTime <= wall) &&
                                 (r.EndDateTime is null || r.EndDateTime.Value.DateTime > wall))?.ResourceId;
    }

    // ------------------------------------------------------------------ 4a. cancel a class booking

    public Task CancelClassBookingAsync(string username, long bookingId, CancellationToken aborted) =>
        Bounded<bool>(aborted, async ct =>
        {
            var row = await FindClientRow(username, ct);
            var local = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Username == username &&
                b.Kind == StudioBooking.KindClass && b.MindbodyBookingId == bookingId, ct);
            if (row is not { State: StudioClient.Ready } || string.IsNullOrEmpty(row.MindbodyClientId))
                throw new StudioException(404, "You have no such booking.");
            var clientId = row.MindbodyClientId!;

            var today = SiteToday(await _mb.GetSiteZoneAsync(ct), _mb.Time);
            var (visits, truncated) = await ReadSchedule(clientId, today.AddDays(-366), today.AddDays(366), ct);
            var visit = visits.FirstOrDefault(v => v.Id == bookingId);
            if (visit is null)
            {
                if (local is { State: StudioBooking.Cancelled }) return true; // an app retry of a cancel that worked
                if (truncated) throw new StudioException(503, "Your bookings could not be checked completely; please try again.");
                throw new StudioException(404, "You have no such booking.");
            }
            if (visit.ClientId != clientId || visit.ClassId is null)
                throw new StudioException(404, "You have no such booking.");
            if (visit.LateCancelled == true)
            {
                await MarkCancelled(local, ct);
                return true;
            }

            try
            {
                await _mb.WithToken(token => _mb.Client.ClassApi.RemoveClientFromClass(new ClassReq.RemoveClientFromClassOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    Body = new RemoveClientFromClassRequest
                    {
                        ClientId = clientId,
                        ClassId = visit.ClassId.Value,
                        VisitId = checked((int)bookingId),
                    },
                }, MindbodyGateway.WriteOptions, ct), ct);
            }
            catch (SdkException ex)
            {
                // REFUSAL REMEDY / UNKNOWN OUTCOME: look at the schedule; a booking that is gone is a successful cancel.
                var after = await ReadSchedule(clientId, today.AddDays(-366), today.AddDays(366), ct);
                var still = after.Items.FirstOrDefault(v => v.Id == bookingId && v.LateCancelled != true);
                if (still is not null)
                {
                    if (ex is ApiException { StatusCode: >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError })
                        throw _mb.Translate(ex);
                    throw new StudioException(ex is SdkTimeoutException ? 504 : 503, "The studio system did not confirm the cancellation; please try again.", ex);
                }
            }
            await MarkCancelled(local, ct);
            _log.LogInformation("Class booking {BookingId} cancelled.", bookingId);
            return true;
        });

    private async Task MarkCancelled(StudioBooking? local, CancellationToken ct)
    {
        if (local is null) return;
        local.State = StudioBooking.Cancelled;
        local.ClaimId = Guid.NewGuid();
        await _db.SaveChangesAsync(ct);
    }

    // ------------------------------------------------------------------ 4b. cancel an appointment booking

    public Task CancelAppointmentBookingAsync(string username, long bookingId, CancellationToken aborted) =>
        Bounded<bool>(aborted, async ct =>
        {
            var row = await FindClientRow(username, ct);
            if (row is not { State: StudioClient.Ready } || string.IsNullOrEmpty(row.MindbodyClientId))
                throw new StudioException(404, "You have no such booking.");
            var clientId = row.MindbodyClientId!;
            var local = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Username == username &&
                b.Kind == StudioBooking.KindAppointment && b.MindbodyBookingId == bookingId, ct);
            var today = SiteToday(await _mb.GetSiteZoneAsync(ct), _mb.Time);

            async Task<Appointment?> Find() => (await Read(() => _mb.WithToken(token => _mb.Client.AppointmentApi.GetStaffAppointments(
                new AppointmentReq.GetStaffAppointmentsOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    RequestClientId = clientId,
                    RequestAppointmentIds = [checked((int)bookingId)],
                    RequestStartDate = QDate(today.AddDays(-366)),
                    RequestEndDate = QDate(today.AddDays(366)),
                    RequestLimit = PageSize,
                }, MindbodyGateway.ReadOptions, ct), ct), ct)).Appointments?.FirstOrDefault(a => a.Id == bookingId);

            var appt = await Find();
            if (appt is null || appt.ClientId != clientId)
            {
                if (local is { State: StudioBooking.Cancelled }) return true;
                throw new StudioException(404, "You have no such booking.");
            }
            if (IsCancelled(appt)) { await MarkCancelled(local, ct); return true; }

            try
            {
                await _mb.WithToken(token => _mb.Client.AppointmentApi.UpdateAppointment(new AppointmentReq.UpdateAppointmentOperationRequest
                {
                    SiteId = _mb.SiteId,
                    Authorization = token,
                    Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
                }, MindbodyGateway.WriteOptions, ct), ct);
            }
            catch (SdkException ex)
            {
                // REFUSAL REMEDY / UNKNOWN OUTCOME: re-read; an appointment that is already cancelled is a successful cancel.
                Appointment? after;
                try { after = await Find(); }
                catch (SdkException)
                {
                    throw new StudioException(ex is SdkTimeoutException ? 504 : 503, "The studio system did not confirm the cancellation; please try again.", ex);
                }
                // A cancelled appointment drops out of the schedule read, so "no longer listed" means cancelled.
                if (after is not null && !IsCancelled(after))
                {
                    if (ex is ApiException { StatusCode: >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError })
                        throw _mb.Translate(ex);
                    throw new StudioException(ex is SdkTimeoutException ? 504 : 503, "The studio system did not confirm the cancellation; please try again.", ex);
                }
            }
            await MarkCancelled(local, ct);
            _log.LogInformation("Appointment booking {BookingId} cancelled.", bookingId);
            return true;
        });
}
