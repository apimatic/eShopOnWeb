using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Makes a signed-in shopper a client of the studio exactly once. The shopper's row in <c>StudioClients</c> (primary
/// key = the identity) is claimed before Mindbody is called, so concurrent or repeated first bookings cannot create
/// the client twice.
/// </summary>
public class StudioClientService
{
    private static readonly TimeSpan TakeoverAge = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(20);

    private readonly CatalogContext _db;
    private readonly MindbodyGateway _gateway;
    private readonly SiteClock _clock;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioClientService> _logger;

    public StudioClientService(CatalogContext db, MindbodyGateway gateway, SiteClock clock, UserManager<ApplicationUser> users, ILogger<StudioClientService> logger)
    {
        _db = db;
        _gateway = gateway;
        _clock = clock;
        _users = users;
        _logger = logger;
    }

    public static string Key(string identity) => identity.Trim().ToUpperInvariant();

    /// <summary>The Mindbody client id of a shopper who already is a studio client, else null.</summary>
    public async Task<string?> FindExistingAsync(string identity, CancellationToken ct)
    {
        var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.OwnerIdentity == Key(identity), ct);
        return row is { State: StudioClient.Active } ? row.MindbodyClientId : null;
    }

    /// <summary>
    /// The shopper behind an identity: their eShop user (for the e-mail address), or, for an operator naming a shopper,
    /// someone who already is a studio client. The caller's own identity comes from the JWT and is always accepted.
    /// </summary>
    public async Task<StudioShopper> GetShopperAsync(string identity, bool mustBeKnown, CancellationToken ct)
    {
        var user = await _users.FindByNameAsync(identity) ?? await _users.FindByEmailAsync(identity);
        var userName = user?.UserName ?? identity.Trim();
        var email = user?.Email ?? (identity.Contains('@') ? identity.Trim() : null);
        if (mustBeKnown && user is null && await FindExistingAsync(userName, ct) is null)
            throw StudioException.NotFound("There is no such shopper.");
        return new StudioShopper(userName, email);
    }

    /// <summary>Returns the shopper's Mindbody client id, creating the client with their first booking.</summary>
    public async Task<string> ResolveAsync(StudioShopper user, ClientDetails? details, CancellationToken ct)
    {
        var identity = user.UserName;
        var existing = await FindExistingAsync(identity, ct);
        if (existing is not null)
            return existing;

        var input = Validate(details);
        var email = user.Email;
        if (string.IsNullOrWhiteSpace(email))
            throw StudioException.Conflict("The shopper has no e-mail address, which the studio needs to create the client.");

        input = await ValidateAgainstStudioAsync(input, ct);
        input = input with
        {
            FirstName = string.IsNullOrWhiteSpace(input.FirstName) ? LocalPart(email) : input.FirstName,
            LastName = string.IsNullOrWhiteSpace(input.LastName) ? "Shopper" : input.LastName,
        };

        var key = Key(identity);
        var mine = await ClaimAsync(key, input.HomeLocationId, email, ct);
        if (mine.Active)
            return mine.ClientId!;

        var row = mine.Row!;
        try
        {
            var id = await CreateOrFindAsync(email, input, ct);
            row.State = StudioClient.Active;
            row.MindbodyClientId = id;
            row.Version++;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Studio client linked for a shopper (mindbodyClientId={ClientId})", id);
            return id;
        }
        catch
        {
            // Every path is safe to retry: CreateOrFindAsync always looks the client up by e-mail before creating one,
            // so releasing the claim cannot lead to a second client for the same shopper.
            await ReleaseAsync(row);
            throw;
        }
    }

    private async Task<string> CreateOrFindAsync(string email, ValidDetails input, CancellationToken ct)
    {
        var found = await FindByEmailAsync(email, ct);
        if (found is not null)
            return found;

        try
        {
            var response = await _gateway.CallAsync((auth, token) => _gateway.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = auth,
                Body = new AddClientRequest
                {
                    FirstName = input.FirstName,
                    LastName = input.LastName,
                    Email = email,
                    AddressLine1 = input.Street,
                    City = input.City,
                    State = input.State,
                    PostalCode = input.PostalCode,
                    BirthDate = SiteClock.BodyParam(input.BirthDate.ToDateTime(TimeOnly.MinValue)),
                    MobilePhone = input.MobilePhone,
                    ReferredBy = input.Referral,
                    HomeLocation = new MindbodyPublicApi.Models.Location { Id = input.HomeLocationId },
                },
            }, cancellationToken: token), true, ct);

            if (string.IsNullOrWhiteSpace(response.Client?.Id))
                throw new StudioProviderException(null, null, null, true);
            return response.Client.Id!;
        }
        catch (StudioProviderException ex) when (ex.OutcomeUnknown)
        {
            // The client may have been created although no answer came back: look it up before giving up.
            using var settle = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            string? id;
            try
            {
                id = await FindByEmailAsync(email, settle.Token);
            }
            catch (StudioException)
            {
                throw; // the outcome stays unknown; the claim stays Pending and a retry settles it first
            }

            if (id is not null)
                return id;
            throw new StudioProviderException(null, null, null, false, ex);
        }
    }

    private async Task<string?> FindByEmailAsync(string email, CancellationToken ct)
    {
        var clients = await _gateway.PageAsync(async (limit, offset, token) =>
        {
            var r = await _gateway.CallAsync((auth, t) => _gateway.Client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = auth,
                RequestSearchText = email,
                RequestIncludeInactive = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: t), false, token);
            return ((IReadOnlyList<ClientWithSuspensionInfo>?)r.Clients, r.PaginationResponse?.TotalResults);
        }, 10, ct);

        var matches = clients.Where(c => string.Equals(c.Email?.Trim(), email.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count > 1)
            throw StudioException.Conflict("More than one studio client has this shopper's e-mail address; the front desk must resolve it.");
        return matches.Count == 1 ? matches[0].Id : null;
    }

    private sealed record Claim(bool Active, string? ClientId, StudioClient? Row);

    private async Task<Claim> ClaimAsync(string key, int homeLocationId, string email, CancellationToken ct)
    {
        var row = new StudioClient
        {
            OwnerIdentity = key,
            State = StudioClient.Pending,
            HomeLocationId = homeLocationId,
            CreatedUtc = _clock.UtcNow,
            AttemptStartedUtc = _clock.UtcNow,
        };
        _db.StudioClients.Add(row);
        try
        {
            await _db.SaveChangesAsync(ct);
            return new Claim(false, null, row);
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException or InvalidOperationException)
        {
            _db.Entry(row).State = EntityState.Detached;
        }

        var deadline = _clock.UtcNow + MaxWait;
        while (true)
        {
            var existing = await _db.StudioClients.FirstOrDefaultAsync(c => c.OwnerIdentity == key, ct);
            if (existing is null)
                return await ClaimAsync(key, homeLocationId, email, ct);
            if (existing.State == StudioClient.Active)
            {
                await _db.Entry(existing).ReloadAsync(ct);
                return new Claim(true, existing.MindbodyClientId, null);
            }

            if (_clock.UtcNow - existing.AttemptStartedUtc > TakeoverAge)
            {
                existing.AttemptStartedUtc = _clock.UtcNow;
                existing.Version++;
                try
                {
                    await _db.SaveChangesAsync(ct);
                    return new Claim(false, null, existing); // the previous attempt is long dead; CreateOrFind looks the client up first
                }
                catch (DbUpdateConcurrencyException)
                {
                    await _db.Entry(existing).ReloadAsync(ct);
                    continue;
                }
            }

            if (_clock.UtcNow >= deadline)
                throw StudioException.Conflict("The studio client for this shopper is still being created; please retry.");

            await Task.Delay(500, ct);
            await _db.Entry(existing).ReloadAsync(ct);
        }
    }

    private async Task ReleaseAsync(StudioClient row)
    {
        try
        {
            _db.StudioClients.Remove(row);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Could not release a studio client claim");
        }
    }

    // ---- input ---------------------------------------------------------------------------------------------------

    private sealed record ValidDetails(
        string FirstName, string LastName, int HomeLocationId, string Street, string City, string State,
        string PostalCode, DateOnly BirthDate, string MobilePhone, string Referral);

    private ValidDetails Validate(ClientDetails? d)
    {
        var missing = new List<string>();
        string? Need(string? v, string name)
        {
            if (string.IsNullOrWhiteSpace(v)) { missing.Add(name); return null; }
            return v.Trim();
        }

        var street = Need(d?.StreetAddress, "streetAddress");
        var city = Need(d?.City, "city");
        var state = Need(d?.State, "state");
        var postal = Need(d?.PostalCode, "postalCode");
        var mobile = Need(d?.MobilePhone, "mobilePhone");
        var referral = Need(d?.Referral, "referral");
        var birthText = Need(d?.BirthDate, "birthDate");
        if (d?.HomeLocationId is null) missing.Add("homeLocationId");

        if (missing.Count > 0)
            throw StudioException.BadRequest($"A first booking needs these details: {string.Join(", ", missing)}.");

        var datePart = birthText!.Length >= 10 ? birthText[..10] : birthText;
        if (!DateOnly.TryParseExact(datePart, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var birth)
            || birth >= DateOnly.FromDateTime(_clock.UtcNow.UtcDateTime) || birth.Year < 1900)
            throw StudioException.BadRequest("birthDate must be a past date in the form yyyy-MM-dd.");

        return new ValidDetails(
            Clean(d!.FirstName), Clean(d.LastName), d.HomeLocationId!.Value, street!, city!, state!, postal!, birth, mobile!, referral!);
    }

    // The studio needs a first and last name, which neither the JWT nor the eShop identity carries: use what the
    // shopper gave, else a placeholder derived from the identity (see ResolveAsync) so the booking is not blocked.
    private static string Clean(string? name) => string.IsNullOrWhiteSpace(name) ? string.Empty : name.Trim();

    private static string LocalPart(string email)
    {
        var at = email.IndexOf('@');
        return at > 0 ? email[..at] : email;
    }

    private async Task<ValidDetails> ValidateAgainstStudioAsync(ValidDetails input, CancellationToken ct)
    {
        var locations = await _gateway.PageAsync(async (limit, offset, token) =>
        {
            var r = await _gateway.CallAsync((auth, t) => _gateway.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = auth,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: t), false, token);
            return ((IReadOnlyList<MindbodyPublicApi.Models.Location>?)r.Locations, r.PaginationResponse?.TotalResults);
        }, 20, ct);
        if (locations.All(l => l.Id != input.HomeLocationId))
            throw StudioException.BadRequest("homeLocationId is not one of the studio's locations.");

        var referrals = await _gateway.CallAsync((auth, t) => _gateway.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        {
            SiteId = _gateway.SiteId,
            Authorization = auth,
        }, cancellationToken: t), false, ct);
        var referral = referrals.ReferralTypes?.FirstOrDefault(r => string.Equals(r, input.Referral, StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw StudioException.BadRequest("referral is not one of the studio's referral types: " + string.Join(", ", referrals.ReferralTypes ?? []) + ".");
        return input with { Referral = referral };
    }
}

/// <summary>An eShop identity as the studio sees it.</summary>
public record StudioShopper(string UserName, string? Email);
