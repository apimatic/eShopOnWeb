using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The studio features. Every write follows: claim (a row in our own database whose primary key refuses a second caller)
/// -> Mindbody call -> record the result. A lost connection never reports failure: the outcome is settled by re-reading Mindbody.
/// </summary>
public class StudioService
{
    public static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(25);
    private const int MaxClassRangeDays = 31;
    private const int MaxSlotRangeDays = 92;
    private const int MaxSlots = 10_000;
    private const int ClassLookupDays = 366;
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(30);

    private readonly AppIdentityDbContext _db;
    private readonly MindbodyGateway _gateway;
    private readonly StudioReads _reads;
    private readonly SiteClock _clock;
    private readonly MindbodySettings _settings;
    private readonly ILogger<StudioService> _logger;

    public StudioService(AppIdentityDbContext db, MindbodyGateway gateway, StudioReads reads, SiteClock clock, MindbodySettings settings, ILogger<StudioService> logger)
    {
        _db = db;
        _gateway = gateway;
        _reads = reads;
        _clock = clock;
        _settings = settings;
        _logger = logger;
    }

    /// <summary>One total budget for the whole request, linked to the caller's own cancellation.</summary>
    public async Task<T> BoundedAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(RequestBudget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw StudioException.Unavailable("The studio system took too long to answer; please try again.");
        }
    }

    // ---------------------------------------------------------------- F1 classes

    public async Task<StudioClassListResponse> ListClassesAsync(string? username, string? fromText, string? toText, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var today = await _clock.TodayAsync(ct);
        var (from, to) = ParseRange(fromText, toText, today, today.AddDays(7), MaxClassRangeDays);

        string? viewer = null;
        if (username != null)
        {
            viewer = (await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.Username == username && c.State == StudioClientStates.Ready, ct))?.MindbodyClientId;
        }

        var result = await _reads.GetClassesAsync(from, to, zone, viewer, null, shopperView: true, ct);
        var now = _clock.UtcNow;
        var list = new List<StudioClassDto>();
        foreach (var c in result.Items)
        {
            if (!TryTimes(c, zone, out var start, out var end)) continue;
            var day = DateOnly.FromDateTime(start.DateTime);
            if (day < from || day > to) continue;
            if (!IsAttendable(c, viewer != null, end, now)) continue;
            list.Add(ToDto(c, start, end));
        }
        list.Sort((a, b) => a.StartTime.CompareTo(b.StartTime));
        return new StudioClassListResponse(from.ToString("yyyy-MM-dd"), to.ToString("yyyy-MM-dd"), list, result.Truncated, result.TotalResults);
    }

    private static bool TryTimes(Class c, TimeZoneInfo zone, out DateTimeOffset start, out DateTimeOffset end)
    {
        start = end = default;
        if (c.StartDateTime is not { } s || c.EndDateTime is not { } e) return false;
        start = SiteClock.FromWire(s, zone);
        end = SiteClock.FromWire(e, zone);
        return true;
    }

    /// <summary>A class a shopper can attend: on the schedule, shown to clients, bookable online, not over and not full.</summary>
    private static bool IsAttendable(Class c, bool hasViewer, DateTimeOffset end, DateTimeOffset now)
    {
        if (c.Id == null || c.IsCanceled == true || c.Active != true) return false;
        if (end <= now) return false;
        if (c.WebCapacity is not > 0) return false;
        if (c.TotalBooked is { } booked && booked >= c.WebCapacity) return false;
        if (hasViewer && c.IsAvailable == false) return false;
        return true;
    }

    private static StudioClassDto ToDto(Class c, DateTimeOffset start, DateTimeOffset end) => new(
        c.Id!.Value,
        c.ClassDescription?.Name,
        c.ClassDescription?.Description,
        start, end,
        c.Location?.Id,
        c.Location?.Name,
        c.Staff?.DisplayName ?? c.Staff?.Name,
        c.WebCapacity is { } wc ? Math.Max(0, wc - (c.TotalBooked ?? 0)) : null,
        c.IsWaitlistAvailable == true);

    private static (DateOnly From, DateOnly To) ParseRange(string? fromText, string? toText, DateOnly defFrom, DateOnly defTo, int maxDays)
    {
        var from = fromText == null ? defFrom : ParseDate(fromText, "from");
        var to = toText == null ? (fromText == null ? defTo : from.AddDays(7)) : ParseDate(toText, "to");
        if (to < from) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber + 1 > maxDays) throw StudioException.BadRequest($"The range may cover at most {maxDays} days.");
        return (from, to);
    }

    private static DateOnly ParseDate(string text, string name)
    {
        // accept yyyy-MM-dd, or a full ISO date-time (its date part, as written)
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)) return DateOnly.FromDateTime(dto.DateTime);
        throw StudioException.BadRequest($"'{name}' must be a date such as 2026-12-31.");
    }

    // ---------------------------------------------------------------- F2 session times

    public async Task<StudioSlotListResponse> ListSlotsAsync(int? sessionTypeId, string? fromText, string? toText, CancellationToken ct)
    {
        if (sessionTypeId is not > 0) throw StudioException.BadRequest("'sessionTypeId' is required.");
        if (string.IsNullOrWhiteSpace(fromText) || string.IsNullOrWhiteSpace(toText)) throw StudioException.BadRequest("'from' and 'to' are required.");
        var from = ParseDate(fromText, "from");
        var to = ParseDate(toText, "to");
        if (to < from) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber + 1 > MaxSlotRangeDays) throw StudioException.BadRequest($"The range may cover at most {MaxSlotRangeDays} days.");

        var zone = await _clock.GetZoneAsync(ct);
        var st = await _reads.RequireAppointmentSessionTypeAsync(sessionTypeId.Value, ct);
        var grid = await _reads.GetSessionStartTimesAsync(sessionTypeId.Value, ct);
        var length = TimeSpan.FromMinutes(st.DefaultTimeLength!.Value);

        var slots = new List<StudioSlotDto>();
        var truncated = false;
        for (var day = from; day <= to && !truncated; day = day.AddDays(1))
        {
            foreach (var t in grid)
            {
                if (t >= TimeSpan.FromDays(1)) continue;
                var start = SiteClock.FromSiteLocal(day.ToDateTime(TimeOnly.MinValue).Add(t), zone);
                if (start == null) continue; // DST gap: that wall time does not exist
                if (slots.Count >= MaxSlots) { truncated = true; break; }
                slots.Add(new StudioSlotDto(start.Value, start.Value.Add(length)));
            }
        }
        return new StudioSlotListResponse(sessionTypeId.Value, from.ToString("yyyy-MM-dd"), to.ToString("yyyy-MM-dd"), slots, truncated);
    }

    // ---------------------------------------------------------------- F5 trainers

    public async Task<StudioTrainerListResponse> ListTrainersAsync(int? limit, int? offset, CancellationToken ct)
    {
        var lim = limit ?? 50;
        var off = offset ?? 0;
        if (lim is < 1 or > 100) throw StudioException.BadRequest("'limit' must be between 1 and 100.");
        if (off < 0) throw StudioException.BadRequest("'offset' must not be negative.");

        var r = await _gateway.CallAsync((c, token, opts) => c.StaffApi.GetStaff(new GetStaffOperationRequest
        {
            SiteId = _settings.SiteId, Authorization = token, RequestIncludeInactive = true, RequestLimit = lim, RequestOffset = off,
        }, opts, ct), ct, write: false);
        var members = r.StaffMembers ?? [];

        // Without the viewing permission Mindbody returns only the public fields (contact fields null). A page of system or
        // contact-less staff looks identical, so this is only logged, never turned into a refusal.
        if (members.Count > 0 && members.All(s => s.Email == null && s.MobilePhone == null && s.HomePhone == null && s.WorkPhone == null && s.Address == null && s.City == null && s.PostalCode == null))
        {
            _logger.LogWarning("GetStaff page without any contact details; if this persists the configured Mindbody user may lack permission to view them");
        }

        var dtos = members.Select(s => new StudioTrainerDto(
            s.Id, s.FirstName, s.LastName, s.DisplayName ?? s.Name, s.Email, s.MobilePhone, s.HomePhone, s.WorkPhone,
            s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.ImageUrl, s.Active, s.ClassTeacher, s.AppointmentInstructor)).ToList();
        var total = r.PaginationResponse?.TotalResults ?? (off + dtos.Count);
        return new StudioTrainerListResponse(dtos, lim, off, dtos.Count, total, off + dtos.Count < total);
    }

    // ---------------------------------------------------------------- F3a client

    private static string NewIdFor(string username)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(username.Trim().ToLowerInvariant()));
        return "es" + Convert.ToHexString(hash)[..24].ToLowerInvariant();
    }

    /// <summary>The caller's Mindbody client, created once from their eShop identity on first use.</summary>
    private async Task<string> EnsureClientAsync(string username, StudioProfile? profile, CancellationToken ct)
    {
        var existing = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.Username == username, ct);
        if (existing is { State: StudioClientStates.Ready, MindbodyClientId: { } readyId }) return readyId;

        var newId = existing?.NewId ?? NewIdFor(username);
        if (existing == null)
        {
            ValidateProfileShape(username, profile);
            await ValidateProfileAgainstStudioAsync(profile!, ct);
            // claim: the primary key refuses a second creator
            var claim = new StudioClient { Username = username, NewId = newId, State = StudioClientStates.Creating };
            _db.StudioClients.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (IsDuplicateKey(ex))
            {
                _db.Entry(claim).State = EntityState.Detached;
                return await ResumeClientAsync(username, profile, ct);
            }
            return await CreateClientCoreAsync(claim, profile!, ct);
        }
        return await ResumeClientAsync(username, profile, ct);
    }

    private async Task<string> ResumeClientAsync(string username, StudioProfile? profile, CancellationToken ct)
    {
        var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.Username == username, ct)
            ?? throw StudioException.Conflict("Your studio account is being set up; please try again.");
        if (row is { State: StudioClientStates.Ready, MindbodyClientId: { } id }) return id;

        // Creating: either another request is creating it, or an earlier attempt's outcome is unknown. Settle by re-reading.
        var found = await _reads.FindClientByIdAsync(row.NewId, ct);
        if (found?.Id != null) return await MarkClientReadyAsync(row, found.Id, ct);

        if (_clock.UtcNow - row.CreatedUtc < StaleClaim)
            throw StudioException.Conflict("Your studio account is being set up; please try again in a moment.");

        ValidateProfileShape(username, profile);
        await ValidateProfileAgainstStudioAsync(profile!, ct);
        row.CreatedUtc = _clock.UtcNow;
        row.Version++;
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { throw StudioException.Conflict("Your studio account is being set up; please try again in a moment."); }
        return await CreateClientCoreAsync(row, profile!, ct);
    }

    private async Task<string> CreateClientCoreAsync(StudioClient row, StudioProfile p, CancellationToken ct)
    {
        try
        {
            // a client we already created under this NewId (earlier attempt, or lost local state) is adopted, never duplicated
            var already = await _reads.FindClientByIdAsync(row.NewId, ct);
            if (already?.Id != null) return await MarkClientReadyAsync(row, already.Id, ct);

            var dob = DateOnly.ParseExact(p.DateOfBirth!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            var response = await _gateway.CallAsync((c, token, opts) => c.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = _settings.SiteId,
                Authorization = token,
                Body = new AddClientRequest
                {
                    FirstName = p.FirstName!.Trim(),
                    LastName = p.LastName!.Trim(),
                    Email = row.Username,
                    NewId = row.NewId,
                    AddressLine1 = p.StreetAddress!.Trim(),
                    City = p.City!.Trim(),
                    State = p.State!.Trim(),
                    PostalCode = p.PostalCode!.Trim(),
                    BirthDate = new DateTimeOffset(dob.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    MobilePhone = p.MobilePhone!.Trim(),
                    ReferredBy = p.ReferredBy,
                    HomeLocation = new Location { Id = p.HomeLocationId },
                    SendAccountEmails = true,
                    SendScheduleEmails = true,
                    SendPromotionalEmails = false,
                },
            }, opts, ct), ct, write: true);

            var id = response.Client?.Id;
            if (string.IsNullOrWhiteSpace(id))
            {
                var settled = await _reads.FindClientByIdAsync(row.NewId, ct);
                id = settled?.Id;
            }
            if (string.IsNullOrWhiteSpace(id)) throw StudioException.Unavailable("The studio system did not confirm your account; please try again.");
            return await MarkClientReadyAsync(row, id, ct);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            // The create may have landed. Re-read by the NewId we sent before saying anything.
            ClientWithSuspensionInfo? found = null;
            try { found = await _reads.FindClientByIdAsync(row.NewId, ct); }
            catch (StudioException) { /* still unknown: the claim stays Creating and the next request settles it */ }
            if (found?.Id != null) return await MarkClientReadyAsync(row, found.Id, ct);
            throw StudioException.Unavailable("The studio system did not confirm your account in time; please try again.", ex);
        }
        catch (StudioException)
        {
            // Definitive refusal: release the claim so the shopper can correct their details.
            _db.StudioClients.Remove(row);
            try { await _db.SaveChangesAsync(CancellationToken.None); } catch (DbUpdateException) { }
            throw;
        }
    }

    private async Task<string> MarkClientReadyAsync(StudioClient row, string mindbodyId, CancellationToken ct)
    {
        row.MindbodyClientId = mindbodyId;
        row.State = StudioClientStates.Ready;
        row.Version++;
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // a concurrent request linked the same client first: use what it recorded
            _db.Entry(row).State = EntityState.Detached;
            var linked = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.Username == row.Username, ct);
            if (linked is { State: StudioClientStates.Ready, MindbodyClientId: { } id }) return id;
            throw StudioException.Conflict("Your studio account is being set up; please try again in a moment.");
        }
        _logger.LogInformation("Studio client linked for {User}", row.Username);
        return mindbodyId;
    }

    private static void ValidateProfileShape(string username, StudioProfile? p)
    {
        if (!username.Contains('@')) throw StudioException.BadRequest("Your account has no email address, which the studio needs to create your client record.");
        var missing = new List<string>();
        if (p == null) p = new StudioProfile();
        void Need(string name, string? value) { if (string.IsNullOrWhiteSpace(value)) missing.Add(name); }
        Need("firstName", p.FirstName);
        Need("lastName", p.LastName);
        if (p.HomeLocationId is not > 0) missing.Add("homeLocationId");
        Need("streetAddress", p.StreetAddress);
        Need("city", p.City);
        Need("state", p.State);
        Need("postalCode", p.PostalCode);
        Need("dateOfBirth", p.DateOfBirth);
        Need("mobilePhone", p.MobilePhone);
        Need("referredBy", p.ReferredBy);
        if (missing.Count > 0)
            throw StudioException.BadRequest("Your first booking must include: " + string.Join(", ", missing) + ".");
        if (!DateOnly.TryParseExact(p.DateOfBirth, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dob) || dob > DateOnly.FromDateTime(DateTime.UtcNow))
            throw StudioException.BadRequest("'dateOfBirth' must be a past date such as 1990-04-23.");
    }

    private async Task ValidateProfileAgainstStudioAsync(StudioProfile p, CancellationToken ct)
    {
        var locations = await _reads.GetLocationsAsync(ct);
        if (!locations.Any(l => l.Id == p.HomeLocationId))
            throw StudioException.BadRequest($"Location {p.HomeLocationId} is not one of the studio's locations.");
        var referrals = await _reads.GetReferralTypesAsync(ct);
        if (!referrals.Contains(p.ReferredBy!, StringComparer.OrdinalIgnoreCase))
            throw StudioException.BadRequest("'referredBy' must be one of: " + string.Join(", ", referrals) + ".");
        // use the studio's own spelling
        p.ReferredBy = referrals.First(r => string.Equals(r, p.ReferredBy, StringComparison.OrdinalIgnoreCase));

        var required = await _reads.GetRequiredClientFieldsAsync(ct);
        var supplied = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone", "ReferredBy", "HomeLocation",
        };
        var unmet = required.Where(r => !supplied.Contains(r)).ToList();
        if (unmet.Count > 0)
            throw StudioException.Unprocessable("The studio requires client details this app does not collect: " + string.Join(", ", unmet) + ".");
        if (await _reads.HasRequiredClientIndexesAsync(ct))
            throw StudioException.Unprocessable("The studio requires client details this app does not collect (client indexes).");
    }

    // ---------------------------------------------------------------- claims

    /// <summary>A second claim on the same primary key. SQL Server raises DbUpdateException; the in-memory provider an ArgumentException.</summary>
    private static bool IsDuplicateKey(Exception ex) => ex is DbUpdateException or ArgumentException;

    private enum ClaimResult { Won, Replay }

    private async Task<(StudioBooking Row, ClaimResult Result)> ClaimBookingAsync(
        string kind, string username, string targetKey, StudioBooking template, Func<StudioBooking, CancellationToken, Task<long?>> settleFound, CancellationToken ct, bool retryIfReleased = true)
    {
        var row = template;
        row.Kind = kind; row.Username = username; row.TargetKey = targetKey; row.State = StudioBookingStates.Booking; row.UpdatedUtc = _clock.UtcNow;
        _db.StudioBookings.Add(row);
        try
        {
            await _db.SaveChangesAsync(ct);
            return (row, ClaimResult.Won);
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            _db.Entry(row).State = EntityState.Detached;
        }

        var existing = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Kind == kind && b.Username == username && b.TargetKey == targetKey, ct);
        if (existing == null)
        {
            // the holder released its claim between our insert and our read
            if (retryIfReleased) return await ClaimBookingAsync(kind, username, targetKey, template, settleFound, ct, retryIfReleased: false);
            throw StudioException.Conflict("Your booking is being processed; please try again in a moment.");
        }
        if (existing.State == StudioBookingStates.Booked) return (existing, ClaimResult.Replay);

        var inFlight = existing.State is StudioBookingStates.Booking or StudioBookingStates.Cancelling;
        var young = _clock.UtcNow - existing.UpdatedUtc < StaleClaim;
        if (inFlight && young)
        {
            // another request is carrying this out right now: wait a little for its result and give the caller that same result
            var finished = await WaitForOutcomeAsync(kind, username, targetKey, ct);
            if (finished != null) return (finished, ClaimResult.Replay);
            if (retryIfReleased) return await ClaimBookingAsync(kind, username, targetKey, template, settleFound, ct, retryIfReleased: false);
            throw StudioException.Conflict("Your booking is being processed; please try again in a moment.");
        }

        var tracked = await _db.StudioBookings.FirstAsync(b => b.Kind == kind && b.Username == username && b.TargetKey == targetKey, ct);
        if (inFlight && tracked.State == StudioBookingStates.Booking)
        {
            // an earlier attempt whose outcome we never learned: settle by re-reading Mindbody
            var id = await settleFound(tracked, ct);
            if (id != null)
            {
                tracked.State = StudioBookingStates.Booked; tracked.BookingId = id; tracked.Version++; tracked.UpdatedUtc = _clock.UtcNow;
                try { await _db.SaveChangesAsync(ct); }
                catch (DbUpdateConcurrencyException) { _db.Entry(tracked).State = EntityState.Detached; }
                var done = await _db.StudioBookings.AsNoTracking().FirstAsync(b => b.Kind == kind && b.Username == username && b.TargetKey == targetKey, ct);
                return (done, ClaimResult.Replay);
            }
        }

        // Cancelled (or a stale claim that Mindbody has no record of): take the claim over with a version check
        tracked.State = StudioBookingStates.Booking;
        tracked.BookingId = null;
        tracked.StartUtc = template.StartUtc; tracked.EndUtc = template.EndUtc;
        tracked.ClassId = template.ClassId; tracked.SessionTypeId = template.SessionTypeId; tracked.LocationId = template.LocationId; tracked.StaffId = template.StaffId;
        tracked.MindbodyClientId = template.MindbodyClientId; tracked.CreatedBy = template.CreatedBy;
        tracked.UpdatedUtc = _clock.UtcNow; tracked.Version++;
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { throw StudioException.Conflict("Your booking is being processed; please try again in a moment."); }
        return (tracked, ClaimResult.Won);
    }

    private async Task<StudioBooking?> WaitForOutcomeAsync(string kind, string username, string targetKey, CancellationToken ct)
    {
        for (var i = 0; i < 16; i++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
            var row = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Kind == kind && b.Username == username && b.TargetKey == targetKey, ct);
            if (row is { State: StudioBookingStates.Booked }) return row;
            if (row == null || row.State is StudioBookingStates.Cancelled) return null; // the first attempt failed and released its claim
        }
        return null;
    }

    private async Task ReleaseAsync(StudioBooking row)
    {
        _db.StudioBookings.Remove(row);
        try { await _db.SaveChangesAsync(CancellationToken.None); }
        catch (DbUpdateException ex) { _logger.LogWarning(ex, "Could not release a booking claim"); }
    }

    private async Task<StudioBookingResponse> FinishBookingAsync(StudioBooking row, long bookingId, DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        row.BookingId = bookingId; row.State = StudioBookingStates.Booked; row.StartUtc = start; row.EndUtc = end; row.UpdatedUtc = _clock.UtcNow; row.Version++;
        await _db.SaveChangesAsync(ct);
        return ToResponse(row, await _clock.GetZoneAsync(ct));
    }

    private static StudioBookingResponse ToResponse(StudioBooking row, TimeZoneInfo zone) => new(
        row.Kind, row.BookingId ?? 0, row.State == StudioBookingStates.Booked ? "booked" : row.State.ToLowerInvariant(),
        SiteClock.ToSite(row.StartUtc, zone), SiteClock.ToSite(row.EndUtc, zone), row.ClassId, row.SessionTypeId, row.LocationId, row.StaffId);

    // ---------------------------------------------------------------- F3b / F6 class booking

    public Task<StudioBookingResponse> BookClassAsync(string username, BookClassRequest request, CancellationToken ct) =>
        BookClassCoreAsync(username, request, request.ClassId, shopperView: true, createdBy: null, ct);

    public async Task<StudioBookingResponse> AdminBookClassAsync(string admin, AdminBookClassRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Shopper)) throw StudioException.BadRequest("'shopper' is required.");
        var shopper = request.Shopper.Trim();
        var client = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.Username == shopper, ct);
        if (client == null) throw StudioException.NotFound($"'{shopper}' is not a studio client; they must make their first booking themselves.");
        if (client.State != StudioClientStates.Ready) throw StudioException.Conflict($"'{shopper}' is still being set up as a studio client.");
        return await BookClassCoreAsync(client.Username, null, request.ClassId, shopperView: false, createdBy: admin, ct);
    }

    private async Task<StudioBookingResponse> BookClassCoreAsync(string username, StudioProfile? profile, int? classId, bool shopperView, string? createdBy, CancellationToken ct)
    {
        if (classId is not > 0) throw StudioException.BadRequest("'classId' is required.");
        var zone = await _clock.GetZoneAsync(ct);
        var today = await _clock.TodayAsync(ct);

        // replay of an already completed booking needs no Mindbody lookup at all
        var classKey = classId.Value.ToString(CultureInfo.InvariantCulture);
        var done = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Kind == "class" && b.Username == username && b.TargetKey == classKey, ct);
        if (done is { State: StudioBookingStates.Booked }) return ToResponse(done, zone);

        // the class must be one this application offers
        var found = await _reads.GetClassesAsync(today, today.AddDays(ClassLookupDays), zone, null, [classId.Value], shopperView, ct);
        var cls = found.Items.FirstOrDefault(c => c.Id == classId)
            ?? throw StudioException.NotFound($"Class {classId} is not on the studio's schedule.");
        if (!TryTimes(cls, zone, out var start, out var end)) throw StudioException.Unprocessable("The class has no schedule time.");
        var now = _clock.UtcNow;
        if (cls.IsCanceled == true) throw StudioException.Conflict("That class has been cancelled.");
        if (end <= now) throw StudioException.Conflict("That class is over.");
        if (shopperView && !IsAttendable(cls, false, end, now)) throw StudioException.NotFound($"Class {classId} is not open for booking.");
        var cap = shopperView ? cls.WebCapacity : cls.MaxCapacity;
        if (cap is { } capacity && (cls.TotalBooked ?? 0) >= capacity) throw StudioException.Conflict("That class is full.");

        var clientId = await EnsureClientAsync(username, profile, ct);
        var key = classKey;
        var template = new StudioBooking
        {
            MindbodyClientId = clientId, ClassId = classId, LocationId = cls.Location?.Id, StartUtc = start, EndUtc = end, CreatedBy = createdBy,
        };
        var (row, result) = await ClaimBookingAsync("class", username, key, template, async (b, token) => (await FindClassVisitAsync(b, zone, token))?.Id, ct);
        if (result == ClaimResult.Replay) return ToResponse(row, zone);

        try
        {
            var response = await _gateway.CallAsync((c, token, opts) => c.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
            {
                SiteId = _settings.SiteId,
                Authorization = token,
                Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId.Value },
            }, opts, ct), ct, write: true);
            var visitId = response.Visit?.Id;
            if (visitId == null)
            {
                visitId = (await FindClassVisitAsync(row, zone, ct))?.Id;
            }
            if (visitId == null) throw new StudioException(503, "The studio system did not confirm the booking; please try again.") { OutcomeUnknown = true };
            return await FinishBookingAsync(row, visitId.Value, start, end, ct);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            return await SettleBookingAsync(row, ex, () => FindClassVisitAsync(row, zone, ct), start, end, zone, ct);
        }
        catch (StudioException)
        {
            await ReleaseAsync(row);
            throw;
        }
    }

    private async Task<Visit?> FindClassVisitAsync(StudioBooking b, TimeZoneInfo zone, CancellationToken ct)
    {
        var visits = await _reads.GetVisitsAsync(b.MindbodyClientId, b.StartUtc, zone, ct);
        return visits.FirstOrDefault(v => v.ClassId == b.ClassId && v.Id != null && !StudioReads.IsCancelledVisit(v));
    }

    /// <summary>After a write whose outcome is unknown: re-read. Found -> it succeeded. Not found -> it did not; release. Cannot read -> keep the claim for the next attempt.</summary>
    private async Task<StudioBookingResponse> SettleBookingAsync(StudioBooking row, StudioException original, Func<Task<Visit?>> findVisit, DateTimeOffset start, DateTimeOffset end, TimeZoneInfo zone, CancellationToken ct)
    {
        try
        {
            var visit = await findVisit();
            if (visit?.Id is { } id)
            {
                _logger.LogWarning("Booking outcome was unknown; the re-read found it");
                return await FinishBookingAsync(row, id, start, end, ct);
            }
        }
        catch (StudioException)
        {
            throw StudioException.Unavailable("The studio system did not confirm the booking; please try again.", original);
        }
        await ReleaseAsync(row);
        throw StudioException.Unavailable("The studio system did not complete the booking; please try again.", original);
    }

    // ---------------------------------------------------------------- F3c appointment booking

    public async Task<StudioBookingResponse> BookAppointmentAsync(string username, BookAppointmentRequest request, CancellationToken ct)
    {
        if (request.SessionTypeId is not > 0) throw StudioException.BadRequest("'sessionTypeId' is required.");
        if (request.LocationId is not > 0) throw StudioException.BadRequest("'locationId' is required.");
        if (request.StartTime is not { } startTime) throw StudioException.BadRequest("'startTime' is required (ISO-8601 with UTC offset).");

        var zone = await _clock.GetZoneAsync(ct);
        var st = await _reads.RequireAppointmentSessionTypeAsync(request.SessionTypeId.Value, ct);
        var length = TimeSpan.FromMinutes(st.DefaultTimeLength!.Value);
        var startSite = SiteClock.ToSite(startTime, zone);
        var wall = startSite.DateTime;
        var startInstant = SiteClock.FromSiteLocal(wall, zone) ?? throw StudioException.BadRequest("That start time does not exist at the studio.");
        if (startInstant <= _clock.UtcNow) throw StudioException.Conflict("That time has already passed.");

        // a retry of a request we already carried out (or that is still unsettled) must land on the same booking, whichever trainer is free now
        var earlier = await _db.StudioBookings.AsNoTracking()
            .Where(b => b.Kind == "appointment" && b.Username == username && b.SessionTypeId == st.Id && b.StartUtc == startInstant && b.State != StudioBookingStates.Cancelled)
            .FirstOrDefaultAsync(ct);
        if (earlier is { State: StudioBookingStates.Booked }) return ToResponse(earlier, zone);

        // the start must be one the studio offers: on the session type's grid and inside a trainer's availability
        var grid = await _reads.GetSessionStartTimesAsync(st.Id!.Value, ct);
        if (!grid.Contains(wall.TimeOfDay)) throw StudioException.BadRequest("That is not a start time for this session type.");
        var items = await _reads.GetBookableItemsAsync(st.Id!.Value, request.LocationId.Value, DateOnly.FromDateTime(wall), zone, ct);
        var match = items.FirstOrDefault(a =>
            a.StartDateTime is { } s && s.DateTime <= wall &&
            (a.BookableEndDateTime ?? a.EndDateTime) is { } e && wall <= e.DateTime &&
            a.Staff?.Id != null &&
            (request.StaffId == null || a.Staff.Id == request.StaffId));
        if (match == null) throw StudioException.Conflict("No trainer is free at that time.");
        var staffId = earlier?.StaffId ?? match.Staff!.Id!.Value; // an unsettled earlier attempt keeps its trainer, so it is the same claim

        var clientId = await EnsureClientAsync(username, request, ct);
        var end = startInstant.Add(length);
        var key = $"{st.Id}:{staffId}:{startInstant.UtcTicks}";
        var template = new StudioBooking
        {
            MindbodyClientId = clientId, SessionTypeId = st.Id, LocationId = request.LocationId, StaffId = staffId, StartUtc = startInstant, EndUtc = end,
        };
        var (row, result) = await ClaimBookingAsync("appointment", username, key, template, async (b, token) => (await FindAppointmentAsync(b, zone, token))?.Id, ct);
        if (result == ClaimResult.Replay) return ToResponse(row, zone);

        try
        {
            var response = await _gateway.CallAsync((c, token, opts) => c.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
            {
                SiteId = _settings.SiteId,
                Authorization = token,
                Body = new AddAppointmentRequest
                {
                    ClientId = clientId,
                    LocationId = request.LocationId.Value,
                    SessionTypeId = st.Id,
                    StaffId = staffId,
                    StartDateTime = SiteClock.ForRequest(wall), // studio wall time, see SiteClock.ForRequest
                },
            }, opts, ct), ct, write: true);
            var id = response.Appointment?.Id ?? (await FindAppointmentAsync(row, zone, ct))?.Id;
            if (id == null) throw new StudioException(503, "The studio system did not confirm the booking; please try again.") { OutcomeUnknown = true };
            return await FinishBookingAsync(row, id.Value, startInstant, end, ct);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            try
            {
                var found = await FindAppointmentAsync(row, zone, ct);
                if (found?.Id is { } id) return await FinishBookingAsync(row, id, startInstant, end, ct);
            }
            catch (StudioException)
            {
                throw StudioException.Unavailable("The studio system did not confirm the booking; please try again.", ex);
            }
            await ReleaseAsync(row);
            throw StudioException.Unavailable("The studio system did not complete the booking; please try again.", ex);
        }
        catch (StudioException)
        {
            await ReleaseAsync(row);
            throw;
        }
    }

    private async Task<Appointment?> FindAppointmentAsync(StudioBooking b, TimeZoneInfo zone, CancellationToken ct)
    {
        var list = await _reads.GetAppointmentsAsync(b.MindbodyClientId, b.StartUtc, zone, ct);
        var wallStart = SiteClock.ToSite(b.StartUtc, zone).DateTime;
        return list.FirstOrDefault(a => a.Id != null && a.SessionTypeId == b.SessionTypeId && a.StartDateTime?.DateTime == wallStart && !StudioReads.IsCancelledAppointment(a));
    }

    // ---------------------------------------------------------------- F4 cancel

    public Task<StudioBookingResponse> CancelClassBookingAsync(string username, long bookingId, CancellationToken ct) =>
        CancelAsync("class", username, bookingId, ct);

    public Task<StudioBookingResponse> CancelAppointmentBookingAsync(string username, long bookingId, CancellationToken ct) =>
        CancelAsync("appointment", username, bookingId, ct);

    private async Task<StudioBookingResponse> CancelAsync(string kind, string username, long bookingId, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        // only the caller's own bookings; anything else looks like it does not exist
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Kind == kind && b.Username == username && b.BookingId == bookingId, ct)
            ?? throw StudioException.NotFound("Booking not found.");
        if (row.State == StudioBookingStates.Cancelled) return ToResponse(row, zone);

        if (row.State == StudioBookingStates.Cancelling && await IsGoneAsync(row, zone, ct))
        {
            return await FinishCancelAsync(row, zone, ct);
        }

        var previous = row.State;
        row.State = StudioBookingStates.Cancelling; row.UpdatedUtc = _clock.UtcNow; row.Version++;
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException)
        {
            throw StudioException.Conflict("This booking is already being cancelled; please try again in a moment.");
        }

        try
        {
            if (kind == "class")
            {
                await _gateway.CallAsync((c, token, opts) => c.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                {
                    SiteId = _settings.SiteId,
                    Authorization = token,
                    Body = new RemoveClientFromClassRequest { ClassId = row.ClassId!.Value, ClientId = row.MindbodyClientId, VisitId = checked((int)bookingId) },
                }, opts, ct), ct, write: true);
            }
            else
            {
                await _gateway.CallAsync((c, token, opts) => c.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                {
                    SiteId = _settings.SiteId,
                    Authorization = token,
                    Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
                }, opts, ct), ct, write: true);
            }
            return await FinishCancelAsync(row, zone, ct);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            try
            {
                if (await IsGoneAsync(row, zone, ct)) return await FinishCancelAsync(row, zone, ct);
                await RestoreAsync(row, previous);
            }
            catch (StudioException)
            {
                // cannot tell: stays Cancelling; the next attempt re-reads before doing anything
            }
            throw StudioException.Unavailable("The studio system did not confirm the cancellation; please try again.", ex);
        }
        catch (StudioException)
        {
            await RestoreAsync(row, previous);
            throw;
        }
    }

    private async Task RestoreAsync(StudioBooking row, string previous)
    {
        row.State = previous == StudioBookingStates.Cancelling ? StudioBookingStates.Booked : previous;
        row.Version++;
        try { await _db.SaveChangesAsync(CancellationToken.None); }
        catch (DbUpdateException ex) { _logger.LogWarning(ex, "Could not restore booking state after a refused cancellation"); }
    }

    private async Task<bool> IsGoneAsync(StudioBooking row, TimeZoneInfo zone, CancellationToken ct)
    {
        if (row.Kind == "class")
        {
            var visits = await _reads.GetVisitsAsync(row.MindbodyClientId, row.StartUtc, zone, ct);
            var v = visits.FirstOrDefault(x => x.Id == row.BookingId);
            return v == null || StudioReads.IsCancelledVisit(v);
        }
        var appts = await _reads.GetAppointmentsAsync(row.MindbodyClientId, row.StartUtc, zone, ct);
        var a = appts.FirstOrDefault(x => x.Id == row.BookingId);
        return a == null || StudioReads.IsCancelledAppointment(a);
    }

    private async Task<StudioBookingResponse> FinishCancelAsync(StudioBooking row, TimeZoneInfo zone, CancellationToken ct)
    {
        row.State = StudioBookingStates.Cancelled; row.UpdatedUtc = _clock.UtcNow; row.Version++;
        await _db.SaveChangesAsync(ct);
        return ToResponse(row, zone);
    }
}
