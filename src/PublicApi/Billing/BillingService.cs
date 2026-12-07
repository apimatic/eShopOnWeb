using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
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
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio (the system of record). A plan is a Maxio product; a brand is a
/// Maxio product family (<c>eshop-brand-{CatalogBrand.Id}</c>); the Maxio customer's reference is the JWT username.
/// </summary>
public class BillingService
{
    private const string BrandPrefix = "eshop-brand-";
    private const string PlanPrefix = "eshop-plan-";
    private const int PerPage = 200;
    private const int MaxPages = 25;
    private static readonly TimeSpan ClaimTtl = TimeSpan.FromMinutes(5);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly IAppLogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, CatalogContext db, IAppLogger<BillingService> logger)
    {
        _client = client;
        _db = db;
        _logger = logger;
    }

    // ------------------------------------------------------------------ plans

    public async Task<ListPlansResponse> ListPlansAsync(CancellationToken ct)
    {
        var (products, truncated) = await ListAllProductsAsync(ct);
        var brands = await BrandsAsync(ct);
        return new ListPlansResponse
        {
            Plans = products.Select(p => ToPlan(p, brands)).Where(p => p != null).Select(p => p!).ToList(),
            Truncated = truncated
        };
    }

    public async Task<PlanDto> CreatePlanAsync(CreatePlanRequest request, CancellationToken ct)
    {
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name)) throw new BillingException(400, "name is required");
        if (name.Length > 100) throw new BillingException(400, "name must be at most 100 characters");
        if (request.MonthlyPrice is null) throw new BillingException(400, "monthlyPrice is required");
        var cents = ToCents(request.MonthlyPrice.Value, "monthlyPrice");
        if (request.BrandId is null) throw new BillingException(400, "brandId is required");

        // invariant: the brand must be one of the shop's catalog brands
        var brands = await BrandsAsync(ct);
        if (!brands.TryGetValue(request.BrandId.Value, out var brandName))
            throw new BillingException(400, $"unknown brand {request.BrandId}: not a brand of the catalog");

        var family = await EnsureFamilyAsync(request.BrandId.Value, brandName, ct);

        var existing = await ListFamilyProductsAsync(family.Handle!, ct);
        if (existing.Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) && p.ArchivedAt == null))
            throw new BillingException(409, $"a plan named '{name}' already exists for this brand");

        var handle = $"{PlanPrefix}{request.BrandId}-{Slug(name)}-{Guid.NewGuid().ToString("N")[..8]}";
        var claim = await ClaimAsync($"plan:{request.BrandId}:{name.ToLowerInvariant()}", handle, ct);
        try
        {
            var product = await Settle(
                () => Call<ProductResponse, CreateProductError>(() => _client.Products.CreateProduct(
                    new CreateProductRequest
                    {
                        ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture),
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = name,
                                Handle = handle,
                                Description = name,
                                PriceInCents = cents,
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month
                            }
                        }
                    }, cancellationToken: ct), e => ListMessage(e.TryGetErrorListResponseModel(out var m) ? m : null)),
                () => RereadAsync(() => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct)));
            return ToPlan(product.Product!, brands)!;
        }
        finally
        {
            await ReleaseAsync(claim);
        }
    }

    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, CurrencyPriceRequest request, CancellationToken ct)
    {
        var currency = request.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency)) throw new BillingException(400, "currency is required");
        if (request.Price is null) throw new BillingException(400, "price is required");
        var cents = ToCents(request.Price.Value, "price");

        var brands = await BrandsAsync(ct);
        var product = await VisiblePlanByIdAsync(planId, brands, ct);

        var site = (await CallRaw(() => _client.Sites.ReadSite(cancellationToken: ct))).Site!;
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(400, $"{currency} is the site's primary currency; change the plan price instead");
        if (site.NonPrimaryCurrencies == null || !site.NonPrimaryCurrencies.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(400, site.NonPrimaryCurrencies is { Count: > 0 }
                ? $"currency {currency} is not defined on the billing site (defined: {string.Join(", ", site.NonPrimaryCurrencies)})"
                : "no additional currencies are defined on the billing site");
        if (product.DefaultProductPricePointId is null)
            throw new BillingException(409, "the plan has no default price point");
        var pricePointId = product.DefaultProductPricePointId.Value;

        var claim = await ClaimAsync($"ccy:{planId}:{currency}", currency, ct);
        try
        {
            var current = await ReadCurrencyPricesAsync(planId, pricePointId, ct);
            var existing = current.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));

            Func<Task<CurrencyPricesResponse>> write = existing == null
                ? () => Call<CurrencyPricesResponse, CreateProductCurrencyPricesError>(() => _client.ProductPricePoints.CreateProductCurrencyPrices(
                    new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = new[]
                            {
                                new CreateProductCurrencyPrice { Currency = currency, Price = (int)Math.Floor(cents / 100m), Role = CurrencyPriceRole.Baseline }
                            }
                        }
                    }, cancellationToken: ct), e => MapMessage(e.TryGetErrorArrayMapResponseModel(out var m) ? m : null))
                : () => Call<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                    new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = existing.Id!.Value, Price = (double)(cents / 100m) } }
                        }
                    }, cancellationToken: ct), e => MapMessage(e.TryGetErrorArrayMapResponseModel(out var m) ? m : null));

            await Settle(write, async () =>
            {
                var after = await ReadCurrencyPricesAsync(planId, pricePointId, ct);
                return after.Any(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase))
                    ? new CurrencyPricesResponse { CurrencyPrices = after }
                    : null;
            });

            var final = (await ReadCurrencyPricesAsync(planId, pricePointId, ct))
                .FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase))
                ?? throw new BillingException(502, "the billing system did not confirm the currency price");

            if (existing == null && (decimal)(final.Price ?? 0) != cents / 100m && cents % 100 != 0)
            {
                // the create request carries whole units only: set the exact price with an update
                await Settle(
                    () => Call<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                        new UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = final.Id!.Value, Price = (double)(cents / 100m) } }
                            }
                        }, cancellationToken: ct), e => MapMessage(e.TryGetErrorArrayMapResponseModel(out var m) ? m : null)),
                    async () =>
                    {
                        var after = await ReadCurrencyPricesAsync(planId, pricePointId, ct);
                        return after.Any(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase) && (decimal)(c.Price ?? 0) == cents / 100m)
                            ? new CurrencyPricesResponse { CurrencyPrices = after }
                            : null;
                    });
                final = (await ReadCurrencyPricesAsync(planId, pricePointId, ct))
                    .First(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            }
            if ((decimal)(final.Price ?? 0) != cents / 100m)
                throw new BillingException(502, "the billing system did not store the requested currency price");
            return new CurrencyPriceDto
            {
                PlanId = planId,
                Currency = currency,
                Price = (decimal)(final.Price ?? 0),
                FormattedPrice = final.FormattedPrice
            };
        }
        finally
        {
            await ReleaseAsync(claim);
        }
    }

    // ------------------------------------------------------------ subscriptions

    public async Task<SubscriptionDto> SubscribeAsync(string? username, string? planHandle, CancellationToken ct)
    {
        username = RequireUser(username);
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required");
        planHandle = planHandle.Trim();
        var brands = await BrandsAsync(ct);
        var plan = await VisiblePlanByHandleAsync(planHandle, brands, ct);
        if (!username.Contains('@')) throw new BillingException(400, "the account has no email address, which billing requires");

        var claim = await ClaimAsync($"sub:{username.ToLowerInvariant()}:{plan.Handle}", null, ct);
        try
        {
            var site = (await CallRaw(() => _client.Sites.ReadSite(cancellationToken: ct))).Site!;
            // no card details: an invoice-collected subscription (remittance on Relationship Invoicing sites)
            var collection = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

            var customer = await EnsureCustomerAsync(username, ct);

            var existing = await CallRaw(() => _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customer.Id!.Value }, cancellationToken: ct));
            if (existing.Any(s => s.Subscription?.Product?.Handle == plan.Handle && !IsTerminal(s.Subscription!.State)))
                throw new BillingException(409, "you already have a subscription to this plan");

            var reference = Guid.NewGuid().ToString("N");
            var created = await Settle(
                () => Call<SubscriptionResponse, CreateSubscriptionError>(() => _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customer.Id,
                                PaymentCollectionMethod = collection,
                                Reference = reference
                            }
                        }
                    }, cancellationToken: ct), e => ListMessage(e.TryGetErrorListResponseModel(out var m) ? m : null)),
                () => RereadAsync(() => _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct)));
            return await ToSubscriptionDtoAsync(created.Subscription!, ct);
        }
        finally
        {
            await ReleaseAsync(claim);
        }
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(string? username, int subscriptionId, CancellationToken ct)
    {
        var subscription = await OwnedAsync(RequireUser(username), subscriptionId, ct);
        return await ToSubscriptionDtoAsync(subscription, ct);
    }

    public Task<SubscriptionDto> PauseAsync(string? username, int id, CancellationToken ct) =>
        ChangeStateAsync(username, id, ct,
            check: s => { if (s.State == SubscriptionState.OnHold) throw new BillingException(409, "the subscription is already paused"); if (IsTerminal(s.State)) throw new BillingException(409, "a cancelled subscription cannot be paused"); },
            write: () => Call<SubscriptionResponse, PauseSubscriptionError>(() => _client.SubscriptionStatus.PauseSubscription(
                new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct), e => ListMessage(e.TryGetErrorListResponseModel(out var m) ? m : null)),
            reached: s => s.State == SubscriptionState.OnHold);

    public Task<SubscriptionDto> ResumeAsync(string? username, int id, CancellationToken ct) =>
        ChangeStateAsync(username, id, ct,
            check: s => { if (s.State != SubscriptionState.OnHold) throw new BillingException(409, "only a paused subscription can be resumed"); },
            write: () => Call<SubscriptionResponse, ResumeSubscriptionError>(() => _client.SubscriptionStatus.ResumeSubscription(
                new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct), e => ListMessage(e.TryGetErrorListResponseModel(out var m) ? m : null)),
            reached: s => s.State != SubscriptionState.OnHold);

    public Task<SubscriptionDto> CancelAsync(string? username, int id, CancellationToken ct) =>
        ChangeStateAsync(username, id, ct,
            check: s => { if (IsTerminal(s.State)) throw new BillingException(409, "the subscription is already cancelled"); },
            write: () => Call<SubscriptionResponse, CancelSubscriptionError>(() => _client.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
                e => e.TryGetCancelSubscriptionErrorResponse(out var r) && r.TryGetErrorListResponseModel(out var l) ? ListMessage(l) : null),
            reached: s => s.State == SubscriptionState.Canceled);

    public Task<SubscriptionDto> RestartAsync(string? username, int id, CancellationToken ct) =>
        ChangeStateAsync(username, id, ct,
            check: s => { if (s.State != SubscriptionState.Canceled) throw new BillingException(409, "only a cancelled subscription can be restarted"); },
            write: () => Call<SubscriptionResponse, ReactivateSubscriptionError>(() => _client.SubscriptionStatus.ReactivateSubscription(
                new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: ct), e => ListMessage(e.TryGetErrorListResponseModel(out var m) ? m : null)),
            reached: s => s.State != SubscriptionState.Canceled);

    public async Task<SubscriptionDto> SwitchPlanAsync(string? username, int id, string? planHandle, CancellationToken ct)
    {
        username = RequireUser(username);
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required");
        planHandle = planHandle.Trim();
        var brands = await BrandsAsync(ct);
        var plan = await VisiblePlanByHandleAsync(planHandle, brands, ct);
        var current = await OwnedAsync(username, id, ct);
        if (current.Product?.Handle == plan.Handle)
            throw new BillingException(409, "the subscription is already on this plan");

        var claim = await ClaimAsync($"op:{id}", null, ct);
        try
        {
            // an immediate product change: applies at once, whatever the state
            await Settle(
                () => Call<SubscriptionResponse, UpdateSubscriptionError>(() => _client.Subscriptions.UpdateSubscription(
                    new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
                    }, cancellationToken: ct), e => ListMessage(e.TryGetErrorListResponseModel(out var m) ? m : null)),
                async () =>
                {
                    var s = await RereadAsync(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
                    return s?.Subscription?.Product?.Handle == plan.Handle ? s : null;
                });
            var confirmed = (await CallRaw(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct))).Subscription!;
            if (confirmed.Product?.Handle != plan.Handle)
                throw new BillingException(502, "the billing system did not move the subscription to the new plan");
            return await ToSubscriptionDtoAsync(confirmed, ct);
        }
        finally
        {
            await ReleaseAsync(claim);
        }
    }

    public async Task<UsageResponse> GetUsageAsync(string? username, int id, string? date, CancellationToken ct)
    {
        username = RequireUser(username);
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, formatted yyyy-MM-dd");
        await OwnedAsync(username, id, ct);

        var response = new UsageResponse { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        var components = await CallRaw(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));

        // the site's time zone is not known: ask for a wider window and keep usages whose own local date is the day
        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        foreach (var component in components.Select(c => c.Component).Where(c => c?.ComponentId != null
                     && (c.Kind == ComponentKind.MeteredComponent || c.Kind == ComponentKind.PrepaidUsageComponent)))
        {
            var componentId = component!.ComponentId!.Value;
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) { response.Truncated = true; break; }
                var usages = await CallRaw(() => _client.SubscriptionComponents.ListUsages(
                    new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                        ComponentId = ComponentIdCloneComponentPricePoint.Int(componentId),
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PerPage
                    }, cancellationToken: ct));
                if (usages.Count == 0) break;
                foreach (var u in usages.Select(x => x.Usage).Where(x => x?.CreatedAt != null && DateOnly.FromDateTime(x.CreatedAt.Value.DateTime) == day))
                {
                    string? quantity = null;
                    if (u!.Quantity != null)
                    {
                        if (u.Quantity.TryGetInt(out var qi)) quantity = qi.ToString(CultureInfo.InvariantCulture);
                        else if (u.Quantity.TryGetString(out var qs)) quantity = qs;
                    }
                    response.Usages.Add(new UsageEntryDto
                    {
                        ComponentId = componentId,
                        ComponentName = component.Name,
                        Quantity = quantity,
                        Memo = u.Memo,
                        RecordedAt = u.CreatedAt
                    });
                }
                if (usages.Count < PerPage) break;
            }
        }
        return response;
    }

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, formatted yyyy-MM-dd");
        if (day <= DateOnly.FromDateTime(DateTime.UtcNow))
            throw new BillingException(400, "the next billing date must be in the future");

        var current = await ReadSubscriptionOr404Async(id, ct);
        if (current.State != SubscriptionState.Active && current.State != SubscriptionState.Trialing && current.State != SubscriptionState.PastDue)
            throw new BillingException(409, $"a subscription in state '{current.State?.Value}' is not billed, so it has no next billing date");

        var target = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        var claim = await ClaimAsync($"op:{id}", null, ct);
        try
        {
            await Settle(
                () => Call<SubscriptionResponse, UpdateSubscriptionError>(() => _client.Subscriptions.UpdateSubscription(
                    new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
                    }, cancellationToken: ct), e => ListMessage(e.TryGetErrorListResponseModel(out var m) ? m : null)),
                async () =>
                {
                    var s = await RereadAsync(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
                    return s?.Subscription != null && BillingDate(s.Subscription) == day ? s : null;
                });
            var after = (await CallRaw(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct))).Subscription!;
            if (BillingDate(after) != day)
                throw new BillingException(502, "the billing system did not confirm the new next billing date");
            return await ToSubscriptionDtoAsync(after, ct, includePaid: false);
        }
        finally
        {
            await ReleaseAsync(claim);
        }
    }

    // ---------------------------------------------------------------- helpers

    private static DateOnly? BillingDate(Subscription s)
    {
        var at = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt;
        return at == null ? null : DateOnly.FromDateTime(at.Value.DateTime);
    }

    private async Task<SubscriptionDto> ChangeStateAsync(string? username, int id, CancellationToken ct,
        Action<Subscription> check, Func<Task<SubscriptionResponse>> write, Func<Subscription, bool> reached)
    {
        username = RequireUser(username);
        var current = await OwnedAsync(username, id, ct);
        check(current);

        var claim = await ClaimAsync($"op:{id}", null, ct);
        try
        {
            var response = await Settle(write, async () =>
            {
                var s = await RereadAsync(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
                return s?.Subscription != null && reached(s.Subscription) ? s : null;
            });
            return await ToSubscriptionDtoAsync(response.Subscription!, ct);
        }
        finally
        {
            await ReleaseAsync(claim);
        }
    }

    private static string RequireUser(string? username) =>
        string.IsNullOrWhiteSpace(username) ? throw new BillingException(401, "the token carries no user identity") : username;

    private static bool IsTerminal(SubscriptionState? state) =>
        state == SubscriptionState.Canceled || state == SubscriptionState.Expired || state == SubscriptionState.FailedToCreate;

    private static long ToCents(decimal price, string field)
    {
        if (price < 0) throw new BillingException(400, $"{field} must not be negative");
        if (decimal.Round(price, 2) != price) throw new BillingException(400, $"{field} accepts at most 2 decimals");
        if (price > 10_000_000m) throw new BillingException(400, $"{field} is too large");
        return (long)(price * 100m);
    }


    private static string Slug(string name)
    {
        var chars = name.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) && c < 128 ? c : '-').ToArray();
        var slug = string.Join("-", new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        return slug.Length == 0 ? "plan" : slug[..Math.Min(slug.Length, 40)];
    }

    private async Task<Dictionary<int, string>> BrandsAsync(CancellationToken ct) =>
        await _db.CatalogBrands.AsNoTracking().ToDictionaryAsync(b => b.Id, b => b.Brand, ct);

    private static int? BrandIdOf(Product p)
    {
        var handle = p.ProductFamily?.Handle;
        if (handle != null && handle.StartsWith(BrandPrefix, StringComparison.Ordinal)
            && int.TryParse(handle[BrandPrefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            return id;
        return null;
    }

    private static bool IsVisible(Product p, Dictionary<int, string> brands) =>
        p.ArchivedAt == null && BrandIdOf(p) is { } b && brands.ContainsKey(b);

    private static PlanDto? ToPlan(Product p, Dictionary<int, string> brands)
    {
        if (!IsVisible(p, brands)) return null;
        var brandId = BrandIdOf(p)!.Value;
        return new PlanDto
        {
            Id = p.Id ?? 0,
            Handle = p.Handle ?? string.Empty,
            Name = p.Name ?? string.Empty,
            Description = p.Description,
            MonthlyPrice = (p.PriceInCents ?? 0) / 100m,
            BrandId = brandId,
            Brand = brands[brandId]
        };
    }

    private async Task<(List<Product> Products, bool Truncated)> ListAllProductsAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; ; page++)
        {
            if (page > MaxPages) return (all, true);
            var batch = await CallRaw(() => _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PerPage }, cancellationToken: ct));
            if (batch.Count == 0) break;
            all.AddRange(batch.Select(b => b.Product).Where(p => p != null).Select(p => p!));
            if (batch.Count < PerPage) break;
        }
        return (all, false);
    }

    private async Task<List<Product>> ListFamilyProductsAsync(string familyHandle, CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await Call<IReadOnlyList<ProductResponse>, ListProductsForProductFamilyError>(
                () => _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest { ProductFamilyId = $"handle:{familyHandle}", Page = page, PerPage = PerPage }, cancellationToken: ct),
                e => e.TryGetString(out var s) ? s : null);
            if (batch.Count == 0) break;
            all.AddRange(batch.Select(b => b.Product).Where(p => p != null).Select(p => p!));
            if (batch.Count < PerPage) break;
        }
        return all;
    }

    private async Task<Product> VisiblePlanByHandleAsync(string handle, Dictionary<int, string> brands, CancellationToken ct)
    {
        var (products, _) = await ListAllProductsAsync(ct);
        return products.FirstOrDefault(p => p.Handle == handle && IsVisible(p, brands))
               ?? throw new BillingException(404, $"plan '{handle}' is not offered");
    }

    private async Task<Product> VisiblePlanByIdAsync(int planId, Dictionary<int, string> brands, CancellationToken ct)
    {
        var product = await Missing(() => CallRaw(() => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: ct)), $"plan {planId} not found");
        if (product.Product == null || !IsVisible(product.Product, brands))
            throw new BillingException(404, $"plan {planId} not found");
        return product.Product;
    }

    private async Task<ProductFamily> EnsureFamilyAsync(int brandId, string brandName, CancellationToken ct)
    {
        var handle = BrandPrefix + brandId.ToString(CultureInfo.InvariantCulture);
        async Task<ProductFamily?> Find()
        {
            var families = await CallRaw(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
            return families.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle && f.ArchivedAt == null);
        }
        var found = await Find();
        if (found != null) return found;

        var claim = await ClaimAsync($"family:{brandId}", handle, ct);
        try
        {
            var created = await Settle(
                () => Call<ProductFamilyResponse, CreateProductFamilyError>(() => _client.ProductFamilies.CreateProductFamily(
                    new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName, Handle = handle } }
                    }, cancellationToken: ct), e => ListMessage(e.TryGetErrorListResponseModel(out var m) ? m : null)),
                async () => { var f = await Find(); return f == null ? null : new ProductFamilyResponse { ProductFamily = f }; });
            return created.ProductFamily!;
        }
        finally
        {
            await ReleaseAsync(claim);
        }
    }

    private async Task<Customer> EnsureCustomerAsync(string username, CancellationToken ct)
    {
        async Task<Customer?> Find()
        {
            try
            {
                return (await CallRaw(() => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = username }, cancellationToken: ct))).Customer;
            }
            catch (BillingException e) when (e.StatusCode == 404)
            {
                return null;
            }
        }
        var customer = await Find();
        if (customer?.Id != null) return customer;

        var claim = await ClaimAsync($"cust:{username.ToLowerInvariant()}", null, ct);
        try
        {
            var local = username[..username.IndexOf('@')];
            var created = await Settle(
                () => Call<CustomerResponse, CreateCustomerError>(() => _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = string.IsNullOrWhiteSpace(local) ? username : local,
                                LastName = "-",
                                Email = username,
                                Reference = username
                            }
                        }
                    }, cancellationToken: ct),
                    e => e.TryGetCustomerErrorResponseModel(out _) ? "the billing system rejected the customer details" : null),
                async () => { var c = await Find(); return c == null ? null : new CustomerResponse { Customer = c }; });
            return created.Customer!;
        }
        finally
        {
            await ReleaseAsync(claim);
        }
    }

    private async Task<Subscription> ReadSubscriptionOr404Async(int id, CancellationToken ct) =>
        (await Missing(() => CallRaw(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)),
            $"subscription {id} not found")).Subscription
        ?? throw new BillingException(404, $"subscription {id} not found");

    /// <summary>The caller's own subscription; anyone else's looks like a missing one.</summary>
    private async Task<Subscription> OwnedAsync(string username, int id, CancellationToken ct)
    {
        var s = await ReadSubscriptionOr404Async(id, ct);
        if (!string.Equals(s.Customer?.Reference, username, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(404, $"subscription {id} not found");
        return s;
    }

    private async Task<SubscriptionDto> ToSubscriptionDtoAsync(Subscription s, CancellationToken ct, bool includePaid = true)
    {
        var dto = new SubscriptionDto
        {
            Id = s.Id ?? 0,
            State = s.State?.Value,
            PlanId = s.Product?.Id,
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            NextBillingAt = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
            CanceledAt = s.CanceledAt
        };
        if (includePaid) dto.Paid = await IsPaidAsync(s, ct);
        return dto;
    }

    /// <summary>paid = nothing owed on this subscription: no balance and no open invoice amount due.</summary>
    private async Task<bool> IsPaidAsync(Subscription s, CancellationToken ct)
    {
        if (s.BalanceInCents > 0) return false;
        decimal due = 0;
        for (var page = 1; ; page++)
        {
            if (page > MaxPages) throw new BillingException(502, "could not verify payment status: too many invoices");
            var response = await CallRaw(() => _client.Invoices.ListInvoices(
                new ListInvoicesRequest { SubscriptionId = s.Id, Page = page, PerPage = PerPage }, cancellationToken: ct));
            foreach (var invoice in response.Invoices)
            {
                if (invoice.Status == InvoiceStatus.Open || invoice.Status == InvoiceStatus.Processing || invoice.Status == InvoiceStatus.Pending)
                {
                    if (decimal.TryParse(invoice.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount))
                        due += amount;
                    else if (!string.IsNullOrWhiteSpace(invoice.DueAmount))
                        throw new BillingException(502, "could not verify payment status: unreadable invoice amount");
                }
            }
            if (response.Invoices.Count < PerPage) break;
        }
        return due <= 0;
    }

    private async Task<IReadOnlyList<CurrencyPrice>> ReadCurrencyPricesAsync(int productId, int pricePointId, CancellationToken ct)
    {
        var point = await CallRaw(() => _client.ProductPricePoints.ReadProductPricePoint(
            new ReadProductPricePointRequest
            {
                ProductId = productId,
                PricePointId = pricePointId,
                CurrencyPrices = true
            }, cancellationToken: ct));
        return point.PricePoint?.CurrencyPrices ?? Array.Empty<CurrencyPrice>();
    }

    // ------------------------------------------------------- error translation

    private static string? ListMessage(ErrorListResponseModel? m) => m == null ? null : string.Join("; ", m.Errors);

    private static string? MapMessage(ErrorArrayMapResponseModel? m) =>
        m?.Errors == null ? null : string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}"));

    private async Task<T> Missing<T>(Func<Task<T>> read, string message)
    {
        try { return await read(); }
        catch (BillingException e) when (e.StatusCode == 404) { throw new BillingException(404, message, e); }
    }

    private Task<T> CallRaw<T>(Func<Task<T>> call) => Call<T, RawError>(call, _ => null);

    private async Task<T> Call<T, TError>(Func<Task<T>> call, Func<TError, string?> describe)
    {
        try
        {
            return await call();
        }
        catch (ApiException<TError> ex)
        {
            var detail = describe(ex.Error);
            _logger.LogWarning("Maxio {Method} {Path} refused with {Status}: {Detail}", ex.Method.Method, ex.RequestUri?.AbsolutePath ?? "", (int)ex.StatusCode, detail ?? "");
            throw MapStatus((int)ex.StatusCode, detail, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogWarning("Maxio {Method} {Path} returned an unreadable body ({Status})", ex.Method.Method, ex.RequestUri?.AbsolutePath ?? "", (int)ex.StatusCode);
            if ((int)ex.StatusCode is >= 200 and < 300)
                throw new UnknownOutcomeException(502, "billing system response could not be read", ex);
            throw MapStatus((int)ex.StatusCode, null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning("Maxio call timed out: {Message}", ex.Message);
            throw new UnknownOutcomeException(504, "billing system timed out", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning("Maxio unreachable: {Message}", ex.Message);
            throw new UnknownOutcomeException(502, "billing system unreachable", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogWarning("Maxio credentials unusable: {Message}", ex.Message);
            throw new BillingException(502, "billing system credentials are not usable", ex);
        }
    }

    private static BillingException MapStatus(int status, string? detail, Exception inner)
    {
        switch (status)
        {
            case 401:
            case 403:
                return new BillingException(502, "billing system refused the application's credentials", inner);
            case 429:
                return new BillingException(503, "billing system is rate limiting, try again later", inner);
            case 404:
                return new BillingException(404, detail ?? "not found in the billing system", inner);
            case >= 400 and < 500:
                return new BillingException(status, detail ?? $"the billing system rejected the request ({status})", inner);
            default:
                return new BillingException(502, "billing system error", inner);
        }
    }

    /// <summary>
    /// Runs a write; if its connection failed after Maxio may have acted, re-reads and reports what Maxio holds.
    /// </summary>
    private async Task<T> Settle<T>(Func<Task<T>> write, Func<Task<T?>> reread) where T : class
    {
        try
        {
            return await write();
        }
        catch (UnknownOutcomeException ex)
        {
            T? found = null;
            try { found = await reread(); } catch (BillingException) { }
            if (found != null) return found;
            throw new BillingException(502, "the billing outcome could not be confirmed; check the current state before retrying", ex);
        }
    }

    private async Task<T?> RereadAsync<T>(Func<Task<T>> read) where T : class
    {
        try { return await CallRaw(read); }
        catch (BillingException e) when (e.StatusCode == 404) { return null; }
    }

    // --------------------------------------------------------------- claims

    private async Task<BillingClaim> ClaimAsync(string key, string? reference, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var claim = new BillingClaim { Key = key, CreatedAtUtc = DateTime.UtcNow, Reference = reference };
            _db.BillingClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct);
                return claim;
            }
            catch (Exception ex) when (ex is DbUpdateException || ex is InvalidOperationException || ex is ArgumentException)
            {
                _db.ChangeTracker.Clear();
                var existing = await _db.BillingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
                if (existing != null && DateTime.UtcNow - existing.CreatedAtUtc > ClaimTtl && attempt == 0)
                {
                    // a crashed process left it behind: remove the stale claim and take it again
                    _db.BillingClaims.Remove(new BillingClaim { Key = key });
                    try { await _db.SaveChangesAsync(ct); } catch (DbUpdateException) { }
                    _db.ChangeTracker.Clear();
                    continue;
                }
                throw new DuplicateException("another change to the same billing record is already in progress");
            }
        }
        throw new DuplicateException("another change to the same billing record is already in progress");
    }

    private async Task ReleaseAsync(BillingClaim claim)
    {
        try
        {
            _db.ChangeTracker.Clear();
            _db.BillingClaims.Remove(new BillingClaim { Key = claim.Key });
            await _db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("could not release billing claim {Key}: {Message}", claim.Key, ex.Message);
        }
    }
}
