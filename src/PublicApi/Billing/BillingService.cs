using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio (system of record). Plan = Maxio product, brand = Maxio product family
/// (handle "brand-{CatalogBrand.Id}"), shopper = Maxio customer whose reference is the JWT user name.
/// </summary>
public partial class BillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ClaimLifetime = TimeSpan.FromMinutes(5);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _log;

    public BillingService(MaxioAdvancedBillingClient client, CatalogContext db, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<BillingService> log)
    {
        _client = client;
        _db = db;
        _brands = brands;
        _users = users;
        _log = log;
    }

    // ---------------------------------------------------------------- error boundary

    private static int MapStatus(int status) => status switch
    {
        404 => 404,
        401 or 403 => 502,   // our credentials, not the caller's fault
        429 => 503,          // our quota
        >= 400 and < 500 => status,
        _ => 502,
    };

    /// <summary>
    /// The one ladder that turns SDK failures into BillingException. <paramref name="detail"/> reads the typed body.
    /// A transport failure on a write is an unknown outcome: <paramref name="settle"/> re-reads Maxio and may return the result.
    /// </summary>
    private async Task<T> Call<T, TError>(Func<Task<T>> call, Func<TError, string?>? detail = null, Func<Task<T?>>? settle = null)
        where TError : class
    {
        try
        {
            return await call();
        }
        catch (ApiException<TError> ex)
        {
            string? text = null;
            try { text = detail?.Invoke(ex.Error); } catch (Exception) { /* detail is best effort */ }
            if (text is null && ex.Error is RawError raw)
            {
                try { text = raw.ReadAsString(); } catch (Exception) { /* best effort */ }
            }
            var status = (int)ex.StatusCode;
            _log.LogWarning("Maxio {Method} {Uri} answered {Status}: {Detail}", ex.Method, ex.RequestUri, status, text);
            var mapped = MapStatus(status);
            var message = mapped is 502 or 503
                ? "The billing system is unavailable."
                : $"Maxio rejected the request ({status}){(string.IsNullOrWhiteSpace(text) ? "" : ": " + Trim(text))}";
            throw new BillingException(mapped, message, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _log.LogError(ex, "Maxio answered with an unreadable body");
            var status = (int)ex.StatusCode;
            throw new BillingException(status is >= 400 and < 500 ? MapStatus(status) : 502,
                "The billing system returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            throw new BillingException(MapStatus((int)ex.StatusCode), "The billing system rejected the request.", ex);
        }
        catch (Exception ex) when (ex is SdkConnectionException or AuthSchemeException)
        {
            if (settle is not null)
            {
                try
                {
                    var settled = await settle();
                    if (settled is not null) return settled;
                }
                catch (Exception settleEx) when (settleEx is not OperationCanceledException)
                {
                    _log.LogError(settleEx, "Could not settle the outcome of a write after a connection failure");
                }
            }
            _log.LogError(ex, "Maxio call failed");
            throw new BillingException(ex is SdkTimeoutException ? 504 : 502,
                settle is not null
                    ? "The billing system did not confirm the request; its outcome is unknown. Check your subscriptions before retrying."
                    : "The billing system is unavailable.", ex);
        }
    }

    private static string Trim(string s) => s.Length > 300 ? s[..300] : s;

    private static string? ListDetail(ErrorListResponse1? e) => e is null ? null : string.Join("; ", e.Errors);

    private static string? MapDetail(ErrorArrayMapResponse1? e) =>
        e?.Errors is null ? null : string.Join("; ", e.Errors.Select(kv => $"{kv.Key}: {kv.Value}"));

    private static CancellationTokenSource Budget(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        return cts;
    }

    // ---------------------------------------------------------------- claims

    private async Task<bool> TryClaim(string key, string reference)
    {
        var cutoff = DateTimeOffset.UtcNow - ClaimLifetime;
        var stale = (await _db.MaxioClaims.Where(c => c.ClaimKey == key).ToListAsync()).Where(c => c.CreatedAt < cutoff).ToList();
        if (stale.Count > 0)
        {
            try
            {
                _db.MaxioClaims.RemoveRange(stale);
                await _db.SaveChangesAsync();
            }
            catch (DbUpdateException) { _db.ChangeTracker.Clear(); }
        }
        try
        {
            _db.MaxioClaims.Add(new MaxioClaim { ClaimKey = key, Reference = reference, CreatedAt = DateTimeOffset.UtcNow });
            await _db.SaveChangesAsync();
            return true;
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    private async Task Release(string key)
    {
        try
        {
            var existing = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.ClaimKey == key);
            if (existing is not null)
            {
                _db.MaxioClaims.Remove(existing);
                await _db.SaveChangesAsync();
            }
        }
        catch (DbUpdateException) { _db.ChangeTracker.Clear(); }
    }

    // ---------------------------------------------------------------- plans

    private static PlanDto ToPlan(Product p) => new(
        p.Id ?? 0, p.Handle ?? "", p.Name ?? "", p.PriceInCents ?? 0, p.Interval, p.IntervalUnit?.Value,
        p.ProductFamily?.Name, p.ProductFamily?.Handle);

    private async Task<List<Product>> ListOfferedProducts(CancellationToken ct)
    {
        var result = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var p = page;
            var items = await Call<IReadOnlyList<ProductResponse>, RawError>(
                () => _client.Products.ListProducts(new Req.Products.ListProductsRequest { Page = p, PerPage = PageSize }, cancellationToken: ct));
            result.AddRange(items.Select(i => i.Product).Where(x => x is not null && x.ArchivedAt is null && !string.IsNullOrWhiteSpace(x.Handle))!);
            if (items.Count < PageSize) return result;
        }
        throw new BillingException(502, "The plan catalog is too large to list completely.");
    }

    public async Task<IReadOnlyList<PlanDto>> ListPlans(CancellationToken ct)
    {
        using var cts = Budget(ct);
        return (await ListOfferedProducts(cts.Token)).Select(ToPlan).ToList();
    }

    private async Task<Product> RequireOfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var plan = (await ListOfferedProducts(ct)).FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        return plan ?? throw new BillingException(404, $"Plan '{handle}' is not offered.");
    }

    // ---------------------------------------------------------------- customers

    private async Task<Customer?> FindCustomer(string userName, CancellationToken ct)
    {
        try
        {
            var r = await Call<CustomerResponse, RawError>(
                () => _client.Customers.ReadCustomerByReference(new Req.Customers.ReadCustomerByReferenceRequest { Reference = userName }, cancellationToken: ct));
            return r.Customer;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<Customer> EnsureCustomer(string userName, CancellationToken ct)
    {
        var existing = await FindCustomer(userName, ct);
        if (existing is not null) return existing;

        var key = $"cust:{userName}";
        if (!await TryClaim(key, userName))
        {
            // Someone else is creating this customer: wait for it to appear.
            for (var i = 0; i < 10; i++)
            {
                await Task.Delay(500, ct);
                existing = await FindCustomer(userName, ct);
                if (existing is not null) return existing;
            }
            throw new BillingException(409, "Your billing profile is being created; try again shortly.");
        }

        try
        {
            var user = await _users.FindByNameAsync(userName);
            var email = user?.Email ?? (userName.Contains('@') ? userName : null);
            if (string.IsNullOrWhiteSpace(email))
                throw new BillingException(422, "Your account has no email address, so a billing profile cannot be created.");
            var local = userName.Contains('@') ? userName[..userName.IndexOf('@')] : userName;
            var body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer { FirstName = local, LastName = local, Email = email, Reference = userName },
            };
            var created = await Call<CustomerResponse, CreateCustomerError>(
                () => _client.Customers.CreateCustomer(new Req.Customers.CreateCustomerOperationRequest { Body = body }, cancellationToken: ct),
                e => e.TryGetCustomerErrorResponse1(out var c) ? c.Errors?.ToString() : null,
                async () => (await FindCustomer(userName, ct)) is { } c ? new CustomerResponse { Customer = c } : null);
            return created.Customer ?? throw new BillingException(502, "The billing system returned no customer.");
        }
        finally
        {
            await Release(key);
        }
    }
}
