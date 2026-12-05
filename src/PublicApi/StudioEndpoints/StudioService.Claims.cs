using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Claims: every write is claimed in our own store first (primary key = the logical request), then sent to the
/// studio, then the result is recorded. A repeated request finds the claim instead of reaching the studio.
/// </summary>
public partial class StudioService
{
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(60);

    private async Task<bool> TryInsertAsync(object entity)
    {
        try
        {
            _db.Add(entity);
            await _db.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    private async Task ReleaseClaimAsync(string key)
    {
        var claim = await _db.StudioClaims.FirstOrDefaultAsync(c => c.Key == key, CancellationToken.None);
        if (claim is not null)
        {
            _db.StudioClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
    }

    private async Task MarkDoneAsync(string key, long resultId)
    {
        var claim = await _db.StudioClaims.FirstOrDefaultAsync(c => c.Key == key, CancellationToken.None);
        if (claim is not null)
        {
            claim.Done = true;
            claim.ResultId = resultId;
            await _db.SaveChangesAsync(CancellationToken.None);
        }
    }

    /// <summary>claim → studio call → record. Returns the booking id and whether it already existed.</summary>
    private async Task<(long id, bool already)> ClaimedWriteAsync(
        string key, string user, string kind,
        Func<Task<long>> write, Func<Task<long?>> find, Func<long, Task<bool>> stillExists)
    {
        var existing = await _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, CancellationToken.None);
        if (existing is not null)
        {
            if (existing.Done && existing.ResultId.HasValue)
            {
                if (await stillExists(existing.ResultId.Value))
                {
                    return (existing.ResultId.Value, true);
                }

                // cancelled outside this application: the claim no longer stands for a booking
                await ReleaseClaimAsync(key);
            }
            else
            {
                var found = await find();
                if (found.HasValue)
                {
                    await MarkDoneAsync(key, found.Value);
                    return (found.Value, true);
                }

                if (DateTime.UtcNow - existing.CreatedUtc < StaleClaim)
                {
                    throw new StudioException(409, "This booking is already being processed. Try again shortly.");
                }

                await ReleaseClaimAsync(key);
            }
        }

        if (!await TryInsertAsync(new StudioClaim { Key = key, UserName = user, Kind = kind }))
        {
            throw new StudioException(409, "This booking is already being processed. Try again shortly.");
        }

        long id;
        try
        {
            id = await write();
        }
        catch (StudioException ex)
        {
            if (!ex.OutcomeUnknown)
            {
                await ReleaseClaimAsync(key);
                throw;
            }

            long? found;
            try
            {
                found = await find();
            }
            catch (Exception)
            {
                _logger.LogError("Studio booking {Kind} left unsettled", kind);
                throw; // claim stays; the retry settles it with the same re-read
            }

            if (!found.HasValue)
            {
                await ReleaseClaimAsync(key);
                throw;
            }

            id = found.Value;
        }

        await MarkDoneAsync(key, id);
        return (id, false);
    }

    /// <summary>claim → studio cancel → record, with the same unknown-outcome settling.</summary>
    private async Task<bool> ClaimedCancelAsync(
        string key, string user, string kind, long bookingId,
        Func<Task<bool>> exists, Func<Task> cancel)
    {
        var existing = await _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, CancellationToken.None);
        if (existing is not null)
        {
            if (existing.UserName != user)
            {
                throw new StudioException(404, "Booking not found.");
            }

            if (existing.Done)
            {
                return true;
            }

            if (!await exists())
            {
                await MarkDoneAsync(key, bookingId);
                await ReleaseBookingClaimAsync(kind, bookingId);
                return true;
            }

            if (DateTime.UtcNow - existing.CreatedUtc < StaleClaim)
            {
                throw new StudioException(409, "This cancellation is already being processed. Try again shortly.");
            }

            await ReleaseClaimAsync(key);
        }

        if (!await TryInsertAsync(new StudioClaim { Key = key, UserName = user, Kind = "cancel-" + kind, ResultId = bookingId }))
        {
            throw new StudioException(409, "This cancellation is already being processed. Try again shortly.");
        }

        try
        {
            await cancel();
        }
        catch (StudioException ex)
        {
            if (!ex.OutcomeUnknown)
            {
                await ReleaseClaimAsync(key);
                throw;
            }

            bool stillThere;
            try
            {
                stillThere = await exists();
            }
            catch (Exception)
            {
                _logger.LogError("Studio cancel {Kind} left unsettled", kind);
                throw;
            }

            if (stillThere)
            {
                await ReleaseClaimAsync(key);
                throw;
            }
        }

        await MarkDoneAsync(key, bookingId);
        await ReleaseBookingClaimAsync(kind, bookingId);
        return true;
    }

    /// <summary>A cancelled booking frees the shopper to book the same thing again.</summary>
    private async Task ReleaseBookingClaimAsync(string kind, long bookingId)
    {
        var claims = await _db.StudioClaims.Where(c => c.Kind == kind && c.ResultId == bookingId).ToListAsync(CancellationToken.None);
        if (claims.Count > 0)
        {
            _db.StudioClaims.RemoveRange(claims);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
    }

    // ---- client link --------------------------------------------------------------------------

    private async Task<StudioClientLink?> FindLinkAsync(string user) =>
        await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserName == user && l.ClientId != null, CancellationToken.None);

    private static void RequireProfile(StudioProfile p)
    {
        var missing = new List<string>();
        void Need(string name, string? value) { if (string.IsNullOrWhiteSpace(value)) missing.Add(name); }
        Need("firstName", p.FirstName);
        Need("lastName", p.LastName);
        Need("addressLine1", p.AddressLine1);
        Need("city", p.City);
        Need("state", p.State);
        Need("postalCode", p.PostalCode);
        Need("mobilePhone", p.MobilePhone);
        Need("referredBy", p.ReferredBy);
        if (!p.HomeLocationId.HasValue) missing.Add("homeLocationId");
        if (!p.BirthDate.HasValue) missing.Add("birthDate");
        if (missing.Count > 0)
        {
            throw new StudioException(400, "First booking needs your studio profile. Missing: " + string.Join(", ", missing) + ".");
        }

        if (p.BirthDate!.Value.Date >= DateTime.UtcNow.Date || p.BirthDate.Value.Year < 1900)
        {
            throw new StudioException(400, "birthDate is not a valid date of birth.");
        }
    }

    /// <summary>The studio client of a shopper, created once from their eShop identity on the first booking.</summary>
    private async Task<StudioClientLink> EnsureLinkAsync(string user, StudioProfile profile, CancellationToken ct)
    {
        var link = await FindLinkAsync(user);
        if (link is not null)
        {
            return link;
        }

        RequireProfile(profile);
        var account = await _users.FindByNameAsync(user);
        if (account is null || string.IsNullOrWhiteSpace(account.Email))
        {
            throw new StudioException(422, "Your account needs an email address before you can book.");
        }

        var location = (await LocationsAsync(ct)).FirstOrDefault(l => l.Id == profile.HomeLocationId);
        if (location is null)
        {
            throw new StudioException(400, "homeLocationId is not one of the studio's locations.");
        }

        var referrals = await Call(t => _client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        {
            SiteId = Site, Authorization = t,
        }, null, ct), ct);
        var referral = referrals.ReferralTypes?.FirstOrDefault(r => string.Equals(r, profile.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
        {
            throw new StudioException(400, "referredBy must be one of: " + string.Join(", ", referrals.ReferralTypes ?? []) + ".");
        }

        var row = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserName == user, CancellationToken.None);
        var stale = row is not null && DateTime.UtcNow - row.CreatedUtc >= StaleClaim;
        if (row is not null && !stale)
        {
            throw new StudioException(409, "Your studio profile is being created. Try again shortly.");
        }

        if (row is null && !await TryInsertAsync(new StudioClientLink { UserName = user }))
        {
            throw new StudioException(409, "Your studio profile is being created. Try again shortly.");
        }

        var first = profile.FirstName!.Trim();
        var last = profile.LastName!.Trim();
        var email = account.Email!;

        async Task<ClientDuplicate?> FindDuplicateAsync() =>
            (await Call(t => _client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
            {
                SiteId = Site, Authorization = t, RequestFirstName = first, RequestLastName = last, RequestEmail = email,
            }, null, ct), ct)).ClientDuplicates?.FirstOrDefault(d => !string.IsNullOrEmpty(d.Id));

        async Task<StudioClientLink> AdoptAsync(string id, long? uniqueId)
        {
            var tracked = await _db.StudioClientLinks.FirstAsync(l => l.UserName == user, CancellationToken.None);
            tracked.ClientId = id;
            tracked.UniqueId = uniqueId;
            await _db.SaveChangesAsync(CancellationToken.None);
            return tracked;
        }

        async Task ReleaseLinkAsync()
        {
            var tracked = await _db.StudioClientLinks.FirstOrDefaultAsync(l => l.UserName == user && l.ClientId == null, CancellationToken.None);
            if (tracked is not null)
            {
                _db.StudioClientLinks.Remove(tracked);
                await _db.SaveChangesAsync(CancellationToken.None);
            }
        }

        try
        {
            var duplicate = await FindDuplicateAsync();
            if (duplicate is not null)
            {
                if (stale)
                {
                    // an earlier attempt of ours whose outcome was unknown did land
                    return await AdoptAsync(duplicate.Id!, duplicate.UniqueId);
                }

                await ReleaseLinkAsync();
                throw new StudioException(409, "The studio already has a client with these details. Ask the front desk to link your account.");
            }

            AddClientResponse created;
            try
            {
                created = await Call(t => _client.ClientApi.AddClient(new AddClientOperationRequest
                {
                    SiteId = Site,
                    Authorization = t,
                    Body = new AddClientRequest
                    {
                        FirstName = first,
                        LastName = last,
                        Email = email,
                        AddressLine1 = profile.AddressLine1!.Trim(),
                        City = profile.City!.Trim(),
                        State = profile.State!.Trim(),
                        PostalCode = profile.PostalCode!.Trim(),
                        // date of birth travels as a UTC midnight so the calendar date survives
                        BirthDate = new DateTimeOffset(DateTime.SpecifyKind(profile.BirthDate!.Value.Date, DateTimeKind.Utc)),
                        MobilePhone = profile.MobilePhone!.Trim(),
                        ReferredBy = referral,
                        HomeLocation = new MindbodyPublicApi.Models.Location { Id = location.Id },
                    },
                }, NoRetry, ct), ct);
            }
            catch (StudioException ex) when (ex.OutcomeUnknown)
            {
                var landed = await FindDuplicateAsync();
                if (landed is null)
                {
                    await ReleaseLinkAsync();
                    throw;
                }

                return await AdoptAsync(landed.Id!, landed.UniqueId);
            }

            if (string.IsNullOrEmpty(created.Client?.Id))
            {
                var landed = await FindDuplicateAsync();
                if (landed is null)
                {
                    await ReleaseLinkAsync();
                    throw new StudioException(502, "The studio did not confirm the new client.", true);
                }

                return await AdoptAsync(landed.Id!, landed.UniqueId);
            }

            return await AdoptAsync(created.Client.Id!, created.Client.UniqueId);
        }
        catch (StudioException ex) when (!ex.OutcomeUnknown)
        {
            await ReleaseLinkAsync();
            throw;
        }
    }
}
