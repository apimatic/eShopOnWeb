using System;
using System.Collections.Generic;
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
/// Maps an eShop identity to its studio client, creating the client once. The claim is the <c>StudioClients</c>
/// row keyed by the eShop username: the store refuses a second insert, so two requests never both call AddClient.
/// </summary>
public class StudioClientResolver
{
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(20);

    private readonly CatalogContext _db;
    private readonly StudioGateway _gateway;
    private readonly StudioDirectory _directory;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioClientResolver> _logger;

    public StudioClientResolver(CatalogContext db, StudioGateway gateway, StudioDirectory directory,
        UserManager<ApplicationUser> users, ILogger<StudioClientResolver> logger)
    {
        _db = db;
        _gateway = gateway;
        _directory = directory;
        _users = users;
        _logger = logger;
    }

    /// <summary>The studio client of an eShop user, or null when the user has none yet.</summary>
    public async Task<string?> FindAsync(string username, CancellationToken ct)
    {
        var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.Username == username, ct);
        return row is { State: StudioClient.Ready } ? row.MindbodyClientId : null;
    }

    public async Task<string> EnsureAsync(string username, StudioProfile? profile, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        var lostClaims = 0;
        for (;;)
        {
            ct.ThrowIfCancellationRequested();
            _db.ChangeTracker.Clear();
            var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.Username == username, ct);

            if (row is { State: StudioClient.Ready, MindbodyClientId: not null }) return row.MindbodyClientId;

            if (row is null)
            {
                // First booking: the profile is required and is checked against what the studio offers before the claim.
                var email = await EmailOf(username);
                await ValidateAsync(profile, ct);
                row = new StudioClient { Username = username, State = StudioClient.Creating };
                _db.StudioClients.Add(row);
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && ++lostClaims <= 5)
                {
                    continue; // lost the claim: the loop now reads the winner's row
                }

                return await CreateAsync(row, profile, email, ct);
            }

            if (DateTime.UtcNow - row.CreatedUtc > StaleClaim)
            {
                // The creator is gone without finishing: take the claim over (checked by the row's version).
                row.CreatedUtc = DateTime.UtcNow;
                row.Version++;
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (DbUpdateConcurrencyException)
                {
                    continue;
                }

                var email = await EmailOf(username);
                return await CreateAsync(row, profile, email, ct);
            }

            if (DateTime.UtcNow - started > MaxWait)
                throw new StudioException(409, "in_progress", "Your studio profile is still being created, try again shortly.");
            await Task.Delay(250, ct);
        }
    }

    private async Task<string> CreateAsync(StudioClient row, StudioProfile? profile, string email, CancellationToken ct)
    {
        try
        {
            var first = profile?.FirstName?.Trim();
            var last = profile?.LastName?.Trim();

            // A client with this name and email may already exist at the studio: adopt it instead of creating.
            string? id = first is null || last is null ? null : await FindDuplicateAsync(first, last, email, ct);
            if (id is null)
            {
                if (profile is null || first is null || last is null)
                    throw new StudioException(422, "profile_required", "The first booking must include the studio profile.");

                try
                {
                    id = await AddClientAsync(profile, first, last, email, ct);
                }
                catch (StudioException ex) when (ex.OutcomeUnknown || ex.Code == "provider_refused")
                {
                    // Either the connection failed after the provider may have created the client, or it refused
                    // because the client now exists: in both cases re-read by the same name and email.
                    id = await FindDuplicateAsync(first, last, email, ct);
                    if (id is null) throw;
                }
            }

            row.State = StudioClient.Ready;
            row.MindbodyClientId = id;
            row.Version++;
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Studio client {ClientId} linked to eShop user {User}", id, row.Username);
            return id;
        }
        catch
        {
            await ReleaseAsync(row);
            throw;
        }
    }

    private async Task ReleaseAsync(StudioClient row)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var stub = new StudioClient { Username = row.Username, Version = row.Version };
            _db.StudioClients.Attach(stub);
            _db.StudioClients.Remove(stub);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release the client claim of {User}", row.Username);
        }
    }

    private async Task<string> EmailOf(string username)
    {
        var user = await _users.FindByNameAsync(username);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email))
            throw new StudioException(422, "email_required", "Your account has no email address, which the studio needs.");
        return email;
    }

    private async Task<string?> FindDuplicateAsync(string first, string last, string email, CancellationToken ct)
    {
        var response = await _gateway.Staff((token, t) => _gateway.Client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
        {
            SiteId = _gateway.SiteId,
            Authorization = token,
            RequestFirstName = first,
            RequestLastName = last,
            RequestEmail = email,
        }, cancellationToken: t), ct);
        return response.ClientDuplicates?.FirstOrDefault(d => !string.IsNullOrEmpty(d.Id))?.Id;
    }

    private async Task<string> AddClientAsync(StudioProfile p, string first, string last, string email, CancellationToken ct)
    {
        var response = await _gateway.Staff((token, t) => _gateway.Client.ClientApi.AddClient(new AddClientOperationRequest
        {
            SiteId = _gateway.SiteId,
            Authorization = token,
            Body = new AddClientRequest
            {
                FirstName = first,
                LastName = last,
                Email = email,
                AddressLine1 = p.AddressLine1!.Trim(),
                City = p.City!.Trim(),
                State = p.State!.Trim(),
                PostalCode = p.PostalCode!.Trim(),
                BirthDate = new DateTimeOffset(p.BirthDate!.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                MobilePhone = p.MobilePhone!.Trim(),
                ReferredBy = p.ReferredBy!.Trim(),
                HomeLocation = new Location { Id = p.HomeLocationId },
                SendAccountEmails = false,
                SendScheduleEmails = false,
            },
        }, cancellationToken: t), ct);

        var id = response.Client?.Id;
        if (string.IsNullOrEmpty(id))
            throw new StudioException(502, "provider_unreadable", "The studio system created no client.") { OutcomeUnknown = true };
        return id;
    }

    private async Task ValidateAsync(StudioProfile? p, CancellationToken ct)
    {
        if (p is null)
            throw new StudioException(422, "profile_required",
                "The first booking must include the studio profile: firstName, lastName, homeLocationId, addressLine1, city, state, postalCode, birthDate, mobilePhone and referredBy.");

        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(p.FirstName)) missing.Add("firstName");
        if (string.IsNullOrWhiteSpace(p.LastName)) missing.Add("lastName");
        if (p.HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(p.AddressLine1)) missing.Add("addressLine1");
        if (string.IsNullOrWhiteSpace(p.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(p.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(p.PostalCode)) missing.Add("postalCode");
        if (p.BirthDate is null) missing.Add("birthDate");
        if (string.IsNullOrWhiteSpace(p.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(p.ReferredBy)) missing.Add("referredBy");
        if (missing.Count > 0)
            throw new StudioException(422, "profile_incomplete", "The studio profile is missing: " + string.Join(", ", missing) + ".");

        if (p.BirthDate!.Value > DateOnly.FromDateTime(DateTime.UtcNow) || p.BirthDate.Value.Year < 1900)
            throw new StudioException(422, "invalid_birth_date", "birthDate is not a plausible date of birth.");

        var locations = await _directory.LocationsAsync(ct);
        if (!locations.Any(l => l.Id == p.HomeLocationId))
            throw new StudioException(422, "unknown_location", $"homeLocationId {p.HomeLocationId} is not one of the studio's locations.");

        var referrals = await _directory.ReferralTypesAsync(ct);
        var referred = p.ReferredBy!.Trim();
        var match = referrals.FirstOrDefault(r => string.Equals(r, referred, StringComparison.OrdinalIgnoreCase));
        if (match is null)
            throw new StudioException(422, "unknown_referral",
                "referredBy must be one of: " + string.Join(", ", referrals) + ".");
        p.ReferredBy = match;

        // Whatever else the studio insists on that this app does not collect cannot be satisfied by the shopper.
        var collected = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "BirthDate", "AddressLine1", "City", "State", "PostalCode", "MobilePhone",
            "ReferredBy", "HomeLocation",
        };
        var required = await _directory.RequiredClientFieldsAsync(ct);
        var uncollectable = required.Where(f => !collected.Contains(f)).ToList();
        if (uncollectable.Count > 0)
            throw new StudioException(422, "unsupported_required_field",
                "The studio requires " + string.Join(", ", uncollectable) + " for new clients, which this app cannot collect yet.");
    }
}
