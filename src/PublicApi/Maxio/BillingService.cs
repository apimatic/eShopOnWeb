using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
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
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// All Maxio calls of the subscription features. Reads go through the retrying client, writes through the
/// write-only client (no resends). Every public method runs under one deadline covering all its SDK calls.
/// </summary>
public class BillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 25;
    private static readonly TimeSpan DefaultBudget = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan UsageBudget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan SwitchBudget = TimeSpan.FromSeconds(40);

    private readonly MaxioClients _clients;
    private readonly WriteClaims _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _log;

    public BillingService(MaxioClients clients, WriteClaims claims, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<BillingService> log)
    {
        _clients = clients;
        _claims = claims;
        _brands = brands;
        _users = users;
        _log = log;
    }

    private MaxioAdvancedBilling.MaxioAdvancedBillingClient R => _clients.Reads;
    private MaxioAdvancedBilling.MaxioAdvancedBillingClient W => _clients.Writes;

    // ---------------------------------------------------------------- plans

    public Task<PlanListDto> ListPlansAsync(CancellationToken requestAborted) =>
        Run(DefaultBudget, requestAborted, async ct =>
        {
            var (plans, truncated) = await LoadPlansAsync(ct);
            return new PlanListDto { Plans = plans.Select(ToPlanDto).ToList(), Truncated = truncated };
        });

    // ---------------------------------------------------------------- subscriptions

    public Task<SubscriptionDto> SubscribeAsync(string user, string? planHandle, CancellationToken requestAborted) =>
        Run(DefaultBudget, requestAborted, async ct =>
        {
            if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
            await RequireOfferedPlanAsync(planHandle, ct);
            await EnsureCustomerAsync(user, ct);

            var site = (await R.Sites.ReadSite(cancellationToken: ct)).Site;
            if (site?.RelationshipInvoicingEnabled is null)
                throw new BillingException(502, "The billing site settings could not be read.");
            var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

            var key = $"subscribe:{user}:{planHandle}";
            var reference = await _claims.TryClaimAsync(key, ct)
                ?? throw new BillingException(409, "A subscription to this plan is already being created.");
            try
            {
                var response = await WriteAsync(
                    c => W.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerReference = user,
                                PaymentCollectionMethod = method,
                                Reference = reference,
                            },
                        },
                    }, cancellationToken: c),
                    async c =>
                    {
                        try { return await R.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: c); }
                        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
                    },
                    ct);
                var sub = response.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
                _log.LogInformation("User {User} subscribed to {Plan} (subscription {Id})", user, planHandle, sub.Id);
                return ToDto(sub);
            }
            finally
            {
                await _claims.ReleaseAsync(key);
            }
        });

    public Task<SubscriptionDto> GetSubscriptionAsync(string user, int id, CancellationToken requestAborted) =>
        Run(DefaultBudget, requestAborted, async ct => ToDto(await LoadOwnedAsync(user, id, ct)));

    public Task<SubscriptionDto> PauseAsync(string user, int id, CancellationToken requestAborted) =>
        Run(DefaultBudget, requestAborted, async ct =>
        {
            var sub = await LoadOwnedAsync(user, id, ct);
            if (sub.State == SubscriptionState.OnHold || sub.State == SubscriptionState.Paused)
                throw new BillingException(409, "The subscription is already paused.");
            if (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Expired)
                throw new BillingException(409, $"A {sub.State} subscription cannot be paused.");
            var r = await WriteAsync(
                c => W.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
                c => ReconcileAsync(id, s => s.State == SubscriptionState.OnHold, c), ct);
            return ToDto(r.Subscription!);
        });

    public Task<SubscriptionDto> ResumeAsync(string user, int id, CancellationToken requestAborted) =>
        Run(DefaultBudget, requestAborted, async ct =>
        {
            var sub = await LoadOwnedAsync(user, id, ct);
            if (sub.State != SubscriptionState.OnHold && sub.State != SubscriptionState.Paused)
                throw new BillingException(409, "Only a paused subscription can be resumed.");
            var r = await WriteAsync(
                c => W.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
                c => ReconcileAsync(id, s => s.State != SubscriptionState.OnHold && s.State != SubscriptionState.Paused, c), ct);
            return ToDto(r.Subscription!);
        });

    public Task<SubscriptionDto> CancelAsync(string user, int id, CancellationToken requestAborted) =>
        Run(DefaultBudget, requestAborted, async ct =>
        {
            var sub = await LoadOwnedAsync(user, id, ct);
            if (sub.State == SubscriptionState.Canceled)
                throw new BillingException(409, "The subscription is already canceled.");
            var r = await WriteAsync(
                c => W.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
                c => ReconcileAsync(id, s => s.State == SubscriptionState.Canceled, c), ct);
            return ToDto(r.Subscription!);
        });

    public Task<SubscriptionDto> RestartAsync(string user, int id, CancellationToken requestAborted) =>
        Run(DefaultBudget, requestAborted, async ct =>
        {
            var sub = await LoadOwnedAsync(user, id, ct);
            if (sub.State != SubscriptionState.Canceled)
                throw new BillingException(409, "Only a canceled subscription can be restarted.");
            var r = await ReactivateAsync(id, ct);
            return ToDto(r);
        });

    public Task<SubscriptionDto> SwitchAsync(string user, int id, string? planHandle, CancellationToken requestAborted) =>
        Run(SwitchBudget, requestAborted, async ct =>
        {
            if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
            await RequireOfferedPlanAsync(planHandle, ct);
            var sub = await LoadOwnedAsync(user, id, ct);
            var state = sub.State;
            var sameHandle = string.Equals(sub.Product?.Handle, planHandle, StringComparison.Ordinal);
            var live = state == SubscriptionState.Active || state == SubscriptionState.Trialing;
            var dead = state == SubscriptionState.Canceled || state == SubscriptionState.Unpaid || state == SubscriptionState.TrialEnded;
            var held = state == SubscriptionState.OnHold || state == SubscriptionState.Paused;
            if (!live && !dead && !held)
                throw new BillingException(409, $"A subscription in state '{state}' cannot be switched.");
            if (sameHandle && live)
                throw new BillingException(409, "The subscription is already on that plan.");

            var key = $"switch:{id}";
            _ = await _claims.TryClaimAsync(key, ct)
                ?? throw new BillingException(409, "A switch of this subscription is already running.");
            try
            {
                if (dead)
                {
                    if (!sameHandle)
                    {
                        await WriteAsync(
                            c => W.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                            {
                                SubscriptionId = id,
                                Body = new UpdateSubscriptionRequest
                                {
                                    Subscription = new UpdateSubscription { ProductHandle = planHandle },
                                },
                            }, cancellationToken: c),
                            c => ReconcileAsync(id, s => s.Product?.Handle == planHandle, c), ct);
                    }
                    await ReactivateAsync(id, ct);
                }
                else
                {
                    if (held)
                    {
                        await WriteAsync(
                            c => W.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
                            c => ReconcileAsync(id, s => s.State != SubscriptionState.OnHold && s.State != SubscriptionState.Paused, c), ct);
                    }
                    if (!sameHandle)
                    {
                        await WriteAsync(
                            c => W.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                            {
                                SubscriptionId = id,
                                Body = new SubscriptionProductMigrationRequest
                                {
                                    Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                                },
                            }, cancellationToken: c),
                            c => ReconcileAsync(id, s => s.Product?.Handle == planHandle, c), ct);
                    }
                }

                var final = (await R.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
                var ok = final is not null
                    && (final.State == SubscriptionState.Active || final.State == SubscriptionState.Trialing)
                    && final.Product?.Handle == planHandle;
                if (!ok)
                    throw new BillingException(502, $"The switch did not complete: the subscription is '{final?.State}' on '{final?.Product?.Handle}'.");
                _log.LogInformation("Subscription {Id} of {User} switched to {Plan}", id, user, planHandle);
                return ToDto(final);
            }
            finally
            {
                await _claims.ReleaseAsync(key);
            }
        });

    public Task<UsageDto> GetUsageAsync(string user, int id, string? date, CancellationToken requestAborted) =>
        Run(UsageBudget, requestAborted, async ct =>
        {
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw new BillingException(400, "date must be given as YYYY-MM-DD.");
            await LoadOwnedAsync(user, id, ct);

            var components = await R.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct);
            var result = new UsageDto { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
            var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var until = since.AddDays(1);

            foreach (var item in components)
            {
                var comp = item.Component;
                if (comp?.ComponentId is null || comp.Kind != ComponentKind.MeteredComponent) continue;
                var dto = new ComponentUsageDto { ComponentId = comp.ComponentId, ComponentHandle = comp.ComponentHandle, ComponentName = comp.Name };
                var page = 1;
                while (true)
                {
                    if (page > MaxPages) { result.Truncated = true; break; }
                    var usages = await R.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                        ComponentId = ComponentIdModel.Int(comp.ComponentId.Value),
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PageSize,
                    }, cancellationToken: ct);
                    foreach (var u in usages.Select(x => x.Usage))
                    {
                        if (u?.CreatedAt is null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                        var qty = QuantityText(u.Quantity);
                        dto.Entries.Add(new UsageEntryDto { Id = u.Id, Quantity = qty, Memo = u.Memo, CreatedAt = u.CreatedAt });
                        if (decimal.TryParse(qty, NumberStyles.Any, CultureInfo.InvariantCulture, out var n)) dto.TotalQuantity += n;
                    }
                    if (usages.Count < PageSize) break;
                    page++;
                }
                result.Components.Add(dto);
            }
            return result;
        });

    // ---------------------------------------------------------------- staff

    public Task<PlanDto> CreatePlanAsync(string? name, decimal? monthlyPrice, string? brand, CancellationToken requestAborted) =>
        Run(DefaultBudget, requestAborted, async ct =>
        {
            if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
            if (monthlyPrice is null || monthlyPrice <= 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
                throw new BillingException(422, "monthlyPrice must be a positive amount with at most 2 decimals.");
            if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "brand is required.");
            var handle = Slug(name);
            if (handle.Length == 0) throw new BillingException(422, "name must contain letters or digits.");

            var catalogBrand = (await _brands.ListAsync(ct))
                .FirstOrDefault(b => string.Equals(b.Brand, brand.Trim(), StringComparison.OrdinalIgnoreCase));
            if (catalogBrand is null)
                throw new BillingException(422, $"'{brand}' is not a brand of the shop's catalog.");

            var key = $"plan:{catalogBrand.Brand}:{handle}";
            var token = await _claims.TryClaimAsync(key, ct)
                ?? throw new BillingException(409, "This plan is already being created.");
            try
            {
                var familyId = await EnsureFamilyAsync(catalogBrand.Brand, ct);
                var response = await WriteAsync(
                    c => W.Products.CreateProduct(new CreateProductRequest
                    {
                        ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = name.Trim(),
                                Description = name.Trim(),
                                PriceInCents = (long)decimal.Round(monthlyPrice.Value * 100m),
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                                Handle = handle,
                            },
                        },
                    }, cancellationToken: c),
                    async c =>
                    {
                        try { return await R.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: c); }
                        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
                    },
                    ct);
                return ToPlanDto(response.Product ?? throw new BillingException(502, "Maxio returned no product."));
            }
            finally
            {
                await _claims.ReleaseAsync(key);
            }
        });

    public Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken requestAborted) =>
        Run(DefaultBudget, requestAborted, async ct =>
        {
            if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "currency is required.");
            if (price is null || price <= 0) throw new BillingException(422, "price must be a positive amount.");
            if (decimal.Truncate(price.Value) != price || price > int.MaxValue)
                throw new BillingException(422, "price must be a whole number of currency units; Maxio's currency price API carries no fractions.");
            var code = currency.Trim().ToUpperInvariant();

            var (plans, truncated) = await LoadPlansAsync(ct);
            var plan = plans.FirstOrDefault(p => p.Id == planId);
            if (plan is null)
                throw truncated ? new BillingException(503, "The plan list is incomplete; try again later.")
                                : new BillingException(404, $"Plan {planId} does not exist.");
            if (plan.DefaultProductPricePointId is null)
                throw new BillingException(502, "The plan has no default price point.");
            var pricePointId = plan.DefaultProductPricePointId.Value;

            var site = (await R.Sites.ReadSite(cancellationToken: ct)).Site;
            if (site?.NonPrimaryCurrencies is null || !site.NonPrimaryCurrencies.Contains(code, StringComparer.OrdinalIgnoreCase))
                throw new BillingException(422, $"'{code}' is not a non-primary currency enabled on the billing site.");

            var amount = (int)price.Value;
            var key = $"currency:{planId}:{code}";
            _ = await _claims.TryClaimAsync(key, ct)
                ?? throw new BillingException(409, "This currency price is already being set.");
            try
            {
                await WriteAsync(
                    c => W.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = new List<CreateProductCurrencyPrice>
                            {
                                new() { Currency = code, Price = amount, Role = CurrencyPriceRole.Baseline },
                            },
                        },
                    }, cancellationToken: c),
                    async c =>
                    {
                        var pp = (await R.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                        {
                            ProductId = ProductIdModel.Int(planId),
                            PricePointId = PricePointIdModel.Int(pricePointId),
                            CurrencyPrices = true,
                        }, cancellationToken: c)).PricePoint;
                        var match = pp?.CurrencyPrices?.Any(cp => string.Equals(cp.Currency, code, StringComparison.OrdinalIgnoreCase)
                            && cp.Role == CurrencyPriceRole.Baseline && cp.Price == amount) == true;
                        return match ? new CurrencyPricesResponse { CurrencyPrices = new List<CurrencyPrice>() } : null;
                    },
                    ct);
                return new CurrencyPriceDto { PlanId = planId, Currency = code, Price = amount };
            }
            finally
            {
                await _claims.ReleaseAsync(key);
            }
        });

    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, DateOnly? date, CancellationToken requestAborted) =>
        Run(DefaultBudget, requestAborted, async ct =>
        {
            if (date is null) throw new BillingException(400, "date is required (YYYY-MM-DD).");
            if (date.Value <= DateOnly.FromDateTime(DateTime.UtcNow))
                throw new BillingException(422, "The next billing date must be in the future.");
            Subscription sub;
            try { sub = (await R.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription!; }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { throw new BillingException(404, "Subscription not found."); }
            if (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Expired)
                throw new BillingException(409, $"A {sub.State} subscription is not billed.");

            var at = new DateTimeOffset(date.Value.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
            bool Matches(Subscription s) => s.NextAssessmentAt is { } n && DateOnly.FromDateTime(n.DateTime) == date.Value;
            var r = await WriteAsync(
                c => W.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
                }, cancellationToken: c),
                c => ReconcileAsync(id, Matches, c), ct);
            var updated = r.Subscription!;
            if (!Matches(updated))
            {
                updated = (await R.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription!;
                if (!Matches(updated))
                    throw new BillingException(502, $"Maxio did not schedule the next billing for {date:yyyy-MM-dd}; it reports {updated.NextAssessmentAt:O}.");
            }
            return ToDto(updated);
        });

    // ---------------------------------------------------------------- helpers

    private async Task<Subscription> LoadOwnedAsync(string user, int id, CancellationToken ct)
    {
        Subscription? sub;
        try
        {
            sub = (await R.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new BillingException(404, "Subscription not found.");
        }
        if (sub is null || !string.Equals(sub.Customer?.Reference, user, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<Subscription> ReactivateAsync(int id, CancellationToken ct)
    {
        var r = await WriteAsync(
            c => W.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
            }, cancellationToken: c),
            c => ReconcileAsync(id, s => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing, c), ct);
        return r.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
    }

    private async Task<SubscriptionResponse?> ReconcileAsync(int id, Func<Subscription, bool> done, CancellationToken ct)
    {
        var r = await R.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
        return r.Subscription is { } s && done(s) ? r : null;
    }

    private async Task<(List<Product> Plans, bool Truncated)> LoadPlansAsync(CancellationToken ct)
    {
        var plans = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await R.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: ct);
            plans.AddRange(items.Select(i => i.Product).Where(p => p is not null && p.ArchivedAt is null)!);
            if (items.Count < PageSize) return (plans, false);
        }
        return (plans, true);
    }

    private async Task RequireOfferedPlanAsync(string handle, CancellationToken ct)
    {
        var (plans, truncated) = await LoadPlansAsync(ct);
        if (plans.Any(p => p.Handle == handle)) return;
        throw truncated ? new BillingException(503, "The plan list is incomplete; try again later.")
                        : new BillingException(404, $"Plan '{handle}' is not offered.");
    }

    private async Task EnsureCustomerAsync(string user, CancellationToken ct)
    {
        if (await FindCustomerAsync(user, ct)) return;

        var key = $"customer:{user}";
        var claim = await _claims.TryClaimAsync(key, ct);
        if (claim is null)
        {
            // another request is creating the customer: wait for it instead of failing
            for (var i = 0; i < 10; i++)
            {
                await Task.Delay(300, ct);
                if (await FindCustomerAsync(user, ct)) return;
            }
            throw new BillingException(409, "The customer record is still being created; try again.");
        }
        try
        {
            var appUser = await _users.FindByNameAsync(user);
            var email = appUser?.Email ?? user;
            var local = user.Split('@')[0];
            await WriteAsync(
                c => W.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = email, Reference = user },
                    },
                }, cancellationToken: c),
                async c =>
                {
                    try { return await R.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: c); }
                    catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
                },
                ct);
        }
        finally
        {
            await _claims.ReleaseAsync(key);
        }
    }

    private async Task<bool> FindCustomerAsync(string user, CancellationToken ct)
    {
        try
        {
            var c = await R.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: ct);
            return c.Customer is not null;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    private async Task<int> EnsureFamilyAsync(string brand, CancellationToken ct)
    {
        async Task<int?> Find(CancellationToken c)
        {
            var families = await R.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: c);
            return families.Select(f => f.ProductFamily)
                .FirstOrDefault(f => f is not null && f.ArchivedAt is null
                    && string.Equals(f.Name, brand, StringComparison.OrdinalIgnoreCase))?.Id;
        }

        if (await Find(ct) is { } existing) return existing;
        var created = await WriteAsync(
            c => W.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest
                {
                    ProductFamily = new CreateProductFamily { Name = brand, Handle = Slug(brand) },
                },
            }, cancellationToken: c),
            async c => await Find(c) is { } id
                ? new ProductFamilyResponse { ProductFamily = new ProductFamily { Id = id, Name = brand } }
                : null,
            ct);
        return created.ProductFamily?.Id ?? throw new BillingException(502, "Maxio returned no product family.");
    }

    /// <summary>
    /// A write: when the connection fails after Maxio may have acted, the outcome is settled by re-reading
    /// provider state with <paramref name="reconcile"/> (matching this write only); no match means unknown (5xx).
    /// </summary>
    private async Task<T> WriteAsync<T>(Func<CancellationToken, Task<T>> call, Func<CancellationToken, Task<T?>> reconcile,
        CancellationToken ct) where T : class
    {
        try
        {
            return await call(ct);
        }
        catch (SdkConnectionException ex)
        {
            T? found = null;
            try { found = await reconcile(ct); }
            catch (Exception rex) when (rex is not OperationCanceledException) { _log.LogError(rex, "Re-read after an unknown write outcome failed"); }
            if (found is not null)
            {
                _log.LogWarning(ex, "Write outcome settled by re-read: it had landed");
                return found;
            }
            _log.LogError(ex, "Maxio write outcome is unknown");
            throw new BillingException(ex is SdkTimeoutException ? 504 : 502,
                "The billing provider did not confirm the change; its outcome is unknown. Check the subscription before retrying.", ex);
        }
    }

    /// <summary>One deadline over every SDK call of the request, and the one SDK-failure → HTTP mapper.</summary>
    private async Task<T> Run<T>(TimeSpan budget, CancellationToken requestAborted, Func<CancellationToken, Task<T>> body)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(budget);
        try
        {
            return await body(cts.Token);
        }
        catch (BillingException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing provider took too long to answer.");
        }
        catch (ResponseDeserializationException ex)
        {
            _log.LogError(ex, "Unreadable Maxio response (HTTP {Status})", (int)ex.StatusCode);
            throw new BillingException(502, "The billing provider returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            throw Translate(ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new BillingException(504, "The billing provider took too long to answer.", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new BillingException(502, "The billing provider is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials are missing or rejected");
            throw new BillingException(502, "The billing provider is unavailable.", ex);
        }
    }

    private BillingException Translate(ApiException ex)
    {
        var status = (int)ex.StatusCode;
        _log.LogWarning("Maxio answered HTTP {Status} for {Method} {Uri}", status, ex.Method, ex.RequestUri);
        if (status is 401 or 403) return new BillingException(502, "The billing provider is unavailable.", ex);
        if (status == 429) return new BillingException(503, "The billing provider is busy; try again shortly.", ex);
        if (status >= 500) return new BillingException(502, "The billing provider failed to process the request.", ex);
        var reason = Reasons(ex);
        if (status == 404) return new BillingException(404, reason ?? "Maxio does not know that resource.", ex);
        return new BillingException(422, reason ?? $"Maxio rejected the request (HTTP {status}).", ex);
    }

    private static string? Reasons(ApiException ex)
    {
        static string? List(ApiError e, Func<ErrorListResponse1?> typed)
        {
            var t = typed();
            if (t is not null) return string.Join(" ", t.Errors);
            return e.TryGetRawError(out var raw) ? Trim(raw.ReadAsString()) : null;
        }

        return ex switch
        {
            ApiException<CreateSubscriptionError> a => List(a.Error, () => a.Error.TryGetErrorListResponse1(out var v) ? v : null),
            ApiException<UpdateSubscriptionError> a => List(a.Error, () => a.Error.TryGetErrorListResponse1(out var v) ? v : null),
            ApiException<PauseSubscriptionError> a => List(a.Error, () => a.Error.TryGetErrorListResponse1(out var v) ? v : null),
            ApiException<ResumeSubscriptionError> a => List(a.Error, () => a.Error.TryGetErrorListResponse1(out var v) ? v : null),
            ApiException<ReactivateSubscriptionError> a => List(a.Error, () => a.Error.TryGetErrorListResponse1(out var v) ? v : null),
            ApiException<MigrateSubscriptionProductError> a => List(a.Error, () => a.Error.TryGetErrorListResponse1(out var v) ? v : null),
            ApiException<CreateProductError> a => List(a.Error, () => a.Error.TryGetErrorListResponse1(out var v) ? v : null),
            ApiException<CreateProductFamilyError> a => List(a.Error, () => a.Error.TryGetErrorListResponse1(out var v) ? v : null),
            ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError> a => Trim(a.Error.ReadAsString()),
            _ => null,
        };
    }

    private static string? Trim(string? s) =>
        string.IsNullOrWhiteSpace(s) ? null : (s.Length > 300 ? s[..300] : s);

    private static string QuantityText(Quantity1? q)
    {
        if (q is null) return string.Empty;
        if (q.TryGetInt(out var i)) return i.ToString(CultureInfo.InvariantCulture);
        return q.TryGetString(out var s) ? s : string.Empty;
    }

    private static string Slug(string value)
    {
        var sb = new StringBuilder();
        foreach (var ch in value.Trim().ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }

    private static PlanDto ToPlanDto(Product p) => new()
    {
        Id = p.Id,
        Handle = p.Handle,
        Name = p.Name,
        Description = p.Description,
        PriceInCents = p.PriceInCents,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.ToString(),
        Brand = p.ProductFamily?.Name,
    };

    private static SubscriptionDto ToDto(Subscription s)
    {
        if (s.BalanceInCents is null)
            throw new BillingException(502, "Maxio did not report the subscription balance.");
        return new SubscriptionDto
        {
            Id = s.Id,
            State = s.State?.ToString(),
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            Paid = s.BalanceInCents <= 0,
            BalanceInCents = s.BalanceInCents.Value,
            NextBillingAt = s.NextAssessmentAt,
            CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
            CanceledAt = s.CanceledAt,
        };
    }
}
