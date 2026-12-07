using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Creates the Mindbody client of an eShop identity exactly once. The claim is a
/// <see cref="StudioClient"/> row inserted (primary key = user name) BEFORE Mindbody is called:
/// a second concurrent or resent first booking is rejected by the key, not by a read.
/// </summary>
public class StudioClientService
{
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(60);

    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly MindbodyGateway _gateway;
    private readonly StudioDirectory _directory;
    private readonly TimeProvider _clock;
    private readonly ILogger<StudioClientService> _logger;

    public StudioClientService(CatalogContext db, UserManager<ApplicationUser> users, MindbodyGateway gateway,
        StudioDirectory directory, ILogger<StudioClientService> logger, TimeProvider? clock = null)
    {
        _db = db;
        _users = users;
        _gateway = gateway;
        _directory = directory;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>The Mindbody client id of the shopper, created at the first call.</summary>
    public async Task<string> EnsureClientAsync(string userName, StudioClientDetails? details, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 25; attempt++)
        {
            var existing = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName, ct);

            if (existing is { State: StudioClientState.Active, MindbodyClientId: not null })
            {
                return existing.MindbodyClientId;
            }

            StudioClient? owned = null;
            ValidatedDetails? valid = null;
            if (existing == null)
            {
                valid = await ValidateAsync(userName, details, ct);
                var row = new StudioClient
                {
                    UserName = userName,
                    State = StudioClientState.Pending,
                    HomeLocationId = valid.HomeLocationId,
                    CreatedUtc = _clock.GetUtcNow().UtcDateTime,
                    Version = Guid.NewGuid()
                };
                _db.StudioClients.Add(row);
                try
                {
                    await _db.SaveChangesAsync(ct);
                    owned = row;
                }
                catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
                {
                    // Someone else claimed this shopper first: look at what they did.
                    _db.Entry(row).State = EntityState.Detached;
                    continue;
                }
            }
            else if (_clock.GetUtcNow().UtcDateTime - existing.CreatedUtc > StaleClaim)
            {
                // The first attempt died without finishing: take it over (one winner, by the version token).
                valid = await ValidateAsync(userName, details, ct);
                _db.StudioClients.Attach(existing);
                existing.Version = Guid.NewGuid();
                existing.HomeLocationId = valid.HomeLocationId;
                existing.CreatedUtc = _clock.GetUtcNow().UtcDateTime;
                try
                {
                    await _db.SaveChangesAsync(ct);
                    owned = existing;
                }
                catch (DbUpdateException)
                {
                    _db.Entry(existing).State = EntityState.Detached;
                    continue;
                }
            }

            if (owned != null && valid != null)
            {
                return await CreateAsync(owned, userName, valid, ct);
            }

            // Another request is creating the client right now: wait for it.
            await Task.Delay(400, ct);
        }

        throw new StudioException(409, "Your studio profile is being created, please try again in a moment.");
    }

    /// <summary>The Mindbody client id of a shopper who must already have one (admin booking).</summary>
    public async Task<string?> FindClientIdAsync(string userName, CancellationToken ct)
    {
        var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName, ct);
        return row is { State: StudioClientState.Active } ? row.MindbodyClientId : null;
    }

    private async Task<string> CreateAsync(StudioClient claim, string userName, ValidatedDetails details, CancellationToken ct)
    {
        try
        {
            // The same e-mail may already be a client of the studio (earlier visit, database reset):
            // adopt it instead of creating a duplicate.
            string? clientId = await FindByEmailAsync(details.Email, ct);
            clientId ??= await AddClientAsync(details, ct);

            claim.MindbodyClientId = clientId;
            claim.State = StudioClientState.Active;
            claim.Version = Guid.NewGuid();
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Studio client linked for shopper {UserHash} -> Mindbody client {ClientId}",
                Hash(userName), clientId);
            return clientId;
        }
        catch (StudioException ex) when (ex.UnknownOutcome)
        {
            // The create may have landed although no answer came back: look it up by e-mail before reporting.
            string? found = null;
            try
            {
                using var cts = MindbodyGateway.BudgetFor(CancellationToken.None);
                found = await FindByEmailAsync(details.Email, cts.Token);
            }
            catch (StudioException)
            {
            }

            if (found != null)
            {
                claim.MindbodyClientId = found;
                claim.State = StudioClientState.Active;
                claim.Version = Guid.NewGuid();
                await _db.SaveChangesAsync(CancellationToken.None);
                return found;
            }

            // Still unknown: the claim stays Pending and the next attempt takes it over once it is stale.
            throw;
        }
        catch (StudioException)
        {
            // Mindbody refused: release the claim so the shopper can correct the details and try again.
            _db.StudioClients.Remove(claim);
            try
            {
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            catch (DbUpdateException)
            {
            }
            throw;
        }
    }

    private async Task<string?> FindByEmailAsync(string email, CancellationToken ct)
    {
        string siteId = _gateway.Settings.SiteId;
        var response = await _gateway.CallAsync(t => _gateway.Client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = siteId,
            Authorization = t,
            RequestSearchText = email,
            RequestLimit = 50
        }, cancellationToken: ct), ct);
        return response.Clients?.FirstOrDefault(c => string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private async Task<string> AddClientAsync(ValidatedDetails d, CancellationToken ct)
    {
        string siteId = _gateway.Settings.SiteId;
        var response = await _gateway.CallAsync(t => _gateway.Client.ClientApi.AddClient(new AddClientOperationRequest
        {
            SiteId = siteId,
            Authorization = t,
            Body = new AddClientRequest
            {
                FirstName = d.FirstName,
                LastName = d.LastName,
                Email = d.Email,
                AddressLine1 = d.AddressLine1,
                City = d.City,
                State = d.State,
                PostalCode = d.PostalCode,
                BirthDate = d.BirthDateWire,
                MobilePhone = d.MobilePhone,
                ReferredBy = d.ReferralSource,
                HomeLocation = new Location { Id = d.HomeLocationId }
            }
        }, cancellationToken: ct), ct, isWrite: true, badRequestStatus: 422);

        var id = response.Client?.Id;
        if (string.IsNullOrEmpty(id))
        {
            throw new StudioException(502, "The studio service did not create your profile.", unknownOutcome: true);
        }
        return id;
    }

    private sealed record ValidatedDetails(
        int HomeLocationId, string AddressLine1, string City, string State, string PostalCode, DateOnly BirthDate,
        string MobilePhone, string ReferralSource, string FirstName, string LastName, string Email, DateTimeOffset BirthDateWire);

    /// <summary>
    /// Checks the first-booking details against the studio's own lists (locations, referral types,
    /// required fields) before anything is claimed or sent.
    /// </summary>
    private async Task<ValidatedDetails> ValidateAsync(string userName, StudioClientDetails? d, CancellationToken ct)
    {
        d ??= new StudioClientDetails();
        var snapshot = await _directory.GetAsync(ct);

        var missing = new List<string>();
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d.AddressLine1)) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
        if (string.IsNullOrWhiteSpace(d.BirthDate)) missing.Add("birthDate");
        if (string.IsNullOrWhiteSpace(d.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d.ReferralSource)) missing.Add("referralSource");
        if (missing.Count > 0)
        {
            throw new StudioException(400,
                "This is your first studio booking: please also provide " + string.Join(", ", missing) + ".");
        }

        if (!snapshot.Locations.Any(l => l.Id == d.HomeLocationId))
        {
            throw new StudioException(400, $"homeLocationId {d.HomeLocationId} is not one of the studio's locations.");
        }

        string? referral = snapshot.ReferralTypes.FirstOrDefault(r =>
            string.Equals(r, d.ReferralSource!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral == null)
        {
            throw new StudioException(400,
                "referralSource must be one of: " + string.Join(", ", snapshot.ReferralTypes) + ".");
        }

        if (!DateOnly.TryParseExact(d.BirthDate!.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None,
                out var birthDate)
            || birthDate > StudioTime.TodayAt(snapshot.TimeZone, _clock) || birthDate.Year < 1900)
        {
            throw new StudioException(400, "birthDate must be a past date written as yyyy-MM-dd.");
        }

        var user = await _users.FindByNameAsync(userName);
        string? email = !string.IsNullOrWhiteSpace(d.Email) ? d.Email!.Trim() : user?.Email;
        if (string.IsNullOrWhiteSpace(email) && userName.Contains('@'))
        {
            email = userName;
        }
        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@'))
        {
            throw new StudioException(400, "An e-mail address is needed to create your studio profile: provide email.");
        }

        var (first, last) = SplitName(d.FirstName, d.LastName, email);
        return new ValidatedDetails(d.HomeLocationId!.Value, d.AddressLine1!.Trim(), d.City!.Trim(), d.State!.Trim(),
            d.PostalCode!.Trim(), birthDate, d.MobilePhone!.Trim(), referral, first, last, email,
            StudioTime.DayToWire(birthDate.ToDateTime(TimeOnly.MinValue), snapshot.TimeZone));
    }

    private static (string First, string Last) SplitName(string? first, string? last, string email)
    {
        if (!string.IsNullOrWhiteSpace(first) && !string.IsNullOrWhiteSpace(last))
        {
            return (first.Trim(), last.Trim());
        }

        string local = email.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        string Cap(string s) => char.ToUpperInvariant(s[0]) + s[1..];
        string f = !string.IsNullOrWhiteSpace(first) ? first.Trim() : parts.Length > 0 ? Cap(parts[0]) : "Shopper";
        string l = !string.IsNullOrWhiteSpace(last) ? last.Trim() : parts.Length > 1 ? Cap(parts[^1]) : "eShopper";
        return (f, l);
    }

    private static string Hash(string value) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)))[..8];
}
