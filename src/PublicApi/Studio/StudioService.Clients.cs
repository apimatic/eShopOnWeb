using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public sealed partial class StudioService
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(60);

    /// <summary>The Mindbody client for an eShop user, or null when the user has none yet.</summary>
    private async Task<string?> FindClientIdAsync(string username, CancellationToken ct) =>
        (await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.Username == username, ct))?.MindbodyClientId;

    /// <summary>
    /// The shopper is a studio client, created once from their eShop identity at the home location they
    /// choose on their first booking. Order: claim (insert the link row) -> AddClient -> record the client id.
    /// </summary>
    private async Task<string> EnsureClientAsync(string username, StudioClientDetails? details, CancellationToken ct)
    {
        var link = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.Username == username, ct);
        if (link?.MindbodyClientId is { } existing) return existing;

        if (link is null)
        {
            var prepared = await PrepareNewClientAsync(username, details, ct);

            var claim = new StudioClientLink
            {
                Username = username,
                HomeLocationId = prepared.HomeLocationId,
                CreatedUtc = DateTime.UtcNow,
            };
            _db.StudioClientLinks.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct); // the primary key refuses a second concurrent creation
            }
            catch (Exception ex) when (IsDuplicateKey(ex))
            {
                _db.Entry(claim).State = EntityState.Detached;
                return await AwaitOtherClientCreation(username, prepared.Email, prepared.Request, ct);
            }

            return await CreateClientAsync(claim, prepared.Email, prepared.Request, ct);
        }

        return await AwaitOtherClientCreation(username, null, null, ct);
    }

    private sealed record Prepared(AddClientRequest Request, string Email, int HomeLocationId);

    private async Task<Prepared> PrepareNewClientAsync(string username, StudioClientDetails? d, CancellationToken ct)
    {
        if (d is null) throw new StudioException(400, "Your first booking needs your details: home location, name, address, date of birth, mobile number and how you heard of the studio.");

        var missing = new List<string>();
        void Need(string name, bool present) { if (!present) missing.Add(name); }
        Need("homeLocationId", d.HomeLocationId is not null);
        Need("firstName", !string.IsNullOrWhiteSpace(d.FirstName));
        Need("lastName", !string.IsNullOrWhiteSpace(d.LastName));
        Need("addressLine1", !string.IsNullOrWhiteSpace(d.AddressLine1));
        Need("city", !string.IsNullOrWhiteSpace(d.City));
        Need("state", !string.IsNullOrWhiteSpace(d.State));
        Need("postalCode", !string.IsNullOrWhiteSpace(d.PostalCode));
        Need("dateOfBirth", d.DateOfBirth is not null);
        Need("mobilePhone", !string.IsNullOrWhiteSpace(d.MobilePhone));
        Need("referredBy", !string.IsNullOrWhiteSpace(d.ReferredBy));
        if (missing.Count > 0)
            throw new StudioException(400, "Your first booking also needs: " + string.Join(", ", missing) + ".");
        if (d.DateOfBirth!.Value > DateOnly.FromDateTime(DateTime.UtcNow))
            throw new StudioException(400, "dateOfBirth cannot be in the future.");

        var user = await _users.FindByNameAsync(username);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email))
            throw new StudioException(422, "Your account has no email address, which the studio needs.");

        // Home location must be one of the studio's locations.
        var (locations, locTruncated, _, _) = await ReadPages<Location>(async off =>
        {
            var r = await _gw.Read("GetLocations", (c, token) => c.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestLimit = PageSize,
                RequestOffset = off,
            }, cancellationToken: ct), ct);
            var list = (IReadOnlyList<Location>)(r.Locations ?? new List<Location>());
            return new Page<Location>(list, r.PaginationResponse?.TotalResults, list.Count);
        }, 0, l => l.Id == d.HomeLocationId);
        var location = locations.FirstOrDefault(l => l.Id == d.HomeLocationId);
        if (location is null)
        {
            if (locTruncated) throw new StudioException(503, "The studio's locations could not be fully read. Try again.");
            throw new StudioException(400, "homeLocationId is not one of the studio's locations.");
        }

        // How they heard of the studio must be one of the studio's referral types.
        var referral = await _gw.Read("GetClientReferralTypes", (c, token) => c.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = _gw.SiteId, Authorization = token }, cancellationToken: ct), ct);
        var types = referral.ReferralTypes ?? new List<string>();
        var canonical = types.FirstOrDefault(t => string.Equals(t, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (canonical is null)
            throw new StudioException(400, "referredBy must be one of: " + string.Join(", ", types) + ".");

        // Anything else the studio insists on.
        var required = await _gw.Read("GetRequiredClientFields", (c, token) => c.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { SiteId = _gw.SiteId, Authorization = token }, cancellationToken: ct), ct);
        var provided = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "firstname", "lastname", "email", "addressline1", "city", "state", "postalcode", "birthdate",
            "mobilephone", "referredby", "homelocation",
        };
        foreach (var name in required.RequiredClientFields ?? new List<string>())
        {
            var key = new string(name.Where(char.IsLetterOrDigit).ToArray());
            if (!provided.Contains(key))
                throw new StudioException(422, $"The studio also requires '{name}' for new clients, which this app cannot collect.");
        }

        // A person the studio already has is not created twice; the front desk resolves it.
        var dupes = await _gw.Read("GetClientDuplicates", (c, token) => c.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = token,
            RequestEmail = email,
            RequestFirstName = d.FirstName!.Trim(),
            RequestLastName = d.LastName!.Trim(),
        }, cancellationToken: ct), ct);
        if (dupes.ClientDuplicates is { Count: > 0 })
            throw new StudioException(409, "The studio already has a client with these details. Please ask the front desk to link your account.");

        var request = new AddClientRequest
        {
            FirstName = d.FirstName!.Trim(),
            LastName = d.LastName!.Trim(),
            Email = email,
            AddressLine1 = d.AddressLine1!.Trim(),
            City = d.City!.Trim(),
            State = d.State!.Trim(),
            PostalCode = d.PostalCode!.Trim(),
            MobilePhone = d.MobilePhone!.Trim(),
            ReferredBy = canonical,
            // A calendar date: midnight UTC so the date on the wire is the shopper's date.
            BirthDate = SiteClock.CalendarDateOnWire(d.DateOfBirth.Value),
            HomeLocation = new Location { Id = d.HomeLocationId },
        };
        return new Prepared(request, email!, d.HomeLocationId!.Value);
    }

    private async Task<string> CreateClientAsync(StudioClientLink claim, string email, AddClientRequest request, CancellationToken ct)
    {
        string? clientId = null;
        try
        {
            var response = await _gw.Write("AddClient", (c, token) => c.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = request,
            }, MindbodyGateway.NoRetry, ct), ct);
            clientId = response.Client?.Id;
            if (string.IsNullOrWhiteSpace(clientId))
                throw new StudioException(502, "The studio did not return the new client.") { OutcomeUnknown = true };
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            // The client may exist. Settle it here, before answering: look it up by what the write carried.
            try
            {
                clientId = await FindClientByEmailAsync(email, request.FirstName, request.LastName, CancellationToken.None);
            }
            catch (StudioException)
            {
                // the re-read failed too: the claim stays open for the next attempt to settle
            }
            if (clientId is null) throw;
        }
        catch (StudioException)
        {
            // The studio refused: nothing was created, so the claim is released.
            _db.StudioClientLinks.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }

        claim.MindbodyClientId = clientId;
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Linked eShop user to Mindbody client {ClientId}", clientId);
        return clientId!;
    }

    /// <summary>A concurrent (or earlier, interrupted) creation exists. Wait for it, or settle it if it is stale.</summary>
    private async Task<string> AwaitOtherClientCreation(string username, string? email, AddClientRequest? request, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            var link = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.Username == username, ct);
            if (link is null) throw new StudioException(409, "Your studio profile was being created and is not ready. Try again.");
            if (link.MindbodyClientId is { } id) return id;

            if (DateTime.UtcNow - link.CreatedUtc > StaleAfter)
            {
                // An interrupted creation: if the client exists at the studio, adopt it; otherwise start over.
                var user = await _users.FindByNameAsync(username);
                var mail = email ?? user?.Email;
                string? found = null;
                if (!string.IsNullOrWhiteSpace(mail) && request is not null)
                    found = await FindClientByEmailAsync(mail, request.FirstName, request.LastName, ct);
                var tracked = await _db.StudioClientLinks.FirstOrDefaultAsync(l => l.Username == username, ct);
                if (tracked is null) continue;
                if (found is not null)
                {
                    tracked.MindbodyClientId = found;
                    await _db.SaveChangesAsync(ct);
                    return found;
                }
                _db.StudioClientLinks.Remove(tracked);
                await _db.SaveChangesAsync(ct);
                throw new StudioException(409, "Your studio profile was not created. Please try your booking again.");
            }

            if (DateTime.UtcNow > deadline)
                throw new StudioException(409, "Your studio profile is still being created. Try again in a moment.");
            await Task.Delay(500, ct);
        }
    }

    /// <summary>The one client with these names and this email, or null (never a guess among several).</summary>
    private async Task<string?> FindClientByEmailAsync(string email, string? first, string? last, CancellationToken ct)
    {
        var response = await _gw.Read("GetClients", (c, token) => c.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = token,
            RequestSearchText = email,
            RequestIncludeInactive = true,
            RequestLimit = PageSize,
        }, cancellationToken: ct), ct);
        var matches = (response.Clients ?? new List<ClientWithSuspensionInfo>())
            .Where(c => c.Id is not null
                && string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase)
                && (first is null || string.Equals(c.FirstName, first, StringComparison.OrdinalIgnoreCase))
                && (last is null || string.Equals(c.LastName, last, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        return matches.Count == 1 ? matches[0].Id : null;
    }

    /// <summary>For the front desk: a shopper's client, from their link or (once) from the studio by email.</summary>
    private async Task<string> ResolveShopperClientAsync(string shopper, CancellationToken ct)
    {
        var id = await FindClientIdAsync(shopper, ct);
        if (id is not null) return id;
        var user = await _users.FindByNameAsync(shopper);
        if (user is null) throw new StudioException(404, "There is no such shopper.");
        if (string.IsNullOrWhiteSpace(user.Email))
            throw new StudioException(422, "The shopper has no email address to find them at the studio.");
        var found = await FindClientByEmailAsync(user.Email, null, null, ct);
        if (found is null)
            throw new StudioException(422, "The shopper is not a client of the studio yet; they join with their first booking.");
        return found;
    }
}
