using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// "A signed-in shopper is a client of the studio, created once from their eShop identity."
/// The link row's primary key (the eShop user id) is the claim: it is written before Mindbody is called, so two requests racing
/// to create the same client send Mindbody one create and both continue with the same client.
/// </summary>
public class StudioClients
{
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PollEvery = TimeSpan.FromMilliseconds(250);

    private static readonly HashSet<string> ProvidedFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone",
        "ReferredBy", "HomeLocation",
    };

    private readonly CatalogContext _db;
    private readonly MindbodyGateway _gateway;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioClients> _logger;

    public StudioClients(CatalogContext db, MindbodyGateway gateway, TimeProvider time, ILogger<StudioClients> logger)
    {
        _db = db;
        _gateway = gateway;
        _time = time;
        _logger = logger;
    }

    /// <summary>Returns the shopper's Mindbody client, creating it (once) on the first booking.</summary>
    public async Task<StudioClientLink> EnsureClientAsync(string userId, string userName, RegistrationInput? reg, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var link = await _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserId == userId, ct);
            if (link is { State: StudioStates.Ready }) return link;

            if (link is null)
            {
                var names = Names(userName, reg);
                var row = new StudioClientLink
                {
                    UserId = userId,
                    State = StudioStates.Claimed,
                    FirstName = names.First,
                    LastName = names.Last,
                    Email = names.Email ?? string.Empty,
                    HomeLocationId = reg?.HomeLocationId ?? 0,
                    ClaimedAt = _time.GetUtcNow(),
                };
                // Validate everything that can be refused locally before the claim; a refusal then leaves nothing behind.
                var details = await ValidateAsync(userName, reg, ct);
                row.HomeLocationId = details.HomeLocationId;
                if (!await TryInsertAsync(row, ct)) continue; // another request holds the claim: wait for it
                return await CreateAsync(row, details, ct);
            }

            // Claimed by another request.
            if (_time.GetUtcNow() - link.ClaimedAt > StaleClaim)
            {
                var tracked = await _db.StudioClientLinks.FirstOrDefaultAsync(l => l.UserId == userId, ct);
                if (tracked is null) continue;
                tracked.ClaimedAt = _time.GetUtcNow();
                tracked.Version++;
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (DbUpdateConcurrencyException)
                {
                    _db.Entry(tracked).State = EntityState.Detached;
                    continue;
                }
                _db.Entry(tracked).State = EntityState.Detached;
                // reconcile what the crashed request may have done; only validate details if a create is still needed
                return await CreateAsync(tracked, null, ct, reg, userName);
            }

            await Task.Delay(PollEvery, ct);
        }
    }

    // ---- validation -------------------------------------------------------------------------------------------------

    private static (string First, string Last, string? Email) Names(string userName, RegistrationInput? reg)
    {
        var email = !string.IsNullOrWhiteSpace(reg?.Email) ? reg!.Email!.Trim() : userName.Contains('@') ? userName : null;
        var local = userName.Contains('@') ? userName[..userName.IndexOf('@')] : userName;
        var first = !string.IsNullOrWhiteSpace(reg?.FirstName) ? reg!.FirstName!.Trim() : local;
        var last = !string.IsNullOrWhiteSpace(reg?.LastName) ? reg!.LastName!.Trim() : "Shopper";
        return (first.Length > 100 ? first[..100] : first, last.Length > 100 ? last[..100] : last, email);
    }

    private sealed record Details(
        string First, string Last, string Email, int HomeLocationId, string AddressLine1, string City, string State,
        string PostalCode, DateOnly BirthDate, string MobilePhone, string Referral);

    private async Task<Details> ValidateAsync(string userName, RegistrationInput? reg, CancellationToken ct)
    {
        reg ??= new RegistrationInput();
        var missing = new List<string>();
        if (reg.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(reg.AddressLine1)) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(reg.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(reg.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(reg.PostalCode)) missing.Add("postalCode");
        if (reg.BirthDate is null) missing.Add("birthDate");
        if (string.IsNullOrWhiteSpace(reg.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(reg.Referral)) missing.Add("referral");
        var (first, last, email) = Names(userName, reg);
        if (email is null) missing.Add("email");
        if (missing.Count > 0)
            throw new StudioException(422, "registration_incomplete",
                "A first booking needs the studio's new-client details; missing: " + string.Join(", ", missing) + ".");

        var birth = reg.BirthDate!.Value;
        var today = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime);
        if (birth > today || birth.Year < 1900)
            throw new StudioException(422, "invalid_birth_date", "birthDate must be a real date of birth (yyyy-MM-dd).");
        var phone = new string(reg.MobilePhone!.Where(char.IsDigit).ToArray());
        if (phone.Length < 7 || phone.Length > 15)
            throw new StudioException(422, "invalid_mobile_phone", "mobilePhone must be a phone number.");

        // The location must be one of the studio's, the referral one of the studio's referral types.
        var locations = await _gateway.ReadAsync((site, token) => _gateway.Api.SiteApi.GetLocations(
            new GetLocationsOperationRequest { SiteId = site, Authorization = token, RequestLimit = 200 }, cancellationToken: ct), ct);
        if (!(locations.Locations ?? []).Any(l => l.Id == reg.HomeLocationId))
            throw new StudioException(422, "invalid_home_location", "homeLocationId is not one of the studio's locations.");

        var referrals = await _gateway.ReadAsync((site, token) => _gateway.Api.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = site, Authorization = token }, cancellationToken: ct), ct);
        var types = referrals.ReferralTypes ?? [];
        var referral = types.FirstOrDefault(t => string.Equals(t, reg.Referral!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw new StudioException(422, "invalid_referral", "referral must be one of: " + string.Join(", ", types) + ".");

        var required = await _gateway.ReadAsync((site, token) => _gateway.Api.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { SiteId = site, Authorization = token }, cancellationToken: ct), ct);
        var unsupported = (required.RequiredClientFields ?? []).Where(f => !ProvidedFields.Contains(f)).ToList();
        if (unsupported.Count > 0)
            throw new StudioException(422, "studio_requires_more_details",
                "The studio also requires: " + string.Join(", ", unsupported) + "; please register at the front desk.");

        return new Details(first, last, email!, reg.HomeLocationId!.Value, reg.AddressLine1!.Trim(), reg.City!.Trim(),
            reg.State!.Trim(), reg.PostalCode!.Trim(), birth, phone, referral);
    }

    // ---- creation ---------------------------------------------------------------------------------------------------

    private async Task<StudioClientLink> CreateAsync(StudioClientLink row, Details? details, CancellationToken ct,
        RegistrationInput? reg = null, string? userName = null)
    {
        var keepClaim = false;
        try
        {
            var existing = await FindDuplicateAsync(row, ct);
            if (existing is null)
            {
                details ??= await ValidateAsync(userName ?? row.Email, reg, ct);
                keepClaim = true; // from here on Mindbody may have acted
                try
                {
                    var added = await _gateway.WriteAsync((site, token) => _gateway.Api.ClientApi.AddClient(
                        new AddClientOperationRequest
                        {
                            SiteId = site,
                            Authorization = token,
                            Body = new AddClientRequest
                            {
                                FirstName = row.FirstName,
                                LastName = row.LastName,
                                Email = row.Email,
                                AddressLine1 = details.AddressLine1,
                                City = details.City,
                                State = details.State,
                                PostalCode = details.PostalCode,
                                BirthDate = SiteClock.WallAsUtc(details.BirthDate.ToDateTime(TimeOnly.MinValue)),
                                MobilePhone = details.MobilePhone,
                                ReferredBy = details.Referral,
                                HomeLocation = new Location { Id = details.HomeLocationId },
                            },
                        }, cancellationToken: ct), ct);
                    if (added.Client?.Id is null)
                        throw new StudioException(424, "studio_unreadable", "The studio did not return the new client.");
                    existing = new ClientDuplicate { Id = added.Client.Id, UniqueId = added.Client.UniqueId };
                    keepClaim = false;
                }
                catch (StudioException ex) when (ex.Code == "studio_refused")
                {
                    // Mindbody refused the create. If the client exists (another instance, another system) that is what we wanted.
                    keepClaim = false;
                    existing = await FindDuplicateAsync(row, ct);
                    if (existing is null)
                        throw new StudioException(422, "studio_refused_registration", ex.Message, ex.MindbodyCode, ex);
                }
                catch (StudioException ex)
                {
                    // The connection failed after the create may have landed: settle it by re-reading, not by reporting failure.
                    using var settle = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    existing = await FindDuplicateAsync(row, settle.Token);
                    if (existing is null)
                    {
                        if (ex is not StudioUnknownOutcomeException) { keepClaim = false; throw; }
                        throw new StudioException(409, "in_progress", "Your studio account is still being set up; try again in a moment.");
                    }
                    keepClaim = false;
                }
            }

            return await MarkReadyAsync(row.UserId, existing.Id!, existing.UniqueId, details?.HomeLocationId, ct);
        }
        catch when (!keepClaim)
        {
            await ReleaseAsync(row.UserId);
            throw;
        }
    }

    private async Task<ClientDuplicate?> FindDuplicateAsync(StudioClientLink row, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(row.Email)) return null;
        var found = await _gateway.ReadAsync((site, token) => _gateway.Api.ClientApi.GetClientDuplicates(
            new GetClientDuplicatesOperationRequest
            {
                SiteId = site, Authorization = token, RequestFirstName = row.FirstName, RequestLastName = row.LastName,
                RequestEmail = row.Email, RequestLimit = 100,
            }, cancellationToken: ct), ct);
        // deterministic pick: the oldest (smallest id) match whose e-mail is the shopper's
        return (found.ClientDuplicates ?? [])
            .Where(d => d.Id is not null && string.Equals(d.Email, row.Email, StringComparison.OrdinalIgnoreCase))
            .OrderBy(d => long.TryParse(d.Id, out var n) ? n : long.MaxValue)
            .FirstOrDefault();
    }

    private async Task<StudioClientLink> MarkReadyAsync(string userId, string clientId, long? uniqueId, int? homeLocationId, CancellationToken ct)
    {
        var tracked = await _db.StudioClientLinks.FirstAsync(l => l.UserId == userId, CancellationToken.None);
        tracked.State = StudioStates.Ready;
        tracked.MindbodyClientId = clientId;
        tracked.MindbodyUniqueId = uniqueId;
        if (homeLocationId is > 0) tracked.HomeLocationId = homeLocationId.Value;
        tracked.Version++;
        await _db.SaveChangesAsync(CancellationToken.None);
        _db.Entry(tracked).State = EntityState.Detached;
        return tracked;
    }

    private async Task ReleaseAsync(string userId)
    {
        try
        {
            var tracked = await _db.StudioClientLinks.FirstOrDefaultAsync(l => l.UserId == userId && l.State == StudioStates.Claimed);
            if (tracked is null) return;
            _db.StudioClientLinks.Remove(tracked);
            await _db.SaveChangesAsync();
            _db.Entry(tracked).State = EntityState.Detached;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release the client claim for {UserId}; it expires on its own", userId);
        }
    }

    /// <summary>Insert-or-refuse: the primary key refuses the second claim.</summary>
    private async Task<bool> TryInsertAsync(StudioClientLink row, CancellationToken ct)
    {
        try
        {
            _db.StudioClientLinks.Add(row);
            await _db.SaveChangesAsync(ct);
            _db.Entry(row).State = EntityState.Detached;
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(row).State = EntityState.Detached;
            var exists = await _db.StudioClientLinks.AsNoTracking().AnyAsync(l => l.UserId == row.UserId, CancellationToken.None);
            if (exists) return false; // lost the race
            throw;
        }
    }
}
