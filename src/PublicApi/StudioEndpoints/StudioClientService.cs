using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>What the studio asks of every new client; given with the first booking.</summary>
public class FirstBookingDetails
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateTime? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

/// <summary>Creates, once per shopper, the Mindbody client behind an eShop identity.</summary>
public class StudioClientService
{
    private static readonly TimeSpan StalePending = TimeSpan.FromMinutes(2);

    private readonly AppIdentityDbContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly MindbodyGateway _gateway;
    private readonly StudioCatalog _catalog;
    private readonly ILogger<StudioClientService> _logger;

    public StudioClientService(AppIdentityDbContext db, UserManager<ApplicationUser> users, MindbodyGateway gateway,
        StudioCatalog catalog, ILogger<StudioClientService> logger)
    {
        _db = db;
        _users = users;
        _gateway = gateway;
        _catalog = catalog;
        _logger = logger;
    }

    /// <summary>The studio client of this user when one exists, without creating anything.</summary>
    public async Task<StudioClient?> FindAsync(string userName, CancellationToken ct) =>
        await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName && c.State == StudioClient.Created, ct);

    public async Task<StudioClient> GetOrCreateAsync(string userName, FirstBookingDetails? details, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 12; attempt++)
        {
            _db.ChangeTracker.Clear();
            var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserName == userName, ct);
            if (row is { State: StudioClient.Created })
            {
                return row;
            }

            if (row is null)
            {
                var prepared = await PrepareAsync(userName, details, ct);
                var claim = new StudioClient
                {
                    UserName = userName,
                    MindbodyClientId = prepared.NewId,
                    HomeLocationId = prepared.HomeLocationId,
                    State = StudioClient.Pending,
                };
                _db.StudioClients.Add(claim);
                try
                {
                    await _db.SaveChangesAsync(ct); // the claim: the primary key refuses a second one
                }
                catch (DbUpdateException)
                {
                    continue; // another request claimed it first; look at what it left
                }

                return await CreateAtMindbodyAsync(claim, prepared, ct);
            }

            bool stale = DateTimeOffset.UtcNow - row.UpdatedUtc > StalePending;
            if (row.State == StudioClient.Unknown || (row.State == StudioClient.Pending && stale))
            {
                // Settle by looking for the client we may have created.
                if (await ExistsAtMindbodyAsync(row.MindbodyClientId, ct) == true)
                {
                    await SetStateAsync(row, StudioClient.Created, ct);
                    return row;
                }

                var prepared = await PrepareAsync(userName, details, ct);
                row.State = StudioClient.Pending;
                row.HomeLocationId = prepared.HomeLocationId;
                row.Version++;
                row.UpdatedUtc = DateTimeOffset.UtcNow;
                try
                {
                    await _db.SaveChangesAsync(ct); // re-claim; the version token refuses a second taker
                }
                catch (DbUpdateConcurrencyException)
                {
                    continue;
                }

                return await CreateAtMindbodyAsync(row, prepared, ct);
            }

            // Pending and recent: the other request is still busy.
            await Task.Delay(500, ct);
        }

        throw new StudioException(409, "onboarding_in_progress", "Your studio profile is still being created. Try again in a moment.", 3);
    }

    private record Prepared(string NewId, int HomeLocationId, AddClientRequest Body);

    private async Task<Prepared> PrepareAsync(string userName, FirstBookingDetails? d, CancellationToken ct)
    {
        var facts = await _catalog.GetAsync(ct);
        var missing = new List<string>();
        void Need(bool ok, string name)
        {
            if (!ok) missing.Add(name);
        }

        Need(d?.HomeLocationId is not null, "homeLocationId");
        Need(!string.IsNullOrWhiteSpace(d?.StreetAddress), "streetAddress");
        Need(!string.IsNullOrWhiteSpace(d?.City), "city");
        Need(!string.IsNullOrWhiteSpace(d?.State), "state");
        Need(!string.IsNullOrWhiteSpace(d?.PostalCode), "postalCode");
        Need(d?.DateOfBirth is not null, "dateOfBirth");
        Need(!string.IsNullOrWhiteSpace(d?.MobilePhone), "mobilePhone");
        Need(!string.IsNullOrWhiteSpace(d?.ReferredBy), "referredBy");
        if (missing.Count > 0)
        {
            throw new StudioException(400, "client_details_required",
                "A first booking needs the studio's new-client details; missing: " + string.Join(", ", missing) + ".");
        }

        StudioCatalog.RequireLocation(facts, d!.HomeLocationId!.Value);
        var referral = facts.ReferralTypes.FirstOrDefault(r => string.Equals(r, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
        {
            throw new StudioException(400, "unknown_referral_source",
                "referredBy must be one of: " + string.Join(", ", facts.ReferralTypes) + ".");
        }

        if (d.DateOfBirth!.Value.Date >= DateTime.UtcNow.Date)
        {
            throw new StudioException(400, "invalid_date_of_birth", "dateOfBirth must be in the past.");
        }

        var user = await _users.FindByNameAsync(userName);
        if (user is null)
        {
            throw new StudioException(404, "shopper_not_found", "There is no such shopper.");
        }

        string email = user.Email ?? (userName.Contains('@') ? userName : string.Empty);
        string local = userName.Split('@')[0];
        string newId = "es" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userName.ToLowerInvariant())))[..14].ToLowerInvariant();

        var body = new AddClientRequest
        {
            FirstName = string.IsNullOrWhiteSpace(d.FirstName) ? local : d.FirstName.Trim(),
            LastName = string.IsNullOrWhiteSpace(d.LastName) ? "eShopOnWeb" : d.LastName.Trim(),
            Email = string.IsNullOrEmpty(email) ? null : email,
            AddressLine1 = d.StreetAddress!.Trim(),
            City = d.City!.Trim(),
            State = d.State!.Trim(),
            PostalCode = d.PostalCode!.Trim(),
            BirthDate = SiteClock.DateStart(facts.Zone, d.DateOfBirth.Value),
            MobilePhone = d.MobilePhone!.Trim(),
            ReferredBy = referral,
            HomeLocation = new Location { Id = d.HomeLocationId.Value },
            NewId = newId,
        };
        return new Prepared(newId, d.HomeLocationId.Value, body);
    }

    private async Task<StudioClient> CreateAtMindbodyAsync(StudioClient row, Prepared prepared, CancellationToken ct)
    {
        try
        {
            var response = await _gateway.RunAsync((token, c) => _gateway.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                Body = prepared.Body,
            }, MindbodyGateway.NoRetry, c), true, ct);

            row.MindbodyClientId = response.Client?.Id ?? prepared.NewId;
            await SetStateAsync(row, StudioClient.Created, ct);
            return row;
        }
        catch (MindbodyUnknownOutcomeException)
        {
            // The write may have landed: look for the client by the id we sent.
            bool? exists = await ExistsAtMindbodyAsync(prepared.NewId, ct);
            if (exists == true)
            {
                await SetStateAsync(row, StudioClient.Created, ct);
                return row;
            }

            if (exists == false)
            {
                await ReleaseAsync(row, ct);
                throw new StudioException(502, "studio_unavailable", "The studio system did not answer. Nothing was created; try again.", 3);
            }

            await SetStateAsync(row, StudioClient.Unknown, ct);
            throw new StudioException(503, "outcome_unknown", "The studio system did not answer; your profile may or may not have been created. Try again shortly.", 5);
        }
        catch (StudioException)
        {
            await ReleaseAsync(row, ct);
            throw;
        }
    }

    /// <summary>True/false when Mindbody answered, null when it could not be asked.</summary>
    private async Task<bool?> ExistsAtMindbodyAsync(string clientId, CancellationToken ct)
    {
        try
        {
            var found = await _gateway.RunAsync((token, c) => _gateway.Client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestClientIDs = [clientId],
                RequestIncludeInactive = true,
            }, cancellationToken: c), false, ct, settling: true);
            return found.Clients?.Any(x => string.Equals(x.Id, clientId, StringComparison.OrdinalIgnoreCase)) == true;
        }
        catch (StudioException ex)
        {
            _logger.LogWarning(ex, "Could not settle whether studio client {ClientId} exists", clientId);
            return null;
        }
    }

    private async Task SetStateAsync(StudioClient row, string state, CancellationToken ct)
    {
        row.State = state;
        row.Version++;
        row.UpdatedUtc = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    private async Task ReleaseAsync(StudioClient row, CancellationToken ct)
    {
        _db.StudioClients.Remove(row);
        await _db.SaveChangesAsync(ct);
    }
}
