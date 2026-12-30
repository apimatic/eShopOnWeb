using System;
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
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// All calls to Maxio. Maxio is the system of record; the only link kept is the
/// shopper -> Maxio customer, which is the customer's <c>reference</c> (the JWT user name).
/// </summary>
public sealed class BillingService
{
    private const string FamilyHandle = "eshop-subscriptions";
    private const string BrandPrefix = "Brand: ";
    private const int PerPage = 200;
    private const int MaxPages = 25;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(40);

    /// <summary>Every write passes this so the SDK never resends it.</summary>
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Turns _turns;
    private readonly ILogger<BillingService> _log;

    public BillingService(MaxioAdvancedBillingClient client, Turns turns, ILogger<BillingService> log)
    {
        _client = client;
        _turns = turns;
        _log = log;
    }

    // ------------------------------------------------------------------ plans

    public Task<PlansResponse> ListPlans(CancellationToken ct) => Bounded(false, ct, async c =>
    {
        var (products, truncated) = await AllProducts(c);
        return new PlansResponse(products.Select(ToPlan).ToList(), truncated);
    });

    // -------------------------------------------------------------- subscribe

    public Task<(SubscriptionDto Subscription, bool Created)> Subscribe(string shopper, string email, string? planHandle, CancellationToken ct) =>
        Bounded(true, ct, async c =>
        {
            var handle = RequirePlan(planHandle);
            await RequireOfferedPlan(handle, c);
            return await _turns.Take($"sub:{shopper}:{handle}", async () =>
            {
                var customerId = await EnsureCustomer(shopper, email, c);

                async Task<SubscriptionResponse?> Existing() => await FindHeld(customerId, handle, null, c);

                var held = await Existing();
                if (held != null) return (await ToDto(held.Subscription!, c), false);

                var collection = await CollectionMethodForSite(c);
                var created = await Settle(
                    () => Guard<SubscriptionResponse, CreateSubscriptionError>(() => _client.Subscriptions.CreateSubscription(
                        new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = handle,
                                    CustomerId = customerId,
                                    PaymentCollectionMethod = collection,
                                }
                            }
                        }, SendOnce, c),
                        e => ListReason(e)),
                    Existing, true);
                _log.LogInformation("Subscribed {Shopper} to {Plan}: subscription {Id}", shopper, handle, created.Subscription?.Id);
                return (await ToDto(created.Subscription!, c), true);
            }, c);
        });

    // ------------------------------------------------------------------- read

    public Task<SubscriptionDto> Get(string shopper, int subscriptionId, CancellationToken ct) =>
        Bounded(false, ct, async c => await ToDto(await LoadOwned(shopper, subscriptionId, c), c));

    // ------------------------------------------------------- pause and resume

    public Task<SubscriptionDto> Pause(string shopper, int id, CancellationToken ct) => Bounded(true, ct, async c =>
    {
        var sub = await LoadOwned(shopper, id, c);
        if (sub.State == SubscriptionState.OnHold) return await ToDto(sub, c);
        if (!Live(sub.State)) throw new BillingException(409, $"A subscription that is {sub.State} cannot be paused.");

        var res = await Settle(
            () => Guard<SubscriptionResponse, PauseSubscriptionError>(() => _client.SubscriptionStatus.PauseSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, SendOnce, c),
                e => ListReason(e)),
            async () => Pick(await Read(id, c), s => s.State == SubscriptionState.OnHold), false);
        return await ToDto(res.Subscription!, c);
    });

    public Task<SubscriptionDto> Resume(string shopper, int id, CancellationToken ct) => Bounded(true, ct, async c =>
    {
        var sub = await LoadOwned(shopper, id, c);
        if (sub.State != SubscriptionState.OnHold)
        {
            if (Live(sub.State)) return await ToDto(sub, c);   // already running: the repeat
            throw new BillingException(409, $"A subscription that is {sub.State} cannot be resumed; only a paused one can.");
        }
        var res = await Settle(
            () => Guard<SubscriptionResponse, ResumeSubscriptionError>(() => _client.SubscriptionStatus.ResumeSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, SendOnce, c),
                e => ListReason(e)),
            async () => Pick(await Read(id, c), s => s.State != SubscriptionState.OnHold && Live(s.State)), false);
        return await ToDto(res.Subscription!, c);
    });

    // -------------------------------------------------------- cancel, restart

    public Task<SubscriptionDto> Cancel(string shopper, int id, CancellationToken ct) => Bounded(true, ct, async c =>
    {
        var sub = await LoadOwned(shopper, id, c);
        if (sub.State == SubscriptionState.Canceled) return await ToDto(sub, c);
        if (!Live(sub.State)) throw new BillingException(409, $"A subscription that is {sub.State} cannot be cancelled.");

        var res = await Settle(
            () => Guard<SubscriptionResponse, CancelSubscriptionError>(() => _client.SubscriptionStatus.CancelSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, SendOnce, c),
                e => e.Match(
                    onNoContent: r => "subscription not found",
                    onCancelSubscriptionErrorResponse: m => Json(m),
                    otherwise: r => Raw(r))),
            async () => Pick(await Read(id, c), s => s.State == SubscriptionState.Canceled), false);
        return await ToDto(res.Subscription!, c);
    });

    public Task<SubscriptionDto> Restart(string shopper, int id, CancellationToken ct) => Bounded(true, ct, async c =>
        await _turns.Take($"sub:{shopper}:{id}", async () =>
        {
            var sub = await LoadOwned(shopper, id, c);
            if (Live(sub.State)) return await ToDto(sub, c);   // not cancelled: the repeat
            if (!Restartable(sub.State))
                throw new BillingException(409, $"A subscription that is {sub.State} cannot be restarted.");
            await RequireNoOtherHolder(sub, sub.Product?.Handle, c);
            return await ToDto(await Reactivate(id, c), c);
        }, c));

    // ----------------------------------------------------------------- switch

    public Task<SubscriptionDto> Switch(string shopper, int id, string? planHandle, CancellationToken ct) => Bounded(true, ct, async c =>
    {
        var target = RequirePlan(planHandle);
        await RequireOfferedPlan(target, c);
        return await _turns.Take($"sub:{shopper}:{id}", async () =>
        {
            var sub = await LoadOwned(shopper, id, c);
            var current = sub.Product?.Handle;
            var sameProduct = string.Equals(current, target, StringComparison.Ordinal);
            if (sameProduct && Live(sub.State)) return await ToDto(sub, c);   // already on it: the repeat

            await RequireNoOtherHolder(sub, target, c);
            var state = sub.State;
            if (sameProduct)   // cancelled on the target already: only reactivate
            {
                if (!Restartable(state)) throw new BillingException(409, $"A subscription that is {state} cannot be switched.");
                return await ToDto(await Reactivate(id, c), c);
            }
            if (state == SubscriptionState.Active || state == SubscriptionState.Trialing)
            {
                await Settle(
                    () => Guard<SubscriptionResponse, MigrateSubscriptionProductError>(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = target }
                            }
                        }, SendOnce, c),
                        e => ListReason(e)),
                    async () => Pick(await Read(id, c), s => s.Product?.Handle == target && Live(s.State)), false);
            }
            else if (Restartable(state))
            {
                await Settle(
                    () => Guard<SubscriptionResponse, UpdateSubscriptionError>(() => _client.Subscriptions.UpdateSubscription(
                        new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = target } }
                        }, SendOnce, c),
                        e => ListReason(e)),
                    async () => Pick(await Read(id, c), s => s.Product?.Handle == target), false);
                await Reactivate(id, c);
            }
            else throw new BillingException(409, $"A subscription that is {state} cannot be switched to another plan.");

            var after = await Read(id, c);
            if (after.Subscription?.Product?.Handle != target || !Live(after.Subscription?.State))
                throw new BillingException(502, "The switch did not take effect in the billing system.");
            return await ToDto(after.Subscription!, c);
        }, c);
    });

    // ------------------------------------------------------------------ usage

    public Task<UsageResponse> Usage(string shopper, int id, string? date, CancellationToken ct) => Bounded(false, ct, async c =>
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "Query parameter 'date' is required and must be YYYY-MM-DD.");
        await LoadOwned(shopper, id, c);

        var comps = await Guard(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id },
            null, c));
        var metered = comps.Select(x => x.Component).Where(x => x?.ComponentId != null &&
            (x.Kind == ComponentKind.MeteredComponent || x.Kind == ComponentKind.PrepaidUsageComponent)).ToList();

        var items = new List<UsageItemDto>();
        var truncated = false;
        foreach (var comp in metered)
        {
            var (usages, cut) = await Pages(async page => await Guard(() => _client.SubscriptionComponents.ListUsages(
                new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = comp!.ComponentId!.Value,
                    SinceDate = new DateTimeOffset(day, TimeSpan.Zero),
                    UntilDate = new DateTimeOffset(day.AddDays(1), TimeSpan.Zero),
                    Page = page,
                    PerPage = PerPage,
                }, null, c)), 50);
            truncated |= cut;
            foreach (var u in usages.Select(x => x.Usage))
            {
                if (u == null) continue;
                if (u.CreatedAt is { } at && at.Date != day.Date) continue;   // the day's own calendar date, as stamped
                string? qty = null;
                if (u.Quantity != null)
                    qty = u.Quantity.TryGetString(out var s) ? s : u.Quantity.TryGetInt(out var n) ? n.ToString(CultureInfo.InvariantCulture) : null;
                items.Add(new UsageItemDto(u.Id, u.ComponentId, u.ComponentHandle ?? comp!.ComponentHandle, comp!.Name, qty, u.Memo, u.CreatedAt));
            }
        }
        return new UsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), items, truncated);
    });

    // ------------------------------------------------------------ admin plans

    public Task<(PlanDto Plan, bool Created)> CreatePlan(string? name, decimal? monthlyPrice, string brand, CancellationToken ct) =>
        Bounded(true, ct, async c =>
        {
            if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "Plan name is required.");
            if (monthlyPrice is null || monthlyPrice <= 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
                throw new BillingException(400, "Monthly price must be greater than zero with at most two decimals.");
            var cents = (long)(monthlyPrice.Value * 100m);
            var handle = Slug($"{brand}-{name}");
            var description = BrandPrefix + brand;

            return await _turns.Take($"plan:{handle}", async () =>
            {
                async Task<ProductResponse?> Existing()
                {
                    try
                    {
                        return await Guard(() => _client.Products.ReadProductByHandle(
                            new MaxioAdvancedBilling.Requests.Products.ReadProductByHandleRequest { ApiHandle = handle }, null, c));
                    }
                    catch (BillingException e) when (e.StatusCode == 404) { return null; }
                }
                ProductResponse? Same(ProductResponse? p) => p?.Product is { } x && x.Name == name && x.PriceInCents == cents
                    && x.Description == description && x.Interval == 1 && x.IntervalUnit == IntervalUnit.Month && x.ArchivedAt == null ? p : null;

                var existing = await Existing();
                if (existing != null)
                    return Same(existing) != null
                        ? (ToPlan(existing), false)
                        : throw new BillingException(409, $"A plan with handle '{handle}' already exists with different details.");

                var familyId = await EnsureFamily(c);
                var created = await Settle(
                    () => Guard<ProductResponse, CreateProductError>(() => _client.Products.CreateProduct(
                        new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
                        {
                            ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                            Body = new CreateOrUpdateProductRequest
                            {
                                Product = new CreateOrUpdateProduct
                                {
                                    Name = name!, Handle = handle, Description = description, PriceInCents = cents,
                                    Interval = 1, IntervalUnit = IntervalUnit.Month,
                                }
                            }
                        }, SendOnce, c),
                        e => ListReason(e)),
                    async () => Same(await Existing()), true);
                return (ToPlan(created), true);
            }, c);
        });

    public Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct) =>
        Bounded(true, ct, async c =>
        {
            if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
                throw new BillingException(400, "Currency must be a 3-letter code.");
            if (price is null || price <= 0 || decimal.Round(price.Value, 2) != price)
                throw new BillingException(400, "Price must be greater than zero with at most two decimals.");
            var cur = currency.Trim().ToUpperInvariant();

            ProductResponse product;
            try
            {
                product = await Guard(() => _client.Products.ReadProduct(
                    new MaxioAdvancedBilling.Requests.Products.ReadProductRequest { ProductId = planId }, null, c));
            }
            catch (BillingException e) when (e.StatusCode == 404) { throw new BillingException(404, "Plan not found."); }
            if (product.Product.ArchivedAt != null) throw new BillingException(404, "Plan not found.");
            var pricePointId = product.Product.DefaultProductPricePointId
                ?? throw new BillingException(409, "The plan has no default price point to attach a currency price to.");

            var site = (await Guard(() => _client.Sites.ReadSite(null, c))).Site;
            var allowed = site.NonPrimaryCurrencies ?? new List<string>();
            if (!allowed.Contains(cur, StringComparer.OrdinalIgnoreCase))
                throw new BillingException(400, $"Currency {cur} is not enabled for the site (or is its primary currency). " +
                    $"Enabled: {string.Join(", ", allowed)}.");

            return await _turns.Take($"cur:{planId}:{cur}", async () =>
            {
                async Task<CurrencyPrice?> Current()
                {
                    var pp = await Guard(() => _client.ProductPricePoints.ReadProductPricePoint(
                        new MaxioAdvancedBilling.Requests.ProductPricePoints.ReadProductPricePointRequest
                        {
                            ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true,
                        }, null, c));
                    return pp.PricePoint?.CurrencyPrices?.FirstOrDefault(x => string.Equals(x.Currency, cur, StringComparison.OrdinalIgnoreCase));
                }
                bool Matches(CurrencyPrice? x) => x?.Price is { } p && (decimal)p == price;

                var cp = await Current();
                if (Matches(cp)) return new CurrencyPriceDto(planId, cur, price.Value);

                if (cp?.Id is { } cpId)
                {
                    await UpdatePrice(pricePointId, cpId, price.Value, c);
                }
                else
                {
                    var whole = (int)Math.Round(price.Value, 0, MidpointRounding.AwayFromZero);
                    await SettleVoid(
                        () => Guard<CurrencyPricesResponse, CreateProductCurrencyPricesError>(() => _client.ProductPricePoints.CreateProductCurrencyPrices(
                            new MaxioAdvancedBilling.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                            {
                                ProductPricePointId = pricePointId,
                                Body = new CreateProductCurrencyPricesRequest
                                {
                                    CurrencyPrices = [new CreateProductCurrencyPrice { Currency = cur, Price = whole, Role = CurrencyPriceRole.Baseline }]
                                }
                            }, SendOnce, c),
                            e => e.TryGetErrorArrayMapResponseModel(out var m) ? Json(m) : RawOf(e)),
                        async () => (await Current()) != null, true);
                    cp = await Current();
                    if (!Matches(cp) && cp?.Id is { } newId)
                        await UpdatePrice(pricePointId, newId, price.Value, c);
                }
                if (!Matches(await Current()))
                    throw new BillingException(502, "The currency price was not applied by the billing system (it may follow the site's exchange rate).");
                return new CurrencyPriceDto(planId, cur, price.Value);
            }, c);
        });

    private Task UpdatePrice(int pricePointId, int currencyPriceId, decimal price, CancellationToken c) =>
        SettleVoid(
            () => Guard<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                new MaxioAdvancedBilling.Requests.ProductPricePoints.UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = [new UpdateCurrencyPrice { Id = currencyPriceId, Price = (double)price }]
                    }
                }, SendOnce, c),
                e => e.TryGetErrorArrayMapResponseModel(out var m) ? Json(m) : RawOf(e)),
            async () => false, false);

    // ------------------------------------------------------ next billing date

    public Task<NextBillingDateDto> SetNextBillingDate(int id, string? date, CancellationToken ct) => Bounded(true, ct, async c =>
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "'date' is required and must be YYYY-MM-DD.");
        if (day.Date <= DateTime.UtcNow.Date)
            throw new BillingException(400, "The next billing date must be in the future.");
        SubscriptionResponse sub;
        try { sub = await Read(id, c); }
        catch (BillingException e) when (e.StatusCode == 404) { throw new BillingException(404, "Subscription not found."); }

        bool On(Subscription s) => s.NextAssessmentAt is { } n && n.Date == day.Date;
        var shown = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (sub.Subscription != null && On(sub.Subscription)) return new NextBillingDateDto(id, shown);
        if (!Live(sub.Subscription?.State))
            throw new BillingException(409, $"A subscription that is {sub.Subscription?.State} has no next billing date.");

        await Settle(
            () => Guard<SubscriptionResponse, UpdateSubscriptionError>(() => _client.Subscriptions.UpdateSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest
                    {
                        Subscription = new UpdateSubscription { NextBillingAt = new DateTimeOffset(day.AddHours(12), TimeSpan.Zero) }
                    }
                }, SendOnce, c),
                e => ListReason(e)),
            async () => Pick(await Read(id, c), On), false);
        var after = await Read(id, c);
        if (after.Subscription == null || !On(after.Subscription))
            throw new BillingException(502, "The billing system did not apply the new next billing date.");
        return new NextBillingDateDto(id, shown);
    });

    // ================================================================ helpers

    private static string RequirePlan(string? handle) =>
        string.IsNullOrWhiteSpace(handle) ? throw new BillingException(400, "Plan handle is required.") : handle.Trim();

    private async Task RequireOfferedPlan(string handle, CancellationToken c)
    {
        var (products, truncated) = await AllProducts(c);
        if (products.Any(p => string.Equals(p.Handle, handle, StringComparison.Ordinal))) return;
        if (truncated) throw new BillingException(502, "The plan catalog is too large to verify the plan.");
        throw new BillingException(400, $"Unknown plan '{handle}'.");
    }

    private async Task<(List<Product> Items, bool Truncated)> AllProducts(CancellationToken c)
    {
        var (list, cut) = await Pages(async page => await Guard(() => _client.Products.ListProducts(
            new MaxioAdvancedBilling.Requests.Products.ListProductsRequest { Page = page, PerPage = PerPage }, null, c)), MaxPages);
        return (list.Select(x => x.Product).Where(x => x != null && x.ArchivedAt == null).ToList(), cut);
    }

    private static async Task<(List<T> Items, bool Truncated)> Pages<T>(Func<int, Task<IReadOnlyList<T>>> fetch, int cap)
    {
        var all = new List<T>();
        for (var page = 1; page <= cap; page++)
        {
            var got = await fetch(page);
            all.AddRange(got);
            if (got.Count < PerPage) return (all, false);
        }
        return (all, true);
    }

    private async Task<int> EnsureCustomer(string shopper, string email, CancellationToken c)
    {
        async Task<int?> Find()
        {
            try
            {
                var r = await Guard(() => _client.Customers.ReadCustomerByReference(
                    new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = shopper }, null, c));
                return r.Customer.Id;
            }
            catch (BillingException e) when (e.StatusCode == 404) { return null; }
        }
        var found = await Find();
        if (found != null) return found.Value;

        var local = email.Contains('@') ? email[..email.IndexOf('@')] : email;
        await SettleVoid(
            () => Guard<CustomerResponse, CreateCustomerError>(() => _client.Customers.CreateCustomer(
                new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = email, Reference = shopper }
                    }
                }, SendOnce, c),
                e => e.TryGetCustomerErrorResponseModel(out var m) ? Json(m) : RawOf(e)),
            async () => (await Find()) != null, true);
        return await Find() ?? throw new BillingException(502, "The billing customer could not be created.");
    }

    private async Task<CollectionMethod> CollectionMethodForSite(CancellationToken c)
    {
        var site = (await Guard(() => _client.Sites.ReadSite(null, c))).Site;
        return site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
    }

    private async Task<SubscriptionResponse?> FindHeld(int customerId, string handle, int? exceptId, CancellationToken c)
    {
        var (subs, cut) = await Pages(async page => await Guard(() => _client.Subscriptions.ListSubscriptions(
            new MaxioAdvancedBilling.Requests.Subscriptions.ListSubscriptionsRequest { CustomerId = customerId, Page = page, PerPage = PerPage }, null, c)), MaxPages);
        var match = subs.FirstOrDefault(s => s.Subscription != null && s.Subscription.Id != exceptId
            && s.Subscription.Product?.Handle == handle && Live(s.Subscription.State));
        if (match == null && cut) throw new BillingException(502, "Too many subscriptions to check whether the plan is already held.");
        return match;
    }

    private async Task RequireNoOtherHolder(Subscription sub, string? handle, CancellationToken c)
    {
        if (handle == null || sub.Customer?.Id == null) return;
        var other = await FindHeld(sub.Customer.Id.Value, handle, sub.Id, c);
        if (other != null) throw new BillingException(409, $"You already hold an active subscription to plan '{handle}' (subscription {other.Subscription!.Id}).");
    }

    private async Task<SubscriptionResponse> Read(int id, CancellationToken c) =>
        await Guard(() => _client.Subscriptions.ReadSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, null, c));

    /// <summary>Ownership: another shopper's subscription is answered as not found.</summary>
    private async Task<Subscription> LoadOwned(string shopper, int id, CancellationToken c)
    {
        SubscriptionResponse r;
        try { r = await Read(id, c); }
        catch (BillingException e) when (e.StatusCode == 404) { throw new BillingException(404, "Subscription not found."); }
        var sub = r.Subscription;
        if (sub == null || !string.Equals(sub.Customer?.Reference, shopper, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<Subscription> Reactivate(int id, CancellationToken c)
    {
        var res = await Settle(
            () => Guard<SubscriptionResponse, ReactivateSubscriptionError>(() => _client.SubscriptionStatus.ReactivateSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest { SubscriptionId = id }, SendOnce, c),
                e => ListReason(e)),
            async () => Pick(await Read(id, c), s => Live(s.State)), false);
        return res.Subscription!;
    }

    private async Task<SubscriptionDto> ToDto(Subscription s, CancellationToken c)
    {
        var balance = s.BalanceInCents ?? throw new BillingException(502, "The billing system did not report the subscription balance.");
        var open = await Guard(() => _client.Invoices.ListInvoices(
            new MaxioAdvancedBilling.Requests.Invoices.ListInvoicesRequest { SubscriptionId = s.Id, Status = InvoiceStatus.Open, PerPage = 1 }, null, c));
        var paid = balance == 0 && open.Invoices.Count == 0;
        return new SubscriptionDto(s.Id ?? 0, s.Product?.Handle, s.Product?.Name, s.State?.ToString(), paid, balance,
            s.CurrentPeriodEndsAt, s.NextAssessmentAt, s.CanceledAt);
    }

    private static SubscriptionResponse? Pick(SubscriptionResponse r, Func<Subscription, bool> test) =>
        r.Subscription != null && test(r.Subscription) ? r : null;

    private static bool Live(SubscriptionState? s) =>
        s != null && s != SubscriptionState.Canceled && s != SubscriptionState.Expired && s != SubscriptionState.FailedToCreate;

    private static bool Restartable(SubscriptionState? s) =>
        s == SubscriptionState.Canceled || s == SubscriptionState.Unpaid || s == SubscriptionState.TrialEnded;

    private async Task<int> EnsureFamily(CancellationToken c)
    {
        async Task<int?> Find()
        {
            var list = await Guard(() => _client.ProductFamilies.ListProductFamilies(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), null, c));
            return list.Select(x => x.ProductFamily).FirstOrDefault(f => f?.Handle == FamilyHandle)?.Id;
        }
        var id = await Find();
        if (id != null) return id.Value;
        await SettleVoid(
            () => Guard<ProductFamilyResponse, CreateProductFamilyError>(() => _client.ProductFamilies.CreateProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = "eShop subscriptions", Handle = FamilyHandle }
                    }
                }, SendOnce, c),
                e => e.TryGetErrorListResponseModel(out var m) ? Json(m) : RawOf(e)),
            async () => (await Find()) != null, true);
        return await Find() ?? throw new BillingException(502, "The plan family could not be created.");
    }

    private static PlanDto ToPlan(Product p) => new(p.Id, p.Handle, p.Name, p.PriceInCents,
        p.Description != null && p.Description.StartsWith(BrandPrefix, StringComparison.Ordinal) ? p.Description[BrandPrefix.Length..] : null,
        p.Interval, p.IntervalUnit?.ToString());

    private static PlanDto ToPlan(ProductResponse r) => ToPlan(r.Product);

    private static string Slug(string s)
    {
        var slug = Regex.Replace(s.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return slug.Length == 0 ? "plan" : slug;
    }

    // ------------------------------------------------------------ error plumbing

    private static string Json(object o) => Trim(JsonSerializer.Serialize(o, o.GetType()));
    private static string Raw(RawError r) => Trim(r.ReadAsString());
    private static string RawOf(ApiError e) => e.TryGetRawError(out var r) ? Raw(r) : "rejected by the billing system";
    private static string Trim(string s) => s.Length > 400 ? s[..400] : s;

    /// <summary>Reason for the many operations whose 422 body is an <see cref="ErrorListResponseModel"/>.</summary>
    private static string ListReason(ApiError e)
    {
        var m = e switch
        {
            CreateSubscriptionError x => Try(x.TryGetErrorListResponseModel),
            UpdateSubscriptionError x => Try(x.TryGetErrorListResponseModel),
            PauseSubscriptionError x => Try(x.TryGetErrorListResponseModel),
            ResumeSubscriptionError x => Try(x.TryGetErrorListResponseModel),
            ReactivateSubscriptionError x => Try(x.TryGetErrorListResponseModel),
            MigrateSubscriptionProductError x => Try(x.TryGetErrorListResponseModel),
            CreateProductError x => Try(x.TryGetErrorListResponseModel),
            _ => null,
        };
        return m != null ? Json(m) : RawOf(e);
    }

    private delegate bool Getter(out ErrorListResponseModel? value);
    private static ErrorListResponseModel? Try(Getter g) => g(out var v) ? v : null;

    private static BillingException FromStatus(int status, string reason) => status switch
    {
        401 or 403 => new BillingException(502, "The billing system rejected the application's credentials."),
        429 => new BillingException(503, "The billing system is busy; try again shortly."),
        404 => new BillingException(404, $"Not found in the billing system: {reason}"),
        >= 400 and < 500 => new BillingException(status, $"The billing system refused the request: {reason}"),
        _ => new BillingException(502, $"The billing system failed ({status})."),
    };

    private BillingException Common(SdkException ex)
    {
        _log.LogError(ex, "Maxio call failed");
        return ex switch
        {
            SdkTimeoutException => new BillingException(504, "The billing system did not answer in time.", ex, ambiguous: true),
            SdkConnectionException => new BillingException(502, "The billing system could not be reached.", ex, ambiguous: true),
            ResponseDeserializationException d => new BillingException(502, "The billing system returned a response that could not be processed.", ex,
                ambiguous: (int)d.StatusCode is >= 200 and < 300),
            ApiException a => FromStatus((int)a.StatusCode, "see billing system"),
            _ => new BillingException(502, "The billing system is not available.", ex),
        };
    }

    private async Task<T> Guard<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (ApiException<RawError> ex)
        {
            _log.LogWarning("Maxio answered {Status}: {Reason}", (int)ex.StatusCode, Raw(ex.Error));
            throw FromStatus((int)ex.StatusCode, Raw(ex.Error));
        }
        catch (SdkException ex) { throw Common(ex); }
    }

    private async Task<T> Guard<T, TErr>(Func<Task<T>> call, Func<TErr, string> reason) where TErr : ApiError
    {
        try { return await call(); }
        catch (ApiException<TErr> ex)
        {
            var why = reason(ex.Error);
            _log.LogWarning("Maxio answered {Status}: {Reason}", (int)ex.StatusCode, why);
            throw FromStatus((int)ex.StatusCode, why);
        }
        catch (SdkException ex) { throw Common(ex); }
    }

    /// <summary>
    /// Runs a write once. After a dropped connection or timeout (and, when <paramref name="alsoOn422"/>, a
    /// refusal) the proof read runs once: a match is the success; no match keeps the error.
    /// </summary>
    private async Task<T> Settle<T>(Func<Task<T>> write, Func<Task<T?>> proof, bool alsoOn422) where T : class
    {
        try { return await write(); }
        catch (BillingException e) when (e.Ambiguous || (alsoOn422 && e.StatusCode == 422))
        {
            T? found = null;
            try { found = await proof(); } catch (BillingException) { }
            if (found != null) return found;
            if (e.Ambiguous) throw new BillingException(502, "The outcome of the request is unknown; check before retrying.", e);
            throw;
        }
    }

    /// <summary>Same as <see cref="Settle{T}"/> for a write whose result is not used; the proof says whether it took effect.</summary>
    private async Task SettleVoid<T>(Func<Task<T>> write, Func<Task<bool>> proof, bool alsoOn422)
    {
        try { await write(); }
        catch (BillingException e) when (e.Ambiguous || (alsoOn422 && e.StatusCode == 422))
        {
            var ok = false;
            try { ok = await proof(); } catch (BillingException) { }
            if (ok) return;
            if (e.Ambiguous) throw new BillingException(502, "The outcome of the request is unknown; check before retrying.", e);
            throw;
        }
    }

    /// <summary>The call budget; a write runs on it alone so a hang-up never cuts it after Maxio may have acted.</summary>
    private async Task<T> Bounded<T>(bool write, CancellationToken ct, Func<CancellationToken, Task<T>> body)
    {
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try { return await body(cts.Token); }
        catch (OperationCanceledException) when (write || !ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing operation timed out.", ambiguous: write);
        }
    }
}
