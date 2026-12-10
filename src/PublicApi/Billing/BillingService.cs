using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>An error the endpoint answers with a 4xx/5xx status and a reason.</summary>
public sealed class BillingException : Exception
{
    public int Status { get; }
    public BillingException(int status, string message, Exception? inner = null) : base(message, inner) => Status = status;
}

public record PlanDto(int PlanId, string Handle, string Name, string? Description, long? PriceInCents,
    int? Interval, string? IntervalUnit, int BrandId, string BrandName);

public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Complete);

public record SubscriptionDto(int Id, string? PlanHandle, string? PlanName, string? State, bool Paid,
    long BalanceInCents, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? CanceledAt, string? Note = null);

public record UsageComponentDto(int ComponentId, string? Name, string? UnitName, decimal Quantity, bool Truncated);

public record UsageDto(int SubscriptionId, string Date, IReadOnlyList<UsageComponentDto> Components, bool Complete);

public record CurrencyPriceDto(int PlanId, string Currency, string? FormattedPrice, double? Price);

public record NextBillingDto(int SubscriptionId, DateTimeOffset NextBillingAt);

/// <summary>
/// Subscription billing on top of Maxio (system of record). The app stores nothing about plans or subscriptions.
/// </summary>
public class BillingService
{
    private const string FAMILY_PREFIX = "eshop-brand-";
    private const int PAGE_SIZE = 200;
    private const int MAX_PAGES = 25;

    // in-process claims: a second identical write is stopped before it reaches Maxio.
    private static readonly ConcurrentDictionary<string, byte> InFlight = new();
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands, ILogger<BillingService> logger)
    {
        _client = client;
        _brands = brands;
        _logger = logger;
    }

    // ------------------------------------------------------------------ plans

    public async Task<PlanListDto> ListPlans(CancellationToken ct)
    {
        var (plans, complete) = await VisiblePlans(false, ct);
        return new PlanListDto(plans, complete);
    }

    // ---------------------------------------------------------- subscriptions

    public async Task<SubscriptionDto> Subscribe(string caller, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(422, "planHandle is required.");
        planHandle = planHandle.Trim();
        var plan = await RequireOfferedPlan(planHandle, ct);

        var reference = Normalize(caller);
        var claim = $"subscribe:{reference}:{plan.Handle}";
        if (!InFlight.TryAdd(claim, 0))
            throw new BillingException(409, "A subscribe request for this plan is already in progress.");
        try
        {
            var customerId = await EnsureCustomer(caller, ct);
            var site = await Call(() => _client.Sites.ReadSite(cancellationToken: ct));
            var method = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

            var response = await Call(() => _client.Subscriptions.CreateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = method,
                    }
                }
            }, cancellationToken: ct), 422);
            var sub = response.Subscription ?? throw new BillingException(502, "Billing provider returned no subscription.");
            _logger.LogInformation("Subscribed customer {CustomerId} to {Plan}: subscription {SubscriptionId}", customerId, plan.Handle, sub.Id);
            return ToDto(sub);
        }
        finally
        {
            InFlight.TryRemove(claim, out _);
        }
    }

    public async Task<SubscriptionDto> GetSubscription(string caller, int id, CancellationToken ct)
    {
        var sub = await Owned(caller, id, ct);
        return ToDto(sub);
    }

    public async Task<SubscriptionDto> Pause(string caller, int id, CancellationToken ct)
    {
        await Owned(caller, id, ct);
        var r = await Call(() => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return ToDto(r.Subscription);
    }

    public async Task<SubscriptionDto> Resume(string caller, int id, CancellationToken ct)
    {
        await Owned(caller, id, ct);
        var r = await Call(() => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return ToDto(r.Subscription);
    }

    public async Task<SubscriptionDto> Cancel(string caller, int id, CancellationToken ct)
    {
        var sub = await Owned(caller, id, ct);
        if (sub.State == SubscriptionState.Canceled)
            throw new BillingException(409, "The subscription is already cancelled.");
        var r = await Call(() => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
        {
            SubscriptionId = id,
            Body = new CancellationRequest { Subscription = new CancellationOptions() }
        }, cancellationToken: ct));
        return ToDto(r.Subscription);
    }

    public async Task<SubscriptionDto> Restart(string caller, int id, CancellationToken ct)
    {
        var sub = await Owned(caller, id, ct);
        if (sub.State != SubscriptionState.Canceled)
            throw new BillingException(409, $"Only a cancelled subscription can be restarted; this one is {sub.State}.");
        var claim = $"restart:{id}";
        if (!InFlight.TryAdd(claim, 0)) throw new BillingException(409, "A restart is already in progress.");
        try
        {
            // PreserveBalance keeps what the shopper owed at cancellation so `paid` stays honest;
            // a write that may charge money is never auto-retried by the SDK.
            var r = await Call(() => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true, Resume = true }
            }, new RequestOptions { MaxRetries = 0 }, ct));
            return ToDto(r.Subscription);
        }
        finally { InFlight.TryRemove(claim, out _); }
    }

    public async Task<SubscriptionDto> Switch(string caller, int id, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(422, "planHandle is required.");
        var sub = await Owned(caller, id, ct);
        var plan = await RequireOfferedPlan(planHandle.Trim(), ct);
        if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(409, "The subscription is already on that plan.");

        var claim = $"switch:{id}";
        if (!InFlight.TryAdd(claim, 0)) throw new BillingException(409, "A plan switch is already in progress.");
        try
        {
            Subscription result;
            if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing)
            {
                var r = await Call(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = true }
                    }
                }, cancellationToken: ct));
                result = r.Subscription;
            }
            else
            {
                // Migration is refused unless active/trialing; a plain product update works in any state.
                var r = await Call(() => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new MaxioAdvancedBilling.Models.UpdateSubscription { ProductHandle = plan.Handle } }
                }, cancellationToken: ct));
                result = r.Subscription;
            }

            // Verify the plan really changed before reporting success.
            var after = await Call(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
            if (!string.Equals(after.Subscription?.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
                throw new BillingException(409, "The billing provider did not move the subscription to the requested plan.");
            return ToDto(after.Subscription);
        }
        finally { InFlight.TryRemove(claim, out _); }
    }

    public async Task<UsageDto> Usage(string caller, int id, DateOnly day, CancellationToken ct)
    {
        await Owned(caller, id, ct);
        var comps = await Call(() => _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        var metered = comps.Select(c => c.Component).Where(c => c?.Kind == ComponentKind.MeteredComponent && c.ComponentId != null).ToList();

        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        var result = new List<UsageComponentDto>();
        var complete = true;
        foreach (var comp in metered)
        {
            decimal total = 0;
            var truncated = true;
            for (var page = 1; page <= MAX_PAGES; page++)
            {
                var p = page;
                var usages = await Call(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(comp!.ComponentId!.Value),
                    SinceDate = since,
                    UntilDate = until,
                    Page = p,
                    PerPage = PAGE_SIZE,
                }, cancellationToken: ct));
                foreach (var u in usages.Select(x => x.Usage))
                {
                    // the server window is date based; keep only usage recorded on the requested calendar day
                    if (u.CreatedAt is { } at && DateOnly.FromDateTime(at.DateTime) != day) continue;
                    total += ReadQuantity(u.Quantity);
                }
                if (usages.Count < PAGE_SIZE) { truncated = false; break; }
            }
            complete &= !truncated;
            result.Add(new UsageComponentDto(comp!.ComponentId!.Value, comp.Name, comp.UnitName, total, truncated));
        }
        return new UsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, complete);
    }

    // ------------------------------------------------------------------ staff

    public async Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, int? brandId, string? description, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(422, "name is required.");
        if (monthlyPrice is null || monthlyPrice <= 0) throw new BillingException(422, "monthlyPrice must be greater than zero.");
        var cents = ToCents(monthlyPrice.Value, "monthlyPrice");
        if (brandId is null) throw new BillingException(422, "brandId is required.");
        var brand = (await _brands.ListAsync(ct)).FirstOrDefault(b => b.Id == brandId);
        if (brand is null) throw new BillingException(422, $"Brand {brandId} is not in the shop's catalog.");

        var handle = $"eshop-plan-{brand.Id}-{Slug(name)}";
        if (!InFlight.TryAdd($"plan:{handle}", 0)) throw new BillingException(409, "This plan is already being created.");
        try
        {
            if (await ProductByHandle(handle, ct) is not null)
                throw new BillingException(409, $"A plan '{name}' already exists for brand '{brand.Brand}'.");

            var family = await EnsureFamily(brand, ct);
            var r = await Call(() => _client.Products.CreateProduct(new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
            {
                ProductFamilyId = family.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name.Trim(),
                        Handle = handle,
                        Description = string.IsNullOrWhiteSpace(description) ? $"{brand.Brand} - {name.Trim()}" : description,
                        PriceInCents = cents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                    }
                }
            }, cancellationToken: ct), 422);
            return ToPlan(r.Product, brand.Id, brand.Brand);
        }
        finally { InFlight.TryRemove($"plan:{handle}", out _); }
    }

    public async Task<CurrencyPriceDto> AddCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(422, "currency is required.");
        if (price is null || price <= 0) throw new BillingException(422, "price must be greater than zero.");
        var cents = ToCents(price.Value, "price");
        currency = currency.Trim().ToUpperInvariant();

        var product = (await Call(() => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: ct))).Product;
        var brandId = BrandIdOf(product.ProductFamily?.Handle);
        if (brandId is null || (await _brands.ListAsync(ct)).All(b => b.Id != brandId))
            throw new BillingException(404, $"Plan {planId} was not found.");
        var pricePointId = product.DefaultProductPricePointId
            ?? throw new BillingException(502, "The plan has no default price point.");

        var site = (await Call(() => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        var allowed = site.NonPrimaryCurrencies ?? new List<string>();
        if (allowed.Count > 0 && !allowed.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(422, $"Currency {currency} is not enabled on the billing site. Enabled: {(allowed.Count == 0 ? "none" : string.Join(", ", allowed))}.");

        var claim = $"currency:{planId}:{currency}";
        if (!InFlight.TryAdd(claim, 0)) throw new BillingException(409, "This currency price is already being created.");
        try
        {
            var existing = await Call(() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = ProductIdModel.Int(planId),
                PricePointId = PricePointIdModel.Int(pricePointId),
                CurrencyPrices = true,
            }, cancellationToken: ct));
            if (existing.PricePoint.CurrencyPrices?.Any(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase)) == true)
                throw new BillingException(409, $"The plan already has a {currency} price.");

            var r = await Call(() => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = pricePointId,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = new List<CreateProductCurrencyPrice>
                    {
                        new() { Currency = currency, Price = (int)cents, Role = CurrencyPriceRole.Baseline }
                    }
                }
            }, cancellationToken: ct), 422);
            var created = r.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            return new CurrencyPriceDto(planId, currency, created?.FormattedPrice, created?.Price);
        }
        finally { InFlight.TryRemove(claim, out _); }
    }

    public async Task<NextBillingDto> SetNextBillingDate(int id, string? date, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(date)) throw new BillingException(422, "date is required (YYYY-MM-DD or a timestamp with offset).");
        var sub = (await Call(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct))).Subscription
            ?? throw new BillingException(404, "Subscription not found.");
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw new BillingException(409, $"A subscription in state '{sub.State}' is not billed again, so a next billing date cannot be set.");

        var offset = sub.CreatedAt?.Offset ?? TimeSpan.Zero;
        DateTimeOffset target;
        if (DateOnly.TryParseExact(date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            target = new DateTimeOffset(d.ToDateTime(new TimeOnly(12, 0)), offset);
        else if (!DateTimeOffset.TryParse(date.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out target))
            throw new BillingException(422, "date must be YYYY-MM-DD or a timestamp with offset.");
        if (target <= DateTimeOffset.UtcNow)
            throw new BillingException(422, "The next billing date must be in the future.");

        await Call(() => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new UpdateSubscriptionRequest { Subscription = new MaxioAdvancedBilling.Models.UpdateSubscription { NextBillingAt = target } }
        }, cancellationToken: ct), 422);

        var after = (await Call(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct))).Subscription;
        if (after?.CurrentPeriodEndsAt is null || after.CurrentPeriodEndsAt.Value.ToUniversalTime() != target.ToUniversalTime())
            throw new BillingException(502, "The billing provider did not apply the requested next billing date.");
        return new NextBillingDto(id, after.CurrentPeriodEndsAt.Value);
    }

    // ---------------------------------------------------------------- helpers

    private static string Normalize(string caller) => caller.Trim().ToLowerInvariant();

    private async Task<Subscription> Owned(string caller, int id, CancellationToken ct)
    {
        Subscription? sub;
        try
        {
            sub = (await Call(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct))).Subscription;
        }
        catch (BillingException e) when (e.Status == 404) { sub = null; }
        if (sub?.Customer?.Reference is null || !string.Equals(Normalize(sub.Customer.Reference), Normalize(caller), StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<int> EnsureCustomer(string caller, CancellationToken ct)
    {
        var reference = Normalize(caller);
        var gate = Locks.GetOrAdd("customer:" + reference, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            try
            {
                var found = await Call(() => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct));
                if (found.Customer?.Id is int existing) return existing;
            }
            catch (BillingException e) when (e.Status == 404) { /* none yet */ }

            var at = reference.IndexOf('@');
            if (at <= 0) throw new BillingException(422, "The account has no email address, so a billing profile cannot be created.");
            var local = reference[..at];
            var created = await Call(() => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = local, LastName = local, Email = reference, Reference = reference }
                }
            }, cancellationToken: ct), 422);
            return created.Customer?.Id ?? throw new BillingException(502, "Billing provider returned no customer.");
        }
        finally { gate.Release(); }
    }

    private async Task<int> EnsureFamily(CatalogBrand brand, CancellationToken ct)
    {
        var handle = FAMILY_PREFIX + brand.Id;
        var gate = Locks.GetOrAdd("family:" + handle, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var families = await Call(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
            var f = families.Select(x => x.ProductFamily).FirstOrDefault(x => x?.Handle == handle);
            if (f?.Id is int id) return id;
            var created = await Call(() => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand ?? handle, Handle = handle } }
            }, cancellationToken: ct), 422);
            return created.ProductFamily?.Id ?? throw new BillingException(502, "Billing provider returned no product family.");
        }
        finally { gate.Release(); }
    }

    private async Task<Product?> ProductByHandle(string handle, CancellationToken ct)
    {
        try
        {
            return (await Call(() => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct))).Product;
        }
        catch (BillingException e) when (e.Status == 404) { return null; }
    }

    private async Task<PlanDto> RequireOfferedPlan(string handle, CancellationToken ct)
    {
        var (plans, complete) = await VisiblePlans(false, ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase));
        if (plan is not null) return plan;
        if (!complete) throw new BillingException(503, "The plan list could not be fully read, so the plan cannot be verified.");
        throw new BillingException(422, $"'{handle}' is not a plan that can be subscribed to.");
    }

    private async Task<(List<PlanDto> Plans, bool Complete)> VisiblePlans(bool includeArchived, CancellationToken ct)
    {
        var brands = (await _brands.ListAsync(ct)).ToDictionary(b => b.Id, b => b.Brand ?? "");
        var plans = new List<PlanDto>();
        var complete = false;
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var p = page;
            var products = await Call(() => _client.Products.ListProducts(new ListProductsRequest
            {
                Page = p,
                PerPage = PAGE_SIZE,
                IncludeArchived = includeArchived ? true : null,
            }, cancellationToken: ct));
            foreach (var pr in products.Select(x => x.Product))
            {
                if (pr is null || string.IsNullOrWhiteSpace(pr.Handle) || (!includeArchived && pr.ArchivedAt is not null)) continue;
                var brandId = BrandIdOf(pr.ProductFamily?.Handle);
                if (brandId is null || !brands.TryGetValue(brandId.Value, out var brandName)) continue;
                plans.Add(ToPlan(pr, brandId.Value, brandName));
            }
            if (products.Count < PAGE_SIZE) { complete = true; break; }
        }
        return (plans, complete);
    }

    private static int? BrandIdOf(string? familyHandle) =>
        familyHandle is not null && familyHandle.StartsWith(FAMILY_PREFIX, StringComparison.Ordinal)
        && int.TryParse(familyHandle[FAMILY_PREFIX.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    private static PlanDto ToPlan(Product p, int brandId, string brandName) =>
        new(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", p.Description, p.PriceInCents, p.Interval, p.IntervalUnit?.ToString(), brandId, brandName);

    private static SubscriptionDto ToDto(Subscription? s)
    {
        if (s is null) throw new BillingException(502, "Billing provider returned no subscription.");
        // paid = nothing owed. A balance we cannot read is unknown, never assumed to be zero.
        if (s.BalanceInCents is null) throw new BillingException(502, "The billing provider did not report a balance for this subscription.");
        return new SubscriptionDto(s.Id ?? 0, s.Product?.Handle, s.Product?.Name, s.State?.ToString(),
            s.BalanceInCents <= 0, s.BalanceInCents.Value, s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    private static decimal ReadQuantity(Quantity1? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    private static long ToCents(decimal amount, string field)
    {
        var cents = amount * 100m;
        if (cents != decimal.Truncate(cents)) throw new BillingException(422, $"{field} must have at most 2 decimal places.");
        if (cents > int.MaxValue) throw new BillingException(422, $"{field} is too large.");
        return (long)cents;
    }

    private static string Slug(string name)
    {
        var s = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (s.Length == 0) throw new BillingException(422, "name must contain letters or digits.");
        return s;
    }

    // ------------------------------------------------------------ error mapping

    /// <summary>Runs one SDK call; every SDK failure becomes a BillingException with a 4xx/5xx status and a reason.</summary>
    private static async Task<T> Call<T>(Func<Task<T>> call, int refusalStatus = 409)
    {
        try { return await call(); }
        catch (SdkException ex) { throw Translate(ex, refusalStatus); }
    }

    private static BillingException Translate(SdkException ex, int refusalStatus)
    {
        switch (ex)
        {
            case ResponseDeserializationException:
                return new BillingException(502, "The billing provider returned a response that could not be processed.", ex);
            case ApiException api:
                var status = (int)api.StatusCode;
                if (status == 404) return new BillingException(404, "Not found at the billing provider: " + Reason(api), ex);
                if (status is 401 or 403) return new BillingException(502, "The billing provider is unavailable.", ex);
                if (status == 429) return new BillingException(503, "The billing provider is busy; try again later.", ex);
                if (status is >= 400 and < 500) return new BillingException(refusalStatus, Reason(api), ex);
                return new BillingException(502, "The billing provider failed to process the request.", ex);
            case SdkTimeoutException:
                return new BillingException(504, "The billing provider did not answer in time.", ex);
            default:
                return new BillingException(502, "The billing provider could not be reached.", ex);
        }
    }

    private static string Reason(ApiException api)
    {
        object? error = ((dynamic)api).Error;
        var body = error switch
        {
            RawError raw => (object)raw.ReadAsString(),
            ApiError e => BodyOf(e),
            _ => null
        };
        return body switch
        {
            null => $"HTTP {(int)api.StatusCode}",
            string s => s.Length == 0 ? $"HTTP {(int)api.StatusCode}" : s,
            ErrorListResponse1 l => string.Join("; ", l.Errors),
            var other => JsonSerializer.Serialize(other, other.GetType()),
        };
    }

    private static object? BodyOf(ApiError e)
    {
        switch (e)
        {
            case CreateCustomerError x when x.TryGetCustomerErrorResponse1(out var b): return b;
            case CreateProductCurrencyPricesError x when x.TryGetErrorArrayMapResponse1(out var b): return b;
            case CancelSubscriptionError x when x.TryGetCancelSubscriptionErrorResponse(out var b):
                return b.TryGetErrorListResponse1(out var l) ? l : b.TryGetSingleErrorResponse1(out var s) ? s : null;
            case CreateProductFamilyError x when x.TryGetErrorListResponse1(out var b): return b;
            case CreateProductError x when x.TryGetErrorListResponse1(out var b): return b;
            case CreateSubscriptionError x when x.TryGetErrorListResponse1(out var b): return b;
            case UpdateSubscriptionError x when x.TryGetErrorListResponse1(out var b): return b;
            case PauseSubscriptionError x when x.TryGetErrorListResponse1(out var b): return b;
            case ResumeSubscriptionError x when x.TryGetErrorListResponse1(out var b): return b;
            case ReactivateSubscriptionError x when x.TryGetErrorListResponse1(out var b): return b;
            case MigrateSubscriptionProductError x when x.TryGetErrorListResponse1(out var b): return b;
        }
        return e.TryGetRawError(out var raw) ? raw.ReadAsString() : null;
    }
}
