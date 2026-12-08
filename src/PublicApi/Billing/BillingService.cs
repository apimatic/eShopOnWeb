using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Text;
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
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using ApiProduct = MaxioAdvancedBilling.Models.Product;
using ApiSubscription = MaxioAdvancedBilling.Models.Subscription;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio (the billing system of record).
/// Every public method runs under one overall budget and reports refusals as <see cref="BillingException"/>.
/// </summary>
public class BillingService
{
    private const int PAGE_SIZE = 200;
    private const int MAX_PAGES = 25;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(10);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, CatalogContext db, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<BillingService> logger)
    {
        _client = client;
        _db = db;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- identity

    /// <summary>The shopper's customer reference in Maxio: the JWT name, normalised like Identity does.</summary>
    public static string CustomerReference(ClaimsPrincipal user)
    {
        var name = user.FindFirst(ClaimTypes.Name)?.Value;
        if (string.IsNullOrWhiteSpace(name))
            throw new BillingException(401, "The token carries no user name.");
        return name.Trim().ToUpperInvariant();
    }

    // ---------------------------------------------------------------- 1. plans

    public Task<(List<PlanDto> Plans, bool Truncated)> ListPlansAsync(CancellationToken ct) =>
        Run(ct, async token =>
        {
            var (products, truncated) = await ListOfferedProductsAsync(token);
            var brandNames = await BrandNamesAsync(token);
            return (products.Select(p => ToPlan(p, brandNames)).ToList(), truncated);
        });

    // ---------------------------------------------------------------- 2. subscribe

    public Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal user, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "planHandle is required.");
        planHandle = planHandle.Trim();
        var reference = CustomerReference(user);

        return Run(ct, async token =>
        {
            var product = await RequireOfferedProductAsync(planHandle, token);
            var handle = product.Handle!;

            // claim -> SDK call -> record the result
            var claimKey = $"sub:{reference}:{handle}";
            await AcquireClaimAsync(claimKey, "You already have a subscription to this plan, or a request for it is in progress.",
                async (claim, t) =>
                {
                    if (claim.ResultId is long subId)
                    {
                        var existing = await TryReadSubscriptionAsync((int)subId, t);
                        return existing is not null && IsLive(existing);
                    }
                    return await FindLiveSubscriptionAsync(reference, handle, t) is not null;
                }, token);

            try
            {
                var site = await Sdk(() => _client.Sites.ReadSite(cancellationToken: token));
                // No card is taken: invoice / remittance collection, never automatic.
                var method = site.Site?.RelationshipInvoicingEnabled == true
                    ? CollectionMethod.Remittance
                    : CollectionMethod.Invoice;

                var create = new CreateSubscription { ProductHandle = handle, PaymentCollectionMethod = method };
                var customer = await TryReadCustomerAsync(reference, token);
                if (customer?.Id is int customerId)
                {
                    create = create with { CustomerId = customerId };
                }
                else
                {
                    var (first, last, email) = await CustomerNamesAsync(user);
                    create = create with
                    {
                        CustomerAttributes = new CustomerAttributes { FirstName = first, LastName = last, Email = email, Reference = reference },
                    };
                }

                var response = await Sdk(
                    () => _client.Subscriptions.CreateSubscription(
                        new CreateSubscriptionOperationRequest { Body = new CreateSubscriptionRequest { Subscription = create } },
                        cancellationToken: token),
                    (CreateSubscriptionError e) => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null);

                var sub = response.Subscription
                    ?? throw new BillingException(502, "Billing answered without a subscription.", ambiguous: true);
                await CompleteClaimAsync(claimKey, sub.Id, token);
                return ToDto(sub);
            }
            catch (BillingException ex) when (ex.Ambiguous)
            {
                // The write may have landed: settle it by looking the subscription up by customer reference + plan.
                try
                {
                    var found = await FindLiveSubscriptionAsync(reference, handle, CancellationToken.None);
                    if (found is not null)
                    {
                        await CompleteClaimAsync(claimKey, found.Id, CancellationToken.None);
                        return ToDto(found);
                    }
                    await ReleaseClaimAsync(claimKey);
                }
                catch (BillingException settle)
                {
                    // Still unknown: the claim stays Pending and the next request for this plan settles it.
                    _logger.LogError(settle, "Subscribe outcome unknown for {Key}", claimKey);
                }
                throw;
            }
            catch
            {
                await ReleaseClaimAsync(claimKey);
                throw;
            }
        });
    }

    // ---------------------------------------------------------------- 3. read

    public Task<SubscriptionDto> GetSubscriptionAsync(ClaimsPrincipal user, int subscriptionId, CancellationToken ct) =>
        Run(ct, async token => ToDto(await ReadOwnedAsync(user, subscriptionId, token)));

    // ---------------------------------------------------------------- 4/5. status changes

    public Task<SubscriptionDto> PauseAsync(ClaimsPrincipal user, int id, CancellationToken ct) =>
        Run(ct, async token =>
        {
            var sub = await ReadOwnedAsync(user, id, token);
            if (sub.State == SubscriptionState.OnHold)
                throw new BillingException(409, "The subscription is already paused.");
            if (!IsLive(sub))
                throw new BillingException(409, $"A subscription in state '{sub.State}' cannot be paused.");
            var updated = await Mutate(id,
                () => Sdk(() => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: token),
                    (PauseSubscriptionError e) => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null),
                s => s.State == SubscriptionState.OnHold);
            return ToDto(updated);
        });

    public Task<SubscriptionDto> ResumeAsync(ClaimsPrincipal user, int id, CancellationToken ct) =>
        Run(ct, async token =>
        {
            var sub = await ReadOwnedAsync(user, id, token);
            if (sub.State != SubscriptionState.OnHold)
                throw new BillingException(409, $"Only a paused subscription can be resumed; this one is '{sub.State}'.");
            var updated = await Mutate(id,
                () => Sdk(() => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: token),
                    (ResumeSubscriptionError e) => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null),
                s => s.State != SubscriptionState.OnHold);
            return ToDto(updated);
        });

    public Task<SubscriptionDto> CancelAsync(ClaimsPrincipal user, int id, CancellationToken ct) =>
        Run(ct, async token =>
        {
            var sub = await ReadOwnedAsync(user, id, token);
            if (sub.State == SubscriptionState.Canceled)
                throw new BillingException(409, "The subscription is already cancelled.");
            if (!IsLive(sub))
                throw new BillingException(409, $"A subscription in state '{sub.State}' cannot be cancelled.");
            var updated = await Mutate(id,
                () => Sdk(() => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: token)),
                s => s.State == SubscriptionState.Canceled);
            return ToDto(updated);
        });

    public Task<SubscriptionDto> RestartAsync(ClaimsPrincipal user, int id, CancellationToken ct) =>
        Run(ct, async token =>
        {
            var sub = await ReadOwnedAsync(user, id, token);
            if (sub.State != SubscriptionState.Canceled)
                throw new BillingException(409, $"Only a cancelled subscription can be restarted; this one is '{sub.State}'.");
            var updated = await Mutate(id,
                () => Sdk(() => _client.SubscriptionStatus.ReactivateSubscription(
                        new ReactivateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            // Do not silently forgive what the shopper owed when they cancelled.
                            Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
                        }, cancellationToken: token),
                    (ReactivateSubscriptionError e) => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null),
                s => s.State != SubscriptionState.Canceled);
            return ToDto(updated);
        });

    // ---------------------------------------------------------------- 6. switch

    public Task<SubscriptionDto> SwitchPlanAsync(ClaimsPrincipal user, int id, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "planHandle is required.");
        planHandle = planHandle.Trim();

        return Run(ct, async token =>
        {
            var sub = await ReadOwnedAsync(user, id, token);
            var target = await RequireOfferedProductAsync(planHandle, token);
            if (string.Equals(sub.Product?.Handle, target.Handle, StringComparison.OrdinalIgnoreCase))
                throw new BillingException(409, "The subscription is already on that plan.");

            bool onTarget(ApiSubscription s) => string.Equals(s.Product?.Handle, target.Handle, StringComparison.OrdinalIgnoreCase);

            if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing)
            {
                try
                {
                    var migrated = await Mutate(id, () => Sdk(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                            new MigrateSubscriptionProductRequest
                            {
                                SubscriptionId = id,
                                Body = new SubscriptionProductMigrationRequest
                                {
                                    Migration = new SubscriptionProductMigration { ProductHandle = target.Handle, PreservePeriod = true },
                                },
                            }, cancellationToken: token),
                        (MigrateSubscriptionProductError e) => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null),
                        onTarget);
                    return ToDto(migrated);
                }
                catch (BillingException ex) when (ex.StatusCode == 422)
                {
                    _logger.LogInformation("Prorated migration refused ({Reason}); changing plan through the subscription update.", ex.Message);
                }
            }

            // Any other state (including cancelled): an immediate product change that leaves the state as it is.
            var updated = await Mutate(id, () => Sdk(() => _client.Subscriptions.UpdateSubscription(
                    new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = target.Handle } },
                    }, cancellationToken: token),
                (UpdateSubscriptionError e) => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null),
                onTarget);
            return ToDto(updated);
        });
    }

    // ---------------------------------------------------------------- 7. usage

    public Task<SubscriptionUsageResponse> GetUsageAsync(ClaimsPrincipal user, int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must be a real calendar date formatted YYYY-MM-DD.");

        return Run(ct, async token =>
        {
            await ReadOwnedAsync(user, id, token);
            var components = await Sdk(() => _client.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: token));

            var response = new SubscriptionUsageResponse { Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
            // since_date / until_date are each midnight of their date, in a zone the response does not state, while
            // created_at carries the site's offset. Ask for a day either side so the window covers day D in any zone,
            // then keep only the usages whose created_at calendar day (in its own offset) is D.
            var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

            foreach (var wrapper in components)
            {
                var c = wrapper.Component;
                if (c?.ComponentId is not int componentId || c.Kind != ComponentKind.MeteredComponent)
                    continue;

                var dto = new ComponentUsageDto { ComponentId = componentId, ComponentHandle = c.ComponentHandle, Name = c.Name, UnitName = c.UnitName };
                for (var page = 1; ; page++)
                {
                    if (page > MAX_PAGES) { dto.Truncated = true; response.Truncated = true; break; }
                    var batch = await Sdk(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                        ComponentId = ComponentIdModel.Int(componentId),
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PAGE_SIZE,
                    }, cancellationToken: token));

                    foreach (var u in batch)
                    {
                        var usage = u.Usage;
                        if (usage?.CreatedAt is not DateTimeOffset createdAt) continue;
                        // created_at carries the site's offset: the calendar day is the one it shows.
                        if (DateOnly.FromDateTime(createdAt.DateTime) != day) continue;
                        var qty = ReadQuantity(usage.Quantity);
                        dto.Usages.Add(new UsageEntryDto { Id = usage.Id, Quantity = qty, Memo = usage.Memo, CreatedAt = createdAt });
                        dto.TotalQuantity += qty;
                    }
                    if (batch.Count < PAGE_SIZE) break;
                }
                response.Components.Add(dto);
            }
            return response;
        });
    }

    // ---------------------------------------------------------------- 8. plans (staff)

    public Task<PlanDto> CreatePlanAsync(CreatePlanRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            throw new BillingException(400, "name is required.");
        if (request.MonthlyPrice <= 0 || decimal.Round(request.MonthlyPrice, 2) != request.MonthlyPrice)
            throw new BillingException(400, "monthlyPrice must be positive with at most two decimals.");

        return Run(ct, async token =>
        {
            var brand = await ResolveBrandAsync(request, token);
            var name = request.Name.Trim();
            var handle = Slug(brand) + "-" + Slug(name);
            var cents = (long)(request.MonthlyPrice * 100m);

            var claimKey = $"plan:{brand.ToLowerInvariant()}:{name.ToLowerInvariant()}";
            await AcquireClaimAsync(claimKey, "A plan with that name already exists for the brand.",
                async (claim, t) => (await ListOfferedProductsAsync(t)).Products.Any(p => string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase)),
                token);
            try
            {
                var familyId = await EnsureProductFamilyAsync(brand, token);
                ApiProduct? product;
                try
                {
                    var created = await Sdk(() => _client.Products.CreateProduct(new CreateProductRequest
                        {
                            ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                            Body = new CreateOrUpdateProductRequest
                            {
                                Product = new CreateOrUpdateProduct
                                {
                                    Name = name,
                                    Handle = handle,
                                    Description = name,
                                    PriceInCents = cents,
                                    Interval = 1,
                                    IntervalUnit = IntervalUnit.Month,
                                },
                            },
                        }, cancellationToken: token),
                        (CreateProductError e) => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null);
                    product = created.Product;
                }
                catch (BillingException ex) when (ex.Ambiguous)
                {
                    // The write may have landed: look the plan up by the handle we chose.
                    product = (await ListOfferedProductsAsync(CancellationToken.None)).Products
                        .FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase));
                    if (product is null) throw;
                }
                if (product?.Id is not int productId)
                    throw new BillingException(502, "Billing answered without a plan.", ambiguous: true);
                await CompleteClaimAsync(claimKey, productId, token);
                return ToPlan(product, new[] { brand });
            }
            catch (BillingException ex) when (!ex.Ambiguous)
            {
                await ReleaseClaimAsync(claimKey);
                throw;
            }
            catch (BillingException)
            {
                // Outcome unknown and not found: nothing was created.
                await ReleaseClaimAsync(claimKey);
                throw;
            }
        });
    }

    // ---------------------------------------------------------------- 9. currency price (staff)

    public Task<CurrencyPriceResponse> AddCurrencyPriceAsync(int planId, CreateCurrencyPriceRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Currency) || request.Currency.Trim().Length != 3)
            throw new BillingException(400, "currency must be a three-letter ISO code.");
        if (request.Price <= 0)
            throw new BillingException(400, "price must be positive.");
        if (decimal.Truncate(request.Price) != request.Price)
            throw new BillingException(422, "price must be a whole number of currency units: Maxio's currency price takes an integer.");

        var currency = request.Currency.Trim().ToUpperInvariant();
        return Run(ct, async token =>
        {
            var (products, _) = await ListOfferedProductsAsync(token);
            var product = products.FirstOrDefault(p => p.Id == planId)
                ?? throw new BillingException(404, $"Plan {planId} does not exist or is not on offer.");
            if (product.DefaultProductPricePointId is not int pricePointId)
                throw new BillingException(422, "The plan has no default price point to price in another currency.");

            var site = await Sdk(() => _client.Sites.ReadSite(cancellationToken: token));
            var known = new List<string>();
            if (!string.IsNullOrWhiteSpace(site.Site?.Currency)) known.Add(site.Site!.Currency!);
            if (site.Site?.NonPrimaryCurrencies is { } others) known.AddRange(others);
            if (!known.Any(c => string.Equals(c, currency, StringComparison.OrdinalIgnoreCase)))
                throw new BillingException(422, $"Currency {currency} is not enabled on the billing site (enabled: {string.Join(", ", known)}).");

            var claimKey = $"ccy:{planId}:{currency}";
            await AcquireClaimAsync(claimKey, "A price in that currency has already been set, or is being set, for the plan.",
                (claim, t) => Task.FromResult(claim.State == MaxioRequestClaim.DONE), token);
            try
            {
                var result = await Sdk(() => _client.ProductPricePoints.CreateProductCurrencyPrices(
                        new CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = new[]
                                {
                                    new CreateProductCurrencyPrice { Currency = currency, Price = (int)request.Price, Role = CurrencyPriceRole.Baseline },
                                },
                            },
                        }, cancellationToken: token),
                    (CreateProductCurrencyPricesError e) => e.TryGetErrorArrayMapResponse1(out var m) ? DescribeErrorMap(m) : null);

                await CompleteClaimAsync(claimKey, pricePointId, token);
                return new CurrencyPriceResponse
                {
                    PlanId = planId,
                    CurrencyPrices = (result.CurrencyPrices ?? new List<CurrencyPrice>())
                        .Select(c => new CurrencyPriceDto { Currency = c.Currency, Price = c.Price, FormattedPrice = c.FormattedPrice, Role = c.Role?.ToString() })
                        .ToList(),
                };
            }
            catch (BillingException ex) when (!ex.Ambiguous)
            {
                await ReleaseClaimAsync(claimKey);
                throw;
            }
            // An ambiguous outcome keeps the claim Pending: a repeat is refused (409) until it goes stale,
            // after which Maxio itself refuses a duplicate currency price.
        });
    }

    // ---------------------------------------------------------------- 10. next billing date (staff)

    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must be a real calendar date formatted YYYY-MM-DD.");
        if (day <= DateOnly.FromDateTime(DateTime.UtcNow))
            throw new BillingException(422, "The next billing date must be in the future.");

        return Run(ct, async token =>
        {
            var current = await ReadSubscriptionAsync(id, token);
            if (!IsLive(current))
                throw new BillingException(409, $"A subscription in state '{current.State}' is not billed again, so its next billing date cannot be set.");

            // Noon UTC keeps the calendar date in any site time zone from UTC-11 to UTC+11.
            var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
            bool reached(ApiSubscription s) => s.CurrentPeriodEndsAt is DateTimeOffset e && DateOnly.FromDateTime(e.DateTime) == day;

            var updated = await Mutate(id, async () =>
            {
                await Sdk(() => _client.Subscriptions.UpdateSubscription(
                        new UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
                        }, cancellationToken: token),
                    (UpdateSubscriptionError e) => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null);
                // The update answer does not carry the new date: read it back.
                return await ReadSubscriptionResponseAsync(id, token);
            }, reached);

            if (!reached(updated))
                throw new BillingException(502, $"Billing accepted the change but the subscription's next billing date reads {updated.CurrentPeriodEndsAt:O}, not {day:yyyy-MM-dd}.");
            return ToDto(updated);
        });
    }

    // ================================================================ helpers

    /// <summary>Runs one request under the overall budget; budget expiry answers 504, the caller's own abort propagates.</summary>
    private static async Task<T> Run<T>(CancellationToken ct, Func<CancellationToken, Task<T>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "Billing did not answer within the allowed time.", ambiguous: true, inner: ex);
        }
    }

    private static bool IsLive(ApiSubscription s) =>
        s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired && s.State != SubscriptionState.FailedToCreate;

    private async Task<ApiSubscription> ReadSubscriptionAsync(int id, CancellationToken ct) =>
        (await ReadSubscriptionResponseAsync(id, ct)).Subscription
        ?? throw new BillingException(502, "Billing answered without a subscription.");

    private Task<SubscriptionResponse> ReadSubscriptionResponseAsync(int id, CancellationToken ct) =>
        Sdk(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));

    private async Task<ApiSubscription?> TryReadSubscriptionAsync(int id, CancellationToken ct)
    {
        try { return await ReadSubscriptionAsync(id, ct); }
        catch (BillingException ex) when (ex.StatusCode == 404) { return null; }
    }

    /// <summary>Reads a subscription and requires it to belong to the caller; anyone else's answers 404.</summary>
    private async Task<ApiSubscription> ReadOwnedAsync(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        var reference = CustomerReference(user);
        var sub = await TryReadSubscriptionAsync(id, ct);
        if (sub is null || !string.Equals(sub.Customer?.Reference, reference, StringComparison.Ordinal))
            throw new BillingException(404, $"Subscription {id} was not found.");
        return sub;
    }

    /// <summary>Runs a state change; when its outcome is unknown, settles it by re-reading the subscription.</summary>
    private async Task<ApiSubscription> Mutate(int id, Func<Task<SubscriptionResponse>> write, Func<ApiSubscription, bool> reached)
    {
        try
        {
            var r = await write();
            return r.Subscription ?? throw new BillingException(502, "Billing answered without a subscription.", ambiguous: true);
        }
        catch (BillingException ex) when (ex.Ambiguous)
        {
            try
            {
                var s = await ReadSubscriptionAsync(id, CancellationToken.None);
                if (reached(s)) return s;
            }
            catch (BillingException) { /* still unknown */ }
            throw;
        }
    }

    private async Task<(List<ApiProduct> Products, bool Truncated)> ListOfferedProductsAsync(CancellationToken ct)
    {
        var all = new List<ApiProduct>();
        for (var page = 1; ; page++)
        {
            if (page > MAX_PAGES) return (all, true);
            var batch = await Sdk(() => _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PAGE_SIZE }, cancellationToken: ct));
            foreach (var item in batch)
                if (item.Product is { ArchivedAt: null } p) all.Add(p);
            if (batch.Count < PAGE_SIZE) return (all, false);
        }
    }

    private async Task<ApiProduct> RequireOfferedProductAsync(string handle, CancellationToken ct)
    {
        var (products, truncated) = await ListOfferedProductsAsync(ct);
        var product = products.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase));
        if (product is not null) return product;
        if (truncated)
            throw new BillingException(503, "The plan list is too long to check this plan right now.");
        throw new BillingException(422, $"'{handle}' is not a plan on offer.");
    }

    private async Task<List<string>> BrandNamesAsync(CancellationToken ct) =>
        (await _brands.ListAsync(ct)).Select(b => b.Brand).ToList();

    private async Task<string> ResolveBrandAsync(CreatePlanRequest request, CancellationToken ct)
    {
        if (request.CatalogBrandId is null && string.IsNullOrWhiteSpace(request.Brand))
            throw new BillingException(400, "brand is required.");
        var brands = await _brands.ListAsync(ct);
        var match = request.CatalogBrandId is int brandId
            ? brands.FirstOrDefault(b => b.Id == brandId)
            : brands.FirstOrDefault(b => string.Equals(b.Brand, request.Brand!.Trim(), StringComparison.OrdinalIgnoreCase));
        return match?.Brand ?? throw new BillingException(422, "brand is not one of the brands in the shop's catalog.");
    }

    private async Task<int> EnsureProductFamilyAsync(string brand, CancellationToken ct)
    {
        static int? Find(IEnumerable<ProductFamilyResponse> list, string brand) => list
            .Select(f => f.ProductFamily)
            .FirstOrDefault(f => f is not null && f.ArchivedAt is null && string.Equals(f.Name, brand, StringComparison.OrdinalIgnoreCase))?.Id;

        var families = await Sdk(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
        if (Find(families, brand) is int existing) return existing;

        try
        {
            var created = await Sdk(() => _client.ProductFamilies.CreateProductFamily(
                    new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand } },
                    }, cancellationToken: ct),
                (CreateProductFamilyError e) => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null);
            return created.ProductFamily?.Id ?? throw new BillingException(502, "Billing answered without a product family.", ambiguous: true);
        }
        catch (BillingException ex) when (ex.Ambiguous || ex.StatusCode == 422)
        {
            // Another request may have created it meanwhile (or ours landed): look again.
            families = await Sdk(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
            if (Find(families, brand) is int again) return again;
            throw;
        }
    }

    private async Task<Customer?> TryReadCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            return (await Sdk(() => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct))).Customer;
        }
        catch (BillingException ex) when (ex.StatusCode == 404) { return null; }
    }

    private async Task<ApiSubscription?> FindLiveSubscriptionAsync(string reference, string planHandle, CancellationToken ct)
    {
        var customer = await TryReadCustomerAsync(reference, ct);
        if (customer?.Id is not int customerId) return null;
        var list = await Sdk(() => _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct));
        return list.Select(s => s.Subscription)
            .FirstOrDefault(s => s is not null && IsLive(s) && string.Equals(s.Product?.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<(string First, string Last, string Email)> CustomerNamesAsync(ClaimsPrincipal principal)
    {
        var name = principal.FindFirst(ClaimTypes.Name)!.Value.Trim();
        var user = await _users.FindByNameAsync(name);
        var email = user?.Email ?? (name.Contains('@') ? name : null)
            ?? throw new BillingException(422, "The account has no e-mail address to open a billing customer with.");
        var local = email.Split('@')[0];
        return (local, local, email);
    }

    // ---- claims: claim -> SDK call -> record the result

    private async Task AcquireClaimAsync(string key, string conflictMessage,
        Func<MaxioRequestClaim, CancellationToken, Task<bool>> earlierResultIsLive, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                _db.MaxioRequestClaims.Add(new MaxioRequestClaim { Key = key, State = MaxioRequestClaim.PENDING, ClaimedAt = DateTimeOffset.UtcNow });
                await _db.SaveChangesAsync(ct);
                return;
            }
            catch (Exception ex) when (IsDuplicateKey(ex))
            {
                // The store refused the second claim for this key.
                _db.ChangeTracker.Clear();
                var existing = await _db.MaxioRequestClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
                if (existing is null) continue; // released in between: claim again

                var inProgress = existing.State == MaxioRequestClaim.PENDING && DateTimeOffset.UtcNow - existing.ClaimedAt < StaleClaim;
                if (inProgress || await earlierResultIsLive(existing, ct))
                    throw new BillingException(409, conflictMessage);

                // The earlier operation ended (or never landed): take the claim over, once.
                try
                {
                    _db.MaxioRequestClaims.Remove(existing);
                    await _db.SaveChangesAsync(ct);
                }
                catch (DbUpdateException)
                {
                    _db.ChangeTracker.Clear();
                    throw new BillingException(409, conflictMessage);
                }
            }
        }
        throw new BillingException(409, conflictMessage);
    }

    /// <summary>SQL Server reports a primary-key violation as DbUpdateException; the in-memory provider as an ArgumentException/InvalidOperationException.</summary>
    private static bool IsDuplicateKey(Exception ex) => ex is DbUpdateException or ArgumentException or InvalidOperationException;

    private async Task CompleteClaimAsync(string key, int? resultId, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var claim = await _db.MaxioRequestClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
        if (claim is null) return;
        claim.State = MaxioRequestClaim.DONE;
        claim.ResultId = resultId;
        await _db.SaveChangesAsync(ct);
    }

    private async Task ReleaseClaimAsync(string key)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var claim = await _db.MaxioRequestClaims.FirstOrDefaultAsync(c => c.Key == key);
            if (claim is null) return;
            _db.MaxioRequestClaims.Remove(claim);
            await _db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not release claim {Key}", key);
        }
    }

    // ---- mapping

    private static PlanDto ToPlan(ApiProduct p, IEnumerable<string> brandNames)
    {
        var family = p.ProductFamily?.Name;
        var brand = family is null ? null : brandNames.FirstOrDefault(b => string.Equals(b, family, StringComparison.OrdinalIgnoreCase));
        return new PlanDto
        {
            Id = p.Id ?? 0,
            Handle = p.Handle,
            Name = p.Name,
            Description = p.Description,
            PriceInCents = p.PriceInCents ?? 0,
            Interval = p.Interval,
            IntervalUnit = p.IntervalUnit?.ToString(),
            Brand = brand,
        };
    }

    private static SubscriptionDto ToDto(ApiSubscription s)
    {
        if (s.BalanceInCents is not long balance)
            throw new BillingException(502, "Billing did not report the subscription's balance, so whether it is paid is unknown.");
        return new SubscriptionDto
        {
            Id = s.Id ?? 0,
            State = s.State?.ToString(),
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            Paid = balance <= 0,
            BalanceInCents = balance,
            NextBillingAt = s.NextAssessmentAt,
            CanceledAt = s.CanceledAt,
        };
    }

    private static string DescribeErrorMap(ErrorArrayMapResponse1 m) =>
        string.Join("; ", (m.Errors ?? new Dictionary<string, System.Text.Json.JsonElement>() as IReadOnlyDictionary<string, System.Text.Json.JsonElement>)
            .Select(kv => $"{kv.Key}: {kv.Value}"));

    private static decimal ReadQuantity(Quantity1? q)
    {
        if (q is null) return 0m;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0m;
    }

    private static string Slug(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch)) sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }

    // ---- Maxio error boundary: one ladder for every call

    private Task<T> Sdk<T>(Func<Task<T>> call) => Sdk<T, ApiError>(call, null);

    private async Task<T> Sdk<T, TError>(Func<Task<T>> call, Func<TError, string?>? detail) where TError : ApiError
    {
        try
        {
            return await call();
        }
        catch (ApiException<TError> ex) when (detail is not null)
        {
            string? text = null;
            try { text = detail(ex.Error); } catch (Exception) { /* fall back to the raw text */ }
            if (text is null && ex.Error.TryGetRawError(out var raw)) text = Trim(raw.ReadAsString());
            throw Translate(ex.StatusCode, text, ex);
        }
        catch (ApiException<RawError> ex)
        {
            throw Translate(ex.StatusCode, Trim(ex.Error.ReadAsString()), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio answered with a body this service cannot read (HTTP {Status})", (int)ex.StatusCode);
            if ((int)ex.StatusCode is >= 200 and < 300)
                throw new BillingException(502, "Billing returned a response that could not be processed.", ambiguous: true, inner: ex);
            throw Translate(ex.StatusCode, null, ex);
        }
        catch (ApiException ex)
        {
            throw Translate(ex.StatusCode, null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new BillingException(504, "Billing did not answer in time.", ambiguous: true, inner: ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(503, "Billing is temporarily unreachable.", ambiguous: true, inner: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or were rejected");
            throw new BillingException(502, "Billing is not available.", inner: ex);
        }
    }

    private BillingException Translate(HttpStatusCode status, string? detail, Exception inner)
    {
        var code = (int)status;
        if (code is 401 or 403)
        {
            // Our own credentials: a deployment fault, never the shopper's.
            _logger.LogError(inner, "Maxio rejected our credentials (HTTP {Status})", code);
            return new BillingException(502, "Billing is not available.", inner: inner);
        }
        if (code == 429)
        {
            _logger.LogWarning("Maxio rate limit: {Detail}", detail);
            return new BillingException(503, "Billing is busy; try again shortly.", inner: inner);
        }
        if (code >= 500)
        {
            _logger.LogError(inner, "Maxio server error {Status}: {Detail}", code, detail);
            return new BillingException(503, "Billing is temporarily unavailable.", ambiguous: true, inner: inner);
        }
        _logger.LogWarning("Maxio refused a request with {Status}: {Detail}", code, detail);
        var reason = string.IsNullOrWhiteSpace(detail) ? $"Billing refused the request (HTTP {code})." : detail;
        return new BillingException(code, reason, inner: inner);
    }

    private static string? Trim(string? s) => s is null ? null : (s.Length > 300 ? s[..300] : s);
}
