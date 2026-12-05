using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What the studio asks of every new client, given with a shopper's first booking.</summary>
public class NewClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

/// <summary>A shopper: the name in the JWT and the email of their eShop identity.</summary>
public record Shopper(string Key, string UserName, string? Email);

/// <summary>
/// A signed-in shopper is a studio client, created once from their eShop identity.
/// </summary>
public class StudioClientService
{
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(90);

    private readonly MindbodyGateway _mb;
    private readonly StudioStore _store;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioClientService> _logger;

    public StudioClientService(MindbodyGateway mb, StudioStore store, UserManager<ApplicationUser> users,
        ILogger<StudioClientService> logger)
    {
        _mb = mb;
        _store = store;
        _users = users;
        _logger = logger;
    }

    public static string KeyOf(string userName) => userName.Trim().ToUpperInvariant();

    public async Task<Shopper> ResolveShopperAsync(string userName, CancellationToken ct)
    {
        var user = await _users.FindByNameAsync(userName);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email) && userName.Contains('@')) email = userName.Trim();
        return new Shopper(KeyOf(userName), userName.Trim(), string.IsNullOrWhiteSpace(email) ? null : email.Trim());
    }

    /// <summary>Deterministic reference sent as the new client's id; it lets a lost answer be reconciled.</summary>
    public static string NewIdFor(string userKey)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(userKey));
        return "es" + Convert.ToHexString(hash, 0, 6).ToLowerInvariant();
    }

    /// <summary>Returns the Mindbody client id of the shopper, creating the client once.</summary>
    public async Task<string> EnsureClientAsync(Shopper shopper, NewClientDetails? details, CancellationToken ct)
    {
        var key = $"client:{shopper.Key}";
        for (var round = 0; round < 4; round++)
        {
            var record = await _store.FindAsync(key, ct);
            if (record is not null)
            {
                if (record.State == StudioStates.Done && record.ClientId != null) return record.ClientId;

                if (record.State == StudioStates.Claimed)
                {
                    record = await _store.WaitSettledAsync(key, StaleClaim, ct);
                    if (record is null) continue;
                    if (record.State == StudioStates.Done && record.ClientId != null) return record.ClientId;
                }

                // Unknown (or a claim that never settled): ask Mindbody what became of the reference we sent.
                var found = await _mb.GetClientByIdAsync(NewIdFor(shopper.Key), ct);
                if (found?.Id != null)
                {
                    await _store.SetAsync(key, StudioStates.Done, found.Id, found.Id, null, ct);
                    return found.Id;
                }
                await _store.ReleaseAsync(key, ct);
                continue;
            }

            var request = await BuildRequestAsync(shopper, details, ct);

            if (!await _store.TryClaimAsync(key, StudioKinds.Client, shopper.Key, null, ct))
                continue; // another request just made the claim: wait for it

            return await CreateAsync(shopper, key, request, ct);
        }
        throw new StudioException(409, "Your studio account is being set up; please try again.");
    }

    private async Task<string> CreateAsync(Shopper shopper, string key, AddClientRequest request, CancellationToken ct)
    {
        try
        {
            var client = await _mb.AddClientAsync(request, ct);
            if (client?.Id is null) throw new UnknownOutcomeException("The studio did not confirm the new client.");
            await _store.SetAsync(key, StudioStates.Done, client.Id, client.Id, null, ct);
            return client.Id;
        }
        catch (MindbodyRefusalException refusal)
        {
            // Refused because the reference is taken: our own earlier attempt, or a request that just made it.
            var found = await _mb.GetClientByIdAsync(request.NewId!, ct);
            if (found?.Id != null && string.Equals(found.Email, request.Email, StringComparison.OrdinalIgnoreCase))
            {
                await _store.SetAsync(key, StudioStates.Done, found.Id, found.Id, null, ct);
                return found.Id;
            }
            _logger.LogWarning("Studio refused to create a client (code {Code})", refusal.Code);
            await _store.ReleaseAsync(key, ct);
            throw;
        }
        catch (UnknownOutcomeException)
        {
            try
            {
                var found = await _mb.GetClientByIdAsync(request.NewId!, ct);
                if (found?.Id != null)
                {
                    await _store.SetAsync(key, StudioStates.Done, found.Id, found.Id, null, ct);
                    return found.Id;
                }
                await _store.ReleaseAsync(key, ct); // it did not land
            }
            catch (StudioException)
            {
                await _store.SetAsync(key, StudioStates.Unknown, null, null, null, ct);
            }
            throw;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            await _store.ReleaseAsync(key, CancellationToken.None);
            throw;
        }
    }

    private async Task<AddClientRequest> BuildRequestAsync(Shopper shopper, NewClientDetails? d, CancellationToken ct)
    {
        if (shopper.Email is null)
            throw new StudioException(409, "The account has no email address, which the studio needs to create a client.");
        if (d is null)
            throw new StudioException(400, "A first booking needs the new-client details: homeLocationId, addressLine1, city, state, postalCode, birthDate, mobilePhone and referredBy.");

        var missing = new List<string>();
        void Need(string name, string? value) { if (string.IsNullOrWhiteSpace(value)) missing.Add(name); }
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        Need("addressLine1", d.AddressLine1);
        Need("city", d.City);
        Need("state", d.State);
        Need("postalCode", d.PostalCode);
        Need("birthDate", d.BirthDate);
        Need("mobilePhone", d.MobilePhone);
        Need("referredBy", d.ReferredBy);
        if (missing.Count > 0)
            throw new StudioException(400, "Missing details for a new studio client: " + string.Join(", ", missing) + ".");

        if (!DateOnly.TryParseExact(d.BirthDate!.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var birth)
            || birth > DateOnly.FromDateTime(DateTime.UtcNow))
            throw new StudioException(400, "birthDate must be a past date written yyyy-MM-dd.");

        var locations = await _mb.GetLocationsAsync(ct);
        var location = locations.FirstOrDefault(l => l.Id == d.HomeLocationId);
        if (location is null)
            throw new StudioException(400, "homeLocationId is not one of the studio's locations: " +
                string.Join(", ", locations.Select(l => l.Id)) + ".");

        var referrals = await _mb.GetReferralTypesAsync(ct);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw new StudioException(400, "referredBy must be one of: " + string.Join(", ", referrals) + ".");

        var (first, last) = NamesFor(shopper, d);

        // Fields the studio requires of every new client that this endpoint cannot supply stop the booking here.
        var supplied = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "BirthDate", "AddressLine1", "City", "State", "PostalCode",
            "MobilePhone", "ReferredBy", "HomeLocation",
        };
        var unmet = (await _mb.GetRequiredClientFieldsAsync(ct)).Where(f => !supplied.Contains(f)).ToList();
        if (unmet.Count > 0)
            throw new StudioException(409, "The studio requires details this app cannot collect: " + string.Join(", ", unmet) + ".");

        return new AddClientRequest
        {
            NewId = NewIdFor(shopper.Key),
            FirstName = first,
            LastName = last,
            Email = shopper.Email,
            AddressLine1 = d.AddressLine1!.Trim(),
            City = d.City!.Trim(),
            State = d.State!.Trim(),
            PostalCode = d.PostalCode!.Trim(),
            // a date of birth is a calendar day: midnight at offset 0 cannot slip to another day
            BirthDate = new DateTimeOffset(birth.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
            MobilePhone = d.MobilePhone!.Trim(),
            ReferredBy = referral,
            HomeLocation = new Location { Id = location.Id },
        };
    }

    /// <summary>The eShop identity has no name, so one is given in the request or taken from the email.</summary>
    private static (string First, string Last) NamesFor(Shopper shopper, NewClientDetails d)
    {
        if (!string.IsNullOrWhiteSpace(d.FirstName) && !string.IsNullOrWhiteSpace(d.LastName))
            return (d.FirstName.Trim(), d.LastName.Trim());
        var local = shopper.Email!.Split('@')[0];
        var parts = local.Split(['.', '_', '-', '+'], StringSplitOptions.RemoveEmptyEntries);
        var first = !string.IsNullOrWhiteSpace(d.FirstName) ? d.FirstName.Trim() : (parts.Length > 0 ? parts[0] : local);
        var last = !string.IsNullOrWhiteSpace(d.LastName) ? d.LastName.Trim() : (parts.Length > 1 ? string.Join(' ', parts.Skip(1)) : local);
        return (first, last);
    }
}
