using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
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
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// All calls to Maxio (the billing system of record). A subscription belongs to the shopper whose JWT user name
/// equals the Maxio customer's <c>reference</c>.
/// </summary>
public class MaxioBilling
{
    private const int PER_PAGE = 200;
    private const int MAX_PAGES = 50;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(45);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly ILogger<MaxioBilling> _logger;

    public MaxioBilling(MaxioAdvancedBillingClient client, Converge converge, ILogger<MaxioBilling> logger)
    {
        _client = client;
        _converge = converge;
        _logger = logger;
    }

    // ------------------------------------------------------------------ plans

    public static string BrandFamilyHandle(int brandId) => $"catalog-brand-{brandId}";

    /// <summary>Every non-archived product on the site: the plans a shopper can subscribe to.</summary>
    public Task<PlanListResult> ListPlansAsync(CancellationToken ct) => Bounded(async token =>
    {
        var plans = new List<PlanDto>();
        var truncated = true;
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var items = await Run(() => _client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PER_PAGE }, cancellationToken: token));
            plans.AddRange(items.Select(i => i.Product).Where(p => p is { ArchivedAt: null }).Select(p => ToPlan(p!)));
            if (items.Count < PER_PAGE) { truncated = false; break; }
        }
        return new PlanListResult(plans, truncated);
    }, ct);

    private async Task<Product> RequirePlanAsync(string? handle, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw BillingException.BadRequest("A plan handle is required.");
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var items = await Run(() => _client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PER_PAGE }, cancellationToken: token));
            var hit = items.Select(i => i.Product)
                .FirstOrDefault(p => p is { ArchivedAt: null } && string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
            if (hit != null) return hit;
            if (items.Count < PER_PAGE) break;
        }
        throw BillingException.NotFound($"Plan '{handle}' is not one of the plans offered.");
    }

    private static PlanDto ToPlan(Product p) => new(
        p.Id ?? 0, p.Handle ?? "", p.Name ?? "", (p.PriceInCents ?? 0) / 100m, p.Interval ?? 1,
        p.IntervalUnit?.Value ?? "month", p.ProductFamily?.Name, p.ProductFamily?.Handle, null);

    // ---------------------------------------------------------- subscriptions

    public Task<SubscriptionDto> SubscribeAsync(string user, string email, string? planHandle, CancellationToken ct) =>
        Bounded(async token =>
        {
            var plan = await RequirePlanAsync(planHandle, token);
            var site = (await Run(() => _client.Sites.ReadSite(cancellationToken: token))).Site;
            // Without card details a paid plan needs a non-automatic collection method.
            var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

            var customer = await _converge.Once($"customer:{user}",
                async t =>
                {
                    try
                    {
                        var c = (await _client.Customers.ReadCustomerByReference(
                            new ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: t)).Customer;
                        return c != null && string.Equals(c.Reference, user, StringComparison.Ordinal) ? c : null;
                    }
                    catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
                    catch (SdkException ex) { throw Translate(ex); }
                },
                async t =>
                {
                    var (first, last) = SplitName(user);
                    return (await RunTyped<CustomerResponse, CreateCustomerError>(() => _client.Customers.CreateCustomer(
                        new CreateCustomerOperationRequest
                        {
                            Body = new CreateCustomerRequest
                            {
                                Customer = new CreateCustomer
                                {
                                    FirstName = first, LastName = last, Email = email, Reference = user
                                }
                            }
                        }, NoRetry, t), e => Describe(e.TryGetCustomerErrorResponse1(out var b) ? b?.Errors?.ToString() : null))).Customer!;
                }, token);

            var customerId = customer.Id ?? throw new BillingException(502, "Billing provider returned a customer without an id.");

            var sub = await _converge.Once($"subscribe:{customerId}:{plan.Handle}",
                async t =>
                {
                    var list = await Run(() => _client.Customers.ListCustomerSubscriptions(
                        new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: t));
                    return list.Select(s => s.Subscription).FirstOrDefault(s => s != null
                        && string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal)
                        && !IsFinished(s.State));
                },
                async t => (await RunTyped<SubscriptionResponse, CreateSubscriptionError>(() => _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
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
                    }, NoRetry, t), e => Describe(ListOf(e.TryGetErrorListResponse1(out var b) ? b : null)))).Subscription!, token);

            return await ToDtoAsync(await ReadOwnedAsync(user, sub.Id!.Value, token), token);
        }, ct);

    private static bool IsFinished(SubscriptionState? s) =>
        s == SubscriptionState.Canceled || s == SubscriptionState.Expired || s == SubscriptionState.FailedToCreate;

    public Task<SubscriptionDto> GetAsync(string user, int id, CancellationToken ct) =>
        Bounded(async token => await ToDtoAsync(await ReadOwnedAsync(user, id, token), token), ct);

    public Task<SubscriptionDto> PauseAsync(string user, int id, CancellationToken ct) =>
        Bounded(token => _converge.Turn($"sub:{id}", async () =>
        {
            var sub = await ReadOwnedAsync(user, id, token);
            if (sub.State == SubscriptionState.OnHold) return await ToDtoAsync(sub, token);   // already paused: done
            await RunTyped<SubscriptionResponse, PauseSubscriptionError>(() => _client.SubscriptionStatus.PauseSubscription(
                new PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, token),
                e => Describe(ListOf(e.TryGetErrorListResponse1(out var b) ? b : null)), reread: () => IsState(user, id, SubscriptionState.OnHold, token));
            return await ToDtoAsync(await ReadOwnedAsync(user, id, token), token);
        }, token), ct);

    public Task<SubscriptionDto> ResumeAsync(string user, int id, CancellationToken ct) =>
        Bounded(token => _converge.Turn($"sub:{id}", async () =>
        {
            var sub = await ReadOwnedAsync(user, id, token);
            if (sub.State != SubscriptionState.OnHold)
                throw BillingException.Conflict($"Subscription {id} is not paused (state: {sub.State?.Value}).");
            await RunTyped<SubscriptionResponse, ResumeSubscriptionError>(() => _client.SubscriptionStatus.ResumeSubscription(
                new ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, token),
                e => Describe(ListOf(e.TryGetErrorListResponse1(out var b) ? b : null)), reread: () => IsNotState(user, id, SubscriptionState.OnHold, token));
            return await ToDtoAsync(await ReadOwnedAsync(user, id, token), token);
        }, token), ct);

    public Task<SubscriptionDto> CancelAsync(string user, int id, CancellationToken ct) =>
        Bounded(token => _converge.Turn($"sub:{id}", async () =>
        {
            var sub = await ReadOwnedAsync(user, id, token);
            if (sub.State == SubscriptionState.Canceled) return await ToDtoAsync(sub, token);   // already cancelled: done
            await RunTyped<SubscriptionResponse, CancelSubscriptionError>(() => _client.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest { SubscriptionId = id, Body = new CancellationRequest { Subscription = new CancellationOptions() } }, NoRetry, token),
                e => Describe(e.TryGetCancelSubscriptionErrorResponse(out var b) ? b?.ToString() : null),
                reread: () => IsState(user, id, SubscriptionState.Canceled, token));
            return await ToDtoAsync(await ReadOwnedAsync(user, id, token), token);
        }, token), ct);

    public Task<SubscriptionDto> RestartAsync(string user, int id, CancellationToken ct) =>
        Bounded(token => _converge.Turn($"sub:{id}", async () =>
        {
            var sub = await ReadOwnedAsync(user, id, token);
            if (sub.State != SubscriptionState.Canceled)
                throw BillingException.Conflict($"Subscription {id} is not cancelled (state: {sub.State?.Value}).");
            // preserve_balance: money still owed stays owed after reactivation.
            await RunTyped<SubscriptionResponse, ReactivateSubscriptionError>(() => _client.SubscriptionStatus.ReactivateSubscription(
                new ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
                }, NoRetry, token),
                e => Describe(ListOf(e.TryGetErrorListResponse1(out var b) ? b : null)),
                reread: () => IsNotState(user, id, SubscriptionState.Canceled, token));
            return await ToDtoAsync(await ReadOwnedAsync(user, id, token), token);
        }, token), ct);

    public Task<SubscriptionDto> SwitchAsync(string user, int id, string? planHandle, CancellationToken ct) =>
        Bounded(token => _converge.Turn($"sub:{id}", async () =>
        {
            var plan = await RequirePlanAsync(planHandle, token);
            var sub = await ReadOwnedAsync(user, id, token);
            if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.Ordinal))
                return await ToDtoAsync(sub, token);   // already on that plan: done

            if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing)
            {
                try
                {
                    await Migrate(id, plan.Handle!, preservePeriod: true, token);
                }
                catch (BillingException ex) when (ex.Status is 422 or 400)
                {
                    // Not eligible for a prorated migration: still put the shopper on the new plan.
                    _logger.LogWarning("Prorated migration of subscription {Id} refused ({Reason}); migrating without preserving the period", id, ex.Message);
                    await Migrate(id, plan.Handle!, preservePeriod: false, token);
                }
            }
            else
            {
                await RunTyped<SubscriptionResponse, UpdateSubscriptionError>(() => _client.Subscriptions.UpdateSubscription(
                    new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
                    }, NoRetry, token), e => Describe(ListOf(e.TryGetErrorListResponse1(out var b) ? b : null)));
            }

            var after = await ReadOwnedAsync(user, id, token);
            if (!string.Equals(after.Product?.Handle, plan.Handle, StringComparison.Ordinal))
                throw new BillingException(502, $"Billing provider did not move subscription {id} to plan '{plan.Handle}'.");
            return await ToDtoAsync(after, token);
        }, token), ct);

    private Task<SubscriptionResponse> Migrate(int id, string handle, bool preservePeriod, CancellationToken token) =>
        RunTyped<SubscriptionResponse, MigrateSubscriptionProductError>(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
            new MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = handle, PreservePeriod = preservePeriod }
                }
            }, NoRetry, token), e => Describe(ListOf(e.TryGetErrorListResponse1(out var b) ? b : null)));

    // ------------------------------------------------------------------ usage

    public Task<UsageResult> UsageAsync(string user, int id, DateOnly date, CancellationToken ct) =>
        Bounded(async token =>
        {
            await ReadOwnedAsync(user, id, token);
            var comps = await Run(() => _client.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: token));
            var truncated = false;
            var result = new List<ComponentUsageDto>();
            foreach (var c in comps.Select(x => x.Component).Where(c => c is { ComponentId: not null, ArchivedAt: null }
                                                                         && c.Kind == ComponentKind.MeteredComponent))
            {
                var entries = new List<UsageEntryDto>();
                var done = false;
                for (var page = 1; page <= MAX_PAGES && !done; page++)
                {
                    var usages = await Run(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                        ComponentId = ComponentIdModel.Int(c!.ComponentId!.Value),
                        SinceDate = new DateTimeOffset(date.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), // widened by a day each side: the site's offset decides the boundary, the local-date filter below decides the day
                        UntilDate = new DateTimeOffset(date.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                        Page = page,
                        PerPage = PER_PAGE,
                    }, cancellationToken: token));
                    foreach (var u in usages.Select(x => x.Usage).Where(u => u != null))
                    {
                        // The day is the site's own calendar day: timestamps carry the site's offset.
                        if (u!.CreatedAt is { } at && DateOnly.FromDateTime(at.DateTime) == date)
                            entries.Add(new UsageEntryDto(u.Id, QuantityOf(u.Quantity), u.Memo, at));
                    }
                    if (usages.Count < PER_PAGE) done = true;
                    else if (page == MAX_PAGES) truncated = true;
                }
                result.Add(new ComponentUsageDto(c!.ComponentId!.Value, c.ComponentHandle, c.Name, c.UnitName,
                    entries.Sum(e => e.Quantity), entries));
            }
            return new UsageResult(id, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
        }, ct);

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ------------------------------------------------------------------ admin

    public Task<PlanDto> CreatePlanAsync(string? name, decimal price, int brandId, string brandName, CancellationToken ct) =>
        Bounded(async token =>
        {
            if (string.IsNullOrWhiteSpace(name)) throw BillingException.BadRequest("A plan name is required.");
            if (price < 0 || decimal.Round(price, 2) != price)
                throw BillingException.BadRequest("The monthly price must be a non-negative amount with at most two decimals.");
            var cents = (long)(price * 100m);
            var familyHandle = BrandFamilyHandle(brandId);
            var productHandle = $"{familyHandle}-{Slug(name)}";

            var family = await _converge.Once($"family:{familyHandle}",
                async t =>
                {
                    var list = await Run(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t));
                    return list.Select(f => f.ProductFamily).FirstOrDefault(f => f != null && f.ArchivedAt == null
                        && string.Equals(f.Handle, familyHandle, StringComparison.Ordinal));
                },
                async t => (await RunTyped<ProductFamilyResponse, CreateProductFamilyError>(() => _client.ProductFamilies.CreateProductFamily(
                    new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest
                        {
                            ProductFamily = new CreateProductFamily { Name = brandName, Handle = familyHandle, Description = brandName }
                        }
                    }, NoRetry, t), e => Describe(ListOf(e.TryGetErrorListResponse1(out var b) ? b : null)))).ProductFamily!, token);

            var product = await _converge.Once($"plan:{productHandle}",
                async t => await FindProduct(familyHandle, productHandle, t),
                async t => (await RunTyped<ProductResponse, CreateProductError>(() => _client.Products.CreateProduct(
                    new CreateProductRequest
                    {
                        ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture),
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = name.Trim(), Handle = productHandle, Description = name.Trim(),
                                PriceInCents = cents, Interval = 1, IntervalUnit = IntervalUnit.Month
                            }
                        }
                    }, NoRetry, t), e => Describe(ListOf(e.TryGetErrorListResponse1(out var b) ? b : null)))).Product!, token);

            if (product.PriceInCents != cents)
                throw BillingException.Conflict($"A plan '{name.Trim()}' already exists for this brand with a different price.");
            return ToPlan(product);
        }, ct);

    private async Task<Product?> FindProduct(string familyHandle, string productHandle, CancellationToken t)
    {
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            IReadOnlyList<ProductResponse> items;
            try
            {
                items = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = $"handle:{familyHandle}", Page = page, PerPage = PER_PAGE, IncludeArchived = true
                }, cancellationToken: t);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
            catch (SdkException ex) { throw Translate(ex); }
            var hit = items.Select(i => i.Product).FirstOrDefault(p => p != null && string.Equals(p.Handle, productHandle, StringComparison.Ordinal));
            if (hit != null) return hit;
            if (items.Count < PER_PAGE) break;
        }
        return null;
    }

    public Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string? currency, decimal price, CancellationToken ct) =>
        Bounded(async token =>
        {
            if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
                throw BillingException.BadRequest("currency must be a three-letter ISO currency code.");
            var code = currency.Trim().ToUpperInvariant();
            if (price < 0) throw BillingException.BadRequest("price must not be negative.");

            var product = await RequireOfferedProduct(planId, token);
            var site = (await Run(() => _client.Sites.ReadSite(cancellationToken: token))).Site;
            if (string.Equals(site?.Currency, code, StringComparison.OrdinalIgnoreCase))
                throw BillingException.BadRequest($"{code} is the site's primary currency; the plan's own price is in it.");
            var allowed = site?.NonPrimaryCurrencies ?? new List<string>();
            if (!allowed.Contains(code, StringComparer.OrdinalIgnoreCase))
                throw BillingException.BadRequest($"{code} is not a currency enabled on the billing site.");

            var pricePointId = product.DefaultProductPricePointId
                ?? throw new BillingException(502, "The plan has no default price point.");
            var key = $"currency:{planId}:{code}";
            return await _converge.Turn(key, async () =>
            {
                var point = (await Run(() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                {
                    ProductId = ProductIdModel.Int(planId), PricePointId = PricePointIdModel.Int(pricePointId), CurrencyPrices = true
                }, cancellationToken: token))).PricePoint;
                var existing = point?.CurrencyPrices?.FirstOrDefault(c =>
                    string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);
                if (existing?.Price is { } p && (decimal)p == price) return new CurrencyPriceDto(planId, code, price);

                if (existing?.Id is { } existingId)
                {
                    await RunTyped<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                        new UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = [new UpdateCurrencyPrice { Id = existingId, Price = (double)price }]
                            }
                        }, NoRetry, token), e => Describe(e.TryGetErrorArrayMapResponse1(out var b) ? b?.Errors?.ToString() : null));
                }
                else
                {
                    await RunTyped<CurrencyPricesResponse, CreateProductCurrencyPricesError>(() => _client.ProductPricePoints.CreateProductCurrencyPrices(
                        new CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = [new CreateProductCurrencyPrice { Currency = code, Price = (int)Math.Floor(price), Role = CurrencyPriceRole.Baseline }]
                            }
                        }, NoRetry, token), e => Describe(e.TryGetErrorArrayMapResponse1(out var b) ? b?.Errors?.ToString() : null),
                        reread: async () => (await ReadCurrency(pricePointId, planId, code, token))?.Price is { } rp && (decimal)rp == price);
                }
                var stored = await ReadCurrency(pricePointId, planId, code, token);
                if (stored?.Id is { } storedId && (stored.Price is not { } now || (decimal)now != price))
                {
                    // Create takes a whole number; settle the exact amount with an update.
                    await RunTyped<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                        new UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = [new UpdateCurrencyPrice { Id = storedId, Price = (double)price }]
                            }
                        }, NoRetry, token), e => Describe(e.TryGetErrorArrayMapResponse1(out var b) ? b?.Errors?.ToString() : null));
                    stored = await ReadCurrency(pricePointId, planId, code, token);
                }
                return new CurrencyPriceDto(planId, code, stored?.Price is { } sp ? (decimal)sp : price);
            }, token);
        }, ct);

    private async Task<CurrencyPrice?> ReadCurrency(int pricePointId, int planId, string code, CancellationToken token)
    {
        var point = (await Run(() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = ProductIdModel.Int(planId), PricePointId = PricePointIdModel.Int(pricePointId), CurrencyPrices = true
        }, cancellationToken: token))).PricePoint;
        return point?.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);
    }

    private async Task<Product> RequireOfferedProduct(int planId, CancellationToken token)
    {
        Product? product;
        try { product = (await _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: token)).Product; }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { product = null; }
        catch (SdkException ex) { throw Translate(ex); }
        if (product == null || product.ArchivedAt != null)
            throw BillingException.NotFound($"Plan {planId} does not exist.");
        return product;
    }

    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, DateOnly date, CancellationToken ct) =>
        Bounded(token => _converge.Turn($"sub:{id}", async () =>
        {
            var sub = await ReadAnyAsync(id, token);
            if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
                throw BillingException.Conflict($"Subscription {id} is {sub.State?.Value}; only an active or trialing subscription has a next billing date to set.");
            var offset = (sub.CurrentPeriodEndsAt ?? sub.NextAssessmentAt)?.Offset ?? TimeSpan.Zero;
            var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
            if (date <= today) throw BillingException.BadRequest("The next billing date must be a future date.");

            if (sub.CurrentPeriodEndsAt is { } current && DateOnly.FromDateTime(current.DateTime) == date)
                return await ToDtoAsync(sub, token);   // already billed on that date: done

            var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), offset);
            await RunTyped<SubscriptionResponse, UpdateSubscriptionError>(() => _client.Subscriptions.UpdateSubscription(
                new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
                }, NoRetry, token), e => Describe(ListOf(e.TryGetErrorListResponse1(out var b) ? b : null)));
            var after = await ReadAnyAsync(id, token);
            return await ToDtoAsync(after, token);
        }, token), ct);

    // ---------------------------------------------------------------- helpers

    private async Task<Subscription> ReadAnyAsync(int id, CancellationToken token)
    {
        try
        {
            return (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: token)).Subscription
                ?? throw BillingException.NotFound($"Subscription {id} does not exist.");
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw BillingException.NotFound($"Subscription {id} does not exist.");
        }
        catch (SdkException ex) { throw Translate(ex); }
    }

    private async Task<Subscription> ReadOwnedAsync(string user, int id, CancellationToken token)
    {
        var sub = await ReadAnyAsync(id, token);
        // Not the shopper's: answer exactly as for a subscription that does not exist.
        if (!string.Equals(sub.Customer?.Reference, user, StringComparison.Ordinal))
            throw BillingException.NotFound($"Subscription {id} does not exist.");
        return sub;
    }

    private async Task<bool> IsState(string user, int id, SubscriptionState state, CancellationToken token) =>
        (await ReadOwnedAsync(user, id, token)).State == state;

    private async Task<bool> IsNotState(string user, int id, SubscriptionState state, CancellationToken token) =>
        (await ReadOwnedAsync(user, id, token)).State != state;

    private async Task<SubscriptionDto> ToDtoAsync(Subscription s, CancellationToken token)
    {
        var paid = await IsPaidAsync(s, token);
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value ?? "unknown", paid, s.Product?.Handle, s.Product?.Name, s.Product?.Id,
            s.PaymentCollectionMethod?.Value, s.BalanceInCents, s.CurrentPeriodEndsAt, s.NextAssessmentAt, s.CancelAtEndOfPeriod);
    }

    /// <summary>paid = nothing is owed: a known balance of zero or less and no invoice with an amount still due.</summary>
    private async Task<bool> IsPaidAsync(Subscription s, CancellationToken token)
    {
        if (s.BalanceInCents is not { } balance || balance > 0) return false;   // unknown is not "nothing owed"
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var res = await Run(() => _client.Invoices.ListInvoices(
                new ListInvoicesRequest { SubscriptionId = s.Id, Page = page, PerPage = PER_PAGE }, cancellationToken: token));
            foreach (var inv in res.Invoices)
            {
                var live = inv.Status == InvoiceStatus.Open || inv.Status == InvoiceStatus.Pending || inv.Status == InvoiceStatus.Processing;
                if (live && decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return false;
            }
            if (res.Invoices.Count < PER_PAGE) return true;
        }
        return false;   // cannot prove nothing is owed
    }

    private static (string First, string Last) SplitName(string user)
    {
        var local = user.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        var first = parts.Length > 0 ? parts[0] : local;
        var last = parts.Length > 1 ? string.Join(' ', parts.Skip(1)) : "Shopper";
        return (first.Length > 0 ? first : "Shopper", last);
    }

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
            sb.Append(char.IsAsciiLetterOrDigit(ch) ? ch : '-');
        return Regex.Replace(sb.ToString(), "-+", "-").Trim('-');
    }

    private static string? ListOf(ErrorListResponse1? e) => e == null ? null : string.Join("; ", e.Errors);
    private static string? Describe(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    // ------------------------------------------------------- error boundary

    private static async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        try { return await call(cts.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing provider did not answer in time.");
        }
    }

    private Task<T> Run<T>(Func<Task<T>> call) => RunTyped<T, ApiError>(call, _ => null);

    /// <summary>
    /// Runs one SDK call and turns every failure kind into a <see cref="BillingException"/>. <paramref name="reread"/>
    /// settles a write whose answer was lost (timeout, dropped connection, refusal): when the provider's record already
    /// shows the intended state the write succeeded.
    /// </summary>
    private async Task<T> RunTyped<T, TError>(Func<Task<T>> call, Func<TError, string?> describe, Func<Task<bool>>? reread = null)
        where TError : ApiError
    {
        try
        {
            return await call();
        }
        catch (ApiException<TError> ex) when (typeof(TError) != typeof(ApiError))
        {
            if (reread != null && await SafeReread(reread)) return default!;
            throw FromStatus(ex.StatusCode, describe(ex.Error), ex);
        }
        catch (ApiException<RawError> ex)
        {
            if (reread != null && await SafeReread(reread)) return default!;
            throw FromStatus(ex.StatusCode, Trim(ex.Error.ReadAsString()), ex);
        }
        catch (SdkException ex) when (reread != null && ex is SdkConnectionException or ResponseDeserializationException)
        {
            if (await SafeReread(reread)) return default!;
            throw Translate(ex);
        }
        catch (SdkException ex)
        {
            throw Translate(ex);
        }
    }

    private static async Task<bool> SafeReread(Func<Task<bool>> reread)
    {
        try { return await reread(); } catch { return false; }
    }

    private static string? Trim(string? s) => s is { Length: > 400 } ? s[..400] : s;

    private BillingException Translate(SdkException ex)
    {
        _logger.LogError(ex, "Maxio call failed: {Message}", ex.Message);
        return ex switch
        {
            SdkTimeoutException => new BillingException(504, "The billing provider did not answer in time.", ex),
            SdkConnectionException => new BillingException(502, "The billing provider is unreachable.", ex),
            ApiException api => FromStatus(api.StatusCode, null, ex),
            AuthSchemeException => new BillingException(502, "The billing provider credentials are not usable.", ex),
            _ => new BillingException(502, "The billing provider failed.", ex),
        };
    }

    private BillingException FromStatus(HttpStatusCode status, string? reason, Exception ex)
    {
        var code = (int)status;
        _logger.LogWarning("Maxio answered {Status}: {Reason}", code, reason);
        return code switch
        {
            401 or 403 => new BillingException(502, "The billing provider refused this application's credentials.", ex),
            429 => new BillingException(503, "The billing provider is temporarily unavailable; retry shortly.", ex),
            404 => new BillingException(404, reason ?? "The billing provider has no such record.", ex),
            >= 400 and < 500 => new BillingException(code == 422 ? 422 : 409, reason ?? "The billing provider rejected the request.", ex),
            _ => new BillingException(502, "The billing provider failed.", ex),
        };
    }
}
