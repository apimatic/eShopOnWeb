using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.Studio;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public partial class StudioService
{
    private sealed record NewClient(
        string Email, int HomeLocationId, string FirstName, string LastName, string AddressLine1, string City,
        string State, string PostalCode, DateOnly BirthDate, string MobilePhone, string ReferredBy);

    /// <summary>
    /// The shopper's studio client, created once from their eShop identity. The first booking carries the details the
    /// studio asks of every new client; later bookings need none.
    /// Order: claim (primary key on the shopper) -> AddClient -> record the result.
    /// </summary>
    private async Task<string> EnsureClientAsync(string shopper, StudioNewClientDetails? details, CancellationToken ct)
    {
        var key = Key(shopper);
        var waited = TimeSpan.Zero;

        for (var round = 0; round < 4; round++)
        {
            var claim = await _db.StudioClientClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ShopperId == key, ct);

            if (claim is null)
            {
                var profile = await ValidateNewClientAsync(shopper, details, ct);
                var mine = new StudioClientClaim
                {
                    ShopperId = key,
                    State = StudioClientClaim.CREATING,
                    NewId = "ESW" + Hex(key, 20),
                    HomeLocationId = profile.HomeLocationId,
                    ClaimedUtc = NowUtc,
                };
                if (await TryClaimAsync(mine, ct))
                    return await CreateClientAsync(mine, profile, ct);
                continue; // someone else claimed it first: read what they made
            }

            if (claim.State == StudioClientClaim.CREATED && !string.IsNullOrEmpty(claim.MindbodyClientId))
                return claim.MindbodyClientId!;

            if (NowUtc - claim.ClaimedUtc < StaleClaim)
            {
                // Another request is creating this client right now: wait for it, bounded.
                if (waited >= ClaimWait)
                    throw StudioFailure.Conflict("Your studio profile is being created, try again in a moment.");
                await Task.Delay(300, ct);
                waited += TimeSpan.FromMilliseconds(300);
                round--;
                continue;
            }

            await RecoverClientClaimAsync(claim, ct);
        }
        throw StudioFailure.Conflict("Your studio profile is being created, try again in a moment.");
    }

    /// <summary>A creating claim whose owner never finished: settle it by the reference it sent, or free it.</summary>
    private async Task RecoverClientClaimAsync(StudioClientClaim stale, CancellationToken ct)
    {
        var (ok, found) = await SettleAsync(c => FindClientByNewIdAsync(stale.NewId, c));
        if (!ok)
            throw StudioFailure.Unavailable(UNAVAILABLE);

        var tracked = await _db.StudioClientClaims.FirstOrDefaultAsync(c => c.ShopperId == stale.ShopperId, ct);
        if (tracked is null || tracked.State != StudioClientClaim.CREATING)
            return;
        if (found is not null)
        {
            tracked.State = StudioClientClaim.CREATED;
            tracked.MindbodyClientId = found;
        }
        else
        {
            _db.StudioClientClaims.Remove(tracked);
        }
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { _db.ChangeTracker.Clear(); }
    }

    private async Task<NewClient> ValidateNewClientAsync(string shopper, StudioNewClientDetails? d, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(bool ok, string name) { if (!ok) missing.Add(name); }
        d ??= new StudioNewClientDetails();
        Need(d.HomeLocationId is not null, "homeLocationId");
        Need(!string.IsNullOrWhiteSpace(d.FirstName), "firstName");
        Need(!string.IsNullOrWhiteSpace(d.LastName), "lastName");
        Need(!string.IsNullOrWhiteSpace(d.AddressLine1), "addressLine1");
        Need(!string.IsNullOrWhiteSpace(d.City), "city");
        Need(!string.IsNullOrWhiteSpace(d.State), "state");
        Need(!string.IsNullOrWhiteSpace(d.PostalCode), "postalCode");
        Need(d.BirthDate is not null, "birthDate");
        Need(!string.IsNullOrWhiteSpace(d.MobilePhone), "mobilePhone");
        Need(!string.IsNullOrWhiteSpace(d.ReferredBy), "referredBy");
        if (missing.Count > 0)
            throw StudioFailure.Invalid("This is your first booking with the studio; it also needs: " + string.Join(", ", missing) + ".");

        var email = shopper.Trim();
        if (!email.Contains('@'))
            throw StudioFailure.Invalid("Your account has no e-mail address, which the studio needs to create your profile.");

        var birth = d.BirthDate!.Value;
        if (birth.Year < 1900 || birth > DateOnly.FromDateTime(_time.UtcNow.UtcDateTime))
            throw StudioFailure.Invalid("birthDate is not a valid date of birth.");

        var locations = await _refs.GetLocationsAsync(ct);
        if (!locations.Any(l => l.Id == d.HomeLocationId))
            throw StudioFailure.Invalid($"homeLocationId {d.HomeLocationId} is not one of the studio's locations.");

        var referrals = await _refs.GetReferralTypesAsync(ct);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw StudioFailure.Invalid("referredBy must be one of: " + string.Join(", ", referrals) + ".");

        // Anything else the studio requires of a new client that we do not collect is named, not guessed.
        var collected = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate",
            "MobilePhone", "ReferredBy", "HomeLocation",
        };
        var extra = (await _refs.GetRequiredClientFieldsAsync(ct)).Where(f => !collected.Contains(f)).ToList();
        if (extra.Count > 0)
            throw StudioFailure.Invalid("The studio also requires: " + string.Join(", ", extra) + ", which this app does not collect yet.");

        return new NewClient(email, d.HomeLocationId!.Value, d.FirstName!.Trim(), d.LastName!.Trim(), d.AddressLine1!.Trim(),
            d.City!.Trim(), d.State!.Trim(), d.PostalCode!.Trim(), birth, d.MobilePhone!.Trim(), referral);
    }

    private async Task<string> CreateClientAsync(StudioClientClaim mine, NewClient p, CancellationToken ct)
    {
        try
        {
            var response = await Call((token, c) => _client.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                Body = new AddClientRequest
                {
                    FirstName = p.FirstName,
                    LastName = p.LastName,
                    Email = p.Email,
                    AddressLine1 = p.AddressLine1,
                    City = p.City,
                    State = p.State,
                    PostalCode = p.PostalCode,
                    BirthDate = SiteTimeService.RequestDate(p.BirthDate),
                    MobilePhone = p.MobilePhone,
                    ReferredBy = p.ReferredBy,
                    HomeLocation = new Location { Id = p.HomeLocationId },
                    NewId = mine.NewId,
                },
            }, cancellationToken: c), ct);

            // "PartialSuccess" still created the client: never run AddClient again for it.
            var id = response.Client?.Id;
            if (string.IsNullOrWhiteSpace(id))
                throw new ProviderUnknownException("AddClient returned no client", new InvalidOperationException());
            return await MarkClientCreatedAsync(mine, id!);
        }
        catch (ProviderRefusedException refused)
        {
            // REFUSAL REMEDY: the client already exists (our NewId was used by an earlier attempt whose answer was lost,
            // or the studio already has this person) -> re-read it and use it.
            var (ok, found) = await SettleAsync(async c =>
                await FindClientByNewIdAsync(mine.NewId, c) ?? await FindDuplicateAsync(p, c));
            if (ok && found is not null)
            {
                _logger.LogWarning("AddClient refused ({Code}); adopted the existing studio client", refused.Code);
                return await MarkClientCreatedAsync(mine, found);
            }
            await ReleaseAsync(mine);
            throw;
        }
        catch (ProviderUnknownException)
        {
            // UNKNOWN OUTCOME: AddClient may have landed. Look it up by the id we chose.
            var (ok, found) = await SettleAsync(c => FindClientByNewIdAsync(mine.NewId, c));
            if (ok && found is not null)
                return await MarkClientCreatedAsync(mine, found);
            if (ok)
            {
                await ReleaseAsync(mine);
                throw StudioFailure.Unavailable("Your studio profile was not created, please try again.");
            }
            // The re-read failed too: leave the claim so the next identical request settles it first.
            mine.ClaimedUtc = NowUtc - StaleClaim;
            try { await SaveAsync(); } catch (Exception) { _db.ChangeTracker.Clear(); }
            throw StudioFailure.Unavailable(UNAVAILABLE);
        }
        catch (OperationCanceledException) when (!_aborted.IsCancellationRequested)
        {
            // Budget exhausted after the claim: settle like an unknown outcome.
            var (ok, found) = await SettleAsync(c => FindClientByNewIdAsync(mine.NewId, c));
            if (ok && found is not null)
                return await MarkClientCreatedAsync(mine, found);
            if (ok)
                await ReleaseAsync(mine);
            else
            {
                mine.ClaimedUtc = NowUtc - StaleClaim;
                try { await SaveAsync(); } catch (Exception) { _db.ChangeTracker.Clear(); }
            }
            throw StudioFailure.Unavailable("The studio took too long to answer, try again.");
        }
    }

    private async Task<string> MarkClientCreatedAsync(StudioClientClaim mine, string clientId)
    {
        mine.State = StudioClientClaim.CREATED;
        mine.MindbodyClientId = clientId;
        await SaveAsync();
        return clientId;
    }

    private async Task<string?> FindClientByNewIdAsync(string newId, CancellationToken ct)
    {
        var r = await Call((token, c) => _client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = Site,
            Authorization = token,
            RequestClientIDs = new[] { newId },
        }, cancellationToken: c), ct);
        return r.Clients?.FirstOrDefault(c => string.Equals(c.Id, newId, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private async Task<string?> FindDuplicateAsync(NewClient p, CancellationToken ct)
    {
        var r = await Call((token, c) => _client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
        {
            SiteId = Site,
            Authorization = token,
            RequestFirstName = p.FirstName,
            RequestLastName = p.LastName,
            RequestEmail = p.Email,
        }, cancellationToken: c), ct);
        return r.ClientDuplicates?.FirstOrDefault(d =>
            string.Equals(d.Email, p.Email, StringComparison.OrdinalIgnoreCase)
            && string.Equals(d.FirstName, p.FirstName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(d.LastName, p.LastName, StringComparison.OrdinalIgnoreCase))?.Id;
    }
}
