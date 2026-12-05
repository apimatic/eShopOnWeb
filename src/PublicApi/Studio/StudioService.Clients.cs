using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public partial class StudioService
{
    /// <summary>
    /// Returns the Mindbody client id of the eShop user, creating the client once from their identity.
    /// The claim (StudioClients, primary key = user id) is written before the SDK call; a second caller
    /// waits on it and carries on with the first caller's result.
    /// </summary>
    private async Task<string> EnsureClientAsync(
        ApplicationUser user, StudioProfile? profile, int? defaultLocationId, bool allowCreate, CancellationToken ct)
    {
        var existing = await ReadClientRow(user.Id, ct);
        if (existing?.Status == StudioClient.Created) return existing.MindbodyClientId;

        if (!allowCreate)
            throw StudioException.Conflict("The shopper is not a studio client yet: they must make their first booking themselves.");

        profile ??= new StudioProfile();
        var homeLocation = profile.HomeLocationId ?? defaultLocationId;
        var missing = MissingProfileFields(profile, homeLocation);
        if (missing.Count > 0)
            throw StudioException.BadRequest("The first booking needs these details: " + string.Join(", ", missing) + ".");
        await ValidateProfileAgainstStudio(profile, homeLocation!.Value, ct);

        var started = DateTime.UtcNow;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var row = await ReadClientRow(user.Id, ct);
            if (row?.Status == StudioClient.Created) return row.MindbodyClientId;

            StudioClient? owned = null;
            if (row is null)
            {
                var entity = new StudioClient
                {
                    UserId = user.Id,
                    Status = StudioClient.Pending,
                    MindbodyClientId = DeterministicClientId(user.Id),
                    HomeLocationId = homeLocation!.Value,
                };
                _db.StudioClients.Add(entity);
                try
                {
                    await _db.SaveChangesAsync(CancellationToken.None);
                    owned = entity;
                }
                catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
                {
                    // the primary key refused the second claim: wait for the first to settle
                    _db.Entry(entity).State = EntityState.Detached;
                    continue;
                }
            }
            else if (row.Status is StudioClient.Unknown or "Released"
                     || (row.Status == StudioClient.Pending && row.UpdatedUtc < DateTime.UtcNow - StalePending))
            {
                var tracked = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserId == user.Id, ct);
                if (tracked is null || tracked.Token != row.Token) continue;
                tracked.Status = StudioClient.Pending;
                tracked.HomeLocationId = homeLocation!.Value;
                tracked.Token = Guid.NewGuid().ToString("N");
                tracked.UpdatedUtc = DateTime.UtcNow;
                try
                {
                    await _db.SaveChangesAsync(CancellationToken.None);
                    owned = tracked;
                }
                catch (DbUpdateConcurrencyException)
                {
                    _db.Entry(tracked).State = EntityState.Detached;
                    continue;
                }
            }

            if (owned is not null) return await CreateClientAtStudio(owned, user, profile, homeLocation!.Value, ct);

            if (DateTime.UtcNow - started > PollBudget)
                throw StudioException.Conflict("Your studio profile is still being created (in progress). Try again in a moment.");
            await Task.Delay(250, ct);
        }
    }

    private Task<StudioClient?> ReadClientRow(string userId, CancellationToken ct) =>
        _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserId == userId, ct);

    private async Task<string> CreateClientAtStudio(
        StudioClient claim, ApplicationUser user, StudioProfile p, int homeLocation, CancellationToken ct)
    {
        var (first, last) = NamesFor(user, p);
        var newId = claim.MindbodyClientId;
        try
        {
            var response = await _gateway.WithStaffToken(
                token => _gateway.Client.ClientApi.AddClient(
                    new AddClientOperationRequest
                    {
                        SiteId = Site,
                        Authorization = token,
                        Body = new AddClientRequest
                        {
                            FirstName = first,
                            LastName = last,
                            Email = user.Email,
                            AddressLine1 = p.StreetAddress!.Trim(),
                            City = p.City!.Trim(),
                            State = p.State!.Trim(),
                            PostalCode = p.PostalCode!.Trim(),
                            BirthDate = new DateTimeOffset(p.DateOfBirth!.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                            MobilePhone = p.MobilePhone!.Trim(),
                            ReferredBy = p.HowDidYouHear!.Trim(),
                            HomeLocation = new Location { Id = homeLocation },
                            NewId = newId,
                        },
                    },
                    MindbodyGateway.NoRetry,
                    ct),
                ct);
            var id = response.Client?.Id;
            if (string.IsNullOrWhiteSpace(id))
                throw new InvalidOperationException("The studio created the client but did not say which one.");
            await SettleClient(claim, StudioClient.Created, id);
            _logger.LogInformation("Studio client created for user {UserId}", user.Id);
            return id;
        }
        catch (Exception ex)
        {
            // Refused, lost, or unreadable: look the client up by the id we chose (then by email).
            string? found = null;
            var readOk = false;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                found = await FindClientAsync(newId, user.Email, cts.Token);
                readOk = true;
            }
            catch (Exception)
            {
                // the re-read failed too
            }

            if (found is not null)
            {
                await SettleClient(claim, StudioClient.Created, found);
                return found;
            }

            if (readOk || MindbodyGateway.IsRefusal(ex))
            {
                await SettleClient(claim, "Released", claim.MindbodyClientId);
                throw;
            }

            await SettleClient(claim, StudioClient.Unknown, claim.MindbodyClientId);
            throw StudioException.Unavailable("Your studio profile is being confirmed. Try again in a moment.");
        }
    }

    private async Task SettleClient(StudioClient claim, string status, string clientId)
    {
        claim.Status = status;
        claim.MindbodyClientId = clientId;
        claim.UpdatedUtc = DateTime.UtcNow;
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            _logger.LogWarning(ex, "Studio client claim for {UserId} was taken over while settling", claim.UserId);
        }
    }

    private async Task<string?> FindClientAsync(string newId, string? email, CancellationToken ct)
    {
        var byId = await _gateway.WithStaffToken(
            t => _gateway.Client.ClientApi.GetClients(
                new GetClientsOperationRequest { SiteId = Site, Authorization = t, RequestClientIDs = [newId] }, null, ct),
            ct);
        var hit = byId.Clients?.FirstOrDefault(c => string.Equals(c.Id, newId, StringComparison.OrdinalIgnoreCase));
        if (hit?.Id is not null) return hit.Id;
        if (string.IsNullOrWhiteSpace(email)) return null;
        var byEmail = await _gateway.WithStaffToken(
            t => _gateway.Client.ClientApi.GetClients(
                new GetClientsOperationRequest { SiteId = Site, Authorization = t, RequestSearchText = email }, null, ct),
            ct);
        return byEmail.Clients?.FirstOrDefault(c => string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private static List<string> MissingProfileFields(StudioProfile p, int? homeLocation)
    {
        var missing = new List<string>();
        if (homeLocation is null or <= 0) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(p.StreetAddress)) missing.Add("streetAddress");
        if (string.IsNullOrWhiteSpace(p.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(p.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(p.PostalCode)) missing.Add("postalCode");
        if (p.DateOfBirth is null) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(p.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(p.HowDidYouHear)) missing.Add("howDidYouHear");
        return missing;
    }

    private async Task ValidateProfileAgainstStudio(StudioProfile p, int homeLocation, CancellationToken ct)
    {
        if (p.DateOfBirth!.Value >= DateOnly.FromDateTime(DateTime.UtcNow) || p.DateOfBirth.Value.Year < 1900)
            throw StudioException.BadRequest("dateOfBirth must be a past date.");
        if (p.MobilePhone!.Count(char.IsDigit) < 7)
            throw StudioException.BadRequest("mobilePhone must be a phone number.");

        var (locations, locComplete) = await _gateway.WithStaffToken(
            t => MindbodyGateway.WalkAsync<Location>(async (limit, offset) =>
            {
                var r = await _gateway.Client.SiteApi.GetLocations(
                    new GetLocationsOperationRequest { SiteId = Site, Authorization = t, RequestLimit = limit, RequestOffset = offset }, null, ct);
                return (r.Locations, r.PaginationResponse?.TotalResults);
            }),
            ct);
        if (locations.All(l => l.Id != homeLocation))
        {
            if (!locComplete) throw StudioException.Unavailable("The studio's locations could not be read in full. Try again.");
            throw StudioException.BadRequest($"homeLocationId {homeLocation} is not a studio location.");
        }

        var referral = await _gateway.WithStaffToken(
            t => _gateway.Client.ClientApi.GetClientReferralTypes(
                new GetClientReferralTypesOperationRequest { SiteId = Site, Authorization = t }, null, ct),
            ct);
        var types = referral.ReferralTypes ?? [];
        var match = types.FirstOrDefault(r => string.Equals(r.Trim(), p.HowDidYouHear!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match is null)
            throw StudioException.BadRequest("howDidYouHear must be one of: " + string.Join(", ", types) + ".");
        p.HowDidYouHear = match;
    }

    /// <summary>The studio requires a first and last name; the eShop identity has none, so they come from the booking or the identity.</summary>
    private static (string First, string Last) NamesFor(ApplicationUser user, StudioProfile p)
    {
        var first = p.FirstName?.Trim();
        var last = p.LastName?.Trim();
        if (!string.IsNullOrEmpty(first) && !string.IsNullOrEmpty(last)) return (first, last);
        var local = (user.Email ?? user.UserName ?? "shopper").Split('@')[0];
        var parts = local.Split(['.', '_', '-', '+', ' '], StringSplitOptions.RemoveEmptyEntries);
        static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
        first = string.IsNullOrEmpty(first) ? Cap(parts.FirstOrDefault() ?? "Shopper") : first;
        last = string.IsNullOrEmpty(last) ? (parts.Length > 1 ? Cap(string.Join(' ', parts.Skip(1).Select(Cap))) : "Shopper") : last;
        return (first, last);
    }
}
