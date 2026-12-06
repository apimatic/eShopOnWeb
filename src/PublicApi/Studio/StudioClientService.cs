using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Mail;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Resolves (or creates, once) the studio client that belongs to an eShop user.</summary>
public class StudioClientService
{
    public static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(2);

    private static readonly string[] SuppliedFields =
    [
        "FirstName", "LastName", "Email", "AddressLine1", "City", "State", "PostalCode", "BirthDate",
        "MobilePhone", "ReferredBy", "HomeLocation",
    ];

    private readonly CatalogContext _db;
    private readonly StudioGateway _gw;
    private readonly StudioCatalog _catalog;
    private readonly SiteClock _clock;
    private readonly ILogger<StudioClientService> _logger;

    public StudioClientService(CatalogContext db, StudioGateway gw, StudioCatalog catalog, SiteClock clock,
        ILogger<StudioClientService> logger)
    {
        _db = db;
        _gw = gw;
        _catalog = catalog;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>The Mindbody client id of a user that already has a studio profile; refuses otherwise.</summary>
    public async Task<string> RequireExistingAsync(string userName, CancellationToken ct)
    {
        var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName, ct);
        if (row?.Status == StudioClaimStatus.Done && row.MindbodyClientId != null) return row.MindbodyClientId;
        throw new StudioException(HttpStatusCode.UnprocessableEntity,
            "That shopper has no studio profile yet; the shopper must make a first booking.");
    }

    public async Task<string> EnsureAsync(string userName, StudioNewClientDetails? details, CancellationToken ct)
    {
        var row = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName, ct);
        if (row?.Status == StudioClaimStatus.Done && row.MindbodyClientId != null) return row.MindbodyClientId;

        if (row == null)
        {
            var request = await ValidateAsync(userName, details, ct);
            var claim = new StudioClient
            {
                UserName = userName,
                Email = request.Email!,
                Status = StudioClaimStatus.Pending,
                CreatedUtc = _clock.UtcNow.UtcDateTime,
            };
            if (await TryClaimAsync(claim, ct))
                return await CreateAsync(claim, request, ct);
            row = await _db.StudioClients.AsNoTracking().FirstAsync(c => c.UserName == userName, ct);
            if (row.Status == StudioClaimStatus.Done && row.MindbodyClientId != null) return row.MindbodyClientId;
        }
        return await SettlePendingAsync(row, ct);
    }

    private async Task<bool> TryClaimAsync(StudioClient claim, CancellationToken ct)
    {
        _db.StudioClients.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    private async Task<string> CreateAsync(StudioClient claim, AddClientRequestData request, CancellationToken ct)
    {
        try
        {
            var response = await _gw.StaffAsync((tok, o, c) => _gw.Client.ClientApi.AddClient(new AddClientOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = tok,
                Body = request.Body,
            }, o, c), ct, write: true);

            var id = response.Client?.Id;
            if (string.IsNullOrEmpty(id))
                throw new StudioException(HttpStatusCode.BadGateway, "The studio did not return the new client.", outcomeUnknown: true);
            if (!string.Equals(response.Status, "Success", StringComparison.OrdinalIgnoreCase))
                _logger.LogWarning("AddClient returned status {Status} for a new client", response.Status);
            return await CompleteAsync(claim.UserName, id, ct);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            // The client may exist already: look it up by the e-mail we sent before answering.
            var found = await FindByEmailAsync(request.Email!, ct);
            if (found != null) return await CompleteAsync(claim.UserName, found, ct);
            _logger.LogError("AddClient outcome unknown for a user; claim left pending");
            throw new StudioException(HttpStatusCode.ServiceUnavailable, "The studio did not confirm your profile; please try again.", ex);
        }
        catch (StudioException)
        {
            await ReleaseAsync(claim.UserName, ct);
            throw;
        }
    }

    private async Task<string> SettlePendingAsync(StudioClient row, CancellationToken ct)
    {
        var found = await FindByEmailAsync(row.Email, ct);
        if (found != null) return await CompleteAsync(row.UserName, found, ct);
        if (_clock.UtcNow.UtcDateTime - row.CreatedUtc > StaleClaim)
        {
            await ReleaseAsync(row.UserName, ct);
            throw new StudioException(HttpStatusCode.Conflict, "Your profile could not be created earlier; please send the booking again.");
        }
        throw new StudioException(HttpStatusCode.Conflict, "Your studio profile is being created; please try again in a moment.");
    }

    private async Task<string?> FindByEmailAsync(string email, CancellationToken ct)
    {
        var (clients, _, _) = await StudioGateway.PageAllAsync<ClientWithSuspensionInfo>(async (offset, limit) =>
        {
            var r = await _gw.StaffAsync((tok, o, c) => _gw.Client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = tok,
                RequestSearchText = email,
                RequestLimit = limit,
                RequestOffset = offset,
            }, o, c), ct);
            return (r.Clients, r.PaginationResponse?.TotalResults);
        });
        return clients.FirstOrDefault(x => string.Equals(x.Email, email, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private async Task<string> CompleteAsync(string userName, string clientId, CancellationToken ct)
    {
        var row = await _db.StudioClients.FirstAsync(c => c.UserName == userName, ct);
        row.MindbodyClientId = clientId;
        row.Status = StudioClaimStatus.Done;
        await _db.SaveChangesAsync(ct);
        return clientId;
    }

    private async Task ReleaseAsync(string userName, CancellationToken ct)
    {
        var row = await _db.StudioClients.FirstOrDefaultAsync(c => c.UserName == userName && c.Status == StudioClaimStatus.Pending, ct);
        if (row == null) return;
        _db.StudioClients.Remove(row);
        await _db.SaveChangesAsync(ct);
    }

    private sealed record AddClientRequestData(AddClientRequest Body, string? Email);

    private async Task<AddClientRequestData> ValidateAsync(string userName, StudioNewClientDetails? d, CancellationToken ct)
    {
        const HttpStatusCode Unprocessable = HttpStatusCode.UnprocessableEntity;
        if (d == null)
            throw new StudioException(Unprocessable, "The first booking must include the new-client details (firstName, lastName, homeLocationId, addressLine1, city, state, postalCode, birthDate, mobilePhone, referredBy).");

        var missing = new[]
        {
            ("firstName", d.FirstName), ("lastName", d.LastName), ("addressLine1", d.AddressLine1), ("city", d.City),
            ("state", d.State), ("postalCode", d.PostalCode), ("birthDate", d.BirthDate), ("mobilePhone", d.MobilePhone),
            ("referredBy", d.ReferredBy),
        }.Where(x => string.IsNullOrWhiteSpace(x.Item2)).Select(x => x.Item1).ToList();
        if (d.HomeLocationId is null) missing.Add("homeLocationId");
        if (missing.Count > 0)
            throw new StudioException(Unprocessable, "Missing new-client details: " + string.Join(", ", missing));

        if (!MailAddress.TryCreate(userName, out var mail) || mail.Address != userName)
            throw new StudioException(Unprocessable, "The signed-in user name is not an e-mail address, so a studio profile cannot be created.");
        if (!DateOnly.TryParseExact(d.BirthDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var birth)
            || birth >= DateOnly.FromDateTime(_clock.UtcNow.UtcDateTime))
            throw new StudioException(Unprocessable, "'birthDate' must be a past date written yyyy-MM-dd.");

        var required = await _gw.StaffAsync((tok, o, c) => _gw.Client.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { SiteId = _gw.SiteId, Authorization = tok }, o, c), ct);
        var unsupported = (required.RequiredClientFields ?? [])
            .Where(f => !SuppliedFields.Contains(f, StringComparer.OrdinalIgnoreCase)).ToList();
        if (unsupported.Count > 0)
            throw new StudioException(Unprocessable, "The studio also requires: " + string.Join(", ", unsupported) + "; please contact the front desk.");

        await _catalog.RequireLocationAsync(d.HomeLocationId!.Value, ct);
        await _catalog.RequireReferralTypeAsync(d.ReferredBy!, ct);

        var body = new AddClientRequest
        {
            FirstName = d.FirstName!.Trim(),
            LastName = d.LastName!.Trim(),
            Email = userName,
            AddressLine1 = d.AddressLine1!.Trim(),
            City = d.City!.Trim(),
            State = d.State!.Trim(),
            PostalCode = d.PostalCode!.Trim(),
            BirthDate = new DateTimeOffset(birth.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
            MobilePhone = d.MobilePhone!.Trim(),
            ReferredBy = d.ReferredBy,
            HomeLocation = new Location { Id = d.HomeLocationId },
            SendAccountEmails = false,
            SendPromotionalEmails = false,
            SendScheduleEmails = false,
        };
        return new AddClientRequestData(body, userName);
    }
}
