using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// An eShop identity is a studio client: found by its email (the eShop user name), created once, at the
/// home location the shopper chose on their first booking.
/// </summary>
public sealed class StudioClientDirectory
{
    private sealed record ClientRef(string Id);

    private readonly MindbodyGateway _gateway;
    private readonly Converge _converge;

    public StudioClientDirectory(MindbodyGateway gateway, Converge converge)
    {
        _gateway = gateway;
        _converge = converge;
    }

    public static string RequireEmail(string? userName)
    {
        var email = userName?.Trim();
        if (string.IsNullOrEmpty(email))
        {
            throw new StudioException(401, "The signed-in user has no user name.");
        }
        if (!email.Contains('@') || email.Contains(' '))
        {
            throw StudioException.BadRequest("The studio identifies clients by email, and this user name is not an email address.");
        }
        return email;
    }

    /// <summary>The studio client id of this identity, or null when they are not a client yet.</summary>
    public async Task<string?> FindAsync(string userName, CancellationToken ct)
        => (await FindRefAsync(RequireEmail(userName), ct))?.Id;

    private async Task<ClientRef?> FindRefAsync(string email, CancellationToken ct)
    {
        var (clients, truncated) = await _gateway.FindClientsByEmailAsync(email, ct);
        var found = clients.FirstOrDefault(c => !string.IsNullOrEmpty(c.Id));
        if (found is null && truncated)
        {
            throw new StudioException(502, "The studio's clients could not be searched in full.");
        }
        return found is null ? null : new ClientRef(found.Id!);
    }

    /// <summary>
    /// The client id of this identity, creating the client from <paramref name="details"/> when none exists.
    /// A repeat, a race, or a dropped call finds the client the first attempt made.
    /// </summary>
    public async Task<string> EnsureAsync(string userName, StudioClientDetails? details, CancellationToken ct)
    {
        var email = RequireEmail(userName);
        var created = await _converge.Once<ClientRef>("client:" + email.ToLowerInvariant(),
            c => FindRefAsync(email, c),
            async c =>
            {
                var body = await BuildAddClientAsync(email, details, c);
                var id = await _gateway.AddClientAsync(body, c);
                return string.IsNullOrEmpty(id)
                    ? throw new StudioException(502, "The studio system did not return the new client.")
                    : new ClientRef(id);
            }, ct);
        return created.Id;
    }

    private async Task<AddClientRequest> BuildAddClientAsync(string email, StudioClientDetails? d, CancellationToken ct)
    {
        var missing = new List<string>();
        void Need(string name, string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                missing.Add(name);
            }
        }
        Need("firstName", d?.FirstName);
        Need("lastName", d?.LastName);
        Need("addressLine1", d?.AddressLine1);
        Need("city", d?.City);
        Need("state", d?.State);
        Need("postalCode", d?.PostalCode);
        Need("birthDate", d?.BirthDate);
        Need("mobilePhone", d?.MobilePhone);
        Need("referredBy", d?.ReferredBy);
        if (d?.HomeLocationId is null or <= 0)
        {
            missing.Add("homeLocationId");
        }
        if (missing.Count > 0)
        {
            throw StudioException.BadRequest(
                "This is the first booking for this shopper, and the studio needs these details of every new client: " + string.Join(", ", missing) + ".");
        }

        var birth = StudioCatalogService.ParseDate(d!.BirthDate!, "birthDate");
        if (birth > DateOnly.FromDateTime(DateTime.UtcNow) || birth.Year < 1900)
        {
            throw StudioException.BadRequest("'birthDate' is not a valid date of birth.");
        }

        var (locations, locTruncated) = await _gateway.GetLocationsAsync(ct);
        var home = locations.FirstOrDefault(l => l.Id == d.HomeLocationId);
        if (home is null)
        {
            if (locTruncated)
            {
                throw new StudioException(502, "The studio's locations could not be read in full.");
            }
            throw StudioException.BadRequest($"homeLocationId {d.HomeLocationId} is not one of the studio's locations.");
        }

        var referrals = await _gateway.GetReferralTypesAsync(ct);
        var referral = d.ReferredBy!.Trim();
        if (referrals.Count > 0)
        {
            var match = referrals.FirstOrDefault(r => string.Equals(r, referral, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                throw StudioException.BadRequest("'referredBy' must be one of: " + string.Join(", ", referrals) + ".");
            }
            referral = match;
        }

        return new AddClientRequest
        {
            FirstName = d.FirstName!.Trim(),
            LastName = d.LastName!.Trim(),
            Email = email,
            AddressLine1 = d.AddressLine1!.Trim(),
            City = d.City!.Trim(),
            State = d.State!.Trim(),
            PostalCode = d.PostalCode!.Trim(),
            MobilePhone = d.MobilePhone!.Trim(),
            BirthDate = SiteZone.ForApi(birth.ToDateTime(TimeOnly.MinValue)),
            ReferredBy = referral,
            HomeLocation = new Location { Id = home.Id },
            SendAccountEmails = false,
            SendScheduleEmails = false,
            SendPromotionalEmails = false
        };
    }
}
