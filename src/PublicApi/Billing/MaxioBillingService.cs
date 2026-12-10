using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing. Maxio is the system of record: every answer here is read from, or written to, Maxio.
/// A shopper is a Maxio customer whose <c>reference</c> is the JWT name claim.
/// </summary>
public class MaxioBillingService
{
    private const string BRAND_FAMILY_PREFIX = "brand-";
    private const int PAGE_SIZE = 200;
    private const int MAX_PAGES = 50;
    private static readonly TimeSpan _callBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _fanOutBudget = TimeSpan.FromSeconds(45);
    // Creating POSTs are never resent by the SDK (a duplicate customer/plan/subscription must not reach Maxio).
    private static readonly RequestOptions _noRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, CatalogContext db,
        IReadRepository<CatalogBrand> brands, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _db = db;
        _brands = brands;
        _logger = logger;
    }

    // ------------------------------------------------------------------ 1. plans

    public Task<PlanListResponse> ListPlansAsync(CancellationToken ct) =>
        Run(ct, _callBudget, async t =>
        {
            var (plans, truncated) = await OfferedPlansAsync(t);
            return new PlanListResponse(plans, truncated);
        });

    private async Task<(List<PlanDto> Plans, bool Truncated)> OfferedPlansAsync(CancellationToken ct)
    {
        var brandIds = (await _brands.ListAsync(ct)).Select(b => b.Id).ToHashSet();
        var plans = new List<PlanDto>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MAX_PAGES) { truncated = true; break; }
            var products = await _client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PAGE_SIZE }, cancellationToken: ct);
            foreach (var p in products.Select(x => x.Product))
            {
                var familyHandle = p.ProductFamily?.Handle;
                if (familyHandle is null || !familyHandle.StartsWith(BRAND_FAMILY_PREFIX, StringComparison.Ordinal)) continue;
                if (!int.TryParse(familyHandle[BRAND_FAMILY_PREFIX.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var brandId)
                    || !brandIds.Contains(brandId)) continue;
                if (p.Id is null || p.Handle is null || p.ArchivedAt is not null) continue;
                plans.Add(new PlanDto(p.Id.Value, p.Handle, p.Name ?? p.Handle, (p.PriceInCents ?? 0) / 100m, brandId));
            }
            if (products.Count < PAGE_SIZE) break;
        }
        return (plans, truncated);
    }

    private async Task<PlanDto> RequireOfferedPlanAsync(string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "planHandle is required.");
        var (plans, truncated) = await OfferedPlansAsync(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (truncated) throw new BillingException(502, "The list of plans is too large to check; try again later.");
        throw new BillingException(404, $"'{planHandle}' is not a plan that can be subscribed to.");
    }

    // ------------------------------------------------------------------ 2. subscribe

    public Task<SubscriptionDto> SubscribeAsync(string caller, string? planHandle, CancellationToken ct) =>
        Run(ct, _fanOutBudget, async t =>
        {
            var plan = await RequireOfferedPlanAsync(planHandle, t);

            // Claim first: the second identical request is refused by the store before it reaches Maxio.
            var claimKey = SubscribeClaim(caller, plan.Handle);
            var claimId = Guid.NewGuid().ToString("N");
            if (!await TryClaimAsync(claimKey, claimId, t))
                throw new BillingException(409, $"You already have, or are already creating, a subscription to '{plan.Handle}'.");

            try
            {
                await EnsureCustomerAsync(caller, t);
                var site = (await _client.Sites.ReadSite(cancellationToken: t)).Site;
                var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

                try
                {
                    var created = await _client.Subscriptions.CreateSubscription(
                        new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = plan.Handle,
                                    CustomerReference = caller,
                                    PaymentCollectionMethod = method,
                                    Reference = claimId,
                                }
                            }
                        }, _noRetry, t);
                    await SetClaimValueAsync(claimKey, "sub:" + created.Subscription.Id);
                    return ToDto(created.Subscription);
                }
                catch (SdkConnectionException)
                {
                    // The write may have landed: settle it by the reference we sent.
                    var found = await FindByReferenceAsync(claimId, t);
                    if (found is not null) return ToDto(found);
                    // Unknown: keep the claim so a retry cannot double-create; the next request re-reads first.
                    throw new BillingException(504, "Maxio did not confirm the subscription; the outcome is unknown. Check your subscriptions before retrying.");
                }
            }
            catch (Exception ex) when (ex is ApiException or BillingException { StatusCode: < 500 })
            {
                // Maxio (or we) refused the call: nothing was created, release the claim.
                await ReleaseClaimAsync(claimKey);
                throw;
            }
        });

    private async Task<Subscription?> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            return (await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct)).Subscription;
        }
        catch (SdkException) { return null; }
    }

    private async Task EnsureCustomerAsync(string caller, CancellationToken ct)
    {
        if (await FindCustomerAsync(caller, ct) is not null) return;

        var claimKey = "customer:" + caller;
        if (!await TryClaimAsync(claimKey, null, ct))
        {
            // A previous attempt claimed it: re-read, it may exist now.
            if (await FindCustomerAsync(caller, ct) is not null) return;
            // The claim is stale (the earlier create never landed) or in flight; take the create over.
            await ReleaseClaimAsync(claimKey);
            if (!await TryClaimAsync(claimKey, null, ct))
                throw new BillingException(409, "Your billing profile is being created; try again.");
        }

        var local = caller.Contains('@') ? caller[..caller.IndexOf('@')] : caller;
        var name = string.IsNullOrWhiteSpace(local) ? "Shopper" : local;
        try
        {
            await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = name, LastName = name, Email = caller, Reference = caller }
                }
            }, _noRetry, ct);
        }
        catch (SdkConnectionException)
        {
            if (await FindCustomerAsync(caller, ct) is null)
                throw new BillingException(504, "Maxio did not confirm the billing profile; the outcome is unknown.");
        }
        catch (ApiException)
        {
            await ReleaseClaimAsync(claimKey);
            throw;
        }
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            return (await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct)).Customer;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ 3. read

    public Task<SubscriptionDto> GetAsync(string caller, int id, CancellationToken ct) =>
        Run(ct, _callBudget, async t => ToDto(await ReadOwnedAsync(caller, id, t)));

    private async Task<Subscription> ReadOwnedAsync(string caller, int id, CancellationToken ct)
    {
        Subscription sub;
        try
        {
            sub = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new BillingException(404, "Subscription not found.");
        }
        // Not yours looks the same as not there.
        if (!string.Equals(sub.Customer?.Reference, caller, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private static SubscriptionDto ToDto(Subscription s, string? warning = null)
    {
        if (s.Id is null) throw new BillingException(502, "Maxio returned a subscription without an id.");
        if (s.BalanceInCents is null) throw new BillingException(502, "Maxio did not report the subscription balance.");
        var state = s.State;
        var overdue = state is not null && (state == SubscriptionState.PastDue || state == SubscriptionState.Unpaid || state == SubscriptionState.SoftFailure);
        // paid: the shopper owes nothing on this subscription.
        var paid = s.BalanceInCents <= 0 && !overdue;
        return new SubscriptionDto(s.Id.Value, state?.Value, s.Product?.Handle, s.Product?.Name, paid, s.BalanceInCents.Value,
            s.CurrentPeriodEndsAt, s.CanceledAt, warning);
    }

    // ------------------------------------------------------------------ 4-5. state changes

    public Task<SubscriptionDto> PauseAsync(string caller, int id, CancellationToken ct) =>
        Run(ct, _callBudget, async t =>
        {
            var sub = await ReadOwnedAsync(caller, id, t);
            if (!(sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing))
                throw new BillingException(409, $"A subscription that is {sub.State?.Value} cannot be paused.");
            return await WriteAndVerify(caller, id, t,
                () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, _noRetry, t),
                s => s.State == SubscriptionState.OnHold);
        });

    public Task<SubscriptionDto> ResumeAsync(string caller, int id, CancellationToken ct) =>
        Run(ct, _callBudget, async t =>
        {
            var sub = await ReadOwnedAsync(caller, id, t);
            if (sub.State != SubscriptionState.OnHold)
                throw new BillingException(409, $"A subscription that is {sub.State?.Value} is not paused.");
            return await WriteAndVerify(caller, id, t,
                () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, _noRetry, t),
                s => s.State != SubscriptionState.OnHold);
        });

    public Task<SubscriptionDto> CancelAsync(string caller, int id, CancellationToken ct) =>
        Run(ct, _callBudget, async t =>
        {
            var sub = await ReadOwnedAsync(caller, id, t);
            if (sub.State == SubscriptionState.Canceled)
                throw new BillingException(409, "The subscription is already cancelled.");
            var result = await WriteAndVerify(caller, id, t,
                () => _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = id, Body = new CancellationRequest { Subscription = new CancellationOptions() } }, null, t),
                s => s.State == SubscriptionState.Canceled);
            // The shopper no longer holds that plan, so they may subscribe to it again.
            if (sub.Product?.Handle is { } handle) await ReleaseClaimAsync(SubscribeClaim(caller, handle));
            return result;
        });

    public Task<SubscriptionDto> RestartAsync(string caller, int id, CancellationToken ct) =>
        Run(ct, _callBudget, async t =>
        {
            var sub = await ReadOwnedAsync(caller, id, t);
            if (!(sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Unpaid || sub.State == SubscriptionState.TrialEnded))
                throw new BillingException(409, $"A subscription that is {sub.State?.Value} cannot be restarted; only cancelled ones can.");

            var key = sub.Product?.Handle is { } handle ? SubscribeClaim(caller, handle) : null;
            if (key is not null && !await TryClaimForAsync(key, id, t))
                throw new BillingException(409, "You already hold another subscription to this plan.");
            try
            {
                return await WriteAndVerify(caller, id, t,
                    () => _client.SubscriptionStatus.ReactivateSubscription(
                        new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, null, t),
                    s => s.State != SubscriptionState.Canceled);
            }
            catch (Exception ex) when (ex is ApiException or BillingException { StatusCode: < 500 })
            {
                if (key is not null) await ReleaseClaimAsync(key);
                throw;
            }
        });

    /// <summary>
    /// Runs one state-changing call. A dropped connection leaves the outcome unknown, so the subscription is
    /// re-read and checked against what the write should have produced before anything is reported.
    /// </summary>
    private async Task<SubscriptionDto> WriteAndVerify(string caller, int id, CancellationToken ct,
        Func<Task<SubscriptionResponse>> write, Func<Subscription, bool> landed)
    {
        try
        {
            return ToDto((await write()).Subscription);
        }
        catch (SdkConnectionException)
        {
            var now = await ReadOwnedAsync(caller, id, ct);
            if (landed(now)) return ToDto(now);
            throw new BillingException(504, "Maxio did not confirm the change; the outcome is unknown. Re-read the subscription before retrying.");
        }
    }

    // ------------------------------------------------------------------ 6. switch

    public Task<SubscriptionDto> SwitchAsync(string caller, int id, string? planHandle, CancellationToken ct) =>
        Run(ct, _fanOutBudget, async t =>
        {
            var sub = await ReadOwnedAsync(caller, id, t);
            var plan = await RequireOfferedPlanAsync(planHandle, t);
            if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.Ordinal))
                throw new BillingException(409, "The subscription is already on that plan.");
            if (!(sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing || sub.State == SubscriptionState.Canceled))
                throw new BillingException(409, $"A subscription that is {sub.State?.Value} cannot be switched.");

            string? warning = null;
            var oldFamily = sub.Product?.ProductFamily?.Id;
            if (oldFamily is not null && oldFamily != await FamilyIdOfAsync(plan, t))
                warning = "Moving to another brand's plan drops the components (and coupons) of the old plan.";

            var oldKey = sub.Product?.Handle is { } oh ? SubscribeClaim(caller, oh) : null;
            var newKey = SubscribeClaim(caller, plan.Handle);
            if (!await TryClaimForAsync(newKey, id, t))
                throw new BillingException(409, "You already hold a subscription to that plan.");

            try
            {
                SubscriptionDto result;
                if (sub.State == SubscriptionState.Canceled)
                {
                    // A cancelled subscription is moved by updating its product; it stays cancelled until restarted.
                    result = await WriteAndVerify(caller, id, t,
                        () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
                        }, null, t),
                        s => s.Product?.Handle == plan.Handle);
                }
                else
                {
                    result = await WriteAndVerify(caller, id, t,
                        () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = true }
                            }
                        }, _noRetry, t),
                        s => s.Product?.Handle == plan.Handle);
                }

                if (result.PlanHandle != plan.Handle)
                    throw new BillingException(502, "Maxio did not put the subscription on the new plan.");
                if (oldKey is not null) await ReleaseClaimAsync(oldKey);
                return result with { Warning = warning };
            }
            catch (Exception ex) when (ex is ApiException or BillingException { StatusCode: < 500 })
            {
                await ReleaseClaimAsync(newKey);
                throw;
            }
        });

    private async Task<int?> FamilyIdOfAsync(PlanDto plan, CancellationToken ct) =>
        (await _client.Products.ReadProduct(new ReadProductRequest { ProductId = plan.Id }, cancellationToken: ct)).Product.ProductFamily?.Id;

    // ------------------------------------------------------------------ 7. usage

    public Task<DailyUsageResponse> UsageAsync(string caller, int id, string? date, CancellationToken ct) =>
        Run(ct, _fanOutBudget, async t =>
        {
            if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw new BillingException(400, "date is required and must be a calendar date formatted YYYY-MM-DD.");
            await ReadOwnedAsync(caller, id, t);

            var components = await _client.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t);

            var result = new List<ComponentUsageDto>();
            foreach (var c in components.Select(x => x.Component).Where(c => c.Kind == ComponentKind.MeteredComponent && c.ComponentId is not null))
            {
                var entries = new List<UsageEntryDto>();
                decimal total = 0;
                var truncated = false;
                for (var page = 1; ; page++)
                {
                    if (page > MAX_PAGES) { truncated = true; break; }
                    // since/until are midnights: day D is [D, D+1).
                    var usages = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = c.ComponentId!.Value,
                        SinceDate = new DateTimeOffset(day, TimeSpan.Zero),
                        UntilDate = new DateTimeOffset(day.AddDays(1), TimeSpan.Zero),
                        Page = page,
                        PerPage = PAGE_SIZE,
                    }, cancellationToken: t);
                    foreach (var u in usages.Select(x => x.Usage))
                    {
                        // until_date is a midnight and may be inclusive: drop anything that belongs to the next day.
                        if (u.CreatedAt is { } at && at.Date > day) continue;
                        var qty = QuantityOf(u.Quantity);
                        total += qty ?? 0;
                        entries.Add(new UsageEntryDto(u.Memo, qty?.ToString(CultureInfo.InvariantCulture), u.CreatedAt));
                    }
                    if (usages.Count < PAGE_SIZE) break;
                }
                result.Add(new ComponentUsageDto(c.ComponentId, c.Name, c.UnitName, total, entries, truncated));
            }
            return new DailyUsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result);
        });

    private static decimal? QuantityOf(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
    {
        if (q is null) return null;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        return null;
    }

    // ------------------------------------------------------------------ 8. new plan

    public Task<PlanDto> CreatePlanAsync(CreatePlanRequest req, CancellationToken ct) =>
        Run(ct, _fanOutBudget, async t =>
        {
            if (string.IsNullOrWhiteSpace(req.Name)) throw new BillingException(400, "name is required.");
            if (req.CatalogBrandId is null) throw new BillingException(400, "catalogBrandId is required.");
            var cents = ToCents(req.MonthlyPrice, "monthlyPrice");

            var brand = await _brands.GetByIdAsync(req.CatalogBrandId.Value, t);
            if (brand is null) throw new BillingException(400, $"Brand {req.CatalogBrandId} is not in the catalog.");

            var name = req.Name.Trim();
            var slug = new string(name.ToLowerInvariant().Select(ch => char.IsAsciiLetterOrDigit(ch) ? ch : '-').ToArray()).Trim('-');
            var handle = $"plan-{brand.Id}-{slug}";
            var familyHandle = BRAND_FAMILY_PREFIX + brand.Id;

            await EnsureFamilyAsync(familyHandle, brand.Brand, t);

            var claimKey = $"plan:{brand.Id}:{name.ToLowerInvariant()}";
            if (!await TryClaimAsync(claimKey, handle, t))
                throw new BillingException(409, $"A plan named '{name}' already exists for this brand, or is being created.");
            try
            {
                try
                {
                    var created = await _client.Products.CreateProduct(new CreateProductRequest
                    {
                        ProductFamilyId = "handle:" + familyHandle,
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = name, Description = name, Handle = handle,
                                PriceInCents = cents, Interval = 1, IntervalUnit = IntervalUnit.Month,
                            }
                        }
                    }, _noRetry, t);
                    var p = created.Product;
                    return new PlanDto(p.Id ?? 0, p.Handle ?? handle, p.Name ?? name, (p.PriceInCents ?? cents) / 100m, brand.Id);
                }
                catch (SdkConnectionException)
                {
                    try
                    {
                        var p = (await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t)).Product;
                        return new PlanDto(p.Id ?? 0, p.Handle ?? handle, p.Name ?? name, (p.PriceInCents ?? cents) / 100m, brand.Id);
                    }
                    catch (SdkException)
                    {
                        throw new BillingException(504, "Maxio did not confirm the plan; the outcome is unknown. Check the plan list before retrying.");
                    }
                }
            }
            catch (ApiException)
            {
                await ReleaseClaimAsync(claimKey);
                throw;
            }
        });

    private async Task<bool> FamilyExistsAsync(string handle, CancellationToken ct)
    {
        var families = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct);
        return families.Any(f => string.Equals(f.ProductFamily.Handle, handle, StringComparison.Ordinal));
    }

    private async Task EnsureFamilyAsync(string handle, string brandName, CancellationToken ct)
    {
        if (await FamilyExistsAsync(handle, ct)) return;

        var claimKey = "family:" + handle;
        if (!await TryClaimAsync(claimKey, null, ct)) return; // created (or being created) by another request
        try
        {
            await _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName, Handle = handle } }
            }, _noRetry, ct);
        }
        catch (SdkConnectionException)
        {
            bool exists;
            try { exists = await FamilyExistsAsync(handle, ct); }
            catch (SdkException) { exists = false; }
            if (!exists) throw new BillingException(504, "Maxio did not confirm the brand's product family; the outcome is unknown.");
        }
        catch (ApiException)
        {
            await ReleaseClaimAsync(claimKey);
            throw;
        }
    }

    private static int ToCents(decimal? price, string field)
    {
        if (price is null || price <= 0) throw new BillingException(400, $"{field} must be greater than zero.");
        var cents = price.Value * 100m;
        if (cents != decimal.Truncate(cents) || cents > int.MaxValue)
            throw new BillingException(400, $"{field} must have at most two decimal places.");
        return (int)cents;
    }

    // ------------------------------------------------------------------ 9. currency price

    public Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, CurrencyPriceRequest req, CancellationToken ct) =>
        Run(ct, _fanOutBudget, async t =>
        {
            if (string.IsNullOrWhiteSpace(req.Currency) || req.Currency.Trim().Length != 3)
                throw new BillingException(400, "currency must be a three-letter currency code.");
            var currency = req.Currency.Trim().ToUpperInvariant();
            var cents = ToCents(req.Price, "price");

            var (plans, truncated) = await OfferedPlansAsync(t);
            if (plans.All(p => p.Id != planId))
                throw new BillingException(truncated ? 502 : 404, $"Plan {planId} was not found.");

            var site = (await _client.Sites.ReadSite(cancellationToken: t)).Site;
            if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
                throw new BillingException(409, $"{currency} is the plan's own currency; the monthly price is already set in it.");
            // Whether the site defines the currency is Maxio's call: its refusal (422) is relayed with its reason.

            var product = (await _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: t)).Product;
            if (product.DefaultProductPricePointId is null)
                throw new BillingException(502, "Maxio did not report the plan's price point.");

            var claimKey = $"currency:{planId}:{currency}";
            if (!await TryClaimAsync(claimKey, null, t))
                throw new BillingException(409, $"{currency} already has a price on this plan, or one is being added.");
            try
            {
                CurrencyPricesResponse response;
                try
                {
                    response = await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = product.DefaultProductPricePointId.Value,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = cents, Role = CurrencyPriceRole.Baseline }]
                        }
                    }, _noRetry, t);
                }
                catch (SdkConnectionException)
                {
                    throw new BillingException(504, "Maxio did not confirm the price; the outcome is unknown. Check the plan before retrying.");
                }
                var item = response.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase))
                    ?? throw new BillingException(502, "Maxio did not return the new price.");
                var stored = (decimal)(item.Price ?? 0);
                // The SDK types the price as an int without a unit; confirm Maxio stored what the staff member asked for.
                if (stored != req.Price)
                {
                    _logger.LogError("Maxio stored {Stored} for {Currency} on plan {Plan} but {Asked} was requested", stored, currency, planId, req.Price);
                    throw new BillingException(502, $"Maxio stored {item.FormattedPrice ?? stored.ToString(CultureInfo.InvariantCulture)} instead of the requested price; check the plan in Maxio.");
                }
                return new CurrencyPriceDto(planId, currency, stored, item.FormattedPrice);
            }
            catch (ApiException)
            {
                await ReleaseClaimAsync(claimKey);
                throw;
            }
        });

    // ------------------------------------------------------------------ 10. next billing date

    public Task<NextBillingDateResponse> SetNextBillingDateAsync(int id, string? date, CancellationToken ct) =>
        Run(ct, _callBudget, async t =>
        {
            if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw new BillingException(400, "date is required and must be a calendar date formatted YYYY-MM-DD.");

            Subscription sub;
            try { sub = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription; }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { throw new BillingException(404, "Subscription not found."); }

            if (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.OnHold || sub.State == SubscriptionState.Expired)
                throw new BillingException(409, $"A subscription that is {sub.State?.Value} is not billed, so it has no next billing date to set.");

            var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
            var next = new DateTimeOffset(day, offset);
            if (next <= DateTimeOffset.UtcNow)
                throw new BillingException(400, "The next billing date must be in the future.");

            try
            {
                await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = next } }
                }, cancellationToken: t);
            }
            catch (SdkConnectionException) { /* settled by the re-read below */ }

            var after = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription;
            if (after.CurrentPeriodEndsAt is null || after.CurrentPeriodEndsAt.Value.Date != day)
                throw new BillingException(504, "Maxio did not confirm the new billing date; the outcome is unknown. Re-read the subscription before retrying.");
            return new NextBillingDateResponse(id, after.CurrentPeriodEndsAt.Value);
        });

    // ------------------------------------------------------------------ claims

    private static string SubscribeClaim(string caller, string planHandle) => $"subscribe:{caller}:{planHandle}";

    /// <summary>Inserts a claim; the primary key refuses a second one. Returns false when it already exists.</summary>
    private async Task<bool> TryClaimAsync(string key, string? value, CancellationToken ct)
    {
        var claim = new MaxioClaim { ClaimKey = key, Value = value };
        _db.MaxioClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            // SQL Server refuses a duplicate key with DbUpdateException; the in-memory store raises ArgumentException.
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    /// <summary>Claims <paramref name="key"/> for one subscription; a claim that subscription already holds counts as taken by it.</summary>
    private async Task<bool> TryClaimForAsync(string key, int subscriptionId, CancellationToken ct)
    {
        if (await TryClaimAsync(key, "sub:" + subscriptionId, ct)) return true;
        var existing = await _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimKey == key, ct);
        return existing?.Value == "sub:" + subscriptionId;
    }

    private async Task SetClaimValueAsync(string key, string value)
    {
        try
        {
            var claim = await _db.MaxioClaims.FindAsync(key);
            if (claim is null) return;
            claim.Value = value;
            await _db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not record the subscription on billing claim {Claim}", key);
        }
    }

    private async Task ReleaseClaimAsync(string key)
    {
        try
        {
            var claim = await _db.MaxioClaims.FindAsync(key);
            if (claim is null) return;
            _db.MaxioClaims.Remove(claim);
            await _db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not release billing claim {Claim}", key);
        }
    }

    // ------------------------------------------------------------------ the one error boundary

    /// <summary>
    /// Every Maxio call goes through here: one total deadline (linked to the request) and one mapping from
    /// Maxio failures to a caller-facing status. Our credentials/quota problems are 5xx, never the caller's fault.
    /// </summary>
    private async Task<T> Run<T>(CancellationToken requestAborted, TimeSpan budget, Func<CancellationToken, Task<T>> call)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(budget);
        try
        {
            return await call(cts.Token);
        }
        catch (BillingException) { throw; }
        catch (ApiException<CreateSubscriptionError> ex) { throw Map(ex, Reason(ex.Error.TryGetErrorListResponse1(out var e) ? e : null)); }
        catch (ApiException<UpdateSubscriptionError> ex) { throw Map(ex, Reason(ex.Error.TryGetErrorListResponse1(out var e) ? e : null)); }
        catch (ApiException<MigrateSubscriptionProductError> ex) { throw Map(ex, Reason(ex.Error.TryGetErrorListResponse1(out var e) ? e : null)); }
        catch (ApiException<PauseSubscriptionError> ex) { throw Map(ex, Reason(ex.Error.TryGetErrorListResponse1(out var e) ? e : null)); }
        catch (ApiException<ResumeSubscriptionError> ex) { throw Map(ex, Reason(ex.Error.TryGetErrorListResponse1(out var e) ? e : null)); }
        catch (ApiException<ReactivateSubscriptionError> ex) { throw Map(ex, Reason(ex.Error.TryGetErrorListResponse1(out var e) ? e : null)); }
        catch (ApiException<CreateProductError> ex) { throw Map(ex, Reason(ex.Error.TryGetErrorListResponse1(out var e) ? e : null)); }
        catch (ApiException<CreateProductCurrencyPricesError> ex) { throw Map(ex, ex.Error.TryGetErrorArrayMapResponse1(out var e) && e.Errors is { Count: > 0 } ? string.Join("; ", e.Errors.Select(kv => $"{kv.Key}: {kv.Value}")) : null); }
        catch (ApiException<CreateProductFamilyError> ex) { throw Map(ex, Reason(ex.Error.TryGetErrorListResponse1(out var e) ? e : null)); }
        catch (ApiException ex) { throw Map(ex, null); }
        catch (SdkTimeoutException ex) { throw new BillingException(504, "Maxio did not answer in time.", ex); }
        catch (SdkConnectionException ex) { throw new BillingException(502, "Maxio could not be reached.", ex); }
        catch (AuthSchemeException ex) { _logger.LogError(ex, "Maxio credentials are missing or unusable"); throw new BillingException(502, "Billing is temporarily unavailable.", ex); }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new BillingException(504, "Billing did not answer in time.");
        }
    }

    private static string? Reason(ErrorListResponse1? e) =>
        e is { Errors.Count: > 0 } ? string.Join("; ", e.Errors) : null;

    private BillingException Map(ApiException ex, string? reason)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Maxio answered {Method} {Path} with {Status}", ex.Method, ex.RequestUri?.AbsolutePath, status);
        return status switch
        {
            404 => new BillingException(404, "Not found in billing.", ex),
            422 => new BillingException(422, reason ?? "Billing rejected the request.", ex),
            401 or 403 => new BillingException(502, "Billing is temporarily unavailable.", ex),
            429 => new BillingException(503, "Billing is busy; try again shortly.", ex),
            _ => new BillingException(502, "Billing could not carry out the request.", ex),
        };
    }
}
