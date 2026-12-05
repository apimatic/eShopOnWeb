using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.Extensions.Logging;
using Sdk = MaxioAdvancedBilling;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

public record PlanView(int? Id, string? Handle, string? Name, string? Description, long? PriceInCents, int? Interval, string? IntervalUnit, string? Brand);
public record PlansView(IReadOnlyList<PlanView> Plans, bool Truncated);
public record SubscriptionView(int? Id, string? State, string? PlanHandle, string? PlanName, int? PlanId, bool Paid, long? BalanceInCents, DateTimeOffset? CurrentPeriodEndsAt, bool? CancelAtEndOfPeriod, DateTimeOffset? CanceledAt);
public record UsageEntryView(long? Id, DateTimeOffset? CreatedAt, decimal Quantity, string? Memo);
public record ComponentUsageView(int? ComponentId, string? Handle, string? Name, string? UnitName, IReadOnlyList<UsageEntryView> Entries, decimal Total, bool Truncated);
public record UsageView(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageView> Components);

/// <summary>All calls to Maxio. Every refusal Maxio makes reaches the caller as a 4xx with its reason.</summary>
public class MaxioGateway
{
    private const int PAGE = 200;
    private const int MAX_PAGES = 50;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly ClaimStore _claims;
    private readonly ILogger<MaxioGateway> _logger;
    private bool? _relationshipInvoicing;

    public MaxioGateway(MaxioAdvancedBillingClient client, ClaimStore claims, ILogger<MaxioGateway> logger)
    {
        _client = client;
        _claims = claims;
        _logger = logger;
    }

    // ---------- error boundary (one ladder for every call) ----------

    private static string Reason(object? body, string fallback)
    {
        if (body == null) return fallback;
        try { return JsonSerializer.Serialize(body); } catch { return fallback; }
    }

    private async Task<T> Call<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct, Func<Exception, string?>? typedReason = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await call(cts.Token);
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            string reason = typedReason?.Invoke(ex) ?? (ex is ApiException<RawError> raw ? SafeRaw(raw.Error) : $"Maxio answered HTTP {status}");
            _logger.LogWarning("Maxio refused {Method} (HTTP {Status}): {Reason}", ex.Method, status, reason);
            if (ex is ResponseDeserializationException)
                throw new MaxioException(502, "Maxio returned a response that could not be processed.", ex);
            if (status is 401 or 403) throw new MaxioException(502, "Billing provider unavailable.", ex);
            if (status == 429) throw new MaxioException(503, "Billing provider is busy; try again later.", ex);
            if (status is >= 400 and < 500) throw new MaxioException(status, reason, ex);
            throw new MaxioException(502, "Billing provider failed.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio timed out");
            throw new MaxioException(504, "Billing provider did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new MaxioException(502, "Billing provider unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or not applied");
            throw new MaxioException(502, "Billing provider credentials are not configured.", ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MaxioException(504, "Billing provider did not answer in time.");
        }
    }

    private static string SafeRaw(RawError raw)
    {
        try
        {
            var s = raw.ReadAsString();
            return string.IsNullOrWhiteSpace(s) ? $"Maxio answered HTTP {(int)raw.StatusCode}" : s;
        }
        catch { return $"Maxio answered HTTP {(int)raw.StatusCode}"; }
    }

    // Typed-body reader for Case A operations: only the concrete error type exposes its accessors.
    private static string? ListReason<TE>(Exception ex, Func<TE, (bool Ok, object? Body)> read) where TE : class
    {
        if (ex is ApiException<TE> typed)
        {
            var (ok, body) = read(typed.Error);
            var fallback = $"Maxio answered HTTP {(int)typed.StatusCode}";
            return ok ? Reason(body, fallback) : fallback;
        }
        return null;
    }

    // ---------- plans ----------

    public async Task<PlansView> ListPlans(CancellationToken ct)
    {
        var (items, truncated) = await ListAllProducts(ct);
        return new PlansView(items.Select(ToPlan).ToList(), truncated);
    }

    private async Task<(List<Product> Items, bool Truncated)> ListAllProducts(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var current = page;
            var batch = await Call(t => _client.Products.ListProducts(new Sdk.Requests.Products.ListProductsRequest { Page = current, PerPage = PAGE }, cancellationToken: t), ct);
            all.AddRange(batch.Select(b => b.Product).Where(p => p != null)!);
            if (batch.Count < PAGE) return (all, false);
        }
        return (all, true);
    }

    private static PlanView ToPlan(Product p)
    {
        string? brand = null;
        if (p.AccountingCode != null && p.AccountingCode.StartsWith("brand:", StringComparison.Ordinal))
            brand = p.AccountingCode["brand:".Length..];
        return new PlanView(p.Id, p.Handle, p.Name, p.Description, p.PriceInCents, p.Interval, p.IntervalUnit?.ToString(), brand);
    }

    private async Task RequireOfferedPlan(string handle, CancellationToken ct)
    {
        var (items, truncated) = await ListAllProducts(ct);
        if (items.Any(p => string.Equals(p.Handle, handle, StringComparison.Ordinal))) return;
        if (truncated) throw new MaxioException(503, "Plan list incomplete; try again later.");
        throw new MaxioException(404, $"Plan '{handle}' is not one of the plans on offer.");
    }

    // ---------- subscriptions ----------

    public async Task<SubscriptionView> Subscribe(string user, string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new MaxioException(400, "planHandle is required.");
        await RequireOfferedPlan(planHandle, ct);
        using var claim = _claims.Claim($"subscribe:{user}:{planHandle}");
        var customerId = await ResolveCustomer(user, ct);
        var method = await RelationshipInvoicing(ct) ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var response = await Call(t => _client.Subscriptions.CreateSubscription(new Sdk.Requests.Subscriptions.CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = planHandle,
                    CustomerId = customerId,
                    PaymentCollectionMethod = method
                }
            }
        }, cancellationToken: t), ct, ex => ListReason<Sdk.Errors.CreateSubscriptionError>(ex, e => (e.TryGetErrorListResponse1(out var b), b)));
        var sub = response.Subscription ?? throw new MaxioException(502, "Maxio returned no subscription.");
        return await ToView(sub, ct);
    }

    private async Task<bool> RelationshipInvoicing(CancellationToken ct)
    {
        if (_relationshipInvoicing is bool known) return known;
        var site = await Call(t => _client.Sites.ReadSite(cancellationToken: t), ct);
        _relationshipInvoicing = site.Site.RelationshipInvoicingEnabled ?? false;
        return _relationshipInvoicing.Value;
    }

    private async Task<int> ResolveCustomer(string user, CancellationToken ct)
    {
        try
        {
            var existing = await Call(t => _client.Customers.ReadCustomerByReference(new Sdk.Requests.Customers.ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: t), ct);
            if (existing.Customer?.Id is int id) return id;
        }
        catch (MaxioException ex) when (ex.StatusCode == 404) { }

        using var claim = _claims.Claim($"customer:{user}");
        var local = user.Contains('@') ? user[..user.IndexOf('@')] : user;
        if (string.IsNullOrWhiteSpace(local)) local = "Shopper";
        try
        {
            var created = await Call(t => _client.Customers.CreateCustomer(new Sdk.Requests.Customers.CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = user.Contains('@') ? user : $"{user}@example.com", Reference = user }
                }
            }, cancellationToken: t), ct, ex => ListReason<Sdk.Errors.CreateCustomerError>(ex, e => (e.TryGetCustomerErrorResponse1(out var b), b)));
            return created.Customer?.Id ?? throw new MaxioException(502, "Maxio returned no customer.");
        }
        catch (MaxioException ex) when (ex.InnerException is SdkConnectionException)
        {
            // outcome unknown: settle by re-reading with the reference we sent
            var again = await Call(t => _client.Customers.ReadCustomerByReference(new Sdk.Requests.Customers.ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: t), ct);
            return again.Customer?.Id ?? throw ex;
        }
    }

    /// <summary>Reads the subscription and answers 404 unless it belongs to <paramref name="user"/>.</summary>
    public async Task<Subscription> ReadOwned(string user, int subscriptionId, CancellationToken ct)
    {
        try
        {
            var response = await Call(t => _client.Subscriptions.ReadSubscription(new Sdk.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t), ct);
            var sub = response.Subscription;
            if (sub == null || !string.Equals(sub.Customer?.Reference, user, StringComparison.OrdinalIgnoreCase))
                throw new MaxioException(404, "Subscription not found.");
            return sub;
        }
        catch (MaxioException ex) when (ex.StatusCode == 404)
        {
            throw new MaxioException(404, "Subscription not found.");
        }
    }

    public async Task<SubscriptionView> Get(string user, int subscriptionId, CancellationToken ct)
        => await ToView(await ReadOwned(user, subscriptionId, ct), ct);

    private async Task<SubscriptionView> ToView(Subscription s, CancellationToken ct)
    {
        if (s.BalanceInCents is null || s.Id is null) throw new MaxioException(502, "Balance unavailable.");
        var paid = s.BalanceInCents == 0 && !await HasOpenInvoiceDue(s.Id.Value, ct);
        return new SubscriptionView(s.Id, s.State?.ToString(), s.Product?.Handle, s.Product?.Name, s.Product?.Id, paid, s.BalanceInCents, s.CurrentPeriodEndsAt, s.CancelAtEndOfPeriod, s.CanceledAt);
    }

    private async Task<bool> HasOpenInvoiceDue(int subscriptionId, CancellationToken ct)
    {
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var current = page;
            var batch = await Call(t => _client.Invoices.ListInvoices(new Sdk.Requests.Invoices.ListInvoicesRequest
            {
                SubscriptionId = subscriptionId,
                Status = InvoiceStatus.Open,
                Page = current,
                PerPage = PAGE
            }, cancellationToken: t), ct);
            foreach (var inv in batch.Invoices)
            {
                if (inv.DueAmount == null) throw new MaxioException(502, "Balance unavailable.");
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0) return true;
            }
            if (batch.Invoices.Count < PAGE) return false;
        }
        throw new MaxioException(502, "Balance unavailable.");
    }

    private async Task<SubscriptionView> Settle(string user, int id, Func<CancellationToken, Task<SubscriptionResponse>> write, Func<Subscription, bool> reached, CancellationToken ct, Func<Exception, string?> reason)
    {
        await ReadOwned(user, id, ct);
        try
        {
            var response = await Call(write, ct, reason);
            return await ToView(response.Subscription ?? throw new MaxioException(502, "Maxio returned no subscription."), ct);
        }
        catch (MaxioException ex) when (ex.InnerException is SdkConnectionException)
        {
            // the write may have landed: settle by re-reading
            var current = await ReadOwned(user, id, ct);
            if (reached(current)) return await ToView(current, ct);
            throw new MaxioException(502, "The outcome is unknown and the change was not seen; check the subscription before retrying.", ex);
        }
    }

    private static bool Is(object? state, string value) => state?.ToString() == value;

    public Task<SubscriptionView> Pause(string user, int id, CancellationToken ct) =>
        Settle(user, id, t => _client.SubscriptionStatus.PauseSubscription(new Sdk.Requests.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            s => Is(s.State, "on_hold"), ct, ex => ListReason<Sdk.Errors.PauseSubscriptionError>(ex, e => (e.TryGetErrorListResponse1(out var b), b)));

    public Task<SubscriptionView> Resume(string user, int id, CancellationToken ct) =>
        Settle(user, id, t => _client.SubscriptionStatus.ResumeSubscription(new Sdk.Requests.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            s => !Is(s.State, "on_hold"), ct, ex => ListReason<Sdk.Errors.ResumeSubscriptionError>(ex, e => (e.TryGetErrorListResponse1(out var b), b)));

    public Task<SubscriptionView> Cancel(string user, int id, CancellationToken ct) =>
        Settle(user, id, t => _client.SubscriptionStatus.CancelSubscription(new Sdk.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            s => Is(s.State, "canceled"), ct, ex => ListReason<Sdk.Errors.CancelSubscriptionError>(ex, e =>
                e.TryGetCancelSubscriptionErrorResponse(out var b) ? (true, b) : (false, null)));

    public Task<SubscriptionView> Restart(string user, int id, CancellationToken ct) =>
        Settle(user, id, t => _client.SubscriptionStatus.ReactivateSubscription(new Sdk.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: t),
            s => !Is(s.State, "canceled"), ct, ex => ListReason<Sdk.Errors.ReactivateSubscriptionError>(ex, e => (e.TryGetErrorListResponse1(out var b), b)));

    public async Task<SubscriptionView> Switch(string user, int id, string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new MaxioException(400, "planHandle is required.");
        await ReadOwned(user, id, ct);
        await RequireOfferedPlan(planHandle, ct);
        var view = await Settle(user, id, t => _client.Subscriptions.UpdateSubscription(new Sdk.Requests.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = planHandle } }
            }, cancellationToken: t),
            s => s.Product?.Handle == planHandle, ct, ex => ListReason<Sdk.Errors.UpdateSubscriptionError>(ex, e => (e.TryGetErrorListResponse1(out var b), b)));
        if (view.PlanHandle != planHandle) throw new MaxioException(502, "Plan change was not applied.");
        return view;
    }

    // ---------- usage ----------

    public async Task<UsageView> Usage(string user, int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new MaxioException(400, "date must be YYYY-MM-DD.");
        await ReadOwned(user, id, ct);
        var comps = await Call(t => _client.SubscriptionComponents.ListSubscriptionComponents(new Sdk.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t), ct);
        var result = new List<ComponentUsageView>();
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        var metered = comps.Select(x => x.Component)
            .Where(c => c?.ComponentId != null && c.Kind != null && c.Kind.Equals(ComponentKind.MeteredComponent))
            .ToList();
        foreach (var c in metered)
        {
            var entries = new List<UsageEntryView>();
            var truncated = true;
            for (var page = 1; page <= MAX_PAGES; page++)
            {
                var current = page;
                var batch = await Call(t => _client.SubscriptionComponents.ListUsages(new Sdk.Requests.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = c!.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = current,
                    PerPage = PAGE
                }, cancellationToken: t), ct);
                foreach (var u in batch.Select(b => b.Usage))
                {
                    entries.Add(new UsageEntryView(u.Id, u.CreatedAt, ParseQty(u.Quantity), u.Memo));
                }
                if (batch.Count < PAGE) { truncated = false; break; }
            }
            result.Add(new ComponentUsageView(c!.ComponentId, c.ComponentHandle, c.Name, c.UnitName, entries, entries.Sum(e => e.Quantity), truncated));
        }
        return new UsageView(id, day.ToString("yyyy-MM-dd"), result);
    }

    private static decimal ParseQty(Sdk.Models.AnyOf.Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---------- staff ----------

    public async Task<PlanView> CreatePlan(string name, decimal price, int brandId, string brandName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new MaxioException(400, "name is required.");
        if (price <= 0) throw new MaxioException(400, "price must be greater than zero.");
        var handle = Slug(name);
        if (handle.Length == 0) throw new MaxioException(400, "name must contain letters or digits.");
        var families = await Call(t => _client.ProductFamilies.ListProductFamilies(new Sdk.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: t), ct);
        var familyId = families.FirstOrDefault()?.ProductFamily?.Id;
        if (familyId == null) throw new MaxioException(422, "No product family is configured in Maxio.");

        using var claim = _claims.Claim($"plan:{handle}");
        Func<CancellationToken, Task<ProductResponse>> write = t => _client.Products.CreateProduct(new Sdk.Requests.Products.CreateProductRequest
        {
            ProductFamilyId = familyId.Value.ToString(CultureInfo.InvariantCulture),
            Body = new CreateOrUpdateProductRequest
            {
                Product = new CreateOrUpdateProduct
                {
                    Name = name,
                    Handle = handle,
                    Description = $"{name} - {brandName}",
                    PriceInCents = (long)Math.Round(price * 100m, MidpointRounding.AwayFromZero),
                    Interval = 1,
                    IntervalUnit = IntervalUnit.Month,
                    AccountingCode = $"brand:{brandId}"
                }
            }
        }, cancellationToken: t);
        try
        {
            var created = await Call(write, ct, ex => ListReason<Sdk.Errors.CreateProductError>(ex, e => (e.TryGetErrorListResponse1(out var b), b)));
            return ToPlan(created.Product ?? throw new MaxioException(502, "Maxio returned no product."));
        }
        catch (MaxioException ex) when (ex.InnerException is SdkConnectionException)
        {
            var read = await Call(t => _client.Products.ReadProductByHandle(new Sdk.Requests.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t), ct);
            if (read.Product != null) return ToPlan(read.Product);
            throw;
        }
    }

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }

    public async Task<object> AddCurrencyPrice(int planId, string currency, decimal price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3) throw new MaxioException(400, "currency must be a 3-letter code.");
        if (price <= 0) throw new MaxioException(400, "price must be greater than zero.");
        currency = currency.Trim().ToUpperInvariant();

        var (items, truncated) = await ListAllProducts(ct);
        var plan = items.FirstOrDefault(p => p.Id == planId);
        if (plan == null)
        {
            if (truncated) throw new MaxioException(503, "Plan list incomplete; try again later.");
            throw new MaxioException(404, "Plan not found.");
        }
        var pricePointId = plan.DefaultProductPricePointId ?? throw new MaxioException(422, "The plan has no default price point.");

        using var claim = _claims.Claim($"currency:{planId}:{currency}");
        var created = await Call(t => _client.ProductPricePoints.CreateProductCurrencyPrices(new Sdk.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
        {
            ProductPricePointId = pricePointId,
            Body = new CreateProductCurrencyPricesRequest
            {
                CurrencyPrices = new[]
                {
                    // UNVERIFIED unit of the integer price; sent in minor units (cents), to be checked against the sandbox.
                    new CreateProductCurrencyPrice { Currency = currency, Price = (int)Math.Round(price * 100m, MidpointRounding.AwayFromZero), Role = CurrencyPriceRole.Baseline }
                }
            }
        }, cancellationToken: t), ct, ex => ListReason<Sdk.Errors.CreateProductCurrencyPricesError>(ex, e => (e.TryGetErrorArrayMapResponse1(out var b), b)));
        return new { planId, pricePointId, currencyPrices = created.CurrencyPrices };
    }

    public async Task<object> SetNextBillingDate(int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new MaxioException(400, "date must be YYYY-MM-DD.");
        var current = (await Call(t => _client.Subscriptions.ReadSubscription(new Sdk.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), ct)).Subscription
            ?? throw new MaxioException(404, "Subscription not found.");
        var offset = current.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
        var response = await Call(t => _client.Subscriptions.UpdateSubscription(new Sdk.Requests.Subscriptions.UpdateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
        }, cancellationToken: t), ct, ex => ListReason<Sdk.Errors.UpdateSubscriptionError>(ex, e => (e.TryGetErrorListResponse1(out var b), b)));
        var sub = response.Subscription ?? throw new MaxioException(502, "Maxio returned no subscription.");
        if (sub.CurrentPeriodEndsAt is DateTimeOffset ends && DateOnly.FromDateTime(ends.DateTime) != day)
            throw new MaxioException(502, "The next billing date was not applied.");
        return new { subscriptionId = id, nextBillingDate = day.ToString("yyyy-MM-dd"), state = sub.State?.ToString() };
    }
}
