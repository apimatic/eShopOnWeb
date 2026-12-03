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
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Studio bookings on top of Mindbody. Every write follows the same order: claim (a row in our own
/// database whose key is derived from what is being booked) -> call Mindbody -> record the result.
/// </summary>
public class StudioService
{
    private const int MaxRangeDays = 92;
    private const int PageSize = 100;
    private const int MaxPages = 20;
    private static readonly TimeSpan ClaimStale = TimeSpan.FromSeconds(12);

    private readonly MindbodyGateway _mb;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway mb, CatalogContext db, UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _mb = mb;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // ------------------------------------------------------------------ time helpers

    private static DateTimeOffset AtSite(DateTime wall, TimeZoneInfo tz)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, tz.GetUtcOffset(wall));
    }

    /// <summary>Mindbody reports class and session times as the studio's wall clock; the parsed offset is not trusted.</summary>
    private static DateTimeOffset AtSite(DateTimeOffset parsed, TimeZoneInfo tz) => AtSite(parsed.DateTime, tz);

    /// <summary>A query date for Mindbody (it compares the date only).</summary>
    private static DateTimeOffset QueryDate(DateOnly d, TimeZoneInfo tz) => AtSite(d.ToDateTime(TimeOnly.MinValue), tz);

    private static DateOnly TodayAtSite(TimeZoneInfo tz) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz).DateTime);

    private static void CheckRange(DateOnly from, DateOnly to)
    {
        if (to < from) throw new StudioException(400, "'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber > MaxRangeDays)
            throw new StudioException(400, $"The range may not be longer than {MaxRangeDays} days.");
    }

    // ------------------------------------------------------------------ 1. classes

    public async Task<StudioClassListResponse> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var tz = await _mb.GetSiteZoneAsync(ct);
        var today = TodayAtSite(tz);
        var start = from ?? today;
        var end = to ?? (from.HasValue ? start.AddDays(7) : today.AddDays(7));
        CheckRange(start, end);

        var all = new List<Class>();
        var truncated = await ReadPagesAsync(async (offset, c) =>
        {
            var page = await _mb.ReadAsync(ctx => _mb.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = ctx.SiteId,
                Authorization = ctx.Token,
                RequestStartDateTime = QueryDate(start, tz),
                RequestEndDateTime = QueryDate(end, tz),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, ctx.Options, c), c);
            all.AddRange(page.Classes ?? []);
            return (page.PaginationResponse?.PageSize ?? 0, page.PaginationResponse?.TotalResults ?? 0);
        }, ct);

        var now = DateTimeOffset.UtcNow;
        var result = new StudioClassListResponse { Truncated = truncated };
        foreach (var c in all)
        {
            if (!IsAttendable(c, tz, now, out _)) continue;
            var day = DateOnly.FromDateTime(AtSite(c.StartDateTime!.Value, tz).DateTime);
            if (day < start || day > end) continue; // Mindbody filters by date only; keep to the requested days
            result.Classes.Add(ToDto(c, tz));
        }
        result.Classes = result.Classes.OrderBy(c => c.StartTime).ThenBy(c => c.Id).ToList();
        return result;
    }

    private static bool IsAttendable(Class c, TimeZoneInfo tz, DateTimeOffset now, out string reason)
    {
        reason = string.Empty;
        if (c.Id == null || c.StartDateTime == null || c.EndDateTime == null) { reason = "The class is not bookable."; return false; }
        if (c.IsCanceled == true) { reason = "The class has been cancelled."; return false; }
        if (c.Active == false) { reason = "The class is not open for booking."; return false; }
        if (AtSite(c.StartDateTime.Value, tz) < now) { reason = "The class has already started."; return false; }
        if (c.IsAvailable == false) { reason = "The class is not open for booking."; return false; }
        if (c.MaxCapacity is > 0 && c.TotalBooked >= c.MaxCapacity) { reason = "The class is full."; return false; }
        if (c.WebCapacity is > 0 && c.WebBooked >= c.WebCapacity) { reason = "The class is full for online booking."; return false; }
        return true;
    }

    private static StudioClassDto ToDto(Class c, TimeZoneInfo tz)
    {
        int? left = null;
        if (c.WebCapacity is > 0 && c.WebBooked != null) left = c.WebCapacity - c.WebBooked;
        else if (c.MaxCapacity is > 0 && c.TotalBooked != null) left = c.MaxCapacity - c.TotalBooked;
        return new StudioClassDto
        {
            Id = c.Id!.Value,
            Name = c.ClassDescription?.Name,
            Description = c.ClassDescription?.Description,
            StartTime = AtSite(c.StartDateTime!.Value, tz),
            EndTime = AtSite(c.EndDateTime!.Value, tz),
            LocationId = c.Location?.Id,
            LocationName = c.Location?.Name,
            TrainerId = c.Staff?.Id,
            TrainerName = c.Staff?.Name ?? c.Staff?.DisplayName,
            SpotsLeft = left,
        };
    }

    /// <summary>Walks Mindbody's pages; true when it stopped before the end.</summary>
    private static async Task<bool> ReadPagesAsync(Func<int, CancellationToken, Task<(int PageSize, int Total)>> readPage, CancellationToken ct)
    {
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var (size, total) = await readPage(offset, ct);
            if (size <= 0) return false;
            offset += size;
            if (offset >= total) return false;
        }
        return true;
    }

    // ------------------------------------------------------------------ 2. session times

    private async Task<List<SessionType>> GetSessionTypesAsync(CancellationToken ct)
    {
        return await _mb.CachedAsync("sessiontypes", async c =>
        {
            var list = new List<SessionType>();
            await ReadPagesAsync(async (offset, c2) =>
            {
                var r = await _mb.ReadAsync(ctx => _mb.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
                {
                    SiteId = ctx.SiteId,
                    Authorization = ctx.Token,
                    RequestOnlineOnly = true,
                    RequestLimit = PageSize,
                    RequestOffset = offset,
                }, ctx.Options, c2), c2);
                list.AddRange(r.SessionTypes ?? []);
                return (r.PaginationResponse?.PageSize ?? 0, r.PaginationResponse?.TotalResults ?? 0);
            }, c);
            return list;
        }, ct);
    }

    private async Task<SessionType> GetAppointmentSessionTypeAsync(int id, CancellationToken ct)
    {
        var st = (await GetSessionTypesAsync(ct)).FirstOrDefault(s => s.Id == id);
        if (st == null || st.Type?.Value != "Appointment")
            throw new StudioException(404, $"Session type {id} is not a one-to-one session the studio offers.");
        return st;
    }

    private async Task<List<TimeOnly>> GetSessionGridAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await _mb.ReadAsync(ctx => _mb.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = ctx.SiteId,
            Authorization = ctx.Token,
            RequestSessionTypeIds = new[] { sessionTypeId },
        }, ctx.Options, ct), ct);
        var times = r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                    ?? r.ActiveSessionTimes ?? [];
        var grid = new List<TimeOnly>();
        foreach (var t in times)
        {
            if (TimeOnly.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)) grid.Add(parsed);
        }
        grid.Sort();
        return grid;
    }

    public async Task<StudioSlotListResponse> ListSlotsAsync(int? sessionTypeId, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        if (sessionTypeId == null) throw new StudioException(400, "'sessionTypeId' is required.");
        var tz = await _mb.GetSiteZoneAsync(ct);
        var today = TodayAtSite(tz);
        var start = from ?? today;
        var end = to ?? start;
        CheckRange(start, end);

        var st = await GetAppointmentSessionTypeAsync(sessionTypeId.Value, ct);
        var length = st.DefaultTimeLength is > 0 ? st.DefaultTimeLength.Value : 60;
        var grid = await GetSessionGridAsync(sessionTypeId.Value, ct);

        var now = DateTimeOffset.UtcNow;
        var response = new StudioSlotListResponse();
        for (var day = start; day <= end; day = day.AddDays(1))
        {
            foreach (var t in grid)
            {
                var wall = day.ToDateTime(t);
                if (tz.IsInvalidTime(wall)) continue; // skipped by a clock change
                var startAt = AtSite(wall, tz);
                if (startAt < now) continue;
                response.Slots.Add(new StudioSlotDto
                {
                    SessionTypeId = sessionTypeId.Value,
                    StartTime = startAt,
                    EndTime = AtSite(wall.AddMinutes(length), tz),
                });
            }
        }
        return response;
    }

    // ------------------------------------------------------------------ studio client

    private static string NewIdFor(string username)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(username.ToLowerInvariant()));
        return "eshop" + Convert.ToHexString(hash)[..32].ToLowerInvariant();
    }

    private async Task<StudioClient?> FindClientRowAsync(string username, CancellationToken ct) =>
        await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.Username == username, ct);

    /// <summary>The studio client of an eShop identity, created at Mindbody exactly once.</summary>
    private async Task<StudioClient> EnsureClientAsync(string username, StudioClientDetails? details, CancellationToken ct)
    {
        var row = await FindClientRowAsync(username, ct);
        if (row is { State: StudioClient.CREATED }) return row;

        var user = await _users.FindByNameAsync(username);
        if (user == null) throw new StudioException(404, $"Shopper '{username}' does not exist.");

        // Look at Mindbody first: a previous attempt may have created the client and died before recording it.
        var newId = NewIdFor(username);
        var existing = await FindMindbodyClientAsync(newId, ct);
        if (existing != null) return await SettleClientAsync(username, newId, existing, row?.HomeLocationId ?? details?.HomeLocationId ?? 0, ct);

        if (details == null)
            throw new StudioException(400, "This is the shopper's first booking: 'client' details (first name, last name, address line, city, state, postal code, birth date, mobile phone, how they heard of the studio and home location) are required.");
        var valid = await ValidateDetailsAsync(details, ct);

        // claim: the primary key (the user name) refuses a second claim
        if (row == null)
        {
            _db.ChangeTracker.Clear();
            _db.StudioClients.Add(new StudioClient { Username = username, NewId = newId, State = StudioClient.CLAIMED, HomeLocationId = valid.HomeLocation });
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (IsStoreConflict(ex))
            {
                // another request claimed it first; Mindbody refuses a reused NewId, so we can proceed safely
                _db.ChangeTracker.Clear();
                _logger.LogInformation("Studio client claim for {User} was taken by a concurrent request", username);
            }
        }

        string? clientId;
        try
        {
            var created = await _mb.WriteAsync(ctx => _mb.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = ctx.SiteId,
                Authorization = ctx.Token,
                Body = new AddClientRequest
                {
                    FirstName = valid.FirstName,
                    LastName = valid.LastName,
                    Email = user.Email,
                    AddressLine1 = valid.Address,
                    City = valid.City,
                    State = valid.State,
                    PostalCode = valid.PostalCode,
                    BirthDate = new DateTimeOffset(valid.BirthDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    MobilePhone = valid.Mobile,
                    ReferredBy = valid.Referral,
                    HomeLocation = new Location { Id = valid.HomeLocation },
                    NewId = newId,
                },
            }, ctx.Options, ct), ct);
            clientId = created.Client?.Id;
            if (created.Errors is { Count: > 0 })
                _logger.LogWarning("Mindbody created client for {User} with {Count} partial errors", username, created.Errors.Count);
        }
        catch (UnknownOutcomeException)
        {
            clientId = (await FindMindbodyClientAsync(newId, ct)) ?? throw new StudioException(503, "Could not confirm the studio account was created; please retry.");
        }
        catch (StudioException ex) when (ex.StatusCode is 400 or 409)
        {
            // a concurrent request may have created it with the same NewId
            clientId = await FindMindbodyClientAsync(newId, ct);
            if (clientId == null)
            {
                await ReleaseClientClaimAsync(username, ct);
                throw;
            }
        }
        if (string.IsNullOrEmpty(clientId))
            throw new StudioException(502, "The studio did not return the new client.");
        return await SettleClientAsync(username, newId, clientId, valid.HomeLocation, ct);
    }

    private async Task<string?> FindMindbodyClientAsync(string newId, CancellationToken ct)
    {
        try
        {
            var r = await _mb.ReadAsync(ctx => _mb.Client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = ctx.SiteId,
                Authorization = ctx.Token,
                RequestClientIDs = new[] { newId },
            }, ctx.Options, ct), ct);
            return r.Clients?.FirstOrDefault(c => c.Id == newId)?.Id;
        }
        catch (StudioException ex) when (ex.StatusCode is 400 or 404)
        {
            return null; // unknown id
        }
    }

    private async Task<StudioClient> SettleClientAsync(string username, string newId, string clientId, int home, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.Username == username, ct);
        if (row == null)
        {
            row = new StudioClient { Username = username, NewId = newId, HomeLocationId = home };
            _db.StudioClients.Add(row);
        }
        row.State = StudioClient.CREATED;
        row.MindbodyClientId = clientId;
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (IsStoreConflict(ex))
        {
            // a concurrent request recorded the same result
            _db.ChangeTracker.Clear();
        }
        return new StudioClient { Username = username, NewId = newId, State = StudioClient.CREATED, MindbodyClientId = clientId, HomeLocationId = home };
    }

    private async Task ReleaseClientClaimAsync(string username, CancellationToken ct)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.Username == username && c.State == StudioClient.CLAIMED, ct);
            if (row != null)
            {
                _db.StudioClients.Remove(row);
                await _db.SaveChangesAsync(ct);
            }
        }
        catch (Exception ex) when (IsStoreConflict(ex))
        {
            _db.ChangeTracker.Clear();
        }
    }

    private sealed record ValidDetails(string FirstName, string LastName, string Address, string City, string State,
        string PostalCode, DateOnly BirthDate, string Mobile, string Referral, int HomeLocation);

    private async Task<ValidDetails> ValidateDetailsAsync(StudioClientDetails d, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(string? v, string name) { if (string.IsNullOrWhiteSpace(v)) missing.Add(name); }
        Need(d.FirstName, "firstName"); Need(d.LastName, "lastName"); Need(d.AddressLine1, "addressLine1");
        Need(d.City, "city"); Need(d.State, "state"); Need(d.PostalCode, "postalCode");
        Need(d.MobilePhone, "mobilePhone"); Need(d.ReferredBy, "referredBy");
        if (d.BirthDate == null) missing.Add("birthDate");
        if (d.HomeLocationId == null) missing.Add("homeLocationId");
        if (missing.Count > 0)
            throw new StudioException(400, "Missing client details: " + string.Join(", ", missing) + ".");
        if (d.BirthDate!.Value > TodayUtc() || d.BirthDate.Value.Year < 1900)
            throw new StudioException(400, "birthDate is not a valid date of birth.");

        var locations = await _mb.CachedAsync("locations", async c =>
        {
            var r = await _mb.ReadAsync(ctx => _mb.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = ctx.SiteId,
                Authorization = ctx.Token,
                RequestLimit = 200,
            }, ctx.Options, c), c);
            return (r.Locations ?? []).ToList();
        }, ct);
        var loc = locations.FirstOrDefault(l => l.Id == d.HomeLocationId);
        if (loc == null)
            throw new StudioException(400, $"homeLocationId {d.HomeLocationId} is not one of the studio's locations.");

        var referrals = await _mb.CachedAsync("referrals", async c =>
        {
            var r = await _mb.ReadAsync(ctx => _mb.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
            {
                SiteId = ctx.SiteId,
                Authorization = ctx.Token,
            }, ctx.Options, c), c);
            return (r.ReferralTypes ?? []).ToList();
        }, ct);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral == null)
            throw new StudioException(400, $"referredBy must be one of: {string.Join(", ", referrals)}.");

        return new ValidDetails(d.FirstName!.Trim(), d.LastName!.Trim(), d.AddressLine1!.Trim(), d.City!.Trim(), d.State!.Trim(),
            d.PostalCode!.Trim(), d.BirthDate.Value, d.MobilePhone!.Trim(), referral, d.HomeLocationId!.Value);
    }

    /// <summary>The store refused a write: SQL raises DbUpdateException, the in-memory provider an ArgumentException for a duplicate key.</summary>
    private static bool IsStoreConflict(Exception ex) => ex is DbUpdateException or ArgumentException;

    private static DateOnly TodayUtc() => DateOnly.FromDateTime(DateTime.UtcNow);

    // ------------------------------------------------------------------ booking claims

    /// <summary>
    /// Takes the claim for a booking. Returns null when the caller now owns the claim and must book;
    /// returns the existing row when the booking is already made (a repeated request).
    /// </summary>
    private async Task<StudioBooking?> AcquireAsync(StudioBooking proposed,
        Func<StudioBooking, CancellationToken, Task<long?>> findAtMindbody, CancellationToken ct)
    {
        for (var i = 0; i < 60; i++)
        {
            ct.ThrowIfCancellationRequested();
            _db.ChangeTracker.Clear();
            var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Key == proposed.Key, ct);
            if (row == null)
            {
                proposed.State = StudioBooking.CLAIMED;
                proposed.UpdatedUtc = DateTimeOffset.UtcNow;
                _db.StudioBookings.Add(proposed);
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (Exception ex) when (IsStoreConflict(ex))
                {
                    continue; // the store refused the second claim: look at the winner's row
                }
                // We hold the claim. If Mindbody already has this booking (made outside the app, or our record
                // was lost), adopt it instead of booking twice.
                long? present;
                try
                {
                    present = await findAtMindbody(proposed, ct);
                }
                catch (Exception)
                {
                    await ReleaseAsync(proposed.Key); // nothing was sent yet; let the retry start clean
                    throw;
                }
                if (present == null) return null;
                proposed.State = StudioBooking.BOOKED;
                proposed.BookingId = present;
                if (await TrySaveAsync(proposed, ct)) return proposed;
                continue;
            }

            switch (row.State)
            {
                case StudioBooking.BOOKED:
                    return row;
                case StudioBooking.CANCELLED:
                    CopyProposal(row, proposed);
                    row.State = StudioBooking.CLAIMED;
                    row.BookingId = null;
                    if (await TrySaveAsync(row, ct)) return null;
                    continue;
                default: // Claimed or Cancelling: another request is in flight, or it died
                    if (DateTimeOffset.UtcNow - row.UpdatedUtc < ClaimStale)
                    {
                        await Task.Delay(400, ct);
                        continue;
                    }
                    var found = await findAtMindbody(row, ct);
                    if (row.State == StudioBooking.CLAIMED)
                    {
                        if (found != null)
                        {
                            row.State = StudioBooking.BOOKED;
                            row.BookingId = found;
                            if (await TrySaveAsync(row, ct)) return row;
                            continue;
                        }
                        // nothing at Mindbody: take the claim over (the version check lets only one request win)
                        CopyProposal(row, proposed);
                        if (await TrySaveAsync(row, ct)) return null;
                        continue;
                    }
                    // a cancel that never finished
                    row.State = found != null ? StudioBooking.BOOKED : StudioBooking.CANCELLED;
                    await TrySaveAsync(row, ct);
                    continue;
            }
        }
        throw new StudioException(503, "Another request for the same booking is still in progress; please retry.");
    }

    private static void CopyProposal(StudioBooking row, StudioBooking p)
    {
        row.Username = p.Username;
        row.MindbodyClientId = p.MindbodyClientId;
        row.StaffId = p.StaffId;
        row.LocationId = p.LocationId;
        row.StartLocal = p.StartLocal;
        row.EndLocal = p.EndLocal;
    }

    private async Task<bool> TrySaveAsync(StudioBooking row, CancellationToken ct)
    {
        row.Version++;
        row.UpdatedUtc = DateTimeOffset.UtcNow;
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (IsStoreConflict(ex))
        {
            return false; // someone else changed it first
        }
    }

    private async Task RecordBookedAsync(string key, long bookingId, CancellationToken ct)
    {
        for (var i = 0; i < 3; i++)
        {
            _db.ChangeTracker.Clear();
            var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Key == key, ct);
            if (row == null) return;
            row.State = StudioBooking.BOOKED;
            row.BookingId = bookingId;
            if (await TrySaveAsync(row, ct)) return;
        }
        _logger.LogWarning("Could not record booking {BookingId} for {Key}; it will be reconciled on the next request", bookingId, key);
    }

    private async Task ReleaseAsync(string key)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Key == key && b.State == StudioBooking.CLAIMED);
            if (row != null)
            {
                _db.StudioBookings.Remove(row);
                await _db.SaveChangesAsync();
            }
        }
        catch (Exception ex) when (IsStoreConflict(ex))
        {
            _logger.LogWarning(ex, "Could not release claim {Key}", key);
            _db.ChangeTracker.Clear();
        }
    }

    // ------------------------------------------------------------------ 3. book a class (shopper and admin)

    public async Task<StudioBookingResponse> BookClassAsync(string username, int classId, StudioClientDetails? details,
        bool adminOverride, CancellationToken ct)
    {
        var tz = await _mb.GetSiteZoneAsync(ct);
        var client = await EnsureClientAsync(username, details, ct);
        var clientId = client.MindbodyClientId!;
        var key = $"class:{clientId}:{classId}";

        // a repeated request for something already booked answers the same success, before any other check
        _db.ChangeTracker.Clear();
        var already = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Key == key && b.State == StudioBooking.BOOKED, ct);
        if (already != null) return ToBookingResponse(already, tz);

        var cls = await FindClassAsync(classId, tz, ct);
        if (cls == null) throw new StudioException(404, $"Class {classId} is not in the studio's timetable.");
        if (adminOverride)
        {
            if (cls.IsCanceled == true) throw new StudioException(409, "The class has been cancelled.");
            if (AtSite(cls.StartDateTime!.Value, tz) < DateTimeOffset.UtcNow) throw new StudioException(409, "The class has already started.");
        }
        else if (!IsAttendable(cls, tz, DateTimeOffset.UtcNow, out var reason))
        {
            throw new StudioException(409, reason);
        }

        var proposed = new StudioBooking
        {
            Key = key,
            Kind = StudioBooking.KIND_CLASS,
            Username = username,
            MindbodyClientId = clientId,
            RefId = classId,
            LocationId = cls.Location?.Id,
            StaffId = cls.Staff?.Id,
            StartLocal = cls.StartDateTime!.Value.DateTime,
            EndLocal = cls.EndDateTime!.Value.DateTime,
        };

        var existing = await AcquireAsync(proposed, (_, c) => FindClassVisitAsync(clientId, classId, proposed.StartLocal, c), ct);
        if (existing != null) return ToBookingResponse(existing, tz);

        long? visitId;
        try
        {
            var added = await _mb.WriteAsync(ctx => _mb.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
            {
                SiteId = ctx.SiteId,
                Authorization = ctx.Token,
                Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId },
            }, ctx.Options, ct), ct);
            if (added.Visit?.WaitlistEntryId != null)
                throw new StudioException(409, "The class is full.");
            visitId = added.Visit?.Id;
            if (visitId == null) throw new UnknownOutcomeException("Mindbody did not return the visit.", new InvalidOperationException());
        }
        catch (StudioException)
        {
            await ReleaseAsync(key);
            throw;
        }
        catch (UnknownOutcomeException)
        {
            visitId = await SettleUnknownAsync(() => FindClassVisitAsync(clientId, classId, proposed.StartLocal, ct), key, ct);
        }
        await RecordBookedAsync(key, visitId!.Value, ct);
        proposed.BookingId = visitId;
        proposed.State = StudioBooking.BOOKED;
        return ToBookingResponse(proposed, tz);
    }

    /// <summary>A write's outcome is unknown: re-read Mindbody. Found = it landed. Not found = still unknown, the claim stays for the next attempt.</summary>
    private async Task<long> SettleUnknownAsync(Func<Task<long?>> find, string key, CancellationToken ct)
    {
        long? found = null;
        try
        {
            found = await find();
        }
        catch (StudioException ex)
        {
            _logger.LogWarning(ex, "Could not re-read Mindbody to settle {Key}", key);
        }
        if (found == null)
            throw new StudioException(503, "The studio did not confirm the booking in time. Please retry; it will not be booked twice.");
        _logger.LogInformation("Booking {Key} had landed at Mindbody although the answer was lost", key);
        return found.Value;
    }

    private async Task<Class?> FindClassAsync(int classId, TimeZoneInfo tz, CancellationToken ct)
    {
        var today = TodayAtSite(tz);
        var r = await _mb.ReadAsync(ctx => _mb.Client.ClassApi.GetClasses(new GetClassesOperationRequest
        {
            SiteId = ctx.SiteId,
            Authorization = ctx.Token,
            RequestClassIds = new[] { classId },
            RequestStartDateTime = QueryDate(today.AddDays(-1), tz),
            RequestEndDateTime = QueryDate(today.AddDays(365), tz),
            RequestSchedulingWindow = true,
            RequestLimit = 10,
        }, ctx.Options, ct), ct);
        return r.Classes?.FirstOrDefault(c => c.Id == classId);
    }

    private async Task<long?> FindClassVisitAsync(string clientId, int classId, DateTime startLocal, CancellationToken ct)
    {
        var visits = await GetVisitsAsync(clientId, DateOnly.FromDateTime(startLocal).AddDays(-1), DateOnly.FromDateTime(startLocal).AddDays(1), ct);
        return visits.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true && v.Id != null && !IsCancelledVisit(v))?.Id;
    }

    private static bool IsCancelledVisit(Visit v) =>
        v.AppointmentStatus?.Value is "Cancelled" or "LateCancelled";

    private async Task<List<Visit>> GetVisitsAsync(string clientId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var tz = await _mb.GetSiteZoneAsync(ct);
        var list = new List<Visit>();
        await ReadPagesAsync(async (offset, c) =>
        {
            var r = await _mb.ReadAsync(ctx => _mb.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = ctx.SiteId,
                Authorization = ctx.Token,
                RequestClientId = clientId,
                RequestStartDate = QueryDate(from, tz),
                RequestEndDate = QueryDate(to, tz),
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, ctx.Options, c), c);
            list.AddRange(r.Visits ?? []);
            return (r.PaginationResponse?.PageSize ?? 0, r.PaginationResponse?.TotalResults ?? 0);
        }, ct);
        return list;
    }

    private static StudioBookingResponse ToBookingResponse(StudioBooking b, TimeZoneInfo tz) => new()
    {
        BookingId = b.BookingId ?? 0,
        Kind = b.Kind,
        Status = "Booked",
        ClassId = b.Kind == StudioBooking.KIND_CLASS ? b.RefId : 0,
        SessionTypeId = b.Kind == StudioBooking.KIND_APPOINTMENT ? b.RefId : 0,
        TrainerId = b.StaffId,
        LocationId = b.LocationId,
        StartTime = AtSite(b.StartLocal, tz),
        EndTime = AtSite(b.EndLocal, tz),
    };

    // ------------------------------------------------------------------ 3. book an appointment

    public async Task<StudioBookingResponse> BookAppointmentAsync(string username, StudioAppointmentBookingRequest req, CancellationToken ct)
    {
        var tz = await _mb.GetSiteZoneAsync(ct);
        var st = await GetAppointmentSessionTypeAsync(req.SessionTypeId, ct);
        var client = await EnsureClientAsync(username, req.Client, ct);
        var clientId = client.MindbodyClientId!;

        var wall = TimeZoneInfo.ConvertTime(req.StartTime, tz).DateTime;
        wall = new DateTime(wall.Year, wall.Month, wall.Day, wall.Hour, wall.Minute, 0, DateTimeKind.Unspecified);

        // The claim is keyed by what is booked (client, session type, start) - not by the trainer, who may be
        // chosen for the shopper. A repeated request is answered from it before any availability check.
        var key = $"appointment:{clientId}:{req.SessionTypeId}:{wall:yyyyMMddTHHmm}";
        _db.ChangeTracker.Clear();
        var already = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Key == key && b.State == StudioBooking.BOOKED, ct);
        if (already != null) return ToBookingResponse(already, tz);

        if (AtSite(wall, tz) < DateTimeOffset.UtcNow) throw new StudioException(400, "startTime is in the past.");

        // the start must be one of the session times offered, and some trainer must be free then
        var grid = await GetSessionGridAsync(req.SessionTypeId, ct);
        if (!grid.Contains(TimeOnly.FromDateTime(wall)))
            throw new StudioException(400, "startTime is not one of the session times for this session type.");

        var slot = await FindBookableAsync(req, wall, ct);
        var staffId = slot.Staff!.Id!.Value;
        var locationId = slot.Location?.Id ?? req.LocationId ?? 0;
        var length = st.DefaultTimeLength is > 0 ? st.DefaultTimeLength.Value : 60;

        var proposed = new StudioBooking
        {
            Key = key,
            Kind = StudioBooking.KIND_APPOINTMENT,
            Username = username,
            MindbodyClientId = clientId,
            RefId = req.SessionTypeId,
            StaffId = staffId,
            LocationId = locationId,
            StartLocal = wall,
            EndLocal = wall.AddMinutes(length),
        };

        var existing = await AcquireAsync(proposed, (_, c) => FindAppointmentAsync(clientId, req.SessionTypeId, wall, c), ct);
        if (existing != null) return ToBookingResponse(existing, tz);

        long? appointmentId;
        try
        {
            var added = await _mb.WriteAsync(ctx => _mb.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
            {
                SiteId = ctx.SiteId,
                Authorization = ctx.Token,
                Body = new AddAppointmentRequest
                {
                    ClientId = clientId,
                    LocationId = locationId,
                    SessionTypeId = req.SessionTypeId,
                    StaffId = staffId,
                    // Mindbody takes a request-body time as the studio's wall clock and ignores the offset's meaning
                    // (verified against the sandbox: 12:00-08:00 is read as 20:00). Label the wall clock as UTC.
                    StartDateTime = new DateTimeOffset(wall, TimeSpan.Zero),
                },
            }, ctx.Options, ct), ct);
            appointmentId = added.Appointment?.Id;
            if (appointmentId == null) throw new UnknownOutcomeException("Mindbody did not return the appointment.", new InvalidOperationException());
        }
        catch (StudioException)
        {
            await ReleaseAsync(key);
            throw;
        }
        catch (UnknownOutcomeException)
        {
            appointmentId = await SettleUnknownAsync(() => FindAppointmentAsync(clientId, req.SessionTypeId, wall, ct), key, ct);
        }
        await RecordBookedAsync(key, appointmentId!.Value, ct);
        proposed.BookingId = appointmentId;
        proposed.State = StudioBooking.BOOKED;
        return ToBookingResponse(proposed, tz);
    }

    private async Task<Availability> FindBookableAsync(StudioAppointmentBookingRequest req, DateTime wall, CancellationToken ct)
    {
        var tz = await _mb.GetSiteZoneAsync(ct);
        var day = DateOnly.FromDateTime(wall);
        var items = new List<Availability>();
        var truncated = await ReadPagesAsync(async (offset, c) =>
        {
            var r = await _mb.ReadAsync(ctx => _mb.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = ctx.SiteId,
                Authorization = ctx.Token,
                RequestSessionTypeIds = new[] { req.SessionTypeId },
                RequestStartDate = QueryDate(day, tz),
                RequestEndDate = QueryDate(day, tz),
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, ctx.Options, c), c);
            items.AddRange(r.Availabilities ?? []);
            return (r.PaginationResponse?.PageSize ?? 0, r.PaginationResponse?.TotalResults ?? 0);
        }, ct);

        var match = items.FirstOrDefault(a =>
            a.Staff?.Id != null && a.StartDateTime != null &&
            (req.TrainerId == null || a.Staff.Id == req.TrainerId) &&
            (req.LocationId == null || a.Location?.Id == req.LocationId) &&
            a.StartDateTime.Value.DateTime <= wall &&
            wall <= (a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime).Value.DateTime);
        if (match != null) return match;
        if (truncated) throw new StudioException(503, "Could not check the trainers' availability in time; please retry.");
        throw new StudioException(409, "No trainer is free at that time.");
    }

    private async Task<long?> FindAppointmentAsync(string clientId, int sessionTypeId, DateTime wall, CancellationToken ct)
    {
        var tz = await _mb.GetSiteZoneAsync(ct);
        var day = DateOnly.FromDateTime(wall);
        var r = await _mb.ReadAsync(ctx => _mb.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
        {
            SiteId = ctx.SiteId,
            Authorization = ctx.Token,
            RequestClientId = clientId,
            RequestStartDate = QueryDate(day, tz),
            RequestEndDate = QueryDate(day, tz),
            RequestLimit = PageSize,
        }, ctx.Options, ct), ct);
        return r.Appointments?.FirstOrDefault(a =>
            a.ClientId == clientId && a.SessionTypeId == sessionTypeId && a.Id != null &&
            a.StartDateTime?.DateTime == wall && !IsCancelledAppointment(a))?.Id;
    }

    private static bool IsCancelledAppointment(Appointment a) => a.Status?.Value is "Cancelled" or "LateCancelled";

    // ------------------------------------------------------------------ 4. cancel

    public Task<StudioCancelResponse> CancelClassAsync(string username, long bookingId, CancellationToken ct) =>
        CancelAsync(username, bookingId, StudioBooking.KIND_CLASS, ct);

    public Task<StudioCancelResponse> CancelAppointmentAsync(string username, long bookingId, CancellationToken ct) =>
        CancelAsync(username, bookingId, StudioBooking.KIND_APPOINTMENT, ct);

    private async Task<StudioCancelResponse> CancelAsync(string username, long bookingId, string kind, CancellationToken ct)
    {
        var tz = await _mb.GetSiteZoneAsync(ct);
        for (var i = 0; i < 30; i++)
        {
            ct.ThrowIfCancellationRequested();
            _db.ChangeTracker.Clear();
            // the caller's own booking only: the row is looked up by owner
            var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Username == username && b.Kind == kind && b.BookingId == bookingId, ct);
            if (row == null)
                throw new StudioException(404, "No such booking for this shopper.");

            switch (row.State)
            {
                case StudioBooking.CANCELLED:
                    return new StudioCancelResponse { BookingId = bookingId }; // a repeated cancel is a success
                case StudioBooking.CANCELLING when DateTimeOffset.UtcNow - row.UpdatedUtc < ClaimStale:
                    await Task.Delay(400, ct);
                    continue;
                case StudioBooking.CLAIMED:
                    throw new StudioException(409, "The booking is still being made.");
            }

            // Booked, or a cancel that died: take the cancel over (the version check lets one request win)
            var lastState = row.State;
            row.State = StudioBooking.CANCELLING;
            if (!await TrySaveAsync(row, ct)) continue;

            try
            {
                if (lastState == StudioBooking.CANCELLING && await IsGoneAsync(row, kind, tz, ct))
                {
                    // the earlier attempt did cancel at Mindbody
                }
                else if (kind == StudioBooking.KIND_CLASS)
                {
                    await CancelClassAtMindbodyAsync(row, ct);
                }
                else
                {
                    await CancelAppointmentAtMindbodyAsync(row, ct);
                }
            }
            catch (UnknownOutcomeException)
            {
                if (!await IsGoneSafeAsync(row, kind, tz, ct))
                    throw new StudioException(503, "The studio did not confirm the cancellation in time. Please retry.");
            }
            catch (StudioException)
            {
                // refused: the booking stands
                await SetStateAsync(row.Key, StudioBooking.BOOKED, StudioBooking.CANCELLING, ct);
                throw;
            }
            await SetStateAsync(row.Key, StudioBooking.CANCELLED, StudioBooking.CANCELLING, ct);
            return new StudioCancelResponse { BookingId = bookingId };
        }
        throw new StudioException(503, "Another request for the same booking is still in progress; please retry.");
    }

    private async Task SetStateAsync(string key, string state, string expected, CancellationToken ct)
    {
        for (var i = 0; i < 3; i++)
        {
            _db.ChangeTracker.Clear();
            var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Key == key, ct);
            if (row == null || row.State != expected) return;
            row.State = state;
            if (await TrySaveAsync(row, ct)) return;
        }
        _logger.LogWarning("Could not record state {State} for {Key}", state, key);
    }

    private async Task CancelClassAtMindbodyAsync(StudioBooking row, CancellationToken ct)
    {
        if (row.BookingId > int.MaxValue) throw new StudioException(400, "Unsupported booking id.");
        await _mb.WriteAsync(ctx => _mb.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
        {
            SiteId = ctx.SiteId,
            Authorization = ctx.Token,
            Body = new RemoveClientFromClassRequest
            {
                ClassId = row.RefId,
                ClientId = row.MindbodyClientId,
                VisitId = (int)row.BookingId!.Value,
            },
        }, ctx.Options, ct), ct);
    }

    private async Task CancelAppointmentAtMindbodyAsync(StudioBooking row, CancellationToken ct)
    {
        await _mb.WriteAsync(ctx => _mb.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
        {
            SiteId = ctx.SiteId,
            Authorization = ctx.Token,
            Body = new UpdateAppointmentRequest { AppointmentId = row.BookingId!.Value, Execute = "cancel" },
        }, ctx.Options, ct), ct);
    }

    private async Task<bool> IsGoneSafeAsync(StudioBooking row, string kind, TimeZoneInfo tz, CancellationToken ct)
    {
        try
        {
            return await IsGoneAsync(row, kind, tz, ct);
        }
        catch (StudioException ex)
        {
            _logger.LogWarning(ex, "Could not re-read Mindbody to settle the cancel of {Key}", row.Key);
            return false;
        }
    }

    private async Task<bool> IsGoneAsync(StudioBooking row, string kind, TimeZoneInfo tz, CancellationToken ct)
    {
        if (kind == StudioBooking.KIND_CLASS)
            return await FindClassVisitAsync(row.MindbodyClientId, row.RefId, row.StartLocal, ct) != row.BookingId;
        return await FindAppointmentAsync(row.MindbodyClientId, row.RefId, row.StartLocal, ct) != row.BookingId;
    }

    // ------------------------------------------------------------------ 5. trainers (front desk)

    public async Task<StudioTrainerListResponse> ListTrainersAsync(CancellationToken ct)
    {
        var all = new List<Staff>();
        var total = 0;
        var truncated = await ReadPagesAsync(async (offset, c) =>
        {
            var r = await _mb.ReadAsync(ctx => _mb.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = ctx.SiteId,
                Authorization = ctx.Token,
                RequestIncludeInactive = true,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, ctx.Options, c), c);
            all.AddRange(r.StaffMembers ?? []);
            total = r.PaginationResponse?.TotalResults ?? total;
            return (r.PaginationResponse?.PageSize ?? 0, total);
        }, ct);

        return new StudioTrainerListResponse
        {
            TotalResults = total,
            Truncated = truncated,
            Trainers = all.Select(s => new StudioTrainerDto
            {
                Id = s.Id,
                Name = s.Name,
                FirstName = s.FirstName,
                LastName = s.LastName,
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
                Active = s.Active,
                ClassTeacher = s.ClassTeacher,
                AppointmentInstructor = s.AppointmentInstructor,
            }).ToList(),
        };
    }
}
