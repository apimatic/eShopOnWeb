using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public partial class StudioService
{
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WaitForOtherCaller = TimeSpan.FromSeconds(10);

    private static string KeyOf(string userName) => userName.Trim().ToUpperInvariant();

    private sealed record NewClient(string FirstName, string LastName, string? Email, FirstBookingDetails Details, DateTimeOffset BirthDate);

    /// <summary>
    /// The studio client of an eShop identity. It is created once, at the shopper's first booking; the
    /// primary key of the StudioClient row is the claim that stops two requests creating it twice.
    /// </summary>
    private async Task<StudioClient> EnsureClientAsync(string userName, FirstBookingDetails? details, CancellationToken ct)
    {
        var key = KeyOf(userName);
        var deadline = DateTime.UtcNow + WaitForOtherCaller;
        while (true)
        {
            var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.IdentityKey == key, ct);
            if (row is { State: StudioClient.Active })
                return row;

            if (row is null)
            {
                var prepared = await PrepareNewClientAsync(userName, details, ct);
                var claim = new StudioClient { IdentityKey = key, State = StudioClient.Claiming, ClaimedAtUtc = DateTime.UtcNow };
                _db.StudioClients.Add(claim);
                try
                {
                    await _db.SaveChangesAsync(ct);   // the claim: a second caller's insert is refused by the primary key
                }
                catch (DbUpdateException)
                {
                    _db.ChangeTracker.Clear();
                    continue;                          // another request is creating the client: wait for it
                }
                return await CompleteClientAsync(claim, prepared, ct);
            }

            if (DateTime.UtcNow - row.ClaimedAtUtc > StaleClaim)
            {
                // The request that held the claim is gone (it may have died mid-call): take it over and reconcile.
                var prepared = await PrepareNewClientAsync(userName, details, ct);
                row.ClaimedAtUtc = DateTime.UtcNow;
                row.Version++;
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (DbUpdateConcurrencyException)
                {
                    _db.ChangeTracker.Clear();
                    continue;
                }
                return await CompleteClientAsync(row, prepared, ct);
            }

            if (DateTime.UtcNow >= deadline)
                throw StudioException.Conflict("Your studio profile is still being set up. Please try again in a moment.");
            await Task.Delay(300, ct);
            _db.ChangeTracker.Clear();
        }
    }

    private async Task<StudioClient> CompleteClientAsync(StudioClient claim, NewClient prepared, CancellationToken ct)
    {
        string id;
        try
        {
            id = await FindOrCreateClientAsync(prepared, ct);
        }
        catch (StudioException)
        {
            await ReleaseClientClaimAsync(claim);   // the studio refused: let the shopper try again with corrected details
            throw;
        }
        catch (OutcomeUnknownException ex)
        {
            // The claim stays: the next attempt takes it over and finds the client by name and email.
            _logger.LogError(ex, "Creating the studio client for {Key} has an unknown outcome", claim.IdentityKey);
            throw new StudioException(504, "The studio did not confirm your profile yet. Please try again.", ex);
        }

        claim.MindbodyClientId = id;
        claim.HomeLocationId = prepared.Details.HomeLocationId!.Value;
        claim.State = StudioClient.Active;
        claim.Version++;
        await _db.SaveChangesAsync(ct);
        return claim;
    }

    private async Task ReleaseClientClaimAsync(StudioClient claim)
    {
        try
        {
            _db.StudioClients.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(ex, "Could not release the client claim; it will expire");
            _db.ChangeTracker.Clear();
        }
    }

    private async Task<string?> EmailOfAsync(string userName)
    {
        var user = await _users.FindByNameAsync(userName);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email) && userName.Contains('@'))
            email = userName;
        return string.IsNullOrWhiteSpace(email) ? null : email.Trim();
    }

    private static (string First, string Last) NamesFrom(string? firstName, string? lastName, string? email, string userName)
    {
        if (!string.IsNullOrWhiteSpace(firstName) && !string.IsNullOrWhiteSpace(lastName))
            return (firstName.Trim(), lastName.Trim());

        var source = (email ?? userName).Split('@')[0];
        var parts = source.Split(new[] { '.', '_', '-', ' ', '+' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(p => char.ToUpperInvariant(p[0]) + p[1..]).ToArray();
        var first = !string.IsNullOrWhiteSpace(firstName) ? firstName.Trim() : parts.FirstOrDefault() ?? "Shopper";
        var last = !string.IsNullOrWhiteSpace(lastName) ? lastName.Trim()
            : parts.Length > 1 ? string.Join(' ', parts.Skip(1)) : "Shopper";
        return (first, last);
    }

    /// <summary>Checks everything a new client needs against what the studio offers, before any claim is taken.</summary>
    private async Task<NewClient> PrepareNewClientAsync(string userName, FirstBookingDetails? d, CancellationToken ct)
    {
        var missing = new List<string>();
        if (d?.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d?.StreetAddress)) missing.Add("streetAddress");
        if (string.IsNullOrWhiteSpace(d?.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d?.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d?.PostalCode)) missing.Add("postalCode");
        if (d?.DateOfBirth is null) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(d?.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d?.ReferredBy)) missing.Add("referredBy");
        if (missing.Count > 0)
            throw StudioException.BadRequest(
                "A first booking needs these details for the studio: " + string.Join(", ", missing) + ".");
        d = d!;

        var zone = await ZoneAsync(ct);
        var dob = d.DateOfBirth!.Value;
        if (dob >= SiteClock.Today(zone) || dob.Year < 1900)
            throw StudioException.BadRequest("dateOfBirth is not a valid date of birth.");

        var locations = await WalkAllAsync<Location>(async (token, offset, c) =>
        {
            var r = await _client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = Site, Authorization = token, RequestLimit = PageSize, RequestOffset = offset
            }, cancellationToken: c);
            return (r.Locations, r.PaginationResponse);
        }, ct);
        var location = locations.FirstOrDefault(l => l.Id == d.HomeLocationId);
        if (location is null)
            throw StudioException.BadRequest("homeLocationId is not one of the studio's locations: "
                + string.Join(", ", locations.Select(l => $"{l.Id} ({l.Name})")) + ".");

        var referrals = await _gateway.ReadAsync((token, c) => _client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = Site, Authorization = token }, cancellationToken: c), ct);
        var referred = referrals.ReferralTypes?.FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referred is null)
            throw StudioException.BadRequest("referredBy must be one of: " + string.Join(", ", referrals.ReferralTypes ?? []) + ".");

        var required = await _gateway.ReadAsync((token, c) => _client.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { SiteId = Site, Authorization = token }, cancellationToken: c), ct);
        var supplied = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone",
            "ReferredBy", "HomeLocation", "Email"
        };
        var unmet = (required.RequiredClientFields ?? []).Where(f => !supplied.Contains(f)).ToList();
        if (unmet.Count > 0)
            throw new StudioException(409, "The studio also requires details this app does not collect: " + string.Join(", ", unmet) + ".");

        var email = await EmailOfAsync(userName);
        if (email is null && required.RequiredClientFields?.Contains("Email", StringComparer.OrdinalIgnoreCase) == true)
            throw StudioException.BadRequest("The studio needs an email address and this account has none.");

        var (first, last) = NamesFrom(d.FirstName, d.LastName, email, userName);
        d.ReferredBy = referred;
        // A date of birth is a calendar date: send it at the site's own midnight so no zone shifts the day.
        return new NewClient(first, last, email, d, SiteClock.StartOfDay(zone, dob));
    }

    /// <summary>Adopts the studio's own record of the same person, else creates it.</summary>
    private async Task<string> FindOrCreateClientAsync(NewClient n, CancellationToken ct)
    {
        var existing = await FindDuplicateAsync(n, ct);
        if (existing is not null)
            return existing;

        var d = n.Details;
        try
        {
            var response = await _gateway.WriteAsync((token, c) => _client.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                Body = new AddClientRequest
                {
                    FirstName = n.FirstName,
                    LastName = n.LastName,
                    Email = n.Email,
                    AddressLine1 = d.StreetAddress!.Trim(),
                    City = d.City!.Trim(),
                    State = d.State!.Trim(),
                    PostalCode = d.PostalCode!.Trim(),
                    BirthDate = n.BirthDate,
                    MobilePhone = d.MobilePhone!.Trim(),
                    ReferredBy = d.ReferredBy,
                    HomeLocation = new Location { Id = d.HomeLocationId },
                    ReactivateInactiveClient = true
                }
            }, cancellationToken: c), ct);

            if (string.IsNullOrWhiteSpace(response.Client?.Id))
            {
                var why = string.Join("; ", (response.Errors ?? []).Select(e => e.Message).Where(m => !string.IsNullOrWhiteSpace(m)));
                throw StudioException.BadRequest(string.IsNullOrWhiteSpace(why)
                    ? "The studio could not create your profile."
                    : "The studio could not create your profile: " + why);
            }
            return response.Client.Id;
        }
        catch (OutcomeUnknownException)
        {
            // The connection failed: look for the client by name and email before deciding.
            var found = await FindDuplicateAsync(n, ct);
            if (found is not null)
                return found;
            throw;
        }
    }

    private async Task<string?> FindDuplicateAsync(NewClient n, CancellationToken ct)
    {
        if (n.Email is null)
            return null;
        var r = await _gateway.ReadAsync((token, c) => _client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
        {
            SiteId = Site,
            Authorization = token,
            RequestFirstName = n.FirstName,
            RequestLastName = n.LastName,
            RequestEmail = n.Email
        }, cancellationToken: c), ct);
        return r.ClientDuplicates?.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.Id))?.Id;
    }
}
