using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using M = MaxioAdvancedBilling.Models;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// All Maxio calls of the subscription features. Maxio is the system of record: nothing is stored here.
/// </summary>
public sealed class BillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    /// <summary>Every write passes this: the SDK never resends it.</summary>
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Turns _turns;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, Turns turns, ILogger<BillingService> logger)
    {
        _client = client;
        _turns = turns;
        _logger = logger;
    }

    // ------------------------------------------------------------------ plans (1)

    public Task<ListPlansResponse> ListPlans(CancellationToken ct) =>
        Run(false, ct, async t =>
        {
            var (products, truncated) = await WalkProducts(t);
            return new ListPlansResponse(products.Where(Subscribable).Select(ToPlan).ToList(), truncated);
        });

    // ------------------------------------------------------------------ subscribe (2)

    public Task<SubscriptionDto> Subscribe(string identity, string? planHandle, CancellationToken ct) =>
        Run(true, ct, async t =>
        {
            if (string.IsNullOrWhiteSpace(planHandle))
                throw new BillingException(400, "planHandle is required.");
            var handle = planHandle.Trim();

            var plan = await FindPlan(p => Subscribable(p) && string.Equals(p.Handle, handle, StringComparison.Ordinal), t)
                ?? throw new BillingException(404, $"Unknown plan '{handle}'.");

            var site = await ReadSite(t);
            var customerId = await GetOrCreateCustomer(identity, t);

            return await _turns.Take($"subscribe|{identity}|{handle}", async () =>
            {
                // A second request for the same plan while the first subscription is live is a repeat.
                var existing = await FindLiveSubscription(customerId, plan, identity, t);
                if (existing != null) return await ToDto(existing, site, t, existing: true);

                var body = new M.CreateSubscriptionRequest
                {
                    Subscription = new M.CreateSubscription
                    {
                        ProductHandle = handle,
                        CustomerId = customerId,
                        // No card details: collect by invoice / remittance.
                        PaymentCollectionMethod = site.RelationshipInvoicingEnabled == true
                            ? CollectionMethod.Remittance
                            : CollectionMethod.Invoice,
                    }
                };

                M.Subscription? created = null;
                try
                {
                    var response = await _client.Subscriptions.CreateSubscription(
                        new CreateSubscriptionOperationRequest { Body = body }, SendOnce, t);
                    created = response.Subscription;
                }
                catch (SdkConnectionException ex)
                {
                    // The write may have landed: look once more.
                    var landed = await FindLiveSubscription(customerId, plan, identity, t);
                    if (landed == null) throw OutcomeUnknown(ex);
                    created = landed;
                }

                if (created?.Id == null) throw new BillingException(502, "Maxio did not return the new subscription.");
                _logger.LogInformation("Subscription {SubscriptionId} created on plan {Plan}", created.Id, handle);
                return await ToDto(created, site, t);
            }, t);
        });

    // ------------------------------------------------------------------ subscription page (3)

    public Task<SubscriptionDto> GetSubscription(string identity, int subscriptionId, CancellationToken ct) =>
        Run(false, ct, async t =>
        {
            var sub = await LoadOwned(identity, subscriptionId, t);
            return await ToDto(sub, await ReadSite(t), t);
        });

    // ------------------------------------------------------------------ pause / resume / cancel / restart (4, 5)

    public Task<SubscriptionDto> Pause(string identity, int id, CancellationToken ct) =>
        StateMove(identity, id, ct,
            done: s => Is(s.State, SubscriptionState.OnHold),
            write: async t => (await _client.SubscriptionStatus.PauseSubscription(
                new PauseSubscriptionRequest { SubscriptionId = id }, SendOnce, t)).Subscription);

    public Task<SubscriptionDto> Resume(string identity, int id, CancellationToken ct) =>
        StateMove(identity, id, ct,
            done: s => Is(s.State, SubscriptionState.Active, SubscriptionState.Trialing),
            write: async t => (await _client.SubscriptionStatus.ResumeSubscription(
                new ResumeSubscriptionRequest { SubscriptionId = id }, SendOnce, t)).Subscription);

    public Task<SubscriptionDto> Cancel(string identity, int id, CancellationToken ct) =>
        StateMove(identity, id, ct,
            done: s => Is(s.State, SubscriptionState.Canceled),
            write: async t => (await _client.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest
                {
                    SubscriptionId = id,
                    Body = new M.CancellationRequest { Subscription = new M.CancellationOptions() }
                }, SendOnce, t)).Subscription);

    public Task<SubscriptionDto> Restart(string identity, int id, CancellationToken ct) =>
        StateMove(identity, id, ct,
            done: s => Is(s.State, SubscriptionState.Active, SubscriptionState.Trialing) && s.CanceledAt == null,
            write: async t => (await _client.SubscriptionStatus.ReactivateSubscription(
                new ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new M.ReactivateSubscriptionRequest { Resume = true, PreserveBalance = true }
                }, SendOnce, t)).Subscription);

    // ------------------------------------------------------------------ switch (6)

    public Task<SubscriptionDto> Switch(string identity, int id, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "planHandle is required.");
        var handle = planHandle.Trim();

        return Run(true, ct, async t =>
        {
            var plan = await FindPlan(p => Subscribable(p) && string.Equals(p.Handle, handle, StringComparison.Ordinal), t)
                ?? throw new BillingException(404, $"Unknown plan '{handle}'.");

            return await _turns.Take($"sub|{id}", async () =>
            {
                var sub = await LoadOwned(identity, id, t);
                var site = await ReadSite(t);
                if (string.Equals(sub.Product?.Handle, handle, StringComparison.Ordinal))
                    return await ToDto(sub, site, t);

                M.Subscription? updated = null;
                try
                {
                    updated = (await _client.Subscriptions.UpdateSubscription(
                        new UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new M.UpdateSubscriptionRequest
                            {
                                Subscription = new M.UpdateSubscription { ProductHandle = plan.Handle }
                            }
                        }, SendOnce, t)).Subscription;
                }
                catch (SdkConnectionException ex)
                {
                    var after = await ReadSubscription(id, t);
                    if (!string.Equals(after.Product?.Handle, handle, StringComparison.Ordinal)) throw OutcomeUnknown(ex);
                    updated = after;
                }

                // Never report a switch Maxio did not make.
                var proof = await ReadSubscription(id, t);
                if (!string.Equals(proof.Product?.Handle, handle, StringComparison.Ordinal))
                    throw new BillingException(502, "Maxio accepted the request but the subscription is not on the new plan.");
                _logger.LogInformation("Subscription {SubscriptionId} switched to plan {Plan}", id, handle);
                return await ToDto(proof, site, t);
            }, t);
        });
    }

    // ------------------------------------------------------------------ usage (7)

    public Task<UsageResponse> GetUsage(string identity, int id, string? date, CancellationToken ct)
    {
        if (!TryParseDate(date, out var day))
            throw new BillingException(400, "date must be a real calendar date in the form YYYY-MM-DD.");

        return Run(false, ct, async t =>
        {
            await LoadOwned(identity, id, t);

            var components = await _client.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t);
            var metered = components
                .Select(c => c.Component)
                .Where(c => c?.ComponentId != null && c.ArchivedAt == null && c.Kind == ComponentKind.MeteredComponent)
                .ToList();

            var entries = new List<UsageEntryDto>();
            var truncated = false;
            // Midnight boundaries are inclusive; a wide window is read and cut to the picked day below.
            var since = new DateTimeOffset(day.AddDays(-1), TimeSpan.Zero);
            var until = new DateTimeOffset(day.AddDays(2), TimeSpan.Zero);

            foreach (var component in metered)
            {
                var done = false;
                for (var page = 1; page <= MaxPages && !done; page++)
                {
                    var usages = await _client.SubscriptionComponents.ListUsages(
                        new ListUsagesRequest
                        {
                            SubscriptionIdOrReference = id,
                            ComponentId = component!.ComponentId!.Value,
                            SinceDate = since,
                            UntilDate = until,
                            Page = page,
                            PerPage = PageSize,
                        }, cancellationToken: t);

                    foreach (var u in usages.Select(x => x.Usage).Where(x => x != null))
                    {
                        // DateTimeOffset.Date is the date in the offset Maxio answered with: the site's own zone.
                        if (u!.CreatedAt is { } at && at.Date == day.Date)
                        {
                            entries.Add(new UsageEntryDto(u.Id, component.Name ?? component.ComponentHandle ?? "", component.ComponentHandle,
                                QuantityOf(u.Quantity), at, u.Memo));
                        }
                    }

                    if (usages.Count < PageSize) done = true;
                    else if (page == MaxPages) truncated = true;
                }
            }

            return new UsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                entries.Sum(e => e.Quantity), entries, truncated);
        });
    }

    // ------------------------------------------------------------------ staff: plans (8)

    public Task<PlanDto> CreatePlan(CreatePlanRequest request, IReadRepository<CatalogBrand> brands, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            throw new BillingException(400, "name is required.");
        if (request.MonthlyPrice is not { } price || price <= 0)
            throw new BillingException(400, "monthlyPrice must be greater than zero.");
        var cents = price * 100m;
        if (cents != decimal.Truncate(cents) || cents > long.MaxValue)
            throw new BillingException(400, "monthlyPrice must have at most two decimals.");
        if (string.IsNullOrWhiteSpace(request.Brand))
            throw new BillingException(400, "brand is required.");

        return Run(true, ct, async t =>
        {
            // The brand must be one of the shop's catalog brands.
            var brand = (await brands.ListAsync(t))
                .FirstOrDefault(b => string.Equals(b.Brand, request.Brand.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new BillingException(422, $"'{request.Brand}' is not a brand in the catalog.");

            var familyId = await _turns.Take($"brand|{brand.Id}", () => EnsureFamily(brand, t), t);

            var started = DateTimeOffset.UtcNow.AddSeconds(-5);
            var name = request.Name.Trim();
            M.Product? product;
            try
            {
                product = (await _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new M.CreateOrUpdateProductRequest
                    {
                        Product = new M.CreateOrUpdateProduct
                        {
                            Name = name,
                            Description = $"{name} ({brand.Brand})",
                            // Maxio leaves a plan without a handle unless one is sent, and shoppers subscribe by handle.
                            Handle = NewHandle(name),
                            PriceInCents = (long)cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false,
                        }
                    }
                }, SendOnce, t)).Product;
            }
            catch (SdkConnectionException ex)
            {
                var (all, _) = await WalkProducts(t);
                product = all.FirstOrDefault(p => p.Name == name && p.PriceInCents == (long)cents
                    && p.ProductFamily?.Id == familyId && p.CreatedAt >= started);
                if (product == null) throw OutcomeUnknown(ex);
            }

            if (product?.Id == null) throw new BillingException(502, "Maxio did not return the new plan.");
            _logger.LogInformation("Plan {PlanId} created in brand {Brand}", product.Id, brand.Brand);
            return ToPlan(product);
        });
    }

    private async Task<int> EnsureFamily(CatalogBrand brand, CancellationToken t)
    {
        var handle = $"eshop-brand-{brand.Id}";
        async Task<int?> Find()
        {
            var families = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t);
            return families.Select(f => f.ProductFamily)
                .FirstOrDefault(f => f?.Handle == handle && f.ArchivedAt == null)?.Id;
        }

        var found = await Find();
        if (found != null) return found.Value;
        try
        {
            var created = (await _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new M.CreateProductFamilyRequest
                {
                    ProductFamily = new M.CreateProductFamily { Name = brand.Brand, Handle = handle }
                }
            }, SendOnce, t)).ProductFamily?.Id;
            if (created != null) return created.Value;
        }
        catch (SdkConnectionException) { }
        catch (ApiException<CreateProductFamilyError>) { }

        // Lost a race / dropped call: the family either exists now or we cannot say.
        found = await Find();
        return found ?? throw new BillingException(502, "Maxio could not provide the product family for this brand.");
    }

    // ------------------------------------------------------------------ staff: currency price (9)

    public Task<CurrencyPriceDto> SetCurrencyPrice(int planId, CurrencyPriceRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Currency))
            throw new BillingException(400, "currency is required.");
        if (request.Price is not { } price || price <= 0)
            throw new BillingException(400, "price must be greater than zero.");
        var currency = request.Currency.Trim().ToUpperInvariant();

        return Run(true, ct, async t =>
        {
            var plan = await FindPlan(p => p.Id == planId, t)
                ?? throw new BillingException(404, $"Unknown plan {planId}.");
            var pricePointId = plan.DefaultProductPricePointId
                ?? throw new BillingException(502, "The plan has no default price point.");

            var site = await ReadSite(t);
            if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
                throw new BillingException(422, $"{currency} is the shop's own currency; the plan's price is already in it.");

            return await _turns.Take($"price|{planId}|{currency}", async () =>
            {
                var existing = await ReadCurrencyPrice(planId, pricePointId, currency, t);
                if (existing?.Price is { } p0 && (decimal)p0 == price)
                    return new CurrencyPriceDto(planId, currency, price);

                try
                {
                    if (existing?.Id != null)
                    {
                        await _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new M.UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = [new M.UpdateCurrencyPrice { Id = existing.Id.Value, Price = (double)price }]
                            }
                        }, SendOnce, t);
                    }
                    else
                    {
                        // The create record takes a whole number; an exact price is then set with the update.
                        await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new M.CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices =
                                [
                                    new M.CreateProductCurrencyPrice
                                    {
                                        Currency = currency,
                                        Price = (int)decimal.Ceiling(price),
                                        Role = CurrencyPriceRole.Baseline,
                                    }
                                ]
                            }
                        }, SendOnce, t);

                        if (price != decimal.Truncate(price))
                        {
                            var created = await ReadCurrencyPrice(planId, pricePointId, currency, t);
                            if (created?.Id == null) throw new BillingException(502, "Maxio did not store the currency price.");
                            await _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                            {
                                ProductPricePointId = pricePointId,
                                Body = new M.UpdateCurrencyPricesRequest
                                {
                                    CurrencyPrices = [new M.UpdateCurrencyPrice { Id = created.Id.Value, Price = (double)price }]
                                }
                            }, SendOnce, t);
                        }
                    }
                }
                catch (SdkConnectionException ex)
                {
                    var landed = await ReadCurrencyPrice(planId, pricePointId, currency, t);
                    if (landed?.Price is not { } p1 || (decimal)p1 != price) throw OutcomeUnknown(ex);
                }

                // Never report a price Maxio did not store.
                var proof = await ReadCurrencyPrice(planId, pricePointId, currency, t);
                if (proof?.Price is not { } stored || (decimal)stored != price)
                    throw new BillingException(502, "Maxio stored a different price than the one requested.");
                _logger.LogInformation("Plan {PlanId} priced in {Currency}", planId, currency);
                return new CurrencyPriceDto(planId, currency, price);
            }, t);
        });
    }

    private async Task<M.CurrencyPrice?> ReadCurrencyPrice(int productId, int pricePointId, string currency, CancellationToken t)
    {
        var response = await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = productId,
            PricePointId = pricePointId,
            CurrencyPrices = true,
        }, cancellationToken: t);
        return response.PricePoint?.CurrencyPrices?
            .FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
    }

    // ------------------------------------------------------------------ staff: next billing date (10)

    public Task<NextBillingDateResponse> SetNextBillingDate(int id, string? date, CancellationToken ct)
    {
        if (!TryParseDate(date, out var day))
            throw new BillingException(400, "date must be a real calendar date in the form YYYY-MM-DD.");

        return Run(true, ct, async t =>
        {
            return await _turns.Take($"sub|{id}", async () =>
            {
                var sub = await ReadSubscription(id, t);
                if (!Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue,
                        SubscriptionState.Unpaid, SubscriptionState.SoftFailure, SubscriptionState.TrialEnded,
                        SubscriptionState.Assessing))
                    throw new BillingException(409, $"The subscription is {sub.State?.Value ?? "in an unknown state"} and is not billed.");

                var current = NextBilling(sub) ?? throw new BillingException(502, "Maxio did not report the current billing date.");
                // Same time of day (and offset) as the date it replaces.
                var target = new DateTimeOffset(day.Year, day.Month, day.Day,
                    current.Hour, current.Minute, current.Second, current.Offset);
                if (target <= DateTimeOffset.UtcNow)
                    throw new BillingException(400, "date must be in the future.");

                if (SameInstant(current, target)) return new NextBillingDateResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), current);

                try
                {
                    await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new M.UpdateSubscriptionRequest
                        {
                            Subscription = new M.UpdateSubscription { NextBillingAt = target }
                        }
                    }, SendOnce, t);
                }
                catch (SdkConnectionException ex)
                {
                    var landed = NextBilling(await ReadSubscription(id, t));
                    if (landed == null || !SameInstant(landed.Value, target)) throw OutcomeUnknown(ex);
                }

                var proof = NextBilling(await ReadSubscription(id, t));
                if (proof == null || !SameInstant(proof.Value, target))
                    throw new BillingException(502, "Maxio accepted the request but did not move the next billing date.");
                _logger.LogInformation("Subscription {SubscriptionId} next billing moved to {Date}", id, day.ToString("yyyy-MM-dd"));
                return new NextBillingDateResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), proof.Value);
            }, t);
        });
    }

    private static DateTimeOffset? NextBilling(M.Subscription s) => s.NextAssessmentAt ?? s.CurrentPeriodEndsAt;

    private static bool SameInstant(DateTimeOffset a, DateTimeOffset b) => Math.Abs((a - b).TotalSeconds) < 1;

    // ------------------------------------------------------------------ shared pieces

    /// <summary>
    /// A state move (pause, resume, cancel, restart): the subscription already in the state is the answer;
    /// else the write goes out once; after a dropped call the subscription is read once more.
    /// </summary>
    private Task<SubscriptionDto> StateMove(string identity, int id, CancellationToken ct,
        Func<M.Subscription, bool> done, Func<CancellationToken, Task<M.Subscription?>> write) =>
        Run(true, ct, t => _turns.Take($"sub|{id}", async () =>
        {
            var sub = await LoadOwned(identity, id, t);
            var site = await ReadSite(t);
            if (done(sub)) return await ToDto(sub, site, t);

            try
            {
                var result = await write(t);
                _logger.LogInformation("Subscription {SubscriptionId} moved to {State}", id, result?.State?.Value);
                return await ToDto(result ?? await ReadSubscription(id, t), site, t);
            }
            catch (SdkConnectionException ex)
            {
                var after = await ReadSubscription(id, t);
                if (!done(after)) throw OutcomeUnknown(ex);
                return await ToDto(after, site, t);
            }
        }, t));

    private async Task<M.Subscription> ReadSubscription(int id, CancellationToken t) =>
        (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t))
            .Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");

    /// <summary>A shopper only ever reaches their own subscriptions; anyone else's is simply not found.</summary>
    private async Task<M.Subscription> LoadOwned(string identity, int id, CancellationToken t)
    {
        M.Subscription sub;
        try { sub = await ReadSubscription(id, t); }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new BillingException(404, "Subscription not found.");
        }

        if (!string.Equals(sub.Customer?.Reference, identity, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<M.Site> ReadSite(CancellationToken t) =>
        (await _client.Sites.ReadSite(cancellationToken: t)).Site
            ?? throw new BillingException(502, "Maxio returned no site.");

    private async Task<SubscriptionDto> ToDto(M.Subscription sub, M.Site site, CancellationToken t, bool existing = false)
    {
        if (sub.Id == null) throw new BillingException(502, "Maxio returned a subscription without an id.");
        var (paid, due) = await IsPaid(sub, site, t);
        return new SubscriptionDto(sub.Id.Value, sub.State?.Value, sub.Product?.Handle, sub.Product?.Name,
            paid, due, NextBilling(sub), sub.CanceledAt, existing);
    }

    /// <summary>
    /// paid = nothing is owed. Never answers "paid" when the amount owed cannot be determined.
    /// </summary>
    private async Task<(bool Paid, decimal Due)> IsPaid(M.Subscription sub, M.Site site, CancellationToken t)
    {
        if (site.RelationshipInvoicingEnabled == true)
        {
            decimal due = 0m;
            for (var page = 1; page <= MaxPages; page++)
            {
                var invoices = await _client.Invoices.ListInvoices(new ListInvoicesRequest
                {
                    SubscriptionId = sub.Id,
                    Status = InvoiceStatus.Open,
                    Page = page,
                    PerPage = PageSize,
                }, cancellationToken: t);
                var list = invoices.Invoices ?? [];
                foreach (var inv in list)
                    if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) && d > 0)
                        due += d;
                if (due > 0) return (false, due);
                if (list.Count < PageSize) return (true, 0m);
            }
            throw new BillingException(503, "The balance of this subscription could not be fully read; try again.");
        }

        if (sub.BalanceInCents is not { } cents)
            throw new BillingException(502, "Maxio did not report the subscription's balance.");
        return cents > 0 ? (false, cents / 100m) : (true, 0m);
    }

    private async Task<(List<M.Product> Items, bool Truncated)> WalkProducts(CancellationToken t)
    {
        var items = new List<M.Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var list = await _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: t);
            items.AddRange(list.Select(p => p.Product).Where(p => p != null && p.ArchivedAt == null)!);
            if (list.Count < PageSize) return (items, false);
        }
        return (items, true);
    }

    /// <summary>The plans the shop offers are the ones <see cref="WalkProducts"/> returns; a cut walk is never "not found".</summary>
    private async Task<M.Product?> FindPlan(Func<M.Product, bool> match, CancellationToken t)
    {
        var (items, truncated) = await WalkProducts(t);
        var found = items.FirstOrDefault(match);
        if (found == null && truncated)
            throw new BillingException(503, "The plan catalog could not be fully read; try again.");
        return found;
    }

    private async Task<M.Subscription?> FindLiveSubscription(int customerId, M.Product plan, string identity, CancellationToken t)
    {
        for (var page = 1; page <= MaxPages; page++)
        {
            var list = await _client.Subscriptions.ListSubscriptions(new ListSubscriptionsRequest
            {
                CustomerId = customerId,
                Product = plan.Id!.Value,
                Page = page,
                PerPage = PageSize,
            }, cancellationToken: t);

            var match = list.Select(s => s.Subscription).FirstOrDefault(s => s != null
                && string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal)
                && string.Equals(s.Customer?.Reference, identity, StringComparison.Ordinal)
                && !Is(s.State, SubscriptionState.Canceled, SubscriptionState.Expired, SubscriptionState.FailedToCreate));
            if (match != null) return match;
            if (list.Count < PageSize) return null;
        }
        throw new BillingException(503, "The shopper's subscriptions could not be fully read; try again.");
    }

    private Task<int> GetOrCreateCustomer(string identity, CancellationToken t) =>
        _turns.Take($"customer|{identity}", async () =>
        {
            var existing = await FindCustomer(identity, t);
            if (existing != null) return existing.Value;

            var local = identity.Contains('@') ? identity[..identity.IndexOf('@')] : identity;
            if (string.IsNullOrWhiteSpace(local)) local = "shopper";
            try
            {
                var created = (await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new M.CreateCustomerRequest
                    {
                        Customer = new M.CreateCustomer
                        {
                            FirstName = local,
                            LastName = "Shopper",
                            Email = identity.Contains('@') ? identity : $"{identity}@shoppers.invalid",
                            Reference = identity,
                        }
                    }
                }, SendOnce, t)).Customer?.Id;
                if (created != null) return created.Value;
                throw new BillingException(502, "Maxio did not return the new customer.");
            }
            catch (SdkConnectionException ex)
            {
                return await FindCustomer(identity, t) ?? throw OutcomeUnknown(ex);
            }
        }, t);

    private async Task<int?> FindCustomer(string identity, CancellationToken t)
    {
        try
        {
            var customer = (await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = identity }, cancellationToken: t)).Customer;
            return string.Equals(customer?.Reference, identity, StringComparison.Ordinal) ? customer?.Id : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>A shopper can subscribe without card details only to a plan with a handle that does not demand a card.</summary>
    private static bool Subscribable(M.Product p) => !string.IsNullOrWhiteSpace(p.Handle) && p.RequireCreditCard != true;

    private static string NewHandle(string name)
    {
        var slug = new string(name.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : (char)45).ToArray());
        slug = System.Text.RegularExpressions.Regex.Replace(slug, "-+", "-").Trim((char)45);
        if (slug.Length > 40) slug = slug[..40].TrimEnd((char)45);
        return $"{(slug.Length == 0 ? "plan" : slug)}-{Guid.NewGuid():N}"[..Math.Min(60, (slug.Length == 0 ? 4 : slug.Length) + 9)];
    }

    private static PlanDto ToPlan(M.Product p) =>
        new(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", (p.PriceInCents ?? 0) / 100m,
            p.ProductFamily?.Name, p.Interval, p.IntervalUnit?.Value);

    private static bool Is(SubscriptionState? state, params SubscriptionState[] any) =>
        state != null && any.Any(a => state == a);

    private static decimal QuantityOf(M.AnyOf.QuantityAllocationPreviewItem? q)
    {
        if (q == null) return 0m;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0m;
    }

    private static bool TryParseDate(string? value, out DateTime day)
    {
        day = default;
        return !string.IsNullOrWhiteSpace(value)
            && value.Length == 10
            && DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);
    }

    private BillingException OutcomeUnknown(Exception ex) =>
        new(ex is SdkTimeoutException ? 504 : 502,
            "Maxio did not answer, so it is not known whether the change was made. Check the subscription before trying again.", ex);

    // ------------------------------------------------------------------ error boundary

    /// <summary>
    /// One budget and one error ladder for every public operation. A write runs on the budget alone, so a
    /// caller hanging up never cuts it after Maxio may have acted.
    /// </summary>
    private async Task<T> Run<T>(bool write, CancellationToken ct, Func<CancellationToken, Task<T>> work)
    {
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (BillingException) { throw; }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio returned a body that could not be read ({Status})", (int)ex.StatusCode);
            throw new BillingException(ex.StatusCode == HttpStatusCode.NotFound ? 404 : 502,
                "Maxio returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            throw ToBilling(ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio timed out");
            throw new BillingException(504, "Maxio did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(502, "Maxio could not be reached.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or were rejected");
            throw new BillingException(502, "Billing is temporarily unavailable.", ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The request took too long.");
        }
    }

    private BillingException ToBilling(ApiException ex)
    {
        var status = (int)ex.StatusCode;
        var reason = ReasonOf(ex);
        if (status == 401 || status == 403)
        {
            _logger.LogError("Maxio rejected our credentials ({Status})", status);
            return new BillingException(502, "Billing is temporarily unavailable.", ex);
        }
        if (status == 429)
        {
            _logger.LogWarning("Maxio rate limit reached");
            return new BillingException(503, "Billing is busy; try again shortly.", ex);
        }
        if (status is 400 or 404 or 409 or 422)
        {
            _logger.LogWarning("Maxio refused ({Status}): {Reason}", status, reason);
            return new BillingException(status, reason ?? $"Maxio refused the request ({status}).", ex);
        }
        _logger.LogError("Maxio answered {Status}: {Reason}", status, reason);
        return new BillingException(502, "Billing is temporarily unavailable.", ex);
    }

    private static string? ReasonOf(ApiException ex) => ex switch
    {
        ApiException<RawError> e => Trim(e.Error.ReadAsString()),
        ApiException<CreateProductError> e => Typed(e.Error, x => x.TryGetErrorListResponseModel(out var m) ? List(m) : null),
        ApiException<CreateProductFamilyError> e => Typed(e.Error, x => x.TryGetErrorListResponseModel(out var m) ? List(m) : null),
        ApiException<CreateCustomerError> e => Typed(e.Error, x => x.TryGetCustomerErrorResponseModel(out var m) ? Json(m) : null),
        ApiException<CreateSubscriptionError> e => Typed(e.Error, x => x.TryGetErrorListResponseModel(out var m) ? List(m) : null),
        ApiException<UpdateSubscriptionError> e => Typed(e.Error, x => x.TryGetErrorListResponseModel(out var m) ? List(m) : null),
        ApiException<PauseSubscriptionError> e => Typed(e.Error, x => x.TryGetErrorListResponseModel(out var m) ? List(m) : null),
        ApiException<ResumeSubscriptionError> e => Typed(e.Error, x => x.TryGetErrorListResponseModel(out var m) ? List(m) : null),
        ApiException<ReactivateSubscriptionError> e => Typed(e.Error, x => x.TryGetErrorListResponseModel(out var m) ? List(m) : null),
        ApiException<CancelSubscriptionError> e => Typed(e.Error, x =>
            x.TryGetCancelSubscriptionErrorResponse(out var m) ? Json(m) : x.TryGetNoContent(out var _) ? "Subscription not found." : null),
        ApiException<CreateProductCurrencyPricesError> e => Typed(e.Error, x => x.TryGetErrorArrayMapResponseModel(out var m) ? Json(m) : null),
        ApiException<UpdateProductCurrencyPricesError> e => Typed(e.Error, x => x.TryGetErrorArrayMapResponseModel(out var m) ? Json(m) : null),
        _ => null,
    };

    private static string? Typed<TError>(TError error, Func<TError, string?> typed) where TError : ApiError =>
        typed(error) ?? (error.TryGetRawError(out var raw) ? Trim(raw.ReadAsString()) : null);

    private static string List(M.ErrorListResponseModel m) => string.Join("; ", m.Errors);

    private static string Json(object o) => JsonSerializer.Serialize(o, o.GetType());

    private static string? Trim(string? s) => string.IsNullOrWhiteSpace(s) ? null : (s.Length > 500 ? s[..500] : s);
}
