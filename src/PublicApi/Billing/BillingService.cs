using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// All Maxio-backed billing behaviour. Maxio is the system of record; nothing is stubbed.
/// Every public method is bounded by one total budget and maps expected refusals to <see cref="BillingException"/>.
/// </summary>
public partial class BillingService
{
    public const string BrandFamilyPrefix = "eshop-brand-";
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private const int MaxPages = 50;
    private const int PerPage = 200;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioClaimStore _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _log;

    public BillingService(MaxioAdvancedBillingClient client, MaxioClaimStore claims,
        IReadRepository<CatalogBrand> brands, UserManager<ApplicationUser> users, ILogger<BillingService> log)
    {
        _client = client;
        _claims = claims;
        _brands = brands;
        _users = users;
        _log = log;
    }

    // ------------------------------------------------------------------ budget + error mapping

    public async Task<T> Bounded<T>(CancellationToken requestAborted, Func<CancellationToken, Task<T>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new BillingException(503, "The billing system did not answer in time.");
        }
    }

    private static int MapStatus(HttpStatusCode status)
    {
        var code = (int)status;
        if (code is 401 or 403) return 502;        // our credentials, not the caller's fault
        if (code == 429) return 503;
        if (code is >= 400 and < 500) return code;
        return 502;
    }

    private static string? Describe(object? body) => body switch
    {
        null => null,
        string s => s,
        ErrorListResponse1 e => string.Join("; ", e.Errors),
        _ => JsonSerializer.Serialize(body),
    };

    private static string Trim(string? s) =>
        string.IsNullOrWhiteSpace(s) ? "Maxio refused the request." : (s.Length > 400 ? s[..400] : s);

    private BillingException FromTyped<TErr>(ApiException<TErr> ex, Func<TErr, object?>? body) where TErr : ApiError
    {
        string? reason = null;
        if (ex.Error.TryGetRawError(out var raw)) reason = raw.ReadAsString();
        else if (body is not null) reason = Describe(body(ex.Error));
        _log.LogWarning("Maxio {Method} {Status}: {Reason}", ex.Method, (int)ex.StatusCode, reason);
        return new BillingException(MapStatus(ex.StatusCode), Trim(reason), ex);
    }

    private BillingException FromTransport(Exception ex)
    {
        _log.LogError(ex, "Maxio call failed");
        return ex switch
        {
            SdkTimeoutException => new BillingException(503, "The billing system did not answer in time.", ex),
            SdkConnectionException => new BillingException(503, "The billing system is unreachable.", ex),
            ResponseDeserializationException r when (int)r.StatusCode >= 400 =>
                new BillingException(MapStatus(r.StatusCode), "Maxio refused the request.", ex),
            _ => new BillingException(502, "The billing system returned a response that could not be processed.", ex),
        };
    }

    /// <summary>Calls an operation with a typed error (Case A).</summary>
    private async Task<T> Run<T, TErr>(Func<Task<T>> call, Func<TErr, object?>? body = null,
        Func<Task<T?>>? settleUnknown = null) where T : class where TErr : ApiError
    {
        try { return await call(); }
        catch (ApiException<TErr> ex) { throw FromTyped(ex, body); }
        catch (ApiException<RawError> ex) { throw new BillingException(MapStatus(ex.StatusCode), Trim(ex.Error.ReadAsString()), ex); }
        catch (SdkConnectionException ex) when (settleUnknown is not null)
        {
            // The write may have landed: settle by re-reading what Maxio holds, never report a bare failure.
            T? found = null;
            try { found = await settleUnknown(); } catch (Exception) { /* still unknown */ }
            if (found is not null) return found;
            throw new BillingException(503, "The outcome of the request is unknown; the billing system may have applied it. Please check and retry.", ex);
        }
        catch (Exception ex) when (ex is ApiException or SdkException) { throw FromTransport(ex); }
    }

    /// <summary>Calls an operation whose error is RawError (Case B).</summary>
    private async Task<T> RunRaw<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (ApiException<RawError> ex)
        {
            _log.LogWarning("Maxio {Method} {Status}", ex.Method, (int)ex.StatusCode);
            throw new BillingException(MapStatus(ex.StatusCode), Trim(ex.Error.ReadAsString()), ex);
        }
        catch (Exception ex) when (ex is ApiException or SdkException) { throw FromTransport(ex); }
    }

    private static bool IsNotFound(BillingException e) => e.StatusCode == 404;

    // ------------------------------------------------------------------ identity / brands

    public static string Normalize(string user) => user.Trim().ToLowerInvariant();

    private async Task<HashSet<int>> BrandIds(CancellationToken ct) =>
        (await _brands.ListAsync(ct)).Select(b => b.Id).ToHashSet();

    private static int? BrandIdOfFamily(string? handle) =>
        handle is not null && handle.StartsWith(BrandFamilyPrefix, StringComparison.Ordinal)
        && int.TryParse(handle[BrandFamilyPrefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    // ------------------------------------------------------------------ F1 plans (the offered set)

    /// <summary>The plans this app offers: non-archived products in the families of current catalog brands.</summary>
    public Task<PlanListDto> ListPlans(CancellationToken ct) => Bounded(ct, OfferedPlans);

    private async Task<PlanListDto> OfferedPlans(CancellationToken ct)
    {
        var brandIds = await BrandIds(ct);
        var families = await RunRaw(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
        var plans = new List<PlanDto>();
        var truncated = false;

        foreach (var f in families.Select(x => x.ProductFamily).Where(x => x is not null && x.ArchivedAt is null))
        {
            var brandId = BrandIdOfFamily(f!.Handle);
            if (brandId is null || !brandIds.Contains(brandId.Value)) continue;

            var page = 1;
            while (true)
            {
                var products = await Run<IReadOnlyList<ProductResponse>, ListProductsForProductFamilyError>(
                    () => _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = $"handle:{f.Handle}",
                        Page = page,
                        PerPage = PerPage,
                    }, cancellationToken: ct), e => e.TryGetString(out var s) ? s : null);

                foreach (var p in products.Select(x => x.Product).Where(x => x is not null && x.ArchivedAt is null && x.Handle is not null))
                    plans.Add(ToPlan(p!, brandId.Value));

                if (products.Count < PerPage) break;
                if (++page > MaxPages) { truncated = true; break; }
            }
        }
        return new PlanListDto(plans, truncated);
    }

    private static PlanDto ToPlan(Product p, int brandId) =>
        new(p.Id ?? 0, p.Handle!, p.Name ?? p.Handle!, (p.PriceInCents ?? 0) / 100m, brandId);

    private async Task<PlanDto> RequireOfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "A plan handle is required.");
        var offered = await OfferedPlans(ct);
        var plan = offered.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan is null) throw new BillingException(404, $"Plan '{handle}' is not a plan that can be subscribed to.");
        return plan;
    }

    // ------------------------------------------------------------------ customer mapping

    private async Task<int> FindCustomerId(string reference, CancellationToken ct)
    {
        var res = await RunRaw(() => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct));
        return res.Customer?.Id ?? throw new BillingException(502, "Maxio returned a customer without an id.");
    }

    private async Task<int> EnsureCustomer(string user, CancellationToken ct)
    {
        var reference = Normalize(user);
        try { return await FindCustomerId(reference, ct); }
        catch (BillingException e) when (IsNotFound(e)) { /* create below */ }

        return await Claimed($"customer:{reference}", ct, keep: false,
            work: async () =>
            {
                var identityUser = await _users.FindByNameAsync(user);
                var email = identityUser?.Email;
                if (string.IsNullOrWhiteSpace(email)) email = user.Contains('@') ? user : $"{user}@example.com";
                var local = email.Split('@')[0];
                try
                {
                    var created = await Run<CustomerResponse, CreateCustomerError>(
                        () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                        {
                            Body = new CreateCustomerRequest
                            {
                                Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = email, Reference = reference },
                            },
                        }, cancellationToken: ct),
                        e => e.TryGetCustomerErrorResponse1(out var b) ? b : null,
                        settleUnknown: async () => await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct));
                    var id = created.Customer?.Id ?? throw new BillingException(502, "Maxio returned a customer without an id.");
                    return (id, id.ToString(CultureInfo.InvariantCulture));
                }
                catch (BillingException e) when (e.StatusCode == 422)
                {
                    // Maxio already holds it (another instance / earlier attempt): the work is done, re-read.
                    var id = await FindCustomerId(reference, ct);
                    return (id, id.ToString(CultureInfo.InvariantCulture));
                }
            },
            fromResult: r => Task.FromResult(int.Parse(r, CultureInfo.InvariantCulture)));
    }

    // ------------------------------------------------------------------ claim helper

    /// <summary>
    /// claim -> work -> record. A second identical request waits for the first one's result and returns it;
    /// when the first is refused (claim released) it proceeds itself.
    /// With keep=false the claim is released after the work (the work itself is idempotent on re-entry).
    /// </summary>
    private async Task<T> Claimed<T>(string key, CancellationToken ct, bool keep,
        Func<Task<(T Value, string Result)>> work, Func<string, Task<T>> fromResult)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (await _claims.TryClaimAsync(key, ct))
            {
                try
                {
                    var (value, result) = await work();
                    if (keep) await _claims.CompleteAsync(key, result, ct);
                    else await _claims.ReleaseAsync(key, CancellationToken.None);
                    return value;
                }
                catch
                {
                    await _claims.ReleaseAsync(key, CancellationToken.None);
                    throw;
                }
            }

            var recorded = await _claims.AwaitResultAsync(key, ct);
            if (recorded is not null)
            {
                var value = await fromResult(recorded);
                if (!EqualityComparer<T>.Default.Equals(value, default!)) return value;
                await _claims.ReleaseAsync(key, ct); // recorded result is no longer valid: take over
            }
        }
        throw new BillingException(503, "Another identical request is still being processed; please retry shortly.");
    }
}
