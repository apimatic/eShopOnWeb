using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The studio features: what shoppers may see and book, and what the front desk may do.</summary>
public sealed class StudioService
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);
    private const int MaxClassRangeDays = 62;
    private const int MaxSlotRangeDays = 366;

    private readonly MindbodyGateway _mb;
    private readonly StudioStore _store;
    private readonly SiteClock _clock;
    private readonly TimeProvider _time;
    private readonly Microsoft.Extensions.Logging.ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway mb, StudioStore store, SiteClock clock, TimeProvider time,
        Microsoft.Extensions.Logging.ILogger<StudioService> logger)
    {
        _logger = logger;
        _mb = mb;
        _store = store;
        _clock = clock;
        _time = time;
    }

    /// <summary>One overall budget for a request, so slow Mindbody calls and retries cannot pile up past it.</summary>
    public async Task<T> Run<T>(Func<CancellationToken, Task<T>> work, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio service took too long to answer.", outcomeUnknown: true);
        }
        catch (Exception ex) when (ex is not StudioException and not OperationCanceledException)
        {
            _logger.LogError(ex, "Studio request failed unexpectedly");
            throw new StudioException(500, "The studio request failed unexpectedly.");   // no internals on the wire
        }
    }

    // ================================================================ F1 classes

    public async Task<ClassListResponse> ListClasses(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var site = await _clock.GetAsync(ct);
        var nowLocal = site.ToSite(_time.GetUtcNow());
        var start = from ?? DateOnly.FromDateTime(nowLocal.DateTime);
        var end = to ?? start.AddDays(7);
        if (end < start) throw new StudioException(400, "'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber > MaxClassRangeDays)
            throw new StudioException(400, $"The range may cover at most {MaxClassRangeDays} days.");

        var page = await _mb.GetClasses(site.At(start.ToDateTime(TimeOnly.MinValue)),
            site.At(end.ToDateTime(new TimeOnly(23, 59, 59))), null, hideCancelled: true, ct);

        var classes = page.Items
            .Where(c => IsAttendable(c, _time.GetUtcNow(), site))
            .Where(c =>
            {
                var local = DateOnly.FromDateTime(c.StartDateTime!.Value.DateTime);   // site-local wall clock
                return local >= start && local <= end;   // Mindbody compares dates only; keep exactly the days asked for
            })
            .OrderBy(c => c.StartDateTime)
            .Select(c => ToDto(c, site))
            .ToList();

        return new ClassListResponse { Classes = classes, IsComplete = page.Complete };
    }

    /// <summary>A class a shopper can attend: on the schedule, not cancelled, still ahead, inside its booking window, with room online.</summary>
    internal static bool IsAttendable(MindbodyPublicApi.Models.Class c, DateTimeOffset now, SiteOffsets site)
    {
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) return false;
        if (c.IsCanceled == true || c.Active == false || c.ClassDescription?.Active == false) return false;
        if (site.FromMindbody(c.StartDateTime.Value) <= now) return false;
        if (c.BookingWindow is { } w)
        {
            if (w.EndDateTime is { } we && site.FromMindbody(we) < now) return false;
        }
        var webCap = c.WebCapacity ?? c.MaxCapacity;
        if (webCap is { } wc && wc <= 0) return false;          // no online signup
        if (c.MaxCapacity is { } max && (c.TotalBooked ?? 0) >= max) return false;
        if (webCap is { } cap && (c.WebBooked ?? 0) >= cap) return false;
        return true;
    }

    private static ClassDto ToDto(MindbodyPublicApi.Models.Class c, SiteOffsets site) => new()
    {
        Id = c.Id!.Value,
        Name = c.ClassDescription?.Name,
        Description = c.ClassDescription?.Description,
        StartTime = site.FromMindbody(c.StartDateTime!.Value),
        EndTime = site.FromMindbody(c.EndDateTime!.Value),
        LocationId = c.Location?.Id,
        LocationName = c.Location?.Name,
        Instructor = c.Staff?.DisplayName ?? c.Staff?.Name,
        SpotsLeft = c.MaxCapacity is { } m ? Math.Max(0, m - (c.TotalBooked ?? 0)) : null,
    };

    // ================================================================ F2 slots

    public async Task<SlotListResponse> ListSlots(int? sessionTypeId, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        if (sessionTypeId is null or <= 0) throw new StudioException(400, "'sessionTypeId' is required.");
        if (from is null || to is null) throw new StudioException(400, "'from' and 'to' dates are required.");
        if (to < from) throw new StudioException(400, "'to' must not be before 'from'.");
        if (to.Value.DayNumber - from.Value.DayNumber + 1 > MaxSlotRangeDays)
            throw new StudioException(400, $"The range may cover at most {MaxSlotRangeDays} days.");

        var type = await FindAppointmentType(sessionTypeId.Value, ct);
        var length = type.DefaultTimeLength ?? 0;
        if (length <= 0) throw new StudioException(422, "That session type has no set length.");

        var grid = await _mb.GetSessionTimeGrid(sessionTypeId.Value, ct);
        var times = grid.Select(g => TimeSpan.TryParse(g, out var t) ? (TimeSpan?)t : null)
            .Where(t => t.HasValue).Select(t => t!.Value).Distinct().OrderBy(t => t).ToList();

        var site = await _clock.GetAsync(ct);
        var now = _time.GetUtcNow();
        var slots = new List<SlotDto>();
        for (var day = from.Value; day <= to.Value; day = day.AddDays(1))
        {
            foreach (var t in times)
            {
                var local = day.ToDateTime(TimeOnly.MinValue).Add(t);
                if (!site.IsValidLocal(local)) continue;   // does not exist on a daylight-saving jump
                var start = site.At(local);
                if (start <= now) continue;               // a session cannot start in the past
                slots.Add(new SlotDto { StartTime = start, EndTime = start.AddMinutes(length) });
            }
        }

        return new SlotListResponse { SessionTypeId = sessionTypeId.Value, SessionTypeName = type.Name, Slots = slots };
    }

    private async Task<SessionType> FindAppointmentType(int id, CancellationToken ct)
    {
        var types = await _mb.GetSessionTypes(onlineOnly: true, ct);
        var type = types.Items.FirstOrDefault(t => t.Id == id && t.Type == Type1.Appointment);
        if (type == null)
        {
            if (!types.Complete) throw new StudioException(503, "The studio's session types could not be read in full.");
            throw new StudioException(404, "The studio does not offer that session type for booking.");
        }
        return type;
    }

    // ================================================================ F3 book

    public Task<BookingResponse> BookClass(string userName, BookClassRequest req, CancellationToken ct) =>
        BookClassCore(userName, req.ClassId, req, shopperMode: true, ct);

    public Task<BookingResponse> AdminBookClass(AdminBookClassRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.ShopperUserName)) throw new StudioException(400, "'shopperUserName' is required.");
        return BookClassCore(req.ShopperUserName.Trim(), req.ClassId, req, shopperMode: false, ct);
    }

    private async Task<BookingResponse> BookClassCore(string userName, int classId, ClientProfile profile, bool shopperMode, CancellationToken ct)
    {
        if (classId <= 0) throw new StudioException(400, "'classId' is required.");
        var key = $"class:{userName.ToLowerInvariant()}:{classId}";   // shopper and front desk share it: no double booking

        return await _store.RunOnce(key, async () =>
        {
            var site = await _clock.GetAsync(ct);
            var cls = await GetClassInTimetable(classId, ct);
            var clsStart = site.FromMindbody(cls.StartDateTime!.Value);
            var clsEnd = site.FromMindbody(cls.EndDateTime ?? cls.StartDateTime!.Value);
            if (cls.IsCanceled == true) throw new StudioException(422, "That class has been cancelled.");
            if (shopperMode && !IsAttendable(cls, _time.GetUtcNow(), site))
                throw new StudioException(422, "That class is not open for booking.");
            if (!shopperMode && clsStart <= _time.GetUtcNow().AddDays(-1))
                throw new StudioException(422, "That class has already taken place.");

            var clientId = await EnsureClient(userName, profile, allowCreate: true, ct);
            var visitId = await _mb.AddClientToClass(clientId, classId, clsStart, ct);

            await _store.AddBooking(new StudioBooking
            {
                Kind = "class", MindbodyId = visitId, UserName = userName, ClassId = classId, ClaimKey = key,
                StartTime = clsStart, EndTime = clsEnd,
            });
            return new BookingResponse
            {
                BookingId = visitId, ClassId = classId, Name = cls.ClassDescription?.Name,
                StartTime = clsStart, EndTime = clsEnd,
            };
        }, ct);
    }

    /// <summary>Looks up one class anywhere in the upcoming timetable.</summary>
    private async Task<MindbodyPublicApi.Models.Class> GetClassInTimetable(int classId, CancellationToken ct)
    {
        var site = await _clock.GetAsync(ct);
        var today = site.ToSite(_time.GetUtcNow()).Date;
        var page = await _mb.GetClasses(site.At(today.AddDays(-1)), site.At(today.AddDays(400)), [classId], hideCancelled: false, ct);
        return page.Items.FirstOrDefault(c => c.Id == classId)
            ?? throw new StudioException(404, "The studio has no such class in its timetable.");
    }

    public async Task<BookingResponse> BookAppointment(string userName, BookAppointmentRequest req, CancellationToken ct)
    {
        if (req.SessionTypeId <= 0) throw new StudioException(400, "'sessionTypeId' is required.");
        if (req.StartTime == default) throw new StudioException(400, "'startTime' is required.");
        var key = $"appt:{userName.ToLowerInvariant()}:{req.SessionTypeId}:{req.StartTime.UtcDateTime:yyyyMMddTHHmm}";

        return await _store.RunOnce(key, async () =>
        {
            var type = await FindAppointmentType(req.SessionTypeId, ct);
            var length = type.DefaultTimeLength ?? 0;
            if (length <= 0) throw new StudioException(422, "That session type has no set length.");

            var site = await _clock.GetAsync(ct);
            var start = site.ToSite(req.StartTime);
            if (start <= _time.GetUtcNow()) throw new StudioException(422, "That time has already passed.");

            // The time must be one the studio starts this session at...
            var grid = await _mb.GetSessionTimeGrid(req.SessionTypeId, ct);
            var onGrid = grid.Any(g => TimeSpan.TryParse(g, out var t) && t == start.TimeOfDay);
            if (!onGrid) throw new StudioException(422, "The studio does not start that session at that time.");

            // ...and a trainer must be free then.
            var day = start.Date;
            var open = await _mb.GetBookableItems(req.SessionTypeId, site.At(day), site.At(day.AddDays(1).AddSeconds(-1)), ct);
            var wallStart = start.DateTime;
            var wallEnd = wallStart.AddMinutes(length);
            var slot = open.Items.FirstOrDefault(a =>
                a.StartDateTime is { } s && s.DateTime <= wallStart
                && (a.BookableEndDateTime ?? a.EndDateTime) is { } be && wallStart <= be.DateTime
                && a.EndDateTime is { } e && wallEnd <= e.DateTime
                && (req.StaffId is null || a.Staff?.Id == req.StaffId)
                && (req.LocationId is null || a.Location?.Id == req.LocationId)
                && a.Staff?.Id != null && a.Location?.Id != null);
            if (slot == null) throw new StudioException(422, "No trainer is free for that session at that time.");

            var clientId = await EnsureClient(userName, req, allowCreate: true, ct);
            var reference = "es" + Hash(key)[..24];
            var appt = await _mb.AddAppointment(new AddAppointmentRequest
            {
                ClientId = clientId, LocationId = slot.Location!.Id!.Value, SessionTypeId = req.SessionTypeId,
                StaffId = slot.Staff!.Id, StartDateTime = start, PartnerExternalId = reference, SendEmail = false,
            }, ct);
            var id = appt.Id ?? throw new StudioException(502, "The studio service did not return the booking.", true);

            await _store.AddBooking(new StudioBooking
            {
                Kind = "appointment", MindbodyId = id, UserName = userName, ClaimKey = key,
                StartTime = start, EndTime = start.AddMinutes(length),
            });
            return new BookingResponse
            {
                BookingId = id, Name = type.Name, StartTime = start, EndTime = start.AddMinutes(length),
            };
        }, ct);
    }

    // ================================================================ F4 cancel

    public Task<CancelResponse> CancelClass(string userName, long bookingId, CancellationToken ct) =>
        Cancel("class", userName, bookingId, ct);

    public Task<CancelResponse> CancelAppointment(string userName, long bookingId, CancellationToken ct) =>
        Cancel("appointment", userName, bookingId, ct);

    private async Task<CancelResponse> Cancel(string kind, string userName, long bookingId, CancellationToken ct)
    {
        var booking = await _store.GetBooking(kind, bookingId, ct);
        // Someone else's booking looks exactly like a booking that does not exist.
        if (booking == null || !string.Equals(booking.UserName, userName, StringComparison.OrdinalIgnoreCase))
            throw new StudioException(404, "You have no such booking.");
        var done = new CancelResponse { BookingId = bookingId };
        if (booking.CancelledUtc != null) return done;   // the app retried: same success

        var client = await _store.GetClient(booking.UserName, ct);
        if (client?.MindbodyClientId is not { } clientId) throw new StudioException(404, "You have no such booking.");

        return await _store.RunOnce($"cancel:{kind}:{bookingId}", async () =>
        {
            if (kind == "class")
                await _mb.CancelClassVisit(clientId, booking.ClassId!.Value, bookingId, booking.StartTime, ct);
            else
                await _mb.CancelAppointment(bookingId, clientId, booking.StartTime, ct);
            await _store.MarkCancelled(kind, bookingId);
            await _store.ReleaseClaim(booking.ClaimKey);   // the shopper may book the same thing again
            return done;
        }, ct);
    }

    // ================================================================ F5 trainers

    public async Task<TrainerListResponse> ListTrainers(CancellationToken ct)
    {
        var page = await _mb.GetStaff(includeInactive: false, ct);
        return new TrainerListResponse
        {
            Trainers = page.Items.Select(s => new TrainerDto
            {
                Id = s.Id, FirstName = s.FirstName, LastName = s.LastName, DisplayName = s.DisplayName,
                Email = s.Email, HomePhone = s.HomePhone, MobilePhone = s.MobilePhone, WorkPhone = s.WorkPhone,
                Address = s.Address, City = s.City, State = s.State, PostalCode = s.PostalCode, Country = s.Country,
                Bio = s.Bio, ImageUrl = s.ImageUrl, Active = s.Active,
                ClassTeacher = s.ClassTeacher, AppointmentInstructor = s.AppointmentInstructor,
            }).ToList(),
            IsComplete = page.Complete,
            TotalAvailable = page.Total,
        };
    }

    // ================================================================ studio client

    /// <summary>The shopper's Mindbody client id; creates the client the first time, exactly once.</summary>
    private async Task<string> EnsureClient(string userName, ClientProfile profile, bool allowCreate, CancellationToken ct)
    {
        var key = userName.ToLowerInvariant();
        while (true)
        {
            var existing = await _store.GetClient(key, ct);
            if (existing is { Ready: true, MindbodyClientId: { } id }) return id;
            if (existing is { Ready: false })
            {
                var waited = await _store.AwaitClient(key, ct);
                if (waited is { Ready: true, MindbodyClientId: { } wid }) return wid;
                continue;   // the creating request gave up: try again ourselves
            }

            if (!allowCreate) throw new StudioException(422, "That shopper has no studio profile yet.");
            var body = await BuildClient(userName, profile, ct);   // validate before claiming anything

            if (!await _store.TryInsertClient(key, profile.HomeLocationId!.Value)) continue;   // lost the race: wait for the winner
            try
            {
                var created = await _mb.AddClient(body, ct);
                await _store.CompleteClient(key, created);
                return created;
            }
            catch
            {
                await _store.DeleteClient(key);
                throw;
            }
        }
    }

    private async Task<AddClientRequest> BuildClient(string userName, ClientProfile p, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(string? v, string name) { if (string.IsNullOrWhiteSpace(v)) missing.Add(name); }
        Need(p.StreetAddress, "streetAddress"); Need(p.City, "city"); Need(p.State, "state");
        Need(p.PostalCode, "postalCode"); Need(p.MobilePhone, "mobilePhone"); Need(p.ReferredBy, "referredBy");
        if (p.DateOfBirth is null) missing.Add("dateOfBirth");
        if (p.HomeLocationId is null or <= 0) missing.Add("homeLocationId");
        var email = !string.IsNullOrWhiteSpace(p.Email) ? p.Email!.Trim() : (userName.Contains('@') ? userName : null);
        if (email == null) missing.Add("email");
        if (missing.Count > 0)
            throw new StudioException(400, "To book for the first time, please also give: " + string.Join(", ", missing) + ".");

        var dob = p.DateOfBirth!.Value;
        if (dob >= DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime) || dob.Year < 1900)
            throw new StudioException(400, "'dateOfBirth' is not a valid date of birth.");

        var locations = await _mb.GetLocations(ct);
        var location = locations.Items.FirstOrDefault(l => l.Id == p.HomeLocationId);
        if (location == null)
            throw new StudioException(400, "'homeLocationId' is not one of the studio's locations.");

        var referrals = await _mb.GetReferralTypes(ct);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, p.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral == null)
            throw new StudioException(400, "'referredBy' must be one of: " + string.Join(", ", referrals) + ".");

        // Whatever else the studio insists on for new clients must have been given.
        var supplied = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate",
            "MobilePhone", "ReferredBy", "HomeLocation",
        };
        var unmet = (await _mb.GetRequiredClientFields(ct)).Where(f => !supplied.Contains(f)).ToList();
        if (unmet.Count > 0)
            throw new StudioException(422, "The studio requires details this app does not collect: " + string.Join(", ", unmet) + ".");

        var (first, last) = NameFrom(userName, p);
        return new AddClientRequest
        {
            FirstName = first, LastName = last, Email = email,
            AddressLine1 = p.StreetAddress!.Trim(), City = p.City!.Trim(), State = p.State!.Trim(), PostalCode = p.PostalCode!.Trim(),
            BirthDate = new DateTimeOffset(dob.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
            MobilePhone = p.MobilePhone!.Trim(), ReferredBy = referral,
            HomeLocation = new MindbodyPublicApi.Models.Location { Id = location.Id },
            NewId = NewClientId(userName),
            SendAccountEmails = false, SendScheduleEmails = false, SendPromotionalEmails = false,
        };
    }

    private static (string First, string Last) NameFrom(string userName, ClientProfile p)
    {
        var local = userName.Split('@')[0];
        var parts = local.Split(['.', '_', '-', ' '], StringSplitOptions.RemoveEmptyEntries);
        string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
        var first = !string.IsNullOrWhiteSpace(p.FirstName) ? p.FirstName!.Trim() : Cap(parts.FirstOrDefault() ?? "Shopper");
        var last = !string.IsNullOrWhiteSpace(p.LastName) ? p.LastName!.Trim()
            : parts.Length > 1 ? Cap(string.Join(' ', parts.Skip(1))) : "Shopper";
        return (first, last);
    }

    /// <summary>A stable id derived from the eShop identity, so a repeated create names the same client.</summary>
    private static string NewClientId(string userName) => "es" + Hash("client:" + userName.ToLowerInvariant())[..20];

    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
}
