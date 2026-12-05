using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public record StudioClassItem(int ClassId, string? Name, string? Description, string StartTime, string EndTime,
    int? LocationId, string? LocationName, string? TrainerName, int? SpotsLeft);

public record StudioClassList(IReadOnlyList<StudioClassItem> Classes, bool Complete, string? IncompleteReason);

public record StudioSlot(string StartTime, string EndTime);

public record StudioSlotList(int SessionTypeId, IReadOnlyList<StudioSlot> Slots, bool Complete);

public record StudioBooking(string BookingId, string Kind, string StartTime, string EndTime, int? ClassId, int? SessionTypeId,
    long? TrainerId, int? LocationId, string? Name, bool Replayed);

public record StudioCancellation(string BookingId, bool Cancelled);

public record StudioTrainer(long? Id, string? FirstName, string? LastName, string? DisplayName, string? Bio, string? ImageUrl,
    string? Email, string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State,
    string? PostalCode, string? Country);

public record StudioTrainerList(IReadOnlyList<StudioTrainer> Trainers, bool Complete);

public class StudioService
{
    private const int MaxClassSpanDays = 366;
    private const int MaxSlotSpanDays = 3660;
    private const int LookAheadDays = 400;

    private readonly StudioGateway _gateway;
    private readonly ClaimStore _claims;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _log;

    public StudioService(StudioGateway gateway, ClaimStore claims, UserManager<ApplicationUser> users, ILogger<StudioService> log)
    {
        _gateway = gateway;
        _claims = claims;
        _users = users;
        _log = log;
    }

    // ═════════════════════════ 1. classes ═════════════════════════

    public async Task<StudioClassList> ListClassesAsync(string? from, string? to, CancellationToken ct)
    {
        var clock = await _gateway.GetClockAsync(ct);
        var today = clock.Today;
        var fromDay = ParseDay(from, "from", clock) ?? today;
        var toDay = ParseDay(to, "to", clock) ?? (from is null || string.IsNullOrWhiteSpace(from) ? today.AddDays(7) : fromDay.AddDays(7));
        if (string.IsNullOrWhiteSpace(from) && !string.IsNullOrWhiteSpace(to)) fromDay = today;
        if (fromDay > toDay) throw StudioException.BadRequest("'from' must not be after 'to'.");
        if (toDay.DayNumber - fromDay.DayNumber + 1 > MaxClassSpanDays)
            throw StudioException.BadRequest($"The range may cover at most {MaxClassSpanDays} days.");

        var (classes, complete) = await _gateway.GetClassesAsync(fromDay, toDay, null, ct);
        var items = new List<(DateTime Wall, StudioClassItem Item)>();
        foreach (var c in classes)
        {
            if (!IsAttendable(c, clock)) continue;
            var wall = SiteClock.WallOf(c.StartDateTime!.Value);
            var day = DateOnly.FromDateTime(wall);
            if (day < fromDay || day > toDay) continue;
            items.Add((wall, ToItem(c, clock)));
        }
        var list = items.OrderBy(i => i.Wall).ThenBy(i => i.Item.ClassId).Select(i => i.Item).ToList();
        return new StudioClassList(list, complete, complete ? null : "The studio has more classes than could be read; narrow the range.");
    }

    private static bool IsFull(Class c)
    {
        if (c.WebCapacity is > 0 && c.WebBooked is { } wb && wb >= c.WebCapacity) return true;
        return c.MaxCapacity is { } max && c.TotalBooked is { } booked && booked >= max;
    }

    private static bool IsAttendable(Class c, SiteClock clock) =>
        c.Id is not null
        && c.StartDateTime is not null && c.EndDateTime is not null
        && c.IsCanceled != true
        && c.Active != false
        && c.IsAvailable != false
        && clock.InstantOfWall(SiteClock.WallOf(c.StartDateTime.Value)) > clock.UtcNow
        && !IsFull(c);

    private static StudioClassItem ToItem(Class c, SiteClock clock)
    {
        int? spots = c.MaxCapacity is { } max && c.TotalBooked is { } b ? Math.Max(0, max - b) : null;
        if (c.WebCapacity is > 0 && c.WebBooked is { } wb) spots = Math.Min(spots ?? int.MaxValue, Math.Max(0, c.WebCapacity.Value - wb));
        return new StudioClassItem(
            c.Id!.Value,
            c.ClassDescription?.Name,
            c.ClassDescription?.Description,
            clock.IsoOfOffsetless(c.StartDateTime!.Value),
            clock.IsoOfOffsetless(c.EndDateTime!.Value),
            c.Location?.Id,
            c.Location?.Name,
            c.Staff?.DisplayName ?? c.Staff?.Name,
            spots);
    }

    // ═════════════════════════ 2. session times ═════════════════════════

    public async Task<StudioSlotList> ListSlotsAsync(int? sessionTypeId, string? from, string? to, CancellationToken ct)
    {
        if (sessionTypeId is null) throw StudioException.BadRequest("'sessionTypeId' is required.");
        var clock = await _gateway.GetClockAsync(ct);
        var fromDay = ParseDay(from, "from", clock) ?? throw StudioException.BadRequest("'from' is required (yyyy-MM-dd).");
        var toDay = ParseDay(to, "to", clock) ?? throw StudioException.BadRequest("'to' is required (yyyy-MM-dd).");
        if (fromDay > toDay) throw StudioException.BadRequest("'from' must not be after 'to'.");
        if (toDay.DayNumber - fromDay.DayNumber + 1 > MaxSlotSpanDays)
            throw StudioException.BadRequest($"The range may cover at most {MaxSlotSpanDays} days.");

        var type = await GetAppointmentTypeAsync(sessionTypeId.Value, ct);
        var length = LengthOf(type);
        var grid = await _gateway.GetSessionTimeGridAsync(sessionTypeId.Value, ct);

        var slots = new List<StudioSlot>(Math.Min(1_000_000, (toDay.DayNumber - fromDay.DayNumber + 1) * Math.Max(1, grid.Count)));
        for (var day = fromDay; day <= toDay; day = day.AddDays(1))
        {
            foreach (var t in grid)
            {
                var wall = day.ToDateTime(TimeOnly.FromTimeSpan(t));
                if (clock.Zone.IsInvalidTime(wall)) continue; // skipped by the spring-forward gap
                var start = clock.InstantOfWall(wall);
                slots.Add(new StudioSlot(clock.IsoOfInstant(start), clock.IsoOfInstant(start.AddMinutes(length))));
            }
        }
        return new StudioSlotList(sessionTypeId.Value, slots, true);
    }

    private async Task<SessionType> GetAppointmentTypeAsync(int id, CancellationToken ct)
    {
        var types = await _gateway.GetSessionTypesAsync(ct);
        var type = types.FirstOrDefault(t => t.Id == id);
        var kind = type?.Type?.ToString();
        if (type is null || kind is null || !(kind.Equals("Appointment", StringComparison.OrdinalIgnoreCase) || kind.Equals("All", StringComparison.OrdinalIgnoreCase)))
            throw StudioException.NotFound($"Session type {id} is not a one-to-one session type the studio offers.");
        return type;
    }

    private static int LengthOf(SessionType type) =>
        type.DefaultTimeLength ?? type.StaffTimeLength
        ?? throw StudioException.Unprocessable("The studio has not set a length for this session type.");

    // ═════════════════════════ shoppers & clients ═════════════════════════

    private sealed record Shopper(string Key, string UserName, string? Email, string ClientId);

    private static string ClientIdFor(string key)
    {
        if (Guid.TryParse(key, out var g)) return "u" + g.ToString("N");
        return "u" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32].ToLowerInvariant();
    }

    private static Shopper ShopperOf(ApplicationUser user) =>
        new(user.Id, user.UserName ?? user.Email ?? user.Id, user.Email, ClientIdFor(user.Id));

    private async Task<Shopper> ResolveCallerAsync(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name
            ?? new[] { ClaimTypes.Name, "name", "unique_name", ClaimTypes.Email, "email", "sub", ClaimTypes.NameIdentifier }
                .Select(t => principal.FindFirst(t)?.Value).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        if (string.IsNullOrWhiteSpace(name)) throw new StudioException(401, "The token does not identify a user.");

        var user = await _users.FindByNameAsync(name) ?? await _users.FindByEmailAsync(name);
        if (user is not null) return ShopperOf(user);

        // a signed-in identity that has no row in the identity database is keyed by its name
        var key = "name:" + name.Trim().ToLowerInvariant();
        return new Shopper(key, name, name.Contains('@') ? name : null, ClientIdFor(key));
    }

    private async Task<Shopper> ResolveShopperAsync(string reference)
    {
        var user = await _users.FindByNameAsync(reference) ?? await _users.FindByEmailAsync(reference) ?? await _users.FindByIdAsync(reference);
        if (user is not null) return ShopperOf(user);

        // same keying as a signed-in identity that has no row in the identity database
        var key = "name:" + reference.Trim().ToLowerInvariant();
        return new Shopper(key, reference, reference.Contains('@') ? reference : null, ClientIdFor(key));
    }

    private sealed record NewClient(int HomeLocationId, string FirstName, string LastName, string Address, string City, string State,
        string PostalCode, DateOnly BirthDate, string MobilePhone, string ReferredBy);

    /// <summary>Finds the shopper's studio client, creating it once (with the details of the first booking) when it does not exist.</summary>
    private async Task EnsureClientAsync(Shopper shopper, JsonElement body, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (await _gateway.GetClientAsync(shopper.ClientId, ct) is not null) return;

            var details = await ReadNewClientAsync(shopper, body, ct);
            var key = "client:" + shopper.Key;
            var (outcome, existing) = await _claims.TryClaimAsync(key, shopper.Key, "client", ct);
            switch (outcome)
            {
                case ClaimOutcome.Won:
                    await CreateClientAsync(shopper, details, key, ct);
                    return;
                case ClaimOutcome.Done:
                    // a completed claim whose client has vanished at the studio: start over
                    await _claims.ReleaseAsync(key);
                    break;
                case ClaimOutcome.InFlight:
                    for (var i = 0; i < 12; i++)
                    {
                        await Task.Delay(500, ct);
                        if (await _gateway.GetClientAsync(shopper.ClientId, ct) is not null) return;
                        if (await _claims.GetAsync(key, ct) is null) break;
                    }
                    if (await _gateway.GetClientAsync(shopper.ClientId, ct) is not null) return;
                    if (await _claims.GetAsync(key, ct) is not null)
                        throw StudioException.Conflict("Your studio account is being created; please try again in a moment.");
                    break;
                case ClaimOutcome.Stale:
                    if (await _gateway.GetClientAsync(shopper.ClientId, ct) is not null) return;
                    await _claims.ReleaseAsync(key);
                    break;
            }
        }
        throw StudioException.Conflict("Your studio account could not be created right now; please try again.");
    }

    private async Task CreateClientAsync(Shopper shopper, NewClient d, string claimKey, CancellationToken ct)
    {
        try
        {
            var res = await _gateway.AddClientAsync(new AddClientRequest
            {
                NewId = shopper.ClientId,
                FirstName = d.FirstName,
                LastName = d.LastName,
                Email = shopper.Email,
                AddressLine1 = d.Address,
                City = d.City,
                State = d.State,
                PostalCode = d.PostalCode,
                BirthDate = new DateTimeOffset(d.BirthDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                MobilePhone = d.MobilePhone,
                ReferredBy = d.ReferredBy,
                HomeLocation = new Location { Id = d.HomeLocationId },
            }, ct);
            if (res.Client?.Id is null && res.Status?.ToString() != "PartialSuccess")
                throw new StudioException(424, "The studio did not confirm the new client.", StudioFailure.UnknownOutcome);
            await _claims.CompleteAsync(claimKey, shopper.ClientId, ct);
        }
        catch (StudioException se) when (se.Failure == StudioFailure.UnknownOutcome)
        {
            // the write may have landed: look the client up by the id we chose before answering
            bool? exists = null;
            try { exists = await _gateway.GetClientAsync(shopper.ClientId, ct) is not null; }
            catch (StudioException) { /* the re-read failed too: the claim stays in flight and the next request settles it */ }
            if (exists == true)
            {
                await _claims.CompleteAsync(claimKey, shopper.ClientId, ct);
                return;
            }
            if (exists == false) await _claims.ReleaseAsync(claimKey);
            throw;
        }
        catch (StudioException)
        {
            await _claims.ReleaseAsync(claimKey);
            throw;
        }
    }

    private async Task<NewClient> ReadNewClientAsync(Shopper shopper, JsonElement body, CancellationToken ct)
    {
        var missing = new List<string>();
        string? Text(params string[] names) => JsonBody.Text(body, names);

        var homeLocation = JsonBody.Int(body, "homeLocationId", "homeLocation", "homeLocationID", "locationId");
        var address = Text("streetAddress", "addressLine1", "address", "street", "address1");
        var city = Text("city", "town");
        var state = Text("state", "stateProvince", "province", "region");
        var postal = Text("postalCode", "zip", "zipCode", "postcode");
        var birth = Text("dateOfBirth", "birthDate", "birthday", "dob");
        var mobile = Text("mobilePhone", "mobileNumber", "mobile", "phone", "phoneNumber", "cellPhone");
        var referred = Text("referredBy", "howDidYouHear", "howHeard", "howDidYouHearAboutUs", "referral", "referralSource", "heardAboutUs");

        if (homeLocation is null) missing.Add("homeLocationId");
        if (address is null) missing.Add("streetAddress");
        if (city is null) missing.Add("city");
        if (state is null) missing.Add("state");
        if (postal is null) missing.Add("postalCode");
        if (birth is null) missing.Add("dateOfBirth");
        if (mobile is null) missing.Add("mobilePhone");
        if (referred is null) missing.Add("referredBy");
        if (missing.Count > 0)
            throw StudioException.BadRequest("This is your first booking, so the studio needs your details. Missing: " + string.Join(", ", missing) + ".");

        if (!DateOnly.TryParse(birth, CultureInfo.InvariantCulture, DateTimeStyles.None, out var birthDate)
            && !(DateTimeOffset.TryParse(birth, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto) && (birthDate = DateOnly.FromDateTime(dto.DateTime)) == birthDate))
            throw StudioException.BadRequest("'dateOfBirth' must be a date such as 1990-05-31.");
        var clock = await _gateway.GetClockAsync(ct);
        if (birthDate >= clock.Today || birthDate.Year < 1900)
            throw StudioException.BadRequest("'dateOfBirth' must be a date in the past.");

        var locations = await _gateway.GetLocationsAsync(ct);
        if (!locations.Any(l => l.Id == homeLocation))
            throw StudioException.BadRequest($"'homeLocationId' {homeLocation} is not one of the studio's locations ({string.Join(", ", locations.Select(l => l.Id))}).");

        var referrals = await _gateway.GetReferralTypesAsync(ct);
        var canonical = referrals.FirstOrDefault(r => r.Equals(referred!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (canonical is null)
            throw StudioException.BadRequest($"'referredBy' must be one of: {string.Join(", ", referrals)}.");

        // fields the studio can require of every client that this app does not collect
        var required = await _gateway.GetRequiredClientFieldsAsync(ct);
        var unsupported = required.Where(f => !Collected.Contains(f, StringComparer.OrdinalIgnoreCase)).ToList();
        if (unsupported.Count > 0)
            throw StudioException.Unprocessable("The studio requires details this app cannot collect: " + string.Join(", ", unsupported) + ".");

        var (first, last) = NamesFor(shopper, Text("firstName", "givenName"), Text("lastName", "familyName", "surname"));
        return new NewClient(homeLocation!.Value, first, last, address!.Trim(), city!.Trim(), state!.Trim(), postal!.Trim(), birthDate, mobile!.Trim(), canonical);
    }

    private static readonly string[] Collected =
        ["FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone", "ReferredBy", "HomeLocation", "HomeLocationId"];

    /// <summary>The client's name comes from the eShop identity (its user name or email) unless the caller supplies one.</summary>
    private static (string First, string Last) NamesFor(Shopper shopper, string? first, string? last)
    {
        if (!string.IsNullOrWhiteSpace(first) && !string.IsNullOrWhiteSpace(last)) return (first.Trim(), last.Trim());
        var local = (shopper.Email ?? shopper.UserName).Split('@')[0];
        var parts = local.Split(['.', '_', '-', '+', ' '], StringSplitOptions.RemoveEmptyEntries);
        string Title(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..].ToLowerInvariant();
        var f = !string.IsNullOrWhiteSpace(first) ? first.Trim() : parts.Length > 0 ? Title(parts[0]) : "Shopper";
        var l = !string.IsNullOrWhiteSpace(last) ? last.Trim() : parts.Length > 1 ? Title(parts[^1]) : "Shopper";
        return (f, l);
    }

    // ═════════════════════════ claim pipeline for bookings ═════════════════════════

    /// <summary>
    /// claim → studio call → record the result. A second request for the same booking is refused by the claim store and
    /// answered with the first one's result, so the mobile app's resend is a success, never a duplicate or a failure.
    /// </summary>
    private async Task<StudioBooking> ClaimedAsync(string key, Shopper shopper, string kind,
        Func<CancellationToken, Task<StudioBooking?>> findExisting, Func<CancellationToken, Task<StudioBooking>> book, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var (outcome, _) = await _claims.TryClaimAsync(key, shopper.Key, kind, ct);
            switch (outcome)
            {
                case ClaimOutcome.Won:
                    try
                    {
                        var made = await book(ct);
                        await _claims.CompleteAsync(key, made.BookingId, ct);
                        return made;
                    }
                    catch (StudioException se) when (se.Failure == StudioFailure.UnknownOutcome)
                    {
                        // the booking may exist: settle it by reading the studio's schedule
                        StudioBooking? found;
                        try { found = await findExisting(ct); }
                        catch (StudioException) { throw; } // re-read failed: the claim stays in flight, the next request settles it
                        if (found is not null)
                        {
                            await _claims.CompleteAsync(key, found.BookingId, ct);
                            return found;
                        }
                        await _claims.ReleaseAsync(key);
                        throw;
                    }
                    catch (StudioException)
                    {
                        await _claims.ReleaseAsync(key);
                        throw;
                    }
                case ClaimOutcome.Done:
                    {
                        var found = await findExisting(ct);
                        if (found is not null) return found with { Replayed = true };
                        await _claims.ReleaseAsync(key); // the booking was removed behind our back: book again
                        break;
                    }
                case ClaimOutcome.InFlight:
                    {
                        for (var i = 0; i < 12; i++)
                        {
                            await Task.Delay(500, ct);
                            var row = await _claims.GetAsync(key, ct);
                            if (row is null) break;
                            if (row.Status == StudioClaimStatus.Done) break;
                        }
                        var current = await _claims.GetAsync(key, ct);
                        if (current is null) break;
                        var found = await findExisting(ct);
                        if (found is not null)
                        {
                            if (current.Status != StudioClaimStatus.Done) await _claims.CompleteAsync(key, found.BookingId, ct);
                            return found with { Replayed = true };
                        }
                        if (current.Status == StudioClaimStatus.Done) { await _claims.ReleaseAsync(key); break; }
                        throw StudioException.Conflict("This booking is already being made; please try again in a moment.");
                    }
                case ClaimOutcome.Stale:
                    {
                        var found = await findExisting(ct);
                        if (found is not null)
                        {
                            await _claims.CompleteAsync(key, found.BookingId, ct);
                            return found with { Replayed = true };
                        }
                        await _claims.ReleaseAsync(key);
                        break;
                    }
            }
        }
        throw StudioException.Conflict("This booking could not be completed right now; please try again.");
    }

    private static bool IsCancelledStatus(string? status) =>
        status is not null && (status.Equals("Cancelled", StringComparison.OrdinalIgnoreCase) || status.Equals("LateCancelled", StringComparison.OrdinalIgnoreCase));

    private async Task<List<VisitWithWaitlistInfo>> ScheduleAsync(Shopper shopper, CancellationToken ct)
    {
        var clock = await _gateway.GetClockAsync(ct);
        var visits = await _gateway.GetScheduleAsync(shopper.ClientId, clock.Today.AddDays(-1), clock.Today.AddDays(LookAheadDays), ct);
        return visits.Where(v => !IsCancelledStatus(v.AppointmentStatus?.ToString()) && v.LateCancelled != true).ToList();
    }

    private async Task<VisitWithWaitlistInfo?> FindClassVisitAsync(Shopper shopper, int classId, CancellationToken ct) =>
        (await ScheduleAsync(shopper, ct)).FirstOrDefault(v => v.ClassId == classId && v.Id is > 0 && v.WaitlistInfo?.WaitlistId is null);

    private static StudioBooking ClassBookingOf(VisitWithWaitlistInfo v, SiteClock clock) =>
        new(v.Id!.Value.ToString(CultureInfo.InvariantCulture), "class",
            clock.IsoOfOffsetless(v.StartDateTime!.Value), clock.IsoOfOffsetless(v.EndDateTime ?? v.StartDateTime!.Value),
            v.ClassId, null, v.StaffId, v.LocationId, v.Name, false);

    // ═════════════════════════ 3a. book a class ═════════════════════════

    public async Task<StudioBooking> BookClassAsync(ClaimsPrincipal principal, JsonElement body, CancellationToken ct)
    {
        var classId = JsonBody.Int(body, "classId", "id") ?? throw StudioException.BadRequest("'classId' is required.");
        var shopper = await ResolveCallerAsync(principal);
        return await BookClassForAsync(shopper, classId, body, adminOverride: false, ct);
    }

    public async Task<StudioBooking> AdminBookClassAsync(JsonElement body, CancellationToken ct)
    {
        var reference = JsonBody.Text(body, "shopper", "shopperUserName", "userName", "user", "email", "shopperId", "userId")
            ?? throw StudioException.BadRequest("'shopper' is required.");
        var classId = JsonBody.Int(body, "classId", "class", "id") ?? throw StudioException.BadRequest("'classId' is required.");
        var shopper = await ResolveShopperAsync(reference);
        if (await _gateway.GetClientAsync(shopper.ClientId, ct) is null)
            throw StudioException.Unprocessable("That shopper is not a studio client yet; they become one with their first booking.");
        return await BookClassForAsync(shopper, classId, body, adminOverride: true, ct);
    }

    private async Task<StudioBooking> BookClassForAsync(Shopper shopper, int classId, JsonElement body, bool adminOverride, CancellationToken ct)
    {
        var clock = await _gateway.GetClockAsync(ct);
        var key = $"classbook:{shopper.Key}:{classId}";

        async Task<StudioBooking?> FindExisting(CancellationToken c)
        {
            var visit = await FindClassVisitAsync(shopper, classId, c);
            return visit is null ? null : ClassBookingOf(visit, clock);
        }

        // a retry of a booking that already succeeded is answered before anything else is checked
        var prior = await _claims.GetAsync(key, ct);
        if (prior?.Status == StudioClaimStatus.Done && await FindExisting(ct) is { } replay) return replay with { Replayed = true };

        var cls = await FindClassAsync(classId, clock, ct);
        if (cls is null) throw StudioException.NotFound($"Class {classId} was not found in the studio's timetable.");
        if (cls.IsCanceled == true) throw StudioException.Conflict("That class has been cancelled.");
        if (cls.StartDateTime is null || clock.InstantOfWall(SiteClock.WallOf(cls.StartDateTime.Value)) <= clock.UtcNow)
            throw StudioException.Conflict("That class has already started.");
        if (!adminOverride)
        {
            if (!IsAttendable(cls, clock))
                throw IsFull(cls) ? StudioException.Conflict("That class is full.") : StudioException.Unprocessable("That class cannot be booked online.");
        }
        else if (IsFull(cls))
        {
            throw StudioException.Conflict("That class is full.");
        }

        if (!adminOverride) await EnsureClientAsync(shopper, body, ct);

        return await ClaimedAsync(key, shopper, "classbook", FindExisting, async c =>
        {
            var res = await _gateway.AddClientToClassAsync(shopper.ClientId, classId, c);
            var visit = res.Visit;
            if (visit?.WaitlistEntryId is not null)
                throw StudioException.Conflict("That class is full; you were not booked into it.");
            if (visit?.Id is null)
                throw new StudioException(424, "The studio did not confirm the booking.", StudioFailure.UnknownOutcome);
            _log.LogInformation("Booked class {ClassId} for a shopper", classId);
            return new StudioBooking(visit.Id.Value.ToString(CultureInfo.InvariantCulture), "class",
                clock.IsoOfOffsetless(visit.StartDateTime ?? cls.StartDateTime.Value),
                clock.IsoOfOffsetless(visit.EndDateTime ?? cls.EndDateTime ?? cls.StartDateTime.Value),
                classId, null, visit.StaffId, visit.LocationId, cls.ClassDescription?.Name, false);
        }, ct);
    }

    private async Task<Class?> FindClassAsync(int classId, SiteClock clock, CancellationToken ct)
    {
        var (classes, _) = await _gateway.GetClassesAsync(clock.Today.AddDays(-1), clock.Today.AddDays(LookAheadDays), [classId], ct);
        return classes.FirstOrDefault(c => c.Id == classId);
    }

    // ═════════════════════════ 3b. book a one-to-one session ═════════════════════════

    public async Task<StudioBooking> BookAppointmentAsync(ClaimsPrincipal principal, JsonElement body, CancellationToken ct)
    {
        var sessionTypeId = JsonBody.Int(body, "sessionTypeId", "sessionType", "typeId") ?? throw StudioException.BadRequest("'sessionTypeId' is required.");
        var startText = JsonBody.Text(body, "startTime", "startDateTime", "start") ?? throw StudioException.BadRequest("'startTime' is required.");
        var wantStaff = JsonBody.Long(body, "staffId", "trainerId");
        var wantLocation = JsonBody.Int(body, "appointmentLocationId", "locationId");

        var shopper = await ResolveCallerAsync(principal);
        var clock = await _gateway.GetClockAsync(ct);
        var type = await GetAppointmentTypeAsync(sessionTypeId, ct);
        var length = LengthOf(type);

        var start = ParseInstant(startText, clock);
        var wall = clock.WallOfInstant(start);
        if (start <= clock.UtcNow) throw StudioException.Unprocessable("That start time is in the past.");

        var grid = await _gateway.GetSessionTimeGridAsync(sessionTypeId, ct);
        if (!grid.Contains(wall.TimeOfDay) || wall.Second != 0)
            throw StudioException.Unprocessable($"{clock.Iso(wall)} is not a time a '{type.Name}' session can start.");

        var wire = SiteClock.ForWire(wall);
        var key = $"apptbook:{shopper.Key}:{sessionTypeId}:{start.UtcTicks}";
        var partnerRef = "eshop-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..24].ToLowerInvariant();

        async Task<StudioBooking?> FindExisting(CancellationToken c)
        {
            var day = DateOnly.FromDateTime(wall);
            var appts = await _gateway.GetAppointmentsAsync(shopper.ClientId, day.AddDays(-1), day.AddDays(1), c);
            var a = appts.FirstOrDefault(x => x.SessionTypeId == sessionTypeId && x.Id is not null
                && x.StartDateTime is not null && SiteClock.WallOf(x.StartDateTime.Value) == wall
                && !IsCancelledStatus(x.Status?.ToString()));
            return a is null ? null : AppointmentBooking(a.Id!.Value, sessionTypeId, a.StaffId, a.LocationId, type.Name, clock, start, length);
        }

        var prior = await _claims.GetAsync(key, ct);
        if (prior?.Status == StudioClaimStatus.Done && await FindExisting(ct) is { } replay) return replay with { Replayed = true };

        // the trainer, location and resources come only from what the studio says is bookable at that time
        var availabilities = await _gateway.GetBookableItemsAsync(sessionTypeId, DateOnly.FromDateTime(wall), ct);
        var chosen = availabilities
            .Where(a => a.StartDateTime is not null && a.Staff?.Id is not null && a.Location?.Id is not null)
            .Where(a => a.StartDateTime!.Value <= start && start <= (a.BookableEndDateTime ?? a.EndDateTime?.AddMinutes(-length) ?? a.StartDateTime.Value))
            .Where(a => wantStaff is null || a.Staff!.Id == wantStaff)
            .Where(a => wantLocation is null || a.Location!.Id == wantLocation)
            .OrderBy(a => a.Staff!.Id).ThenBy(a => a.Location!.Id)
            .FirstOrDefault();
        if (chosen is null)
            throw StudioException.Conflict("No trainer is free for that session at that time.");

        IReadOnlyList<int>? resources = null;
        if (type.ResourceRequired == true)
        {
            var resource = chosen.ResourceAvailabilities?.FirstOrDefault(r => r.ResourceId is not null && (r.StartDateTime is null || r.StartDateTime <= start) && (r.EndDateTime is null || r.EndDateTime >= start.AddMinutes(length)));
            if (resource?.ResourceId is null) throw StudioException.Conflict("No room is free for that session at that time.");
            resources = [resource.ResourceId.Value];
        }

        await EnsureClientAsync(shopper, body, ct);

        return await ClaimedAsync(key, shopper, "apptbook", FindExisting, async c =>
        {
            var res = await _gateway.AddAppointmentAsync(new AddAppointmentRequest
            {
                ClientId = shopper.ClientId,
                LocationId = chosen.Location!.Id!.Value,
                SessionTypeId = sessionTypeId,
                StaffId = chosen.Staff!.Id,
                StartDateTime = wire,
                EndDateTime = SiteClock.ForWire(wall.AddMinutes(length)),
                ResourceIds = resources,
                PartnerExternalId = partnerRef,
            }, c);
            if (res.Appointment?.Id is null)
                throw new StudioException(424, "The studio did not confirm the booking.", StudioFailure.UnknownOutcome);
            _log.LogInformation("Booked appointment of session type {SessionTypeId} for a shopper", sessionTypeId);
            return AppointmentBooking(res.Appointment.Id.Value, sessionTypeId, chosen.Staff.Id, chosen.Location.Id, type.Name, clock, start, length);
        }, ct);
    }

    private static StudioBooking AppointmentBooking(long id, int sessionTypeId, long? staffId, int? locationId, string? name, SiteClock clock, DateTimeOffset start, int length) =>
        new(id.ToString(CultureInfo.InvariantCulture), "appointment", clock.IsoOfInstant(start), clock.IsoOfInstant(start.AddMinutes(length)),
            null, sessionTypeId, staffId, locationId, name, false);

    // ═════════════════════════ 4. cancel ═════════════════════════

    public Task<StudioCancellation> CancelClassBookingAsync(ClaimsPrincipal principal, string bookingId, CancellationToken ct) =>
        CancelAsync(principal, bookingId, isClass: true, ct);

    public Task<StudioCancellation> CancelAppointmentBookingAsync(ClaimsPrincipal principal, string bookingId, CancellationToken ct) =>
        CancelAsync(principal, bookingId, isClass: false, ct);

    private async Task<StudioCancellation> CancelAsync(ClaimsPrincipal principal, string bookingText, bool isClass, CancellationToken ct)
    {
        if (!long.TryParse(bookingText, NumberStyles.None, CultureInfo.InvariantCulture, out var bookingId))
            throw StudioException.BadRequest("'bookingId' must be a number.");
        var shopper = await ResolveCallerAsync(principal);
        var kind = isClass ? "class" : "appointment";
        var key = $"cancel:{kind}:{shopper.Key}:{bookingId}";
        var done = new StudioCancellation(bookingId.ToString(CultureInfo.InvariantCulture), true);

        // a retried cancellation of a booking we already cancelled is a success
        if ((await _claims.GetAsync(key, ct))?.Status == StudioClaimStatus.Done) return done;

        // ownership: only the caller's own schedule is searched, so someone else's booking is "not found"
        if (await _gateway.GetClientAsync(shopper.ClientId, ct) is null) throw StudioException.NotFound("Booking not found.");

        async Task<VisitWithWaitlistInfo?> FindOwn(CancellationToken c) =>
            (await ScheduleAsync(shopper, c)).FirstOrDefault(v => isClass ? v.ClassId > 0 && v.Id == bookingId : v.AppointmentId == bookingId);

        var visit = await FindOwn(ct);
        if (visit is null) throw StudioException.NotFound("Booking not found.");

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var (outcome, _) = await _claims.TryClaimAsync(key, shopper.Key, "cancel", ct);
            switch (outcome)
            {
                case ClaimOutcome.Done:
                    return done;
                case ClaimOutcome.InFlight:
                    for (var i = 0; i < 12; i++)
                    {
                        await Task.Delay(500, ct);
                        var row = await _claims.GetAsync(key, ct);
                        if (row is null || row.Status == StudioClaimStatus.Done) break;
                    }
                    if ((await _claims.GetAsync(key, ct)) is { } still)
                    {
                        if (still.Status == StudioClaimStatus.Done) return done;
                        if (await FindOwn(ct) is null)
                        {
                            await FinishCancelAsync(key, shopper, kind, bookingId, ct);
                            return done;
                        }
                        throw StudioException.Conflict("This booking is already being cancelled; please try again in a moment.");
                    }
                    break;
                case ClaimOutcome.Stale:
                    if (await FindOwn(ct) is null)
                    {
                        await FinishCancelAsync(key, shopper, kind, bookingId, ct);
                        return done;
                    }
                    await _claims.ReleaseAsync(key);
                    break;
                case ClaimOutcome.Won:
                    {
                        StudioException? failure = null;
                        try
                        {
                            if (isClass) await _gateway.RemoveClientFromClassAsync(shopper.ClientId, visit.ClassId!.Value, bookingId, ct);
                            else await _gateway.CancelAppointmentAsync(bookingId, ct);
                        }
                        catch (StudioException se)
                        {
                            failure = se;
                        }

                        if (failure is null || failure.Failure == StudioFailure.UnknownOutcome)
                        {
                            // success, or an answer we could not read: the schedule tells which
                            VisitWithWaitlistInfo? remaining;
                            try { remaining = await FindOwn(ct); }
                            catch (StudioException) when (failure is not null) { throw failure; }
                            if (remaining is null)
                            {
                                await FinishCancelAsync(key, shopper, kind, bookingId, ct);
                                return done;
                            }
                            await _claims.ReleaseAsync(key);
                            throw failure ?? StudioException.Unprocessable("The studio did not cancel that booking.");
                        }
                        await _claims.ReleaseAsync(key);
                        throw failure;
                    }
            }
        }
        throw StudioException.Conflict("This booking could not be cancelled right now; please try again.");
    }

    private async Task FinishCancelAsync(string key, Shopper shopper, string kind, long bookingId, CancellationToken ct)
    {
        await _claims.CompleteAsync(key, bookingId.ToString(CultureInfo.InvariantCulture), ct);
        // the shopper may book the same class or time again later
        await _claims.ReleaseByReferenceAsync(shopper.Key, kind == "class" ? "classbook" : "apptbook", bookingId.ToString(CultureInfo.InvariantCulture));
    }

    // ═════════════════════════ 5. trainers ═════════════════════════

    public async Task<StudioTrainerList> ListTrainersAsync(CancellationToken ct)
    {
        var (staff, complete) = await _gateway.GetStaffAsync(ct);
        var trainers = staff
            .Where(s => s.Active != false && (s.ClassTeacher == true || s.AppointmentInstructor == true) && s.Id is not null)
            .OrderBy(s => s.LastName).ThenBy(s => s.FirstName).ThenBy(s => s.Id)
            .Select(s => new StudioTrainer(s.Id, s.FirstName, s.LastName, s.DisplayName ?? s.Name, s.Bio, s.ImageUrl, s.Email,
                s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country))
            .ToList();
        return new StudioTrainerList(trainers, complete);
    }

    // ═════════════════════════ helpers ═════════════════════════

    private static DateOnly? ParseDay(string? text, string name, SiteClock clock)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim();
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        if (HasOffset(text) && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
            return DateOnly.FromDateTime(clock.WallOfInstant(dto));
        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) return DateOnly.FromDateTime(dt);
        throw StudioException.BadRequest($"'{name}' must be a date such as 2026-12-31.");
    }

    private static bool HasOffset(string text) =>
        System.Text.RegularExpressions.Regex.IsMatch(text, @"(Z|[+-]\d{2}:?\d{2})$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static DateTimeOffset ParseInstant(string text, SiteClock clock)
    {
        text = text.Trim();
        if (HasOffset(text))
        {
            if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto)) return dto;
        }
        else if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
        {
            // no offset: the studio's own wall clock
            return clock.InstantOfWall(dt);
        }
        throw StudioException.BadRequest("'startTime' must be an ISO-8601 date-time such as 2026-12-31T09:00:00-08:00.");
    }
}

/// <summary>Lenient reader for the JSON bodies of the booking endpoints (top level or inside a nested client object).</summary>
public static class JsonBody
{
    private static readonly string[] Nested = ["client", "newClient", "clientDetails", "details", "profile"];

    private static IEnumerable<JsonElement> Scopes(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) yield break;
        yield return root;
        foreach (var n in Nested)
            foreach (var p in root.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.Object && p.Name.Equals(n, StringComparison.OrdinalIgnoreCase))
                    yield return p.Value;
    }

    private static JsonElement? Find(JsonElement root, string[] names)
    {
        foreach (var scope in Scopes(root))
            foreach (var name in names)
                foreach (var p in scope.EnumerateObject())
                    if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                        return p.Value;
        return null;
    }

    public static string? Text(JsonElement root, params string[] names)
    {
        var v = Find(root, names);
        if (v is null) return null;
        var s = v.Value.ValueKind switch
        {
            JsonValueKind.String => v.Value.GetString(),
            JsonValueKind.Number => v.Value.GetRawText(),
            _ => null,
        };
        return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    }

    public static long? Long(JsonElement root, params string[] names)
    {
        var s = Text(root, names);
        return s is not null && long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    public static int? Int(JsonElement root, params string[] names)
    {
        var n = Long(root, names);
        return n is >= int.MinValue and <= int.MaxValue ? (int)n.Value : null;
    }
}
