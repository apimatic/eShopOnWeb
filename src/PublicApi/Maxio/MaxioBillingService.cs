using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The one place the app talks to Maxio (the billing system of record). Every public method is bounded by a
/// total time budget and translates every Maxio failure into a <see cref="MaxioBillingException"/> (4xx with a
/// reason when the caller can act on it, 5xx otherwise).
/// </summary>
public class MaxioBillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private static readonly SemaphoreSlim Gate = new(4); // Maxio allows 4 concurrent calls per site
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };
    private static Site? s_site;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly MaxioClaimStore _claims;
    private readonly ILogger<MaxioBillingService> _log;

    public MaxioBillingService(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, MaxioClaimStore claims, ILogger<MaxioBillingService> log)
    {
        _client = client;
        _brands = brands;
        _users = users;
        _claims = claims;
        _log = log;
    }

    // ---------------------------------------------------------------- shopper features

    public Task<ListPlansResponse> ListPlansAsync(CancellationToken ct) => Bounded(ct, async t =>
    {
        var (plans, truncated) = await LoadPlans(t);
        return new ListPlansResponse { Plans = plans, Truncated = truncated };
    });

    public Task<SubscriptionDto> SubscribeAsync(string? userName, string? planHandle, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw MaxioBillingException.BadRequest("A plan handle is required.");
        var (plans, _) = await LoadPlans(t);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.Ordinal))
                   ?? throw MaxioBillingException.NotFound($"'{planHandle}' is not a plan that can be subscribed to.");

        var reference = Reference(userName);
        var customerId = await EnsureCustomer(userName, reference, t);
        var key = $"sub:{reference}:{plan.Handle}";

        // A recorded subscription that has ended no longer blocks subscribing to the same plan again.
        var prior = await _claims.GetAsync(key, t);
        if (prior?.ResultJson is not null)
        {
            var recorded = JsonSerializer.Deserialize<SubscriptionDto>(prior.ResultJson);
            var current = recorded is null ? null : await TryReadSubscription(recorded.SubscriptionId, t);
            if (current is null || IsEnded(current)) await _claims.ReleaseAsync(key);
        }

        return await Claimed(key, t, async () =>
        {
            var live = await FindLiveSubscription(customerId, plan.PlanId, key, t);
            if (live is not null) return await ToDto(live, t);

            var site = await GetSite(t);
            var body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = plan.Handle,
                    CustomerId = customerId,
                    // no card details: the shopper is invoiced instead of charged automatically
                    PaymentCollectionMethod = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice,
                    Reference = key,
                },
            };
            try
            {
                var created = await Sdk(() => _client.Subscriptions.CreateSubscription(
                    new Req.Subscriptions.CreateSubscriptionOperationRequest { Body = body }, NoRetry, t), t);
                return await ToDto(created.Subscription, t);
            }
            catch (Exception ex) when (ex is ApiException or SdkConnectionException)
            {
                // The provider may already hold it (earlier attempt, other instance, outcome unknown): re-read.
                var found = await FindLiveSubscription(customerId, plan.PlanId, key, t);
                if (found is not null) return await ToDto(found, t);
                throw;
            }
        });
    });

    public Task<SubscriptionDto> GetSubscriptionAsync(string? userName, int subscriptionId, CancellationToken ct) => Bounded(ct, async t =>
        await ToDto(await Owned(userName, subscriptionId, t), t));

    public Task<SubscriptionDto> PauseAsync(string? userName, int id, CancellationToken ct) => Transition(userName, id, "pause", ct,
        s => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing ? null : $"A subscription that is {StateName(s)} cannot be paused.",
        t => _client.SubscriptionStatus.PauseSubscription(new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, null, t),
        s => s.State == SubscriptionState.OnHold);

    public Task<SubscriptionDto> ResumeAsync(string? userName, int id, CancellationToken ct) => Transition(userName, id, "resume", ct,
        s => s.State == SubscriptionState.OnHold ? null : $"Only a paused subscription can be resumed; this one is {StateName(s)}.",
        t => _client.SubscriptionStatus.ResumeSubscription(new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, null, t),
        s => s.State != SubscriptionState.OnHold);

    public Task<SubscriptionDto> CancelAsync(string? userName, int id, CancellationToken ct) => Transition(userName, id, "cancel", ct,
        s => IsEnded(s) ? $"This subscription is already {StateName(s)}." : null,
        t => _client.SubscriptionStatus.CancelSubscription(new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, null, t),
        s => s.State == SubscriptionState.Canceled);

    public Task<SubscriptionDto> RestartAsync(string? userName, int id, CancellationToken ct) => Transition(userName, id, "restart", ct,
        s => s.State == SubscriptionState.Canceled ? null : $"Only a cancelled subscription can be restarted; this one is {StateName(s)}.",
        t => _client.SubscriptionStatus.ReactivateSubscription(new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            // preserve the balance so cancel + restart can never clear what the shopper owes
            Body = new ReactivateSubscriptionRequest { PreserveBalance = true, Resume = Resume.Bool(true) },
        }, null, t),
        s => s.State != SubscriptionState.Canceled);

    public Task<SubscriptionDto> SwitchAsync(string? userName, int id, string? planHandle, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw MaxioBillingException.BadRequest("A plan handle is required.");
        var sub = await Owned(userName, id, t);
        var (plans, _) = await LoadPlans(t);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.Ordinal))
                   ?? throw MaxioBillingException.NotFound($"'{planHandle}' is not a plan that can be subscribed to.");
        if (sub.Product?.Id == plan.PlanId) throw MaxioBillingException.Conflict("The subscription is already on that plan.");
        if (sub.State == SubscriptionState.Expired) throw MaxioBillingException.Conflict("An expired subscription cannot be switched.");

        var key = $"sw:{id}:{plan.PlanId}:{sub.UpdatedAt?.UtcTicks}";
        return await Claimed(key, t, async () =>
        {
            Task Call() => sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing
                ? Sdk(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(new Req.SubscriptionProducts.MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductId = plan.PlanId, PreservePeriod = true },
                    },
                }, null, t), t)
                : Sdk(() => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest
                    {
                        Subscription = new UpdateSubscription { ProductId = plan.PlanId, ProductChangeDelayed = false },
                    },
                }, null, t), t);

            return await Settle(id, Call, s => s.Product?.Id == plan.PlanId, t);
        });
    });

    public Task<UsageForDayDto> UsageForDayAsync(string? userName, int id, string? date, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw MaxioBillingException.BadRequest("date must be a calendar date in the form YYYY-MM-DD.");
        await Owned(userName, id, t);

        var components = await Sdk(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, null, t), t);
        var result = new UsageForDayDto { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };

        foreach (var c in components.Select(x => x.Component).Where(x => x?.ComponentId is not null && x.Kind == ComponentKind.MeteredComponent))
        {
            var row = new UsageComponentDto { ComponentId = c!.ComponentId, Name = c.Name, UnitName = c.UnitName };
            // Fetch a day either side: Maxio's date bounds are in the site's zone, the day filter below is exact.
            var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var until = new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            for (var page = 1; page <= MaxPages; page++)
            {
                var p = page;
                var usages = await Sdk(() => _client.SubscriptionComponents.ListUsages(new Req.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = c.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = p,
                    PerPage = PageSize,
                }, null, t), t);
                foreach (var u in usages.Select(x => x.Usage))
                {
                    if (u.CreatedAt is null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                    row.Quantity += QuantityOf(u);
                    row.Events++;
                }
                if (usages.Count < PageSize) break;
                if (page == MaxPages) { row.Complete = false; result.Complete = false; }
            }
            result.Components.Add(row);
        }
        return result;
    });

    // ---------------------------------------------------------------- staff features

    public Task<PlanDto> CreatePlanAsync(string? name, decimal monthlyPrice, int brandId, CancellationToken ct) => Bounded(ct, async t =>
    {
        name = name?.Trim();
        if (string.IsNullOrEmpty(name)) throw MaxioBillingException.BadRequest("A plan name is required.");
        if (monthlyPrice <= 0 || monthlyPrice > 1_000_000) throw MaxioBillingException.BadRequest("The monthly price must be greater than zero.");
        var cents = decimal.Round(monthlyPrice * 100m, 0, MidpointRounding.AwayFromZero);
        var brand = await _brands.GetByIdAsync(brandId, t)
                    ?? throw MaxioBillingException.BadRequest($"Brand {brandId} is not a brand in the shop's catalog.");

        var familyHandle = FamilyHandle(brand.Id);
        var handle = PlanHandle(brand.Id, name);
        return await Claimed($"plan:{brand.Id}:{name.ToLowerInvariant()}", t, async () =>
        {
            await EnsureFamily(brand, familyHandle, t);
            var existing = await FindPlanByHandle(brand, handle, t);
            if (existing is not null) return existing;
            try
            {
                var created = await Sdk(() => _client.Products.CreateProduct(new Req.Products.CreateProductRequest
                {
                    ProductFamilyId = $"handle:{familyHandle}",
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name,
                            Description = name,
                            Handle = handle,
                            PriceInCents = (long)cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false,
                        },
                    },
                }, NoRetry, t), t);
                return ToPlan(created.Product, brand);
            }
            catch (Exception ex) when (ex is ApiException or SdkConnectionException)
            {
                var found = await FindPlanByHandle(brand, handle, t);
                if (found is not null) return found;
                throw;
            }
        });
    });

    public Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string? currency, decimal price, CancellationToken ct) => Bounded(ct, async t =>
    {
        currency = currency?.Trim().ToUpperInvariant();
        if (currency is null || currency.Length != 3 || !currency.All(char.IsAsciiLetter))
            throw MaxioBillingException.BadRequest("currency must be a three-letter currency code.");
        if (price <= 0 || price > 1_000_000) throw MaxioBillingException.BadRequest("The price must be greater than zero.");

        var (plans, _) = await LoadPlans(t);
        var plan = plans.FirstOrDefault(p => p.PlanId == planId) ?? throw MaxioBillingException.NotFound($"Plan {planId} was not found.");
        var site = await GetSite(t);
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw MaxioBillingException.BadRequest($"{currency} is the plan's own currency; use another currency.");
        if (site.NonPrimaryCurrencies is null || !site.NonPrimaryCurrencies.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw MaxioBillingException.BadRequest($"{currency} is not a currency the billing site is set up for.");

        var product = (await Sdk(() => _client.Products.ReadProduct(new Req.Products.ReadProductRequest { ProductId = planId }, null, t), t)).Product;
        var pricePointId = product.DefaultProductPricePointId
                           ?? throw MaxioBillingException.Conflict("The plan has no default price point to price.");

        return await Claimed($"cur:{pricePointId}:{currency}:{price.ToString(CultureInfo.InvariantCulture)}", t, async () =>
        {
            var pp = (await ReadPricePoint(planId, pricePointId, t)).PricePoint;
            if (pp.UseSiteExchangeRate == true)
                throw MaxioBillingException.Conflict("This plan's prices follow the site exchange rate, so a fixed price cannot be set.");
            CurrencyPrice? Find(ProductPricePointResponse r) => r.PricePoint.CurrencyPrices?
                .FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            Task Update(int currencyPriceId) => Sdk(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(new Req.ProductPricePoints.UpdateProductCurrencyPricesRequest
            {
                ProductPricePointId = pricePointId,
                Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = currencyPriceId, Price = (double)price }] },
            }, null, t), t);

            var existing = Find(new ProductPricePointResponse { PricePoint = pp });
            try
            {
                if (existing?.Id is int existingId) await Update(existingId);
                else
                    // the create operation types the price as a whole number: it is corrected below when that is not exact
                    await Sdk(() => _client.ProductPricePoints.CreateProductCurrencyPrices(new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = (int)decimal.Round(price), Role = CurrencyPriceRole.Baseline }],
                        },
                    }, NoRetry, t), t);
            }
            catch (SdkConnectionException) { /* outcome unknown: settled by the read-back below */ }

            var after = Find(await ReadPricePoint(planId, pricePointId, t));
            if (after is not null && after.Id is int afterId && (decimal)(after.Price ?? 0) != price)
            {
                await Update(afterId);
                after = Find(await ReadPricePoint(planId, pricePointId, t));
            }
            if (after is null || (decimal)(after.Price ?? 0) != price)
                throw new MaxioBillingException(HttpStatusCode.BadGateway, "The billing system did not record the requested currency price.");
            return new CurrencyPriceDto { PlanId = planId, Currency = currency, Price = (decimal)(after.Price ?? 0) };
        });
    });

    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw MaxioBillingException.BadRequest("date must be a calendar date in the form YYYY-MM-DD.");
        if (day <= DateOnly.FromDateTime(DateTime.UtcNow.Date))
            throw MaxioBillingException.BadRequest("The next billing date must be in the future.");

        var sub = await TryReadSubscription(id, t) ?? throw MaxioBillingException.NotFound($"Subscription {id} was not found.");
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing && sub.State != SubscriptionState.PastDue)
            throw MaxioBillingException.Conflict($"A subscription that is {StateName(sub)} is not billed, so it has no next billing date.");

        var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var when = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
        var key = $"nb:{id}:{day:yyyy-MM-dd}:{sub.UpdatedAt?.UtcTicks}";
        return await Claimed(key, t, async () =>
        {
            var result = await Settle(id, () => Sdk(() => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = when } },
            }, null, t), t), s => s.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.DateTime) == day, t);
            return result;
        });
    });

    // ---------------------------------------------------------------- plan catalogue

    private async Task<(List<PlanDto> Plans, bool Truncated)> LoadPlans(CancellationToken t)
    {
        var plans = new List<PlanDto>();
        var truncated = false;
        foreach (var brand in await _brands.ListAsync(t))
        {
            for (var page = 1; page <= MaxPages; page++)
            {
                var p = page;
                IReadOnlyList<ProductResponse> products;
                try
                {
                    products = await Sdk(() => _client.ProductFamilies.ListProductsForProductFamily(new Req.ProductFamilies.ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = $"handle:{FamilyHandle(brand.Id)}",
                        Page = p,
                        PerPage = PageSize,
                    }, null, t), t);
                }
                catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { break; } // no family for this brand yet
                plans.AddRange(products.Select(x => x.Product)
                    .Where(x => x.ArchivedAt is null && x.Id is not null && !string.IsNullOrEmpty(x.Handle))
                    .Select(x => ToPlan(x, brand)));
                if (products.Count < PageSize) break;
                if (page == MaxPages) truncated = true;
            }
        }
        return (plans, truncated);
    }

    private async Task<PlanDto?> FindPlanByHandle(CatalogBrand brand, string handle, CancellationToken t)
    {
        var (plans, _) = await LoadPlans(t);
        return plans.FirstOrDefault(p => p.BrandId == brand.Id && p.Handle == handle);
    }

    private async Task EnsureFamily(CatalogBrand brand, string handle, CancellationToken t)
    {
        async Task<bool> Exists() => (await Sdk(() => _client.ProductFamilies.ListProductFamilies(
            new Req.ProductFamilies.ListProductFamiliesRequest(), null, t), t)).Any(f => f.ProductFamily?.Handle == handle);
        if (await Exists()) return;
        try
        {
            await Sdk(() => _client.ProductFamilies.CreateProductFamily(new Req.ProductFamilies.CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest
                {
                    ProductFamily = new CreateProductFamily { Name = $"eShop brand {brand.Id}: {brand.Brand}", Handle = handle },
                },
            }, NoRetry, t), t);
        }
        catch (Exception ex) when (ex is ApiException or SdkConnectionException)
        {
            if (!await Exists()) throw; // somebody else created it in the meantime: fine
        }
    }

    private static PlanDto ToPlan(Product p, CatalogBrand brand) => new()
    {
        PlanId = p.Id!.Value,
        Handle = p.Handle!,
        Name = p.Name ?? p.Handle!,
        PriceInCents = p.PriceInCents ?? 0,
        MonthlyPrice = (p.PriceInCents ?? 0) / 100m,
        BrandId = brand.Id,
        BrandName = brand.Brand,
    };

    private static string FamilyHandle(int brandId) => $"eshop-brand-{brandId}";

    private static string PlanHandle(int brandId, string name)
    {
        var normalized = name.Trim().ToLowerInvariant();
        var slug = new string(normalized.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
        if (slug.Length > 40) slug = slug[..40].Trim('-');
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..6].ToLowerInvariant();
        return $"eshop-plan-{brandId}-{slug}-{hash}";
    }

    // ---------------------------------------------------------------- customers, ownership, subscriptions

    private static string Reference(string? userName)
    {
        if (string.IsNullOrWhiteSpace(userName)) throw new MaxioBillingException(HttpStatusCode.Unauthorized, "A signed-in shopper is required.");
        return userName.Trim().ToLowerInvariant();
    }

    private async Task<int> EnsureCustomer(string? userName, string reference, CancellationToken t)
    {
        async Task<int?> Read()
        {
            try
            {
                return (await Sdk(() => _client.Customers.ReadCustomerByReference(new Req.Customers.ReadCustomerByReferenceRequest { Reference = reference }, null, t), t)).Customer.Id;
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
        }

        var id = await Read();
        if (id is not null) return id.Value;

        return await Claimed($"cust:{reference}", t, async () =>
        {
            var existing = await Read();
            if (existing is not null) return existing.Value;

            var user = await _users.FindByNameAsync(userName!);
            if (user is null || string.IsNullOrWhiteSpace(user.Email))
                throw MaxioBillingException.BadRequest("The signed-in user has no e-mail address, so a billing account cannot be created.");
            var local = user.Email.Split('@')[0];
            try
            {
                var created = await Sdk(() => _client.Customers.CreateCustomer(new Req.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = local, LastName = "eShopOnWeb", Email = user.Email, Reference = reference },
                    },
                }, NoRetry, t), t);
                return created.Customer.Id ?? throw new MaxioBillingException(HttpStatusCode.BadGateway, "The billing system returned no customer id.");
            }
            catch (Exception ex) when (ex is ApiException or SdkConnectionException)
            {
                var found = await Read(); // reference already taken / outcome unknown: re-read by the reference we sent
                if (found is not null) return found.Value;
                throw;
            }
        });
    }

    private async Task<Subscription> Owned(string? userName, int subscriptionId, CancellationToken t)
    {
        var reference = Reference(userName);
        var sub = await TryReadSubscription(subscriptionId, t);
        // not yours and not existing look identical
        if (sub is null || !string.Equals(sub.Customer?.Reference, reference, StringComparison.OrdinalIgnoreCase))
            throw MaxioBillingException.NotFound($"Subscription {subscriptionId} was not found.");
        return sub;
    }

    private async Task<Subscription?> TryReadSubscription(int id, CancellationToken t)
    {
        try
        {
            return (await Sdk(() => _client.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, null, t), t)).Subscription;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<Subscription?> FindLiveSubscription(int customerId, int productId, string reference, CancellationToken t)
    {
        var subs = await Sdk(() => _client.Customers.ListCustomerSubscriptions(new Req.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, null, t), t);
        return subs.Select(s => s.Subscription).FirstOrDefault(s => s.Product?.Id == productId && !IsEnded(s) && s.State != SubscriptionState.Canceled);
    }

    private static bool IsEnded(Subscription s) => s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired;
    private static string StateName(Subscription s) => s.State?.ToString() ?? "in an unknown state";

    private Task<SubscriptionDto> Transition(string? userName, int id, string action, CancellationToken ct,
        Func<Subscription, string?> precheck, Func<CancellationToken, Task> call, Func<Subscription, bool> reached) => Bounded(ct, async t =>
    {
        var sub = await Owned(userName, id, t);
        var refusal = precheck(sub);
        if (refusal is not null) throw MaxioBillingException.Conflict(refusal);
        var key = $"st:{id}:{action}:{sub.UpdatedAt?.UtcTicks}";
        return await Claimed(key, t, () => Settle(id, () => Sdk(() => call(t), t), reached, t));
    });

    /// <summary>
    /// Runs a write on a subscription, then re-reads it. A refusal or an unknown outcome (connection failure) is
    /// settled by the re-read: if the subscription already reached the target state the work is done.
    /// </summary>
    private async Task<SubscriptionDto> Settle(int id, Func<Task> write, Func<Subscription, bool> reached, CancellationToken t)
    {
        Exception? failure = null;
        try { await write(); }
        catch (Exception ex) when (ex is ApiException or SdkConnectionException) { failure = ex; }

        var after = await TryReadSubscription(id, t) ?? throw MaxioBillingException.NotFound($"Subscription {id} was not found.");
        if (reached(after)) return await ToDto(after, t);
        if (failure is not null) throw failure;
        throw new MaxioBillingException(HttpStatusCode.BadGateway, "The billing system accepted the request but the subscription did not change.");
    }

    private async Task<SubscriptionDto> ToDto(Subscription s, CancellationToken t) => new()
    {
        SubscriptionId = s.Id ?? 0,
        PlanId = s.Product?.Id,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        State = s.State?.ToString(),
        Paid = await ComputePaid(s, t),
        BalanceInCents = s.BalanceInCents,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        NextBillingAt = s.NextAssessmentAt,
        CanceledAt = s.CanceledAt,
    };

    private async Task<bool> ComputePaid(Subscription s, CancellationToken t)
    {
        if (s.BalanceInCents is null) throw new MaxioBillingException(HttpStatusCode.BadGateway, "The billing system did not report the subscription's balance.");
        if (s.BalanceInCents > 0) return false;

        var site = await GetSite(t);
        if (site.RelationshipInvoicingEnabled != true || s.Id is null) return true;

        var statuses = new List<InvoiceStatus> { InvoiceStatus.Open };
        if (s.State == SubscriptionState.Canceled) statuses.Add(InvoiceStatus.Canceled);
        foreach (var status in statuses)
        {
            for (var page = 1; page <= 20; page++)
            {
                var p = page;
                var invoices = (await Sdk(() => _client.Invoices.ListInvoices(new Req.Invoices.ListInvoicesRequest
                {
                    SubscriptionId = s.Id,
                    Status = status,
                    Page = p,
                    PerPage = PageSize,
                }, null, t), t)).Invoices;
                if (invoices.Any(i => decimal.TryParse(i.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)) return false;
                if (invoices.Count < PageSize) break;
                if (page == 20) return false; // cannot prove nothing is owed
            }
        }
        return true;
    }

    private async Task<Site> GetSite(CancellationToken t)
    {
        var cached = s_site;
        if (cached is not null) return cached;
        var site = (await Sdk(() => _client.Sites.ReadSite(null, t), t)).Site;
        s_site = site;
        return site;
    }

    private Task<ProductPricePointResponse> ReadPricePoint(int productId, int pricePointId, CancellationToken t) =>
        Sdk(() => _client.ProductPricePoints.ReadProductPricePoint(new Req.ProductPricePoints.ReadProductPricePointRequest
        {
            ProductId = productId,
            PricePointId = pricePointId,
            CurrencyPrices = true,
        }, null, t), t);

    private static decimal QuantityOf(Usage u)
    {
        if (u.Quantity is null) return 0;
        if (u.Quantity.TryGetInt(out var i)) return i;
        if (u.Quantity.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        throw new MaxioBillingException(HttpStatusCode.BadGateway, "The billing system returned a usage quantity that could not be read.");
    }

    // ---------------------------------------------------------------- plumbing

    /// <summary>One bounded, rate-limited SDK call.</summary>
    private async Task<T> Sdk<T>(Func<Task<T>> call, CancellationToken t)
    {
        await Gate.WaitAsync(t);
        try { return await call(); }
        finally { Gate.Release(); }
    }

    private async Task Sdk(Func<Task> call, CancellationToken t)
    {
        await Gate.WaitAsync(t);
        try { await call(); }
        finally { Gate.Release(); }
    }

    /// <summary>Claim -> work -> record result; a refused claim waits for the first caller's result and returns it.</summary>
    private async Task<T> Claimed<T>(string key, CancellationToken t, Func<Task<T>> work)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (await _claims.TryClaimAsync(key, t))
            {
                try
                {
                    var result = await work();
                    await _claims.CompleteAsync(key, JsonSerializer.Serialize(result));
                    return result;
                }
                catch
                {
                    await _claims.ReleaseAsync(key); // the provider refused or failed: free the key
                    throw;
                }
            }

            while (true)
            {
                var row = await _claims.GetAsync(key, t);
                if (row is null) break; // released: claim it ourselves
                if (row.Status == MaxioClaimStatus.Done && row.ResultJson is not null)
                    return JsonSerializer.Deserialize<T>(row.ResultJson)!;
                if (DateTimeOffset.UtcNow - row.CreatedAt > Budget + TimeSpan.FromSeconds(30))
                {
                    await _claims.ReleaseAsync(key); // abandoned by a crashed instance
                    break;
                }
                await Task.Delay(200, t);
            }
        }
        throw new MaxioBillingException(HttpStatusCode.ServiceUnavailable, "The same request is still being processed; try again shortly.");
    }

    private async Task<T> Bounded<T>(CancellationToken ct, Func<CancellationToken, Task<T>> body)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (MaxioBillingException) { throw; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MaxioBillingException(HttpStatusCode.GatewayTimeout, "The billing system did not answer in time.");
        }
        catch (ResponseDeserializationException ex)
        {
            // 2xx: outcome unknown. Otherwise the provider rejected the request and only the detail was lost.
            var status = (int)ex.StatusCode is >= 200 and < 300 ? HttpStatusCode.BadGateway : MapStatus(ex.StatusCode);
            _log.LogWarning(ex, "Maxio answered {Status} with an unreadable body", (int)ex.StatusCode);
            throw new MaxioBillingException(status, "The billing system returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            var reason = Reason(ex);
            _log.LogWarning("Maxio refused a call with {Status}: {Reason}", (int)ex.StatusCode, reason);
            throw new MaxioBillingException(MapStatus(ex.StatusCode),
                MapStatus(ex.StatusCode) == HttpStatusCode.BadGateway ? "The billing system is unavailable." : $"The billing system refused the request: {reason}", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _log.LogError(ex, "Maxio timed out; the outcome of a write may be unknown");
            throw new MaxioBillingException(HttpStatusCode.GatewayTimeout, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _log.LogError(ex, "Maxio unreachable; the outcome of a write may be unknown");
            throw new MaxioBillingException(HttpStatusCode.BadGateway, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials are missing or were rejected");
            throw new MaxioBillingException(HttpStatusCode.BadGateway, "The billing system is unavailable.", ex);
        }
    }

    // Our credentials / quota are not the caller's fault; a request the provider rejected as invalid is.
    private static HttpStatusCode MapStatus(HttpStatusCode s) => (int)s switch
    {
        401 or 403 => HttpStatusCode.BadGateway,
        429 => HttpStatusCode.ServiceUnavailable,
        404 => HttpStatusCode.NotFound,
        409 => HttpStatusCode.Conflict,
        400 or 422 => (HttpStatusCode)422,
        >= 400 and < 500 => HttpStatusCode.BadRequest,
        _ => HttpStatusCode.BadGateway,
    };

    private static string Reason(ApiException ex)
    {
        try
        {
            object? error = ((dynamic)ex).Error;
            if (error is null) return $"HTTP {(int)ex.StatusCode}";
            var text = error is RawError raw ? raw.ReadAsString() : JsonSerializer.Serialize(error, error.GetType());
            return text.Length > 500 ? text[..500] : text;
        }
        catch
        {
            return $"HTTP {(int)ex.StatusCode}";
        }
    }
}
