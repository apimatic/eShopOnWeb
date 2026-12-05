using System;
using System.Collections.Generic;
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
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Studio clients, bookings and cancellations. Every write follows one order: claim in our own
/// store (a primary key, so a second caller is refused before it reaches the studio) -> studio call
/// -> record the result on the claim. A second caller waits for the first and gets its result.
/// </summary>
public class StudioBookings
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    /// <summary>A claim still unsettled after this long belongs to a request that died; it is reconciled.</summary>
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(60);

    private readonly CatalogContext _db;
    private readonly MindbodyGateway _gw;
    private readonly StudioReads _reads;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioBookings> _logger;

    public StudioBookings(CatalogContext db, MindbodyGateway gw, StudioReads reads,
        UserManager<ApplicationUser> users, ILogger<StudioBookings> logger)
    {
        _db = db;
        _gw = gw;
        _reads = reads;
        _users = users;
        _logger = logger;
    }

    // ---- claim store helpers ------------------------------------------------------------------

    private async Task<bool> TryInsertAsync(object entity, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        _db.Add(entity);
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    private async Task SaveAsync(CancellationToken ct)
    {
        try { await _db.SaveChangesAsync(ct); }
        finally { _db.ChangeTracker.Clear(); }
    }

    private async Task DeleteIfAsync<T>(T? entity, CancellationToken ct) where T : class
    {
        if (entity is null) return;
        _db.ChangeTracker.Clear();
        _db.Remove(entity);
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { /* already gone */ }
        finally { _db.ChangeTracker.Clear(); }
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16].ToLowerInvariant();

    // ---- the studio client (created once per shopper) -----------------------------------------------

    public async Task<StudioClientLink?> FindLinkAsync(string username, CancellationToken ct) =>
        await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.Username == username && l.State == StudioClientLink.Created, ct);

    /// <summary>The caller's studio client; created from the eShop identity on the first booking.</summary>
    public async Task<string> EnsureClientAsync(string username, NewClientDetails? details, CancellationToken ct)
    {
        for (var round = 0; round < 8; round++)
        {
            var link = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.Username == username, ct);
            if (link is { State: StudioClientLink.Created, MindbodyClientId: not null }) return link.MindbodyClientId;

            if (link is null)
            {
                var checkedDetails = await ValidateNewClientAsync(details, ct);
                var mine = new StudioClientLink
                {
                    Username = username,
                    Reference = "es" + Hash(username),
                    State = StudioClientLink.Claimed,
                    CreatedUtc = _gw.UtcNow.UtcDateTime,
                };
                if (await TryInsertAsync(mine, ct))
                    return await CreateClientAsync(mine, checkedDetails, username, ct);
                continue; // lost the race: look at what the winner did
            }

            // Another request is creating this client: wait for it, within the budget.
            if (_gw.UtcNow.UtcDateTime - link.CreatedUtc > StaleAfter)
            {
                var found = await FindClientByReferenceAsync(link.Reference, ct);
                if (found is not null)
                {
                    await MarkLinkCreatedAsync(username, found, ct);
                    return found;
                }
                await DeleteIfAsync(await _db.StudioClientLinks.FirstOrDefaultAsync(l => l.Username == username && l.State == StudioClientLink.Claimed, ct), ct);
                continue;
            }
            await DelayOrInProgress(ct);
        }
        throw StudioException.Conflict("Your studio profile is still being created; please try again.");
    }

    private async Task DelayOrInProgress(CancellationToken ct)
    {
        try { await Task.Delay(PollInterval, ct); }
        catch (OperationCanceledException) { throw StudioException.Conflict("This request is already in progress; please try again shortly."); }
    }

    private async Task<NewClientDetails> ValidateNewClientAsync(NewClientDetails? d, CancellationToken ct)
    {
        var missing = new List<string>();
        if (d?.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d?.AddressLine1)) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(d?.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d?.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d?.PostalCode)) missing.Add("postalCode");
        if (d?.BirthDate is null) missing.Add("birthDate");
        if (string.IsNullOrWhiteSpace(d?.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d?.ReferredBy)) missing.Add("referredBy");
        if (missing.Count > 0)
            throw StudioException.BadRequest("Your first booking needs your studio details; missing: " + string.Join(", ", missing) + ".");
        if (d!.BirthDate!.Value.Date >= _gw.UtcNow.UtcDateTime.Date)
            throw StudioException.BadRequest("birthDate must be in the past.");

        await _reads.RequireLocationAsync(d.HomeLocationId!.Value, ct);

        var referral = await _gw.CallAsync((tok, c) => _gw.Client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = _gw.SiteId, Authorization = tok, RequestIncludeInactive = true }, cancellationToken: c), ct);
        var types = referral.ReferralTypes ?? [];
        if (types.Count > 0)
        {
            var match = types.FirstOrDefault(t => string.Equals(t, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match is null)
                throw StudioException.BadRequest("referredBy must be one of: " + string.Join(", ", types) + ".");
            d.ReferredBy = match;
        }
        return d;
    }

    private async Task<string> CreateClientAsync(StudioClientLink claim, NewClientDetails d, string username, CancellationToken ct)
    {
        var user = await _users.FindByNameAsync(username);
        var email = user?.Email ?? (username.Contains('@') ? username : null);
        var local = username.Split('@')[0];
        var request = new AddClientOperationRequest
        {
            SiteId = _gw.SiteId,
            Body = new AddClientRequest
            {
                FirstName = string.IsNullOrWhiteSpace(d.FirstName) ? local : d.FirstName.Trim(),
                LastName = string.IsNullOrWhiteSpace(d.LastName) ? "(eShop)" : d.LastName.Trim(),
                Email = email,
                AddressLine1 = d.AddressLine1,
                City = d.City,
                State = d.State,
                PostalCode = d.PostalCode,
                BirthDate = new DateTimeOffset(DateTime.SpecifyKind(d.BirthDate!.Value.Date, DateTimeKind.Utc)),
                MobilePhone = d.MobilePhone,
                ReferredBy = d.ReferredBy,
                HomeLocation = new Location { Id = d.HomeLocationId },
                NewId = claim.Reference,
                SendAccountEmails = false,
                SendPromotionalEmails = false,
                SendScheduleEmails = false,
            },
        };

        string? clientId = null;
        try
        {
            var r = await _gw.CallAsync((tok, c) => _gw.Client.ClientApi.AddClient(request with { Authorization = tok }, MindbodyGateway.NoRetry, c), ct);
            clientId = r.Client?.Id;
        }
        catch (StudioException ex)
        {
            // Unknown outcome, or the studio says the reference is taken: either way the client may exist now.
            clientId = await TryFindClientByReferenceAsync(claim.Reference);
            if (clientId is null)
            {
                await ReleaseLinkAsync(username);
                if (ex.StatusCode == 409 || (ex.InnerException is ApiException a && (int)a.StatusCode == 409))
                    throw StudioException.Conflict("The studio already has a client with your details; please contact the studio.");
                throw;
            }
        }
        clientId ??= await FindClientByReferenceAsync(claim.Reference, ct);
        if (clientId is null)
        {
            await ReleaseLinkAsync(username);
            throw new StudioException(424, "The studio did not return your client record.");
        }
        await MarkLinkCreatedAsync(username, clientId, ct);
        _logger.LogInformation("Studio client created for {User}", username);
        return clientId;
    }

    // Reconciliation reads use their own token so a cancelled request can still settle its claim.
    private async Task<string?> TryFindClientByReferenceAsync(string reference)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { return await FindClientByReferenceAsync(reference, cts.Token); }
        catch (StudioException) { return null; }
    }

    private async Task<string?> FindClientByReferenceAsync(string reference, CancellationToken ct)
    {
        var r = await _gw.CallAsync((tok, c) => _gw.Client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = tok,
            RequestClientIDs = [reference],
            RequestIncludeInactive = true,
        }, cancellationToken: c), ct);
        return r.Clients?.FirstOrDefault(c => string.Equals(c.Id, reference, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private async Task MarkLinkCreatedAsync(string username, string clientId, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var link = await _db.StudioClientLinks.FirstOrDefaultAsync(l => l.Username == username, CancellationToken.None);
        if (link is null) return;
        link.State = StudioClientLink.Created;
        link.MindbodyClientId = clientId;
        await SaveAsync(CancellationToken.None);
    }

    private async Task ReleaseLinkAsync(string username)
    {
        _db.ChangeTracker.Clear();
        await DeleteIfAsync(await _db.StudioClientLinks.FirstOrDefaultAsync(l => l.Username == username && l.State == StudioClientLink.Claimed), CancellationToken.None);
    }

    // ---- claim a booking ----------------------------------------------------------------------------

    private async Task<(StudioBooking Row, bool Owner)> ClaimBookingAsync(StudioBooking candidate,
        Func<StudioBooking, Task> reconcileStale, CancellationToken ct)
    {
        for (var round = 0; round < 400; round++)
        {
            if (await TryInsertAsync(Clone(candidate), ct)) return (candidate, true);
            var existing = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b =>
                b.Username == candidate.Username && b.Kind == candidate.Kind && b.TargetKey == candidate.TargetKey, ct);
            if (existing is null) continue; // released: take the claim ourselves
            if (existing.State == StudioBooking.Booked) return (existing, false);
            if (existing.State == StudioBooking.Cancelled)
            {
                await DeleteIfAsync(await _db.StudioBookings.FirstOrDefaultAsync(b => b.Username == existing.Username
                    && b.Kind == existing.Kind && b.TargetKey == existing.TargetKey && b.State == StudioBooking.Cancelled, ct), ct);
                continue;
            }
            if (_gw.UtcNow.UtcDateTime - existing.CreatedUtc > StaleAfter)
            {
                await reconcileStale(existing);
                continue;
            }
            await DelayOrInProgress(ct);
        }
        throw StudioException.Conflict("This booking is already in progress; please try again shortly.");
    }

    private static StudioBooking Clone(StudioBooking b) => new()
    {
        Username = b.Username, Kind = b.Kind, TargetKey = b.TargetKey, State = b.State, Reference = b.Reference,
        BookingId = b.BookingId, ClientId = b.ClientId, ClassId = b.ClassId, StartUtc = b.StartUtc, EndUtc = b.EndUtc, CreatedUtc = b.CreatedUtc,
    };

    private async Task SettleBookingAsync(StudioBooking row, long bookingId)
    {
        _db.ChangeTracker.Clear();
        var tracked = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Username == row.Username && b.Kind == row.Kind && b.TargetKey == row.TargetKey);
        if (tracked is null) return;
        tracked.State = StudioBooking.Booked;
        tracked.BookingId = bookingId;
        await SaveAsync(CancellationToken.None);
        row.State = StudioBooking.Booked;
        row.BookingId = bookingId;
    }

    private async Task ReleaseBookingAsync(StudioBooking row)
    {
        _db.ChangeTracker.Clear();
        await DeleteIfAsync(await _db.StudioBookings.FirstOrDefaultAsync(b => b.Username == row.Username && b.Kind == row.Kind
            && b.TargetKey == row.TargetKey && b.State == StudioBooking.Claimed), CancellationToken.None);
    }

    // ---- class bookings -------------------------------------------------------------------------------

    /// <summary>A shopper books a place in a class (admin = false), or an operator places a shopper in one.</summary>
    public async Task<StudioBookingResponse> BookClassAsync(string username, int classId, NewClientDetails? details,
        bool admin, Guid correlationId, CancellationToken ct)
    {
        string clientId;
        if (admin)
        {
            var link = await FindLinkAsync(username, ct)
                ?? throw StudioException.Conflict("That shopper has no studio client yet; they must book once themselves.");
            clientId = link.MindbodyClientId!;
        }
        else
        {
            clientId = await EnsureClientAsync(username, details, ct);
        }

        var (found, truncated, _) = await _reads.ReadClassesAsync([classId], null, null, admin ? null : clientId, ct);
        var cls = found.FirstOrDefault(c => c.Id == classId);
        if (cls is null)
        {
            if (truncated) throw StudioException.Conflict("The class could not be verified; please try again.");
            throw StudioException.NotFound($"There is no class {classId} in the studio's timetable.");
        }
        if (cls.IsCanceled == true) throw StudioException.Conflict("That class is cancelled.");
        if (cls.EndDateTime is null || cls.StartDateTime is null) throw new StudioException(424, "The studio did not state the class times.");
        if (cls.StartDateTime <= _gw.UtcNow) throw StudioException.Conflict("That class has already started.");
        if (!StudioReads.IsOffered(cls, admin))
            throw StudioException.Conflict(StudioReads.IsFull(cls) ? "That class is full." : "That class is not open for booking.");

        var candidate = new StudioBooking
        {
            Username = username,
            Kind = StudioBooking.KindClass,
            TargetKey = classId.ToString(),
            State = StudioBooking.Claimed,
            Reference = "es-c-" + Hash($"{username}|{classId}"),
            ClientId = clientId,
            ClassId = classId,
            StartUtc = cls.StartDateTime.Value.UtcDateTime,
            EndUtc = cls.EndDateTime.Value.UtcDateTime,
            CreatedUtc = _gw.UtcNow.UtcDateTime,
        };
        var (row, owner) = await ClaimBookingAsync(candidate, async stale =>
        {
            var visit = await TryFindVisitAsync(stale.ClientId!, stale.ClassId!.Value, stale.StartUtc);
            if (visit is not null) await SettleBookingAsync(stale, visit.Value);
            else await ReleaseBookingAsync(stale);
        }, ct);

        if (!owner) return ToBookingResponse(row, correlationId);

        long? bookingId = null;
        try
        {
            var r = await _gw.CallAsync((tok, c) => _gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = tok,
                Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId },
            }, MindbodyGateway.NoRetry, c), ct);
            if (r.Visit?.Id is { } vid && r.Visit.WaitlistEntryId is null) bookingId = vid;
            else if (r.Visit?.WaitlistEntryId is not null)
            {
                await ReleaseBookingAsync(row);
                throw StudioException.Conflict("That class is full.");
            }
        }
        catch (StudioException)
        {
            // Unknown outcome, or the studio refused (e.g. already enrolled): if the place exists, it is the one wanted.
            var visit = await TryFindVisitAsync(clientId, classId, row.StartUtc);
            if (visit is null)
            {
                await ReleaseBookingAsync(row);
                throw;
            }
            bookingId = visit;
        }

        bookingId ??= await TryFindVisitAsync(clientId, classId, row.StartUtc);
        if (bookingId is null)
        {
            await ReleaseBookingAsync(row);
            throw new StudioException(424, "The studio did not confirm the booking.");
        }
        await SettleBookingAsync(row, bookingId.Value);
        _logger.LogInformation("Class {ClassId} booked for {User}: booking {BookingId}", classId, username, bookingId);
        return ToBookingResponse(row, correlationId);
    }

    private StudioBookingResponse ToBookingResponse(StudioBooking row, Guid correlationId)
    {
        var zone = _reads.CachedZone ?? TimeZoneInfo.Utc;
        return new StudioBookingResponse(correlationId, row.BookingId ?? 0, row.Kind == StudioBooking.KindClass ? "class" : "appointment",
            TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(row.StartUtc, DateTimeKind.Utc)), zone),
            TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(row.EndUtc, DateTimeKind.Utc)), zone),
            row.ClassId, null, null, null);
    }

    /// <summary>The visit id of the client's place in the class, read from the client's own schedule.</summary>
    private async Task<long?> TryFindVisitAsync(string clientId, int classId, DateTime startUtc)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var visits = await ReadScheduleAsync(clientId, startUtc, cts.Token);
            return visits.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true && v.Id is not null)?.Id;
        }
        catch (StudioException) { return null; }
    }

    private async Task<List<VisitWithWaitlistInfo>> ReadScheduleAsync(string clientId, DateTime aroundUtc, CancellationToken ct)
    {
        var (visits, truncated, _) = await StudioReads.PagedAsync<VisitWithWaitlistInfo>(async (offset, limit) =>
        {
            var r = await _gw.CallAsync((tok, c) => _gw.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = tok,
                RequestClientId = clientId,
                RequestStartDate = new DateTimeOffset(DateTime.SpecifyKind(aroundUtc.AddDays(-1), DateTimeKind.Utc)),
                RequestEndDate = new DateTimeOffset(DateTime.SpecifyKind(aroundUtc.AddDays(1), DateTimeKind.Utc)),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c), ct);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        });
        if (truncated) throw StudioException.Conflict("The client's schedule could not be fully read; please try again.");
        return visits;
    }

    // ---- appointment bookings -------------------------------------------------------------------------------

    public async Task<StudioBookingResponse> BookAppointmentAsync(string username, AppointmentBookingBody body, Guid correlationId, CancellationToken ct)
    {
        if (body.SessionTypeId is null) throw StudioException.BadRequest("sessionTypeId is required.");
        if (body.LocationId is null) throw StudioException.BadRequest("locationId is required.");
        if (body.StartTime is null) throw StudioException.BadRequest("startTime is required (ISO-8601 with offset).");
        var sessionTypeId = body.SessionTypeId.Value;
        var locationId = body.LocationId.Value;

        var type = await _reads.RequireAppointmentSessionTypeAsync(sessionTypeId, ct);
        await _reads.RequireLocationAsync(locationId, ct);
        var zone = await _reads.GetZoneAsync(ct);

        var start = body.StartTime.Value;
        if (start <= _gw.UtcNow) throw StudioException.BadRequest("startTime must be in the future.");
        var localStart = TimeZoneInfo.ConvertTime(start, zone);
        var grid = await _reads.ReadGridAsync(sessionTypeId, ct);
        if (!grid.Contains(localStart.TimeOfDay))
            throw StudioException.BadRequest("No session of this type starts at that time.");

        var dayStart = StudioReads.AtZone(localStart.Date, zone);
        var availabilities = await _reads.ReadBookableAsync(sessionTypeId, locationId, dayStart, ct);
        var free = availabilities.Where(a =>
            a.Staff?.Id is not null && a.StartDateTime is not null
            && (body.StaffId is null || a.Staff.Id == body.StaffId)
            && StudioReads.AtZone(a.StartDateTime.Value.DateTime, zone) <= start
            && start <= StudioReads.AtZone((a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime).Value.DateTime, zone)).ToList();
        if (free.Count == 0)
            throw StudioException.Conflict(body.StaffId is null ? "No trainer is free at that time." : "That trainer is not free at that time.");
        var staffId = free[0].Staff!.Id!.Value;

        var clientId = await EnsureClientAsync(username, body, ct);
        var minutes = type.DefaultTimeLength ?? 60;
        var targetKey = $"{sessionTypeId}:{start.UtcDateTime:yyyyMMddTHHmmss}";
        var candidate = new StudioBooking
        {
            Username = username,
            Kind = StudioBooking.KindAppointment,
            TargetKey = targetKey,
            State = StudioBooking.Claimed,
            Reference = "es-a-" + Hash($"{username}|{targetKey}"),
            ClientId = clientId,
            StartUtc = start.UtcDateTime,
            EndUtc = start.UtcDateTime.AddMinutes(minutes),
            CreatedUtc = _gw.UtcNow.UtcDateTime,
        };
        var (row, owner) = await ClaimBookingAsync(candidate, async stale =>
        {
            var id = await TryFindAppointmentAsync(stale.ClientId!, stale.Reference, stale.StartUtc);
            if (id is not null) await SettleBookingAsync(stale, id.Value);
            else await ReleaseBookingAsync(stale);
        }, ct);
        if (!owner) return WithAppointment(ToBookingResponse(row, correlationId), sessionTypeId, locationId, null);

        long? bookingId = null;
        try
        {
            var r = await _gw.CallAsync((tok, c) => _gw.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = tok,
                Body = new AddAppointmentRequest
                {
                    ClientId = clientId,
                    LocationId = locationId,
                    SessionTypeId = sessionTypeId,
                    StaffId = staffId,
                    StartDateTime = TimeZoneInfo.ConvertTime(start, zone),
                    EndDateTime = TimeZoneInfo.ConvertTime(start.AddMinutes(minutes), zone),
                    PartnerExternalId = row.Reference,
                },
            }, MindbodyGateway.NoRetry, c), ct);
            bookingId = r.Appointment?.Id;
        }
        catch (StudioException)
        {
            var id = await TryFindAppointmentAsync(clientId, row.Reference, row.StartUtc);
            if (id is null)
            {
                await ReleaseBookingAsync(row);
                throw;
            }
            bookingId = id;
        }
        bookingId ??= await TryFindAppointmentAsync(clientId, row.Reference, row.StartUtc);
        if (bookingId is null)
        {
            await ReleaseBookingAsync(row);
            throw new StudioException(424, "The studio did not confirm the booking.");
        }
        await SettleBookingAsync(row, bookingId.Value);
        _logger.LogInformation("Appointment booked for {User}: booking {BookingId}", username, bookingId);
        return WithAppointment(ToBookingResponse(row, correlationId), sessionTypeId, locationId, staffId);
    }

    private static StudioBookingResponse WithAppointment(StudioBookingResponse r, int sessionTypeId, int locationId, long? staffId) =>
        r with { SessionTypeId = sessionTypeId, LocationId = locationId, StaffId = staffId };

    private async Task<long?> TryFindAppointmentAsync(string clientId, string reference, DateTime startUtc)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var found = await ReadAppointmentsAsync(clientId, startUtc, null, cts.Token);
            return found.FirstOrDefault(a => a.PartnerExternalId == reference && a.Id is not null
                && a.Status != Status.Cancelled && a.Status != Status.LateCancelled)?.Id;
        }
        catch (StudioException) { return null; }
    }

    private async Task<List<Appointment>> ReadAppointmentsAsync(string clientId, DateTime aroundUtc, IReadOnlyList<int>? ids, CancellationToken ct)
    {
        var (items, truncated, _) = await StudioReads.PagedAsync<Appointment>(async (offset, limit) =>
        {
            var r = await _gw.CallAsync((tok, c) => _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = tok,
                RequestClientId = clientId,
                RequestAppointmentIds = ids,
                RequestStartDate = new DateTimeOffset(DateTime.SpecifyKind(aroundUtc.AddDays(-1), DateTimeKind.Utc)),
                RequestEndDate = new DateTimeOffset(DateTime.SpecifyKind(aroundUtc.AddDays(1), DateTimeKind.Utc)),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c), ct);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        });
        if (truncated) throw StudioException.Conflict("The appointments could not be fully read; please try again.");
        return items;
    }

    // ---- cancellations ----------------------------------------------------------------------------------------

    /// <summary>A booking the caller made (or an operator made for them); anything else is "not found".</summary>
    private async Task<StudioBooking> RequireOwnedAsync(string username, string kind, long bookingId, CancellationToken ct) =>
        await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Username == username && b.Kind == kind
            && b.BookingId == bookingId && b.State != StudioBooking.Claimed, ct)
        ?? throw StudioException.NotFound("There is no such booking of yours.");

    public async Task CancelClassBookingAsync(string username, long bookingId, CancellationToken ct)
    {
        var row = await RequireOwnedAsync(username, StudioBooking.KindClass, bookingId, ct);
        if (row.State == StudioBooking.Cancelled) return;
        if (row.StartUtc <= _gw.UtcNow.UtcDateTime) throw StudioException.Conflict("That class has already started.");
        if (bookingId > int.MaxValue) throw StudioException.BadRequest("Unsupported booking id.");

        var settled = await ClaimCancellationAsync(StudioBooking.KindClass, bookingId, ct);
        if (settled) return;
        try
        {
            var visits = await ReadScheduleAsync(row.ClientId!, row.StartUtc, ct);
            var present = visits.Any(v => v.Id == bookingId && v.ClassId == row.ClassId && v.LateCancelled != true);
            if (present)
            {
                try
                {
                    await _gw.CallAsync((tok, c) => _gw.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                    {
                        SiteId = _gw.SiteId,
                        Authorization = tok,
                        Body = new RemoveClientFromClassRequest { ClassId = row.ClassId!.Value, ClientId = row.ClientId, VisitId = (int)bookingId },
                    }, MindbodyGateway.NoRetry, c), ct);
                }
                catch (StudioException)
                {
                    var still = (await ReadScheduleAsync(row.ClientId!, row.StartUtc, CancellationToken.None))
                        .Any(v => v.Id == bookingId && v.LateCancelled != true);
                    if (still) throw;
                }
            }
            await MarkCancelledAsync(row, StudioBooking.KindClass, bookingId);
        }
        catch
        {
            await ReleaseCancellationAsync(StudioBooking.KindClass, bookingId);
            throw;
        }
    }

    public async Task CancelAppointmentBookingAsync(string username, long bookingId, CancellationToken ct)
    {
        var row = await RequireOwnedAsync(username, StudioBooking.KindAppointment, bookingId, ct);
        if (row.State == StudioBooking.Cancelled) return;
        if (row.StartUtc <= _gw.UtcNow.UtcDateTime) throw StudioException.Conflict("That appointment has already started.");
        if (bookingId > int.MaxValue) throw StudioException.BadRequest("Unsupported booking id.");

        var settled = await ClaimCancellationAsync(StudioBooking.KindAppointment, bookingId, ct);
        if (settled) return;
        try
        {
            var current = (await ReadAppointmentsAsync(row.ClientId!, row.StartUtc, [(int)bookingId], ct))
                .FirstOrDefault(a => a.Id == bookingId && a.ClientId == row.ClientId);
            if (current is null || current.Status == Status.Cancelled || current.Status == Status.LateCancelled)
            {
                await MarkCancelledAsync(row, StudioBooking.KindAppointment, bookingId);
                return;
            }
            if (current.Status == Status.Completed || current.Status == Status.Arrived || current.Status == Status.NoShow)
                throw StudioException.Conflict("That appointment can no longer be cancelled.");
            try
            {
                await _gw.CallAsync((tok, c) => _gw.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = tok,
                    Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
                }, MindbodyGateway.NoRetry, c), ct);
            }
            catch (StudioException)
            {
                var again = (await ReadAppointmentsAsync(row.ClientId!, row.StartUtc, [(int)bookingId], CancellationToken.None))
                    .FirstOrDefault(a => a.Id == bookingId);
                if (again is not null && again.Status != Status.Cancelled && again.Status != Status.LateCancelled) throw;
            }
            await MarkCancelledAsync(row, StudioBooking.KindAppointment, bookingId);
        }
        catch
        {
            await ReleaseCancellationAsync(StudioBooking.KindAppointment, bookingId);
            throw;
        }
    }

    /// <summary>true = someone else already cancelled it (and we waited for them); false = we hold the claim.</summary>
    private async Task<bool> ClaimCancellationAsync(string kind, long bookingId, CancellationToken ct)
    {
        for (var round = 0; round < 400; round++)
        {
            var mine = new StudioCancellation { Kind = kind, BookingId = bookingId, State = StudioCancellation.Claimed, CreatedUtc = _gw.UtcNow.UtcDateTime };
            if (await TryInsertAsync(mine, ct)) return false;
            var existing = await _db.StudioCancellations.AsNoTracking().FirstOrDefaultAsync(x => x.Kind == kind && x.BookingId == bookingId, ct);
            if (existing is null) continue;
            if (existing.State == StudioCancellation.Done) return true;
            if (_gw.UtcNow.UtcDateTime - existing.CreatedUtc > StaleAfter)
            {
                await ReleaseCancellationAsync(kind, bookingId);
                continue;
            }
            await DelayOrInProgress(ct);
        }
        throw StudioException.Conflict("This cancellation is already in progress; please try again shortly.");
    }

    private async Task MarkCancelledAsync(StudioBooking row, string kind, long bookingId)
    {
        _db.ChangeTracker.Clear();
        var b = await _db.StudioBookings.FirstOrDefaultAsync(x => x.Username == row.Username && x.Kind == row.Kind && x.TargetKey == row.TargetKey);
        if (b is not null) b.State = StudioBooking.Cancelled;
        var c = await _db.StudioCancellations.FirstOrDefaultAsync(x => x.Kind == kind && x.BookingId == bookingId);
        if (c is not null) c.State = StudioCancellation.Done;
        await SaveAsync(CancellationToken.None);
    }

    private async Task ReleaseCancellationAsync(string kind, long bookingId)
    {
        _db.ChangeTracker.Clear();
        await DeleteIfAsync(await _db.StudioCancellations.FirstOrDefaultAsync(x => x.Kind == kind && x.BookingId == bookingId && x.State == StudioCancellation.Claimed), CancellationToken.None);
    }
}
