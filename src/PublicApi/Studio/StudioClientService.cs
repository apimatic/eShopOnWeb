using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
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

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>An eShop user as the studio feature sees them.</summary>
public sealed record StudioUser(string UserId, string UserName, string? Email);

/// <summary>Resolves eShop identities and makes sure each has exactly one studio (Mindbody) client.</summary>
public sealed class StudioClientService
{
    private static readonly TimeSpan PendingGrace = TimeSpan.FromSeconds(30);

    private readonly MindbodyGateway _mb;
    private readonly StudioScheduleService _schedule;
    private readonly AppIdentityDbContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioClientService> _logger;

    public StudioClientService(MindbodyGateway mb, StudioScheduleService schedule, AppIdentityDbContext db,
        UserManager<ApplicationUser> users, ILogger<StudioClientService> logger)
    {
        _mb = mb;
        _schedule = schedule;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // ---- identity -----------------------------------------------------------------------------------------------

    /// <summary>The caller, from the JWT (its name claim). 403 when the token names nobody this app knows.</summary>
    public async Task<StudioUser> GetCallerAsync(ClaimsPrincipal principal)
    {
        var name = principal.FindFirstValue(ClaimTypes.Name) ?? principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name)) throw new StudioException(403, "The token does not identify a shopper.");
        return await FindUserAsync(name, 403, "The token does not identify a known shopper.");
    }

    public async Task<StudioUser> FindUserAsync(string userNameOrEmail, int missingStatus, string missingReason)
    {
        var user = await _users.FindByNameAsync(userNameOrEmail) ?? await _users.FindByEmailAsync(userNameOrEmail);
        if (user is null) throw new StudioException(missingStatus, missingReason);
        return new StudioUser(user.Id, user.UserName ?? userNameOrEmail, user.Email);
    }

    // ---- studio client ------------------------------------------------------------------------------------------

    /// <summary>The studio client id for the user, creating the client from their identity and the given details on the first call.</summary>
    public async Task<string> EnsureClientAsync(StudioUser user, StudioProfile? profile, bool allowCreate, CancellationToken ct)
    {
        var existing = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserId == user.UserId, ct);
        if (existing is { State: StudioStates.Active }) return existing.MindbodyClientId;

        var newId = DeriveClientId(user.UserId);

        if (existing is not null)
        {
            // A creation that was claimed but never confirmed: ask the studio before doing anything else.
            if (await ClientExistsAsync(newId, ct))
            {
                await MarkActiveAsync(user.UserId, newId, existing.HomeLocationId, ct);
                return newId;
            }

            if (DateTimeOffset.UtcNow - existing.UpdatedUtc < PendingGrace)
                throw new StudioException(409, "Your studio profile is still being created; try again in a moment.", "InProgress");

            // Stale claim and the studio has no such client: drop it and claim again.
            if (!await TryDeleteClientClaimAsync(user.UserId, existing.UpdatedUtc, ct))
                throw new StudioException(409, "Your studio profile is still being created; try again in a moment.", "InProgress");
        }

        if (!allowCreate)
            throw new StudioException(409, "The shopper has no studio profile yet; send their details to create one.", "NoStudioProfile");

        // The mapping row can be missing while the studio already has the client (restored database, lost write): adopt it.
        if (await ClientExistsAsync(newId, ct))
        {
            await MarkActiveAsync(user.UserId, newId, profile?.HomeLocationId ?? 0, ct);
            return newId;
        }

        // A client the studio already holds under the shopper's e-mail is theirs: use it rather than create a duplicate.
        if (await FindClientIdByEmailAsync(user.Email, ct) is { } byEmail)
        {
            await MarkActiveAsync(user.UserId, byEmail, profile?.HomeLocationId ?? 0, ct);
            return byEmail;
        }

        var details = await ValidateProfileAsync(user, profile, ct);

        // Claim first: the primary key refuses a second creation for the same user before Mindbody is called.
        var claim = new StudioClient
        {
            UserId = user.UserId, MindbodyClientId = newId, HomeLocationId = details.HomeLocationId,
            State = StudioStates.Pending, UpdatedUtc = DateTimeOffset.UtcNow,
        };
        _db.StudioClients.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            var winner = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserId == user.UserId, ct);
            if (winner is { State: StudioStates.Active }) return winner.MindbodyClientId;
            throw new StudioException(409, "Your studio profile is still being created; try again in a moment.", "InProgress");
        }

        try
        {
            var response = await _mb.CallAsync((t, k) => _mb.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = _mb.SiteId, Authorization = t,
                Body = new AddClientRequest
                {
                    NewId = newId,
                    FirstName = details.FirstName, LastName = details.LastName, Email = user.Email,
                    AddressLine1 = details.AddressLine1, City = details.City, State = details.State, PostalCode = details.PostalCode,
                    BirthDate = new DateTimeOffset(details.BirthDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    MobilePhone = details.MobilePhone, ReferredBy = details.ReferredBy,
                    HomeLocation = new Location { Id = details.HomeLocationId },
                    SendAccountEmails = false, SendScheduleEmails = false, SendPromotionalEmails = false,
                },
            }, MindbodyGateway.NoRetry, k), write: true, ct);

            var created = response.Client?.Id;
            if (string.IsNullOrWhiteSpace(created))
            {
                var why = response.Errors?.FirstOrDefault()?.Message;
                throw new StudioException(422, why ?? "The studio could not create your profile.", "ClientNotCreated");
            }

            await MarkActiveAsync(user.UserId, created, details.HomeLocationId, ct);
            return created;
        }
        catch (StudioOutcomeUnknownException ex)
        {
            // The answer was lost: look the client up by the id we chose before answering.
            using var settle = new CancellationTokenSource(MindbodyGateway.SettleBudget);
            try
            {
                if (await ClientExistsAsync(newId, settle.Token))
                {
                    await MarkActiveAsync(user.UserId, newId, details.HomeLocationId, settle.Token);
                    return newId;
                }

                await ReleaseClientClaimAsync(user.UserId);
            }
            catch (StudioException)
            {
                _logger.LogError("Could not settle the studio client creation for {UserId}; the claim stays pending", user.UserId);
            }

            throw new StudioException(503, "The studio did not confirm your profile in time; please try again.", "OutcomeUnknown", ex);
        }
        catch (StudioException)
        {
            await ReleaseClientClaimAsync(user.UserId);
            throw;
        }
    }

    private async Task<bool> ClientExistsAsync(string clientId, CancellationToken ct)
    {
        var r = await _mb.CallAsync((t, k) => _mb.Client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = _mb.SiteId, Authorization = t, RequestClientIDs = [clientId], RequestIncludeInactive = true,
        }, cancellationToken: k), write: false, ct);
        return r.Clients?.Any(c => string.Equals(c.Id, clientId, StringComparison.OrdinalIgnoreCase)) == true;
    }

    private async Task<string?> FindClientIdByEmailAsync(string? email, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(email)) return null;
        var r = await _mb.CallAsync((t, k) => _mb.Client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = _mb.SiteId, Authorization = t, RequestSearchText = email, RequestIncludeInactive = false, RequestLimit = 50,
        }, cancellationToken: k), write: false, ct);
        var matches = r.Clients?.Where(c => !string.IsNullOrWhiteSpace(c.Id) && string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase)).ToList();
        return matches is { Count: 1 } ? matches[0].Id : null;
    }

    private async Task MarkActiveAsync(string userId, string clientId, int homeLocationId, CancellationToken ct)
    {
        var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserId == userId, ct);
        if (row is null)
        {
            _db.StudioClients.Add(new StudioClient { UserId = userId, MindbodyClientId = clientId, HomeLocationId = homeLocationId, State = StudioStates.Active, UpdatedUtc = DateTimeOffset.UtcNow });
        }
        else
        {
            row.MindbodyClientId = clientId;
            if (homeLocationId != 0) row.HomeLocationId = homeLocationId;
            row.State = StudioStates.Active;
            row.UpdatedUtc = DateTimeOffset.UtcNow;
        }

        await _db.SaveChangesAsync(ct);
    }

    private async Task<bool> TryDeleteClientClaimAsync(string userId, DateTimeOffset seenUpdatedUtc, CancellationToken ct)
    {
        var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserId == userId && c.State == StudioStates.Pending, ct);
        if (row is null || row.UpdatedUtc != seenUpdatedUtc) return false;
        _db.StudioClients.Remove(row);
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    private async Task ReleaseClientClaimAsync(string userId)
    {
        var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserId == userId && c.State == StudioStates.Pending);
        if (row is null) return;
        _db.StudioClients.Remove(row);
        await _db.SaveChangesAsync();
    }

    /// <summary>A stable, alphanumeric studio client id for an eShop user, so a repeated creation names the same client.</summary>
    public static string DeriveClientId(string userId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(userId));
        return "esw" + Convert.ToHexString(hash, 0, 10).ToLowerInvariant();
    }

    // ---- first-booking details ----------------------------------------------------------------------------------

    private sealed record Details(int HomeLocationId, string FirstName, string LastName, string AddressLine1, string City,
        string State, string PostalCode, DateOnly BirthDate, string MobilePhone, string ReferredBy);

    private async Task<Details> ValidateProfileAsync(StudioUser user, StudioProfile? p, CancellationToken ct)
    {
        var missing = new List<string>();
        if (p is null)
        {
            missing.AddRange(new[] { "homeLocationId", "addressLine1", "city", "state", "postalCode", "birthDate", "mobilePhone", "referredBy" });
        }
        else
        {
            if (p.HomeLocationId is null) missing.Add("homeLocationId");
            if (string.IsNullOrWhiteSpace(p.AddressLine1)) missing.Add("addressLine1");
            if (string.IsNullOrWhiteSpace(p.City)) missing.Add("city");
            if (string.IsNullOrWhiteSpace(p.State)) missing.Add("state");
            if (string.IsNullOrWhiteSpace(p.PostalCode)) missing.Add("postalCode");
            if (p.BirthDate is null) missing.Add("birthDate");
            if (string.IsNullOrWhiteSpace(p.MobilePhone)) missing.Add("mobilePhone");
            if (string.IsNullOrWhiteSpace(p.ReferredBy)) missing.Add("referredBy");
        }

        if (missing.Count > 0)
            throw new StudioException(400, "First booking needs these details: " + string.Join(", ", missing) + ".", "MissingDetails");

        p = p!;
        if (p.BirthDate!.Value > DateOnly.FromDateTime(DateTime.UtcNow) || p.BirthDate.Value.Year < 1900)
            throw new StudioException(400, "birthDate is not a valid date of birth.", "InvalidBirthDate");

        var locations = await _schedule.GetLocationsAsync(ct);
        if (locations.All(l => l.Id != p.HomeLocationId))
            throw new StudioException(400, "homeLocationId is not one of the studio's locations.", "InvalidLocation");

        var referrals = await _schedule.GetReferralTypesAsync(ct);
        var referral = referrals.FirstOrDefault(r => string.Equals(r, p.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referral is null)
            throw new StudioException(400, "referredBy must be one of: " + string.Join(", ", referrals) + ".", "InvalidReferral");

        // The identity holds no personal name; fall back to the account name rather than refuse the booking.
        var local = (user.Email ?? user.UserName).Split('@')[0];
        var first = string.IsNullOrWhiteSpace(p.FirstName) ? local : p.FirstName.Trim();
        var last = string.IsNullOrWhiteSpace(p.LastName) ? "(eShop shopper)" : p.LastName.Trim();

        return new Details(p.HomeLocationId!.Value, first, last, p.AddressLine1!.Trim(), p.City!.Trim(), p.State!.Trim(),
            p.PostalCode!.Trim(), p.BirthDate.Value, p.MobilePhone!.Trim(), referral);
    }
}
