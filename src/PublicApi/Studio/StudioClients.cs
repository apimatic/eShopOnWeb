using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Makes an eShop user a Mindbody client exactly once, at the home location they choose with their first booking.</summary>
public class StudioClients
{
    private static readonly TimeSpan InProgressWait = TimeSpan.FromSeconds(8);

    private readonly MindbodyGateway _mb;
    private readonly AppIdentityDbContext _db;
    private readonly ILogger<StudioClients> _logger;
    private readonly TimeProvider _time;

    public StudioClients(MindbodyGateway mb, AppIdentityDbContext db, ILogger<StudioClients> logger, TimeProvider? time = null)
    {
        _mb = mb;
        _db = db;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public Task<StudioClient?> GetActiveAsync(ApplicationUser user, CancellationToken ct) =>
        _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.AppUserId == user.Id && c.State == StudioClientState.Active, ct);

    public async Task<StudioClient> EnsureAsync(ApplicationUser user, StudioProfile profile, CancellationToken ct)
    {
        var existing = await _db.StudioClients.FirstOrDefaultAsync(c => c.AppUserId == user.Id, ct);
        if (existing?.State == StudioClientState.Active) return existing;

        // Not a client yet: the first booking must carry everything the studio asks of a new client.
        var data = await ValidateAsync(user, profile, ct);

        var claim = new StudioClient
        {
            AppUserId = user.Id,
            State = StudioClientState.Pending,
            HomeLocationId = data.HomeLocationId,
            FirstName = data.FirstName,
            LastName = data.LastName,
            Email = data.Email,
            CreatedAt = _time.GetUtcNow(),
        };
        if (existing != null)
        {
            // A claim left Pending by an earlier attempt: settle it before anything else.
            return await WaitOrSettleAsync(existing, ct);
        }

        _db.StudioClients.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            // Another request (a retry, another device) claimed it first.
            _db.Entry(claim).State = EntityState.Detached;
            var winner = await _db.StudioClients.FirstAsync(c => c.AppUserId == user.Id, ct);
            return winner.State == StudioClientState.Active ? winner : await WaitOrSettleAsync(winner, ct);
        }

        try
        {
            var response = await _mb.AddClientAsync(new AddClientRequest
            {
                FirstName = data.FirstName,
                LastName = data.LastName,
                Email = data.Email,
                AddressLine1 = profile.AddressLine1!.Trim(),
                City = profile.City!.Trim(),
                State = profile.State!.Trim(),
                PostalCode = profile.PostalCode!.Trim(),
                BirthDate = data.BirthDate,
                MobilePhone = profile.MobilePhone!.Trim(),
                ReferredBy = data.ReferredBy,
                HomeLocation = new Location { Id = data.HomeLocationId },
                SendAccountEmails = false,
                SendPromotionalEmails = false,
                SendScheduleEmails = false,
            });
            var id = response.Client?.Id;
            if (string.IsNullOrEmpty(id))
                throw new MindbodyUnknownOutcomeException("AddClient returned no client", new InvalidOperationException());
            return await ActivateAsync(claim, id, response.Client?.UniqueId);
        }
        catch (StudioException)
        {
            // Refused: release the claim so the shopper can try again with corrected details.
            await ReleaseAsync(claim);
            throw;
        }
        catch (MindbodyUnknownOutcomeException ex)
        {
            _logger.LogError(ex, "Outcome of creating the studio client for user {UserId} is unknown; settling", user.Id);
            return await SettleAsync(claim, ct);
        }
    }

    /// <summary>The primary key refused a second claim (the in-memory provider reports it as an ArgumentException).</summary>
    public static bool IsDuplicateKey(Exception ex) => ex is DbUpdateException or ArgumentException;

    private async Task<StudioClient> WaitOrSettleAsync(StudioClient row, CancellationToken ct)
    {
        var deadline = _time.GetUtcNow() + InProgressWait;
        while (row.State == StudioClientState.Pending && _time.GetUtcNow() < deadline && !ct.IsCancellationRequested)
        {
            await Task.Delay(300, ct);
            await _db.Entry(row).ReloadAsync(ct);
        }
        if (row.State == StudioClientState.Active) return row;
        return await SettleAsync(row, ct);
    }

    /// <summary>Find out whether the studio created the client, by the name and email that were sent.</summary>
    private async Task<StudioClient> SettleAsync(StudioClient claim, CancellationToken ct)
    {
        System.Collections.Generic.IReadOnlyList<ClientDuplicate> found;
        try
        {
            found = await _mb.GetClientDuplicatesAsync(claim.FirstName, claim.LastName, claim.Email ?? string.Empty, ct);
        }
        catch (StudioException ex)
        {
            _logger.LogError(ex, "Could not settle the studio client for {UserId}; it stays pending", claim.AppUserId);
            throw new StudioException(409, "Your studio profile is still being created; please try again in a moment.", ex);
        }
        var match = found.FirstOrDefault(d => !string.IsNullOrEmpty(d.Id));
        if (match != null) return await ActivateAsync(claim, match.Id!, match.UniqueId);
        await ReleaseAsync(claim);
        throw new StudioException(502, "The studio system did not confirm your profile; please try again.");
    }

    private async Task<StudioClient> ActivateAsync(StudioClient claim, string mindbodyId, long? uniqueId)
    {
        claim.MindbodyClientId = mindbodyId;
        claim.MindbodyUniqueId = uniqueId;
        claim.State = StudioClientState.Active;
        claim.Version = Guid.NewGuid();
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Created studio client for user {UserId}", claim.AppUserId);
        return claim;
    }

    private async Task ReleaseAsync(StudioClient claim)
    {
        _db.StudioClients.Remove(claim);
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            // someone else already settled it
        }
        _db.Entry(claim).State = EntityState.Detached;
    }

    private sealed record ClientData(int HomeLocationId, string FirstName, string LastName, string Email, DateTimeOffset BirthDate, string ReferredBy);

    private async Task<ClientData> ValidateAsync(ApplicationUser user, StudioProfile p, CancellationToken ct)
    {
        var missing = new System.Collections.Generic.List<string>();
        if (p.HomeLocationId is null or <= 0) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(p.FirstName)) missing.Add("firstName");
        if (string.IsNullOrWhiteSpace(p.LastName)) missing.Add("lastName");
        if (string.IsNullOrWhiteSpace(p.AddressLine1)) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(p.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(p.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(p.PostalCode)) missing.Add("postalCode");
        if (string.IsNullOrWhiteSpace(p.BirthDate)) missing.Add("birthDate");
        if (string.IsNullOrWhiteSpace(p.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(p.ReferredBy)) missing.Add("referredBy");
        if (missing.Count > 0)
            throw new StudioException(400, "Your first booking must include the details the studio asks of every new client. Missing: " + string.Join(", ", missing) + ".");

        var email = user.Email ?? (user.UserName != null && user.UserName.Contains('@') ? user.UserName : null);
        if (string.IsNullOrWhiteSpace(email)) throw new StudioException(400, "Your account has no email address, which the studio requires.");

        if (!DateTime.TryParseExact(p.BirthDate!.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var birth)
            || birth > _time.GetUtcNow().UtcDateTime.Date || birth.Year < 1900)
            throw new StudioException(400, "'birthDate' must be a past date written yyyy-MM-dd.");

        var locations = await _mb.GetLocationsAsync(ct);
        if (locations.All(l => l.Id != p.HomeLocationId))
            throw new StudioException(400, $"Location {p.HomeLocationId} is not one of the studio's locations.");

        var referrals = await _mb.GetReferralTypesAsync(ct);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, p.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral == null)
            throw new StudioException(400, "'referredBy' must be one of: " + string.Join(", ", referrals) + ".");

        return new ClientData(p.HomeLocationId!.Value, p.FirstName!.Trim(), p.LastName!.Trim(), email.Trim(),
            new DateTimeOffset(DateTime.SpecifyKind(birth, DateTimeKind.Utc)), referral);
    }
}
