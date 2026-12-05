using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public partial class StudioService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(2);

    // ---------------------------------------------------------------- operation claims

    /// <summary>
    /// Claim -> provider call -> record the result. The primary key refuses a second claim; the second
    /// caller waits for the first one's result and answers with it. A refused first call releases the claim.
    /// </summary>
    private async Task<string> ClaimedWrite(string key, string clientKey, Func<CancellationToken, Task<string>> perform, CancellationToken t,
        TimeSpan? doneTtl = null)
    {
        while (true)
        {
            var existing = await _db.StudioOperations.AsNoTracking().FirstOrDefaultAsync(o => o.Key == key, t);
            if (existing is null)
            {
                var claim = new StudioOperation { Key = key, ClientKey = clientKey };
                if (await TryInsertClaim(claim, t))
                {
                    string result;
                    try
                    {
                        result = await perform(t);
                    }
                    catch
                    {
                        await Remove(claim);
                        throw;
                    }
                    claim.State = StudioOperation.DONE;
                    claim.ResultId = result;
                    await _db.SaveChangesAsync(CancellationToken.None);
                    return result;
                }
                continue; // lost the race: loop reads the winner's claim
            }

            if (existing.State == StudioOperation.DONE)
            {
                if (doneTtl is null || DateTime.UtcNow - existing.CreatedUtc < doneTtl) return existing.ResultId ?? string.Empty;
                // an old settled claim no longer answers a new request: free it and book again
                var old = await _db.StudioOperations.FirstOrDefaultAsync(o => o.Key == key && o.State == StudioOperation.DONE && o.CreatedUtc == existing.CreatedUtc, t);
                if (old is not null) await Remove(old);
                continue;
            }

            if (DateTime.UtcNow - existing.CreatedUtc > StaleClaim)
            {
                // the first caller died before settling: free the claim, the loop takes it
                var stale = await _db.StudioOperations.FirstOrDefaultAsync(o => o.Key == key && o.State == StudioOperation.PENDING && o.CreatedUtc == existing.CreatedUtc, t);
                if (stale is not null) await Remove(stale);
                continue;
            }

            try { await Task.Delay(PollInterval, t); }
            catch (OperationCanceledException)
            {
                throw new StudioException(409, "The same request is still being processed; try again shortly.");
            }
        }
    }

    private async Task<bool> TryInsertClaim(StudioOperation claim, CancellationToken t)
    {
        try
        {
            _db.StudioOperations.Add(claim);
            await _db.SaveChangesAsync(t);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    /// <summary>Forgets a settled booking claim once the booking is cancelled, so the same booking can be made again.</summary>
    private async Task ForgetClaim(string key, CancellationToken t)
    {
        var row = await _db.StudioOperations.FirstOrDefaultAsync(o => o.Key == key, t);
        if (row is not null) await Remove(row);
    }

    /// <summary>Releases a claim (the provider refused the call, or its holder died).</summary>
    private async Task Remove<TEntity>(TEntity entity) where TEntity : class
    {
        try
        {
            _db.Remove(entity);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException)
        {
            // already gone
            _db.Entry(entity).State = EntityState.Detached;
        }
    }

    // ---------------------------------------------------------------- the shopper's client

    private async Task<string?> FindLedgerClient(string key, CancellationToken t)
    {
        var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, t);
        return row?.State == StudioClient.READY ? row.ProviderClientId : null;
    }

    /// <summary>
    /// The caller's studio client, created once from their eShop identity. Only the first booking
    /// creates it; it needs the new-client details.
    /// </summary>
    private async Task<string> EnsureClient(string identity, NewClientDetails? details, CancellationToken t)
    {
        var key = ClientKey(identity);
        List<AssignedClientIndex>? assigned = null;
        while (true)
        {
            var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, t);
            if (row?.State == StudioClient.READY && row.ProviderClientId is not null) return row.ProviderClientId;

            if (row is null)
            {
                if (details is null)
                    throw StudioException.NotFound("This shopper is not a studio client yet; the first booking must carry the new-client details.");
                assigned ??= await ValidateNewClient(details, t);
                var claim = await TryClaimClient(key, t);
                if (claim is not null)
                {
                    string id;
                    try
                    {
                        id = await CreateClientAtProvider(identity, key, details, assigned, t);
                    }
                    catch
                    {
                        await Remove(claim);
                        throw;
                    }
                    claim.State = StudioClient.READY;
                    claim.ProviderClientId = id;
                    await _db.SaveChangesAsync(CancellationToken.None);
                    return id;
                }
                continue;
            }

            if (DateTime.UtcNow - row.CreatedUtc > StaleClaim)
            {
                var stale = await _db.StudioClients.FirstOrDefaultAsync(c => c.Key == key && c.State == StudioClient.PENDING && c.CreatedUtc == row.CreatedUtc, t);
                if (stale is not null) await Remove(stale);
                continue;
            }

            try { await Task.Delay(PollInterval, t); }
            catch (OperationCanceledException)
            {
                throw new StudioException(409, "The studio account is still being created; try again shortly.");
            }
        }
    }

    private async Task<StudioClient?> TryClaimClient(string key, CancellationToken t)
    {
        var claim = new StudioClient { Key = key };
        try
        {
            _db.StudioClients.Add(claim);
            await _db.SaveChangesAsync(t);
            return claim;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return null;
        }
    }

    private async Task<ClientWithSuspensionInfo?> FindProviderClient(string providerId, CancellationToken t)
    {
        var r = await Call(token => _client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = Site,
            Authorization = token,
            RequestClientIDs = [providerId],
            RequestIncludeInactive = true
        }, cancellationToken: t), t);
        return r.Clients?.FirstOrDefault(c => string.Equals(c.Id, providerId, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<string> CreateClientAtProvider(string identity, string key, NewClientDetails d, List<AssignedClientIndex> indexes, CancellationToken t)
    {
        var providerId = ProviderClientIdFor(key);

        // a client created by an earlier attempt whose answer was lost: adopt it
        if (await FindProviderClient(providerId, t) is { } existing) return existing.Id ?? providerId;

        var (first, last, email) = await Names(identity, d);
        var body = new AddClientRequest
        {
            FirstName = first,
            LastName = last,
            Email = email,
            AddressLine1 = d.Street,
            City = d.City,
            State = d.State,
            PostalCode = d.Postal,
            BirthDate = new DateTimeOffset(DateTime.SpecifyKind(d.Dob!.Value.Date, DateTimeKind.Unspecified), TimeSpan.Zero),
            MobilePhone = d.Mobile,
            ReferredBy = d.Referral,
            ClientIndexes = indexes,
            NewId = providerId,
            HomeLocation = new Location { Id = d.HomeLocationId }
        };

        AddClientResponse response;
        try
        {
            response = await Write(token => _client.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                Body = body
            }, cancellationToken: t), async s => await FindProviderClient(providerId, s) is { } c
                ? new AddClientResponse { Client = new Client { Id = c.Id } }
                : null, t);
        }
        catch (ApiException ex) when (ex is not ResponseDeserializationException && (int)ex.StatusCode is 400 or 409)
        {
            // the provider says the client exists (a lost race, another system): that is what we wanted
            if (await FindProviderClient(providerId, t) is { } winner) return winner.Id ?? providerId;
            throw;
        }

        // "PartialSuccess" means the client exists: never create it again
        var id = response.Client?.Id;
        if (string.IsNullOrWhiteSpace(id))
        {
            if (await FindProviderClient(providerId, t) is { } found) return found.Id ?? providerId;
            throw new StudioException(502, "The studio did not return the new client.");
        }
        return id;
    }

    private async Task<(string First, string Last, string? Email)> Names(string identity, NewClientDetails d)
    {
        var user = await _users.FindByNameAsync(identity);
        var email = d.Email ?? user?.Email ?? (identity.Contains('@') ? identity : null);
        var local = (email ?? identity).Split('@')[0];
        var parts = local.Split(['.', '_', '-', ' '], StringSplitOptions.RemoveEmptyEntries);
        static string Cap(string s) => char.ToUpperInvariant(s[0]) + s[1..];
        var first = d.FirstName ?? (parts.Length > 0 ? Cap(parts[0]) : "Shopper");
        var last = d.LastName ?? (parts.Length > 1 ? Cap(string.Join(' ', parts.Skip(1))) : "Shopper");
        return (first, last, email);
    }

    /// <summary>Everything the studio asks of a new client must be present and valid before anything is created.</summary>
    private async Task<List<AssignedClientIndex>> ValidateNewClient(NewClientDetails d, CancellationToken t)
    {
        var missing = new List<string>();
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        if (d.Street is null) missing.Add("streetAddress");
        if (d.City is null) missing.Add("city");
        if (d.State is null) missing.Add("state");
        if (d.Postal is null) missing.Add("postalCode");
        if (d.Dob is null) missing.Add("dateOfBirth");
        if (d.Mobile is null) missing.Add("mobileNumber");
        if (d.Referral is null) missing.Add("referredBy");
        if (missing.Count > 0)
            throw StudioException.BadRequest("The first booking needs the new-client details; missing: " + string.Join(", ", missing) + ".");
        if (d.Dob!.Value.Date >= DateTime.UtcNow.Date)
            throw StudioException.BadRequest("dateOfBirth must be in the past.");

        // the home location must be one of the studio's locations
        var (locations, lComplete, _) = await Walk<Location>(async (limit, offset) =>
        {
            var r = await Call(token => _client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                RequestLimit = limit,
                RequestOffset = offset
            }, cancellationToken: t), t);
            return (r.Locations, r.PaginationResponse);
        });
        if (locations.All(l => l.Id != d.HomeLocationId))
        {
            if (!lComplete) throw new StudioException(503, "The studio locations could not be fully read; try again.");
            throw StudioException.BadRequest($"homeLocationId {d.HomeLocationId} is not a studio location.");
        }

        // how they heard of the studio must be one of the studio's referral types
        var referrals = await Call(token => _client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        {
            SiteId = Site,
            Authorization = token
        }, cancellationToken: t), t);
        var match = referrals.ReferralTypes?.FirstOrDefault(r => string.Equals(r, d.Referral, StringComparison.OrdinalIgnoreCase));
        if (match is null)
            throw StudioException.BadRequest("referredBy must be one of: " + string.Join(", ", referrals.ReferralTypes ?? []) + ".");
        d.ReferredBy = match;
        d.HowDidYouHear = null;

        // fields the studio's own configuration requires of every new client
        var required = await Call(token => _client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
        {
            SiteId = Site,
            Authorization = token
        }, cancellationToken: t), t);
        var supplied = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "AddressLine1", "Address", "City", "State", "PostalCode", "BirthDate",
            "MobilePhone", "ReferredBy", "HomeLocation", "HomeLocationId", "Location"
        };
        var unmet = (required.RequiredClientFields ?? []).Where(f => !supplied.Contains(f)).ToList();
        if (unmet.Count > 0)
            throw StudioException.Unprocessable("The studio requires new clients to provide " + string.Join(", ", unmet) + ", which this app cannot supply.");

        var indexes = await Call(token => _client.ClientApi.GetClientIndexes(new GetClientIndexesOperationRequest
        {
            SiteId = Site,
            Authorization = token,
            RequestRequiredOnly = true
        }, cancellationToken: t), t);
        // every index the studio requires of a new client gets a value from the studio's own list
        var assigned = new List<AssignedClientIndex>();
        foreach (var index in (indexes.ClientIndexes ?? []).Where(x => x.RequiredBusinessMode == true))
        {
            var values = (index.Values ?? []).Where(v => v.Id is not null).ToList();
            if (index.Id is null || values.Count == 0)
                throw StudioException.Unprocessable($"The studio requires new clients to be assigned '{index.Name}', which this app cannot supply.");
            var neutral = values.FirstOrDefault(v => v.Name is { } n &&
                new[] { "none", "other", "n/a", "na", "unknown", "not specified", "prefer not" }.Any(w => n.Contains(w, StringComparison.OrdinalIgnoreCase)));
            assigned.Add(new AssignedClientIndex { Id = index.Id, ValueId = (neutral ?? values[0]).Id });
        }
        return assigned;
    }
}
