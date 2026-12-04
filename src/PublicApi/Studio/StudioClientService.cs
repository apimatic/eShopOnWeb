using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Makes sure an eShop identity has exactly one Mindbody client. The <see cref="StudioClient"/> row is the claim:
/// its primary key (the user name) refuses a second creation, and it is written before the Mindbody write.
/// </summary>
public class StudioClientService
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan WaitBudget = TimeSpan.FromSeconds(15);

    private readonly CatalogContext _db;
    private readonly MindbodyGateway _gw;
    private readonly StudioSiteContext _site;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioClientService> _logger;

    public StudioClientService(CatalogContext db, MindbodyGateway gw, StudioSiteContext site, TimeProvider time, ILogger<StudioClientService> logger)
    {
        _db = db;
        _gw = gw;
        _site = site;
        _time = time;
        _logger = logger;
    }

    /// <summary>Returns the shopper's Mindbody client id, creating the client with their first booking.</summary>
    public async Task<string> EnsureAsync(string userName, string email, StudioClientDetails? details, CancellationToken ct)
    {
        var started = _time.GetTimestamp();
        while (true)
        {
            var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName, ct);
            if (row is null)
            {
                var checkedDetails = await ValidateAsync(details, email, ct);
                var claim = new StudioClient
                {
                    UserName = userName,
                    NewId = NewIdFor(userName),
                    Status = StudioClient.Creating,
                    FirstName = checkedDetails.FirstName,
                    LastName = checkedDetails.LastName,
                    Email = email,
                    CreatedUtc = _time.GetUtcNow().UtcDateTime,
                };
                _db.StudioClients.Add(claim);
                try
                {
                    await _db.SaveChangesAsync(ct); // the claim: a second claimant violates the primary key
                }
                catch (Exception ex) when (StudioBookingService.ClaimRefused(ex))
                {
                    _db.ChangeTracker.Clear();
                    continue; // someone else is creating this client; read their row
                }
                return await CreateAsync(claim, checkedDetails, ct);
            }

            if (row.Status == StudioClient.Active && row.MindbodyClientId is not null)
                return row.MindbodyClientId;

            var age = _time.GetUtcNow().UtcDateTime - row.CreatedUtc;
            if (row.Status == StudioClient.Unknown || age > StaleAfter)
            {
                var settled = await ReconcileAsync(row.UserName, ct);
                if (settled is not null) return settled;
                continue; // released: claim again
            }

            if (_time.GetElapsedTime(started) > WaitBudget)
                throw StudioException.Unavailable("Setting up the studio client is still in progress; please try again.");
            await Task.Delay(400, ct);
        }
    }

    private async Task<string> CreateAsync(StudioClient claim, StudioClientDetails d, CancellationToken ct)
    {
        string? clientId;
        try
        {
            var response = await _gw.WriteAsync(token => _gw.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = new AddClientRequest
                {
                    FirstName = d.FirstName!,
                    LastName = d.LastName!,
                    Email = claim.Email,
                    AddressLine1 = d.AddressLine1,
                    City = d.City,
                    State = d.State,
                    PostalCode = d.PostalCode,
                    BirthDate = StudioSiteContext.DateNoonUtc(d.DateOfBirth!.Value),
                    MobilePhone = d.MobilePhone,
                    ReferredBy = d.ReferredBy,
                    HomeLocation = new Location { Id = d.HomeLocationId },
                    NewId = claim.NewId,
                },
            }, cancellationToken: ct), ct);
            clientId = response.Client?.Id;
            if (string.IsNullOrEmpty(clientId))
                throw new AmbiguousWriteException(new InvalidOperationException("AddClient answered without a client."));
        }
        catch (StudioException refused)
        {
            // The id we gave the client is ours alone (derived from the user name): if the studio already has it, the
            // client was created earlier (for example before this record was lost), so adopt it instead of failing.
            var existing = refused.StatusCode == 503 ? default : await TryFindByNewIdAsync(claim.NewId, ct);
            if (existing.ClientId is null)
            {
                await ReleaseAsync(claim.UserName);
                throw;
            }
            clientId = existing.ClientId;
        }
        catch (AmbiguousWriteException)
        {
            // The write may have landed: look the client up by the id we gave it.
            var found = await TryFindByNewIdAsync(claim.NewId, ct);
            if (found.Read && found.ClientId is null)
            {
                await ReleaseAsync(claim.UserName);
                throw StudioException.Unavailable("The studio system did not answer; please try again.");
            }
            if (!found.Read)
            {
                await SetStatusAsync(claim.UserName, StudioClient.Unknown, null);
                throw StudioException.Unavailable("The studio system did not answer; please try again.");
            }
            clientId = found.ClientId;
        }

        await SetStatusAsync(claim.UserName, StudioClient.Active, clientId);
        _logger.LogInformation("Studio client created for an eShop user: {ClientId}", clientId);
        return clientId!;
    }

    /// <summary>Settles a Creating/Unknown row. Returns the client id, or null once the row was released.</summary>
    public async Task<string?> ReconcileAsync(string userName, CancellationToken ct)
    {
        var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserName == userName, ct);
        if (row is null) return null;
        if (row.Status == StudioClient.Active) return row.MindbodyClientId;

        var found = await TryFindByNewIdAsync(row.NewId, ct);
        if (!found.Read)
            throw StudioException.Unavailable("The studio system did not answer; please try again.");
        if (found.ClientId is null)
        {
            _db.StudioClients.Remove(row);
            await SaveIgnoringMissingAsync(ct);
            return null;
        }
        row.Status = StudioClient.Active;
        row.MindbodyClientId = found.ClientId;
        await _db.SaveChangesAsync(ct);
        return found.ClientId;
    }

    private async Task<(bool Read, string? ClientId)> TryFindByNewIdAsync(string newId, CancellationToken ct)
    {
        try
        {
            var r = await _gw.ReadAsync(token => _gw.Client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestClientIDs = [newId],
                RequestIncludeInactive = true,
            }, cancellationToken: ct), ct);
            return (true, r.Clients?.FirstOrDefault(c => c.Id == newId)?.Id);
        }
        catch (StudioException)
        {
            return (false, null);
        }
    }

    private async Task ReleaseAsync(string userName)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserName == userName);
        if (row is null) return;
        _db.StudioClients.Remove(row);
        await SaveIgnoringMissingAsync(CancellationToken.None);
    }

    private async Task SetStatusAsync(string userName, string status, string? clientId)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClients.FirstAsync(c => c.UserName == userName);
        row.Status = status;
        if (clientId is not null) row.MindbodyClientId = clientId;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task SaveIgnoringMissingAsync(CancellationToken ct)
    {
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { _db.ChangeTracker.Clear(); }
    }

    /// <summary>A stable, valid-looking id for the new client: the studio refuses a second client with the same id.</summary>
    public static string NewIdFor(string userName)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("eshop:" + userName.ToLowerInvariant()));
        return "eshop" + Convert.ToHexString(hash, 0, 10).ToLowerInvariant();
    }

    private async Task<StudioClientDetails> ValidateAsync(StudioClientDetails? d, string email, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(email))
            throw StudioException.Unprocessable("Your account has no e-mail address, which the studio needs for a new client.");
        if (d is null)
            throw StudioException.BadRequest("A first booking must include the 'client' details the studio asks of every new client.");

        var missing = new List<string>();
        void Need(string name, bool present) { if (!present) missing.Add(name); }
        Need("firstName", !string.IsNullOrWhiteSpace(d.FirstName));
        Need("lastName", !string.IsNullOrWhiteSpace(d.LastName));
        Need("homeLocationId", d.HomeLocationId is > 0);
        Need("addressLine1", !string.IsNullOrWhiteSpace(d.AddressLine1));
        Need("city", !string.IsNullOrWhiteSpace(d.City));
        Need("state", !string.IsNullOrWhiteSpace(d.State));
        Need("postalCode", !string.IsNullOrWhiteSpace(d.PostalCode));
        Need("dateOfBirth", d.DateOfBirth is not null);
        Need("mobilePhone", !string.IsNullOrWhiteSpace(d.MobilePhone));
        Need("referredBy", !string.IsNullOrWhiteSpace(d.ReferredBy));
        if (missing.Count > 0)
            throw StudioException.BadRequest("A first booking needs these client details: " + string.Join(", ", missing) + ".");

        var today = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime);
        if (d.DateOfBirth!.Value > today || d.DateOfBirth.Value.Year < 1900)
            throw StudioException.BadRequest("dateOfBirth is not a valid date of birth.");

        var locations = await _site.GetLocationsAsync(ct);
        if (locations.All(l => l.Id != d.HomeLocationId))
            throw StudioException.Unprocessable($"homeLocationId {d.HomeLocationId} is not one of the studio's locations ({string.Join(", ", locations.Select(l => $"{l.Id} {l.Name}"))}).");

        var referrals = await _site.GetReferralTypesAsync(ct);
        var match = referrals.FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match is null)
            throw StudioException.Unprocessable($"referredBy must be one of: {string.Join(", ", referrals)}.");

        var supported = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone",
            "ReferredBy", "HomeLocation", "HomeLocationId",
        };
        var unsupported = (await _site.GetRequiredFieldsAsync(ct)).Where(f => !supported.Contains(f)).ToList();
        if (unsupported.Count > 0)
            throw StudioException.Unprocessable("The studio also requires client fields this app does not collect: " + string.Join(", ", unsupported) + ". Ask the front desk to set you up.");

        return new StudioClientDetails
        {
            FirstName = d.FirstName!.Trim(),
            LastName = d.LastName!.Trim(),
            HomeLocationId = d.HomeLocationId,
            AddressLine1 = d.AddressLine1!.Trim(),
            City = d.City!.Trim(),
            State = d.State!.Trim(),
            PostalCode = d.PostalCode!.Trim(),
            DateOfBirth = d.DateOfBirth,
            MobilePhone = d.MobilePhone!.Trim(),
            ReferredBy = match,
        };
    }
}
