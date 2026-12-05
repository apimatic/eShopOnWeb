using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Customers;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Fronts every call to Maxio: one deadline, one exception translation, shopper ownership, claims.
/// </summary>
public partial class MaxioBillingService
{
    private const int PerPage = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(40);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<MaxioBillingService> _log;

    public MaxioBillingService(MaxioAdvancedBillingClient client, CatalogContext db,
        UserManager<ApplicationUser> users, IReadRepository<CatalogBrand> brands, ILogger<MaxioBillingService> log)
    {
        _client = client;
        _db = db;
        _users = users;
        _brands = brands;
        _log = log;
    }

    // ---------------------------------------------------------------- translation layer

    /// <summary>
    /// Runs one Maxio operation under the request deadline and turns every SDK failure into a BillingException.
    /// On a write whose connection failed, <paramref name="settle"/> re-reads Maxio to learn whether it landed.
    /// </summary>
    private async Task<T> Run<T, TErr>(Func<CancellationToken, Task<T>> op, Func<TErr, string?> reason, CancellationToken ct,
        bool write = false, Func<CancellationToken, Task<T?>>? settle = null) where T : class where TErr : class
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await op(cts.Token);
        }
        catch (BillingException)
        {
            throw;
        }
        catch (ApiException<TErr> ex)
        {
            string? why = null;
            try { why = reason(ex.Error); } catch (Exception) { /* body unreadable */ }
            throw FromStatus((int)ex.StatusCode, why);
        }
        catch (ResponseDeserializationException ex)
        {
            if ((int)ex.StatusCode is >= 200 and < 300)
            {
                _log.LogError(ex, "Maxio answered with an unreadable success body");
                throw new BillingException(502, "The billing system returned a response that could not be processed.");
            }
            throw FromStatus((int)ex.StatusCode, null);
        }
        catch (ApiException ex)
        {
            throw FromStatus((int)ex.StatusCode, null);
        }
        catch (SdkConnectionException ex) when (!ct.IsCancellationRequested)
        {
            _log.LogError(ex, "Maxio connection failure");
            if (write && settle != null)
            {
                try
                {
                    var settled = await settle(ct);
                    if (settled != null) return settled;
                }
                catch (Exception) { /* outcome stays unknown */ }
            }
            var timedOut = ex is SdkTimeoutException;
            if (write)
                throw new BillingException(504, "The billing system did not confirm the change; its outcome is unknown. Read the subscription to see whether it was applied.");
            throw new BillingException(timedOut ? 504 : 502, timedOut ? "The billing system did not answer in time." : "The billing system is unreachable.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time.");
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials missing or unusable");
            throw new BillingException(502, "The billing system is not available.");
        }
    }

    private BillingException FromStatus(int status, string? why)
    {
        _log.LogWarning("Maxio answered HTTP {Status}: {Reason}", status, why);
        return status switch
        {
            404 => new BillingException(404, why ?? "Not found in the billing system."),
            400 => new BillingException(400, why ?? "The billing system rejected the request."),
            409 or 422 => new BillingException(422, why ?? "The billing system refused the request."),
            401 or 403 => new BillingException(502, "The billing system is not available."),
            429 => new BillingException(503, "The billing system is busy, try again shortly."),
            >= 400 and < 500 => new BillingException(400, why ?? "The billing system rejected the request."),
            _ => new BillingException(502, "The billing system failed to process the request."),
        };
    }

    private static string? Json(object? body) => body == null ? null : JsonSerializer.Serialize(body);

    private static string? ListReason(ErrorListResponse1? e) => e == null ? null : string.Join("; ", e.Errors);

    private static string? Raw(RawError e) => e.ReadAsString();

    /// <summary>A read through the translation layer (Case B: RawError).</summary>
    private Task<T> Read<T>(Func<CancellationToken, Task<T>> op, CancellationToken ct) where T : class
        => Run<T, RawError>(op, Raw, ct);

    private sealed record Box<T>(T Value);

    // ---------------------------------------------------------------- paging

    /// <summary>Reads every page; a read that hits the cap throws rather than returning a partial list.</summary>
    private async Task<List<T>> ReadAll<T>(Func<int, CancellationToken, Task<IReadOnlyList<T>>> page, string what, CancellationToken ct)
    {
        var all = new List<T>();
        for (var p = 1; p <= MaxPages; p++)
        {
            var items = await page(p, ct);
            all.AddRange(items);
            if (items.Count < PerPage) return all;
        }
        throw new BillingException(502, $"{what} is too large to read completely.");
    }

    // ---------------------------------------------------------------- claims

    private async Task<bool> TryClaim(string key, string? value = null)
    {
        _db.ChangeTracker.Clear();
        _db.MaxioClaims.Add(new MaxioClaim { Key = key, Value = value });
        try
        {
            await _db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    private async Task ReleaseClaim(string key)
    {
        _db.ChangeTracker.Clear();
        var c = await _db.MaxioClaims.FirstOrDefaultAsync(x => x.Key == key);
        if (c != null)
        {
            _db.MaxioClaims.Remove(c);
            await _db.SaveChangesAsync();
        }
    }

    private async Task SetClaim(string key, string value, string status)
    {
        _db.ChangeTracker.Clear();
        var c = await _db.MaxioClaims.FirstOrDefaultAsync(x => x.Key == key);
        if (c == null) return;
        c.Value = value;
        c.Status = status;
        await _db.SaveChangesAsync();
    }

    private async Task<string?> ClaimValue(string key)
    {
        _db.ChangeTracker.Clear();
        return (await _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(x => x.Key == key))?.Value;
    }

    // ---------------------------------------------------------------- identity

    /// <summary>The canonical, immutable user id for the JWT's user name.</summary>
    public async Task<(string Id, string Email)> ResolveShopper(string? userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
            throw new BillingException(401, "The caller could not be identified.");
        var user = await _users.FindByNameAsync(userName);
        if (user == null)
            throw new BillingException(401, "The caller could not be identified.");
        return (user.Id, user.Email ?? user.UserName ?? user.Id);
    }

    private async Task<int> EnsureCustomer(string userId, string email, CancellationToken ct)
    {
        var existing = await FindCustomer(userId, ct);
        if (existing != null) return existing.Value;

        var key = $"customer:{userId}";
        if (!await TryClaim(key))
        {
            // another request is creating this shopper's customer: wait for it
            for (var i = 0; i < 20; i++)
            {
                await Task.Delay(500, ct);
                existing = await FindCustomer(userId, ct);
                if (existing != null) return existing.Value;
            }
            throw new BillingException(409, "Your billing account is being created, try again shortly.");
        }

        var local = email.Split('@')[0];
        var first = string.IsNullOrWhiteSpace(local) ? "Shopper" : local;
        try
        {
            var created = await Run<CustomerResponse, CreateCustomerError>(
                t => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = first, LastName = "Shopper", Email = email, Reference = userId },
                    },
                }, NoRetry, t),
                e => e.TryGetCustomerErrorResponse1(out var b) ? Json(b) : null,
                ct, write: true,
                settle: async t =>
                {
                    var found = await FindCustomer(userId, t);
                    return found == null ? null : new CustomerResponse { Customer = new Customer { Id = found } };
                });
            var id = created.Customer.Id ?? throw new BillingException(502, "The billing system returned no customer id.");
            await SetClaim(key, id.ToString(CultureInfo.InvariantCulture), "Done");
            return id;
        }
        catch (BillingException)
        {
            // keep the claim when the customer might exist (unknown outcome); otherwise release it
            int? again;
            try { again = await FindCustomer(userId, ct); } catch (Exception) { again = -1; }
            if (again == null) await ReleaseClaim(key);
            throw;
        }
    }

    private async Task<int?> FindCustomer(string userId, CancellationToken ct)
    {
        try
        {
            var r = await Read(t => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = userId }, null, t), ct);
            return r.Customer.Id;
        }
        catch (BillingException ex) when (ex.Status == 404)
        {
            return null;
        }
    }
}
