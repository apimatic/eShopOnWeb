using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Everything the billing endpoints do against Maxio. Maxio is the system of record: the only thing this
/// app stores is the short-lived write claim. Every refusal is a <see cref="MaxioException"/> (4xx + reason).
/// </summary>
public partial class MaxioBilling
{
    public const string FamilyHandle = "eshop-plans";
    private const int PerPage = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);
    private static readonly SemaphoreSlim Gate = new(4); // at most 4 concurrent calls per process
    private static readonly Regex PlanHandle = new(@"^b(\d+)-", RegexOptions.Compiled);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioClaims _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<MaxioBilling> _logger;

    public MaxioBilling(MaxioAdvancedBillingClient client, MaxioClaims claims, IReadRepository<CatalogBrand> brands, ILogger<MaxioBilling> logger)
    {
        _client = client;
        _claims = claims;
        _brands = brands;
        _logger = logger;
    }

    // ------------------------------------------------------------------ plumbing

    /// <summary>One total budget for the whole endpoint operation, linked to the request's own cancellation.</summary>
    public async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> op, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await op(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new MaxioException(504, "The billing system did not answer in time.");
        }
    }

    private async Task<T> Call<T>(Func<Task<T>> call)
    {
        await Gate.WaitAsync();
        try
        {
            return await call();
        }
        catch (SdkTimeoutException ex)
        {
            throw new MaxioException(504, "The billing system timed out.", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new MaxioException(502, "The billing system could not be reached.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or could not be applied");
            throw new MaxioException(502, "The billing system is not available.", ex);
        }
        catch (ApiException ex) // typed errors and ResponseDeserializationException
        {
            throw Translate(ex);
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>A write whose connection fails may still have landed: re-read before answering.</summary>
    private async Task<T> Write<T>(Func<Task<T>> write, Func<Task<T?>> reread) where T : class
    {
        try
        {
            return await Call(write);
        }
        catch (MaxioException ex) when (ex.InnerException is SdkConnectionException)
        {
            T? found = null;
            try { found = await Call(reread); }
            catch (MaxioException) { /* still unknown */ }
            if (found != null) return found;
            _logger.LogError(ex, "Maxio write outcome unknown");
            throw new MaxioException(504, "The billing system did not confirm the change; check the subscription before retrying.", ex);
        }
    }

    private MaxioException Translate(ApiException ex)
    {
        var status = (int)ex.StatusCode;
        var reason = Reason(ex);
        _logger.LogWarning("Maxio answered {Status}: {Reason}", status, reason);
        return status switch
        {
            404 => new MaxioException(404, reason ?? "Not found in the billing system.", ex),
            400 or 422 => new MaxioException(422, reason ?? "The billing system rejected the request.", ex),
            409 => new MaxioException(409, reason ?? "Conflict in the billing system.", ex),
            429 => new MaxioException(503, "The billing system is busy; retry later.", ex),
            _ => new MaxioException(502, "The billing system could not process the request.", ex),
        };
    }

    private static string? Raw(RawError e)
    {
        try
        {
            var s = e.ReadAsString();
            return string.IsNullOrWhiteSpace(s) ? null : (s.Length > 300 ? s[..300] : s);
        }
        catch { return null; }
    }

    private static string? List(ErrorListResponse1? l, ApiError e) =>
        l != null ? string.Join("; ", l.Errors) : (e.TryGetRawError(out var r) ? Raw(r) : null);

    private static string? Map(ErrorArrayMapResponse1? m, ApiError e) =>
        m?.Errors != null ? string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}")) : (e.TryGetRawError(out var r) ? Raw(r) : null);

    private static string? Reason(ApiException ex) => ex switch
    {
        ApiException<RawError> r => Raw(r.Error),
        ApiException<CreateSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var l) ? l : null, e.Error),
        ApiException<PauseSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var l) ? l : null, e.Error),
        ApiException<ResumeSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var l) ? l : null, e.Error),
        ApiException<ReactivateSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var l) ? l : null, e.Error),
        ApiException<MigrateSubscriptionProductError> e => List(e.Error.TryGetErrorListResponse1(out var l) ? l : null, e.Error),
        ApiException<UpdateSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var l) ? l : null, e.Error),
        ApiException<CreateProductError> e => List(e.Error.TryGetErrorListResponse1(out var l) ? l : null, e.Error),
        ApiException<CreateProductFamilyError> e => List(e.Error.TryGetErrorListResponse1(out var l) ? l : null, e.Error),
        ApiException<CreateProductCurrencyPricesError> e => Map(e.Error.TryGetErrorArrayMapResponse1(out var m) ? m : null, e.Error),
        ApiException<UpdateProductCurrencyPricesError> e => Map(e.Error.TryGetErrorArrayMapResponse1(out var m) ? m : null, e.Error),
        ApiException<CancelSubscriptionError> e => e.Error.TryGetRawError(out var r) ? Raw(r) : null,
        ApiException<CreateCustomerError> e => e.Error.TryGetRawError(out var r) ? Raw(r) : null,
        _ => null,
    };

    private static string State(Subscription s) => s.State?.Value ?? "unknown";

    private static SubscriptionDto ToDto(Subscription s)
    {
        // never default a missing balance to "paid"
        if (s.BalanceInCents == null)
            throw new MaxioException(502, "The billing system did not report a balance for this subscription.");
        return new SubscriptionDto
        {
            Id = s.Id ?? 0,
            State = State(s),
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            BalanceInCents = s.BalanceInCents.Value,
            Paid = s.BalanceInCents.Value <= 0,
            CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
            NextBillingAt = s.NextAssessmentAt,
        };
    }

    // ------------------------------------------------------------------ plans

    private async Task<(List<Product> Items, bool Truncated)> ListFamilyProducts(CancellationToken ct)
    {
        var items = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            IReadOnlyList<ProductResponse> batch;
            try
            {
                batch = await Call(() => _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest { ProductFamilyId = "handle:" + FamilyHandle, Page = page, PerPage = PerPage },
                    cancellationToken: ct));
            }
            catch (MaxioException ex) when (ex.StatusCode == 404 && page == 1)
            {
                return (items, false); // family not created yet: no plans
            }
            items.AddRange(batch.Select(b => b.Product).Where(p => p != null)!);
            if (batch.Count < PerPage) return (items, false);
        }
        return (items, true);
    }

    private async Task<Dictionary<int, string>> BrandNames() =>
        (await _brands.ListAsync()).ToDictionary(b => b.Id, b => b.Brand);

    private static int? BrandOf(Product p)
    {
        var m = PlanHandle.Match(p.Handle ?? string.Empty);
        return m.Success && int.TryParse(m.Groups[1].Value, out var id) ? id : null;
    }

    private static PlanDto ToPlan(Product p, int brandId, Dictionary<int, string> brands, string? currency) => new()
    {
        Id = p.Id ?? 0,
        Handle = p.Handle ?? string.Empty,
        Name = p.Name ?? string.Empty,
        BrandId = brandId,
        BrandName = brands.GetValueOrDefault(brandId),
        PriceInCents = p.PriceInCents ?? 0,
        MonthlyPrice = (p.PriceInCents ?? 0) / 100m,
        Currency = currency,
    };

    private async Task<(List<Product> Plans, Dictionary<int, string> Brands, bool Truncated)> OfferedPlans(CancellationToken ct)
    {
        var (items, truncated) = await ListFamilyProducts(ct);
        var brands = await BrandNames();
        var offered = items.Where(p => p.ArchivedAt == null && BrandOf(p) is int b && brands.ContainsKey(b)).ToList();
        return (offered, brands, truncated);
    }

    public async Task<ListPlansResponse> ListPlans(Guid correlationId, CancellationToken ct)
    {
        var (plans, brands, truncated) = await OfferedPlans(ct);
        string? currency = null;
        try { currency = (await Call(() => _client.Sites.ReadSite(cancellationToken: ct))).Site?.Currency; }
        catch (MaxioException) { /* currency is informational */ }
        return new ListPlansResponse(correlationId)
        {
            Plans = plans.Select(p => ToPlan(p, BrandOf(p)!.Value, brands, currency)).ToList(),
            Truncated = truncated,
        };
    }

    private async Task<(Product Plan, int BrandId)> ResolveOfferedPlan(string? handle, int? id, CancellationToken ct)
    {
        var (plans, _, truncated) = await OfferedPlans(ct);
        var found = plans.FirstOrDefault(p => id != null ? p.Id == id : string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (found != null) return (found, BrandOf(found)!.Value);
        if (truncated) throw new MaxioException(503, "The plan catalogue is too large to verify this plan.");
        throw new MaxioException(422, id != null ? $"Plan {id} is not a plan this shop offers." : $"Unknown plan '{handle}'.");
    }

    private async Task<Subscription> ReadSub(int id, CancellationToken ct) =>
        (await Call(() => _client.Subscriptions.ReadSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)))
            .Subscription ?? throw new MaxioException(502, "The billing system returned no subscription.");

    private async Task<Subscription?> TryReadSub(int id, CancellationToken ct)
    {
        try { return await ReadSub(id, ct); }
        catch (MaxioException ex) when (ex.StatusCode == 404) { return null; }
    }

    private async Task<Subscription> LoadOwned(int id, string caller, CancellationToken ct)
    {
        Subscription sub;
        try { sub = await ReadSub(id, ct); }
        catch (MaxioException ex) when (ex.StatusCode == 404) { throw new MaxioException(404, "Subscription not found.", ex); }
        if (!string.Equals(sub.Customer?.Reference, caller, StringComparison.OrdinalIgnoreCase))
            throw new MaxioException(404, "Subscription not found."); // not yours: indistinguishable from unknown
        return sub;
    }

    public async Task<SubscriptionDto> Get(int id, string caller, CancellationToken ct) => ToDto(await LoadOwned(id, caller, ct));
}
