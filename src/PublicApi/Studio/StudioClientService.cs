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

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// What the studio asks of every new client. Sent with the first booking only; ignored once the shopper is a client.
/// </summary>
public class StudioClientDetails
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? StreetAddress { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? DateOfBirth { get; set; }
    public string? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

public record StudioClient(string ClientId, long? UniqueId);

/// <summary>
/// Finds, adopts or creates the studio client of an eShop identity. A shopper becomes a client once: the link row's
/// primary key is claimed before Mindbody is called, so racing or repeated first bookings meet one claim.
/// </summary>
public sealed class StudioClientService
{
    private static readonly TimeSpan InFlightWindow = TimeSpan.FromSeconds(60);

    private readonly StudioGateway _gw;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioClientService> _logger;
    private readonly TimeProvider _time;

    public StudioClientService(StudioGateway gateway, CatalogContext db, UserManager<ApplicationUser> users,
        ILogger<StudioClientService> logger, TimeProvider? time = null)
    {
        _gw = gateway;
        _db = db;
        _users = users;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public static string Normalise(string userName) => userName.Trim().ToLowerInvariant();

    /// <summary>The eShop identity's email, or its user name when it has none (the user name is the email in eShop).</summary>
    private async Task<string> EmailOf(string userName)
    {
        var user = await _users.FindByNameAsync(userName);
        return string.IsNullOrWhiteSpace(user?.Email) ? userName : user!.Email!;
    }

    /// <param name="create">False for the admin path: a shopper without a studio client is refused, never created.</param>
    public async Task<StudioClient> Resolve(string userName, StudioClientDetails? details, bool create, CancellationToken ct)
    {
        var key = Normalise(userName);
        for (var round = 0; round < 6; round++)
        {
            var link = await _db.StudioClientLinks.FirstOrDefaultAsync(l => l.UserName == key, ct);
            if (link is { State: StudioClientLink.LINKED, MindbodyClientId: not null })
                return new StudioClient(link.MindbodyClientId, link.MindbodyUniqueId);

            var email = await EmailOf(userName);

            if (link is not null)
            {
                // Pending: another request is creating the client, or a previous attempt ended without a result.
                if (_time.GetUtcNow() - link.UpdatedAt < InFlightWindow)
                {
                    await Task.Delay(500, ct);
                    _db.Entry(link).State = EntityState.Detached;
                    continue;
                }
                if (!await TakeOver(link, ct)) continue;
                var found = await FindByEmail(email, ct);
                if (found is not null) return await MarkLinked(link, found, ct);
                return await CreateClient(link, userName, email, details, ct);
            }

            // No link yet. A shopper the studio already knows (same email) is adopted, not duplicated.
            var existing = await FindByEmail(email, ct);
            if (existing is null)
            {
                if (!create)
                    throw StudioException.NotFound($"'{userName}' is not a client of the studio yet.");
                await ValidateDetails(details, ct); // 400 before anything is claimed
            }

            var claim = new StudioClientLink
            {
                UserName = key,
                State = StudioClientLink.PENDING,
                HomeLocationId = details?.HomeLocationId,
                CreatedAt = _time.GetUtcNow(),
                UpdatedAt = _time.GetUtcNow(),
            };
            _db.StudioClientLinks.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is DbUpdateException or ArgumentException) // key refused (the in-memory store raises ArgumentException)
            {
                // The primary key refused the second claim: someone else is (or was) creating this client.
                _db.Entry(claim).State = EntityState.Detached;
                continue;
            }

            if (existing is not null) return await MarkLinked(claim, existing, ct);
            return await CreateClient(claim, userName, email, details, ct);
        }
        throw StudioException.Conflict("Your studio profile is being created; try again shortly.");
    }

    private async Task<bool> TakeOver(StudioClientLink link, CancellationToken ct)
    {
        link.UpdatedAt = _time.GetUtcNow();
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.Entry(link).State = EntityState.Detached;
            return false;
        }
    }

    private async Task<StudioClient> MarkLinked(StudioClientLink link, StudioClient client, CancellationToken ct)
    {
        link.State = StudioClientLink.LINKED;
        link.MindbodyClientId = client.ClientId;
        link.MindbodyUniqueId = client.UniqueId;
        link.UpdatedAt = _time.GetUtcNow();
        await _db.SaveChangesAsync(ct);
        return client;
    }

    private async Task Release(StudioClientLink link, CancellationToken ct)
    {
        try
        {
            _db.StudioClientLinks.Remove(link);
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release the client claim of {User}", link.UserName);
        }
    }

    /// <summary>Exact-email match among active clients; two matches are ambiguous and refused.</summary>
    private async Task<StudioClient?> FindByEmail(string email, CancellationToken ct)
    {
        var (clients, truncated, _) = await _gw.Page<ClientWithSuspensionInfo>(async (offset, limit) =>
        {
            var r = await _gw.Read((auth, ro, c) => _gw.Client.ClientApi.GetClients(new MindbodyPublicApi.Requests.ClientApi.GetClientsOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = auth, RequestSearchText = email, RequestLimit = limit, RequestOffset = offset,
            }, ro, c), ct);
            return (r.Clients, r.PaginationResponse);
        }, 5);
        var matches = clients.Where(c => string.Equals(c.Email?.Trim(), email.Trim(), StringComparison.OrdinalIgnoreCase) &&
                                         c.Active != false && c.Id is not null).ToList();
        if (matches.Count > 1)
            throw StudioException.Conflict("More than one studio client has this email address; ask the front desk to merge them.");
        if (matches.Count == 0)
        {
            if (truncated) throw new StudioException(503, "The studio's client list could not be searched completely.");
            return null;
        }
        return new StudioClient(matches[0].Id!, matches[0].UniqueId);
    }

    private static string? Text(params string?[] options) => options.FirstOrDefault(o => !string.IsNullOrWhiteSpace(o))?.Trim();

    private static bool TryBirthDate(StudioClientDetails d, out DateOnly date)
    {
        date = default;
        var raw = Text(d.DateOfBirth, d.BirthDate);
        if (raw is null) return false;
        if (DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) return true;
        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
        {
            date = DateOnly.FromDateTime(dto.DateTime);
            return true;
        }
        return false;
    }

    private async Task ValidateDetails(StudioClientDetails? d, CancellationToken ct)
    {
        if (d is null)
            throw StudioException.BadRequest("First booking: please provide homeLocationId, streetAddress, city, state, postalCode, dateOfBirth, mobilePhone and referredBy.");
        var missing = new List<string>();
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        if (Text(d.StreetAddress, d.AddressLine1) is null) missing.Add("streetAddress");
        if (Text(d.City) is null) missing.Add("city");
        if (Text(d.State) is null) missing.Add("state");
        if (Text(d.PostalCode) is null) missing.Add("postalCode");
        if (Text(d.DateOfBirth, d.BirthDate) is null) missing.Add("dateOfBirth");
        if (Text(d.MobilePhone) is null) missing.Add("mobilePhone");
        if (Text(d.ReferredBy) is null) missing.Add("referredBy");
        if (missing.Count > 0)
            throw StudioException.BadRequest("First booking: missing " + string.Join(", ", missing) + ".");

        if (!TryBirthDate(d, out var born) || born > DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime))
            throw StudioException.BadRequest("dateOfBirth must be a past date (yyyy-MM-dd).");

        var locations = await _gw.Locations(ct);
        if (!locations.Any(l => l.Id == d.HomeLocationId))
            throw StudioException.BadRequest($"homeLocationId {d.HomeLocationId} is not a studio location.");

        var referral = Text(d.ReferredBy)!;
        var referrals = await _gw.ReferralTypes(ct);
        if (!referrals.Any(r => string.Equals(r, referral, StringComparison.OrdinalIgnoreCase)))
            throw StudioException.BadRequest("referredBy must be one of: " + string.Join(", ", referrals) + ".");

        // Anything else the studio marks as required that we do not collect is reported, never silently skipped.
        var collected = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FirstName", "LastName", "Email", "BirthDate", "AddressLine1", "City", "State", "PostalCode", "MobilePhone",
            "ReferredBy", "HomeLocation",
        };
        var unknown = (await _gw.RequiredClientFields(ct)).Where(f => !collected.Contains(f)).ToList();
        if (unknown.Count > 0)
            throw StudioException.Unprocessable("The studio requires more client details than this app collects: " + string.Join(", ", unknown) + ".");
    }

    private async Task<StudioClient> CreateClient(StudioClientLink claim, string userName, string email,
        StudioClientDetails? d, CancellationToken ct)
    {
        try
        {
            await ValidateDetails(d, ct);
        }
        catch
        {
            await Release(claim, ct);
            throw;
        }
        TryBirthDate(d!, out var born);
        var local = email.Contains('@') ? email[..email.IndexOf('@')] : email;
        // The eShop identity holds no name. The shopper's own names are used when sent; otherwise the studio gets
        // the user part of the email address as first name so a booking is never blocked on it.
        var first = Text(d!.FirstName) ?? local;
        var last = Text(d.LastName) ?? "Shopper";

        try
        {
            var res = await _gw.Write((auth, ro, c) => _gw.Client.ClientApi.AddClient(new MindbodyPublicApi.Requests.ClientApi.AddClientOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = auth,
                Body = new AddClientRequest
                {
                    FirstName = first,
                    LastName = last,
                    Email = email,
                    AddressLine1 = Text(d.StreetAddress, d.AddressLine1),
                    City = Text(d.City),
                    State = Text(d.State),
                    PostalCode = Text(d.PostalCode),
                    BirthDate = new DateTimeOffset(born.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    MobilePhone = Text(d.MobilePhone),
                    ReferredBy = Text(d.ReferredBy),
                    HomeLocation = new Location { Id = d.HomeLocationId },
                },
            }, ro, c), ct);

            var id = res.Client?.Id;
            if (string.IsNullOrWhiteSpace(id))
            {
                // PartialSuccess or an unreadable result: the client may exist; look it up before giving up.
                var found = await FindByEmail(email, ct);
                if (found is not null) return await MarkLinked(claim, found, ct);
                await Release(claim, ct);
                throw StudioException.Unprocessable("The studio could not create the client record.");
            }
            claim.HomeLocationId = d.HomeLocationId;
            return await MarkLinked(claim, new StudioClient(id!, res.Client!.UniqueId), ct);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            // The connection failed after Mindbody may have acted: settle it by looking the client up by email.
            try
            {
                var found = await FindByEmail(email, ct);
                if (found is not null) return await MarkLinked(claim, found, ct);
            }
            catch (StudioException)
            {
                // Still unknown: the claim stays Pending and the next attempt settles it.
            }
            throw;
        }
        catch (StudioException)
        {
            await Release(claim, ct); // Mindbody refused: nothing exists, free the claim
            throw;
        }
    }
}
