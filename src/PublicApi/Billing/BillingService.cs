using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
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

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The subscription billing features, with Maxio as the system of record.</summary>
public class BillingService
{
    private const string REFERENCE_PREFIX = "eshop:";
    private const int PAGE_SIZE = 200;
    private const int MAX_PLAN_PAGES = 25;
    private const int MAX_SUBSCRIPTION_PAGES = 25;
    private const int MAX_USAGE_PAGES = 50;

    private readonly MaxioGateway _gw;
    private readonly Turns _turns;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IReadRepository<CatalogBrand> _brands;

    public BillingService(MaxioGateway gw, Turns turns, UserManager<ApplicationUser> users, IReadRepository<CatalogBrand> brands)
    {
        _gw = gw;
        _turns = turns;
        _users = users;
        _brands = brands;
    }

    private MaxioAdvancedBilling.MaxioAdvancedBillingClient C => _gw.Client;

    // ---------------------------------------------------------------- plans

    private static PlanDto ToPlan(Product p) => new(
        p.Id ?? 0, p.Handle, p.Name, p.Description,
        (p.PriceInCents ?? 0) / 100m, p.Interval, p.IntervalUnit?.Value,
        p.ProductFamily?.Name, p.ProductFamily?.Id);

    /// <summary>The plans this application offers: non-archived products in non-archived families.</summary>
    private async Task<(List<Product> Plans, bool Truncated)> OfferedPlans(CancellationToken ct)
    {
        var plans = new List<Product>();
        for (var page = 1; page <= MAX_PLAN_PAGES; page++)
        {
            var batch = await _gw.Read("ListProducts", () => C.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PAGE_SIZE }, cancellationToken: ct));
            foreach (var item in batch)
            {
                var p = item.Product;
                // a plan without a handle cannot be subscribed to by handle, so it is not offered
                if (p is null || string.IsNullOrWhiteSpace(p.Handle) || p.ArchivedAt is not null || p.ProductFamily?.ArchivedAt is not null) continue;
                plans.Add(p);
            }
            if (batch.Count < PAGE_SIZE) return (plans, false);
        }
        return (plans, true);
    }

    private async Task<Product> OfferedPlanByHandle(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var (plans, truncated) = await OfferedPlans(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan is not null) return plan;
        if (truncated) throw new BillingException(502, "The plan list is too large to check; try again later.");
        throw new BillingException(404, $"Plan '{handle}' is not offered.");
    }

    public async Task<PlansResponse> ListPlans(CancellationToken requestAborted)
    {
        using var scope = MaxioGateway.ReadScope(requestAborted);
        var (plans, truncated) = await OfferedPlans(scope.Token);
        return new PlansResponse(plans.Select(ToPlan).ToList(), truncated);
    }

    // ---------------------------------------------------------------- customers

    private static string Reference(string userName) => REFERENCE_PREFIX + userName.Trim().ToLowerInvariant();

    private async Task<int?> FindCustomerId(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _gw.Read("ReadCustomerByReference", () => C.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct));
            return r.Customer.Id;
        }
        catch (BillingException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    /// <summary>The Maxio customer standing for the signed-in user, created on first use (repeat row: the read first).</summary>
    private async Task<int> EnsureCustomer(string userName, CancellationToken readCt, CancellationToken writeCt)
    {
        var reference = Reference(userName);
        return await _turns.Take("customer|" + reference, async () =>
        {
            if (await FindCustomerId(reference, readCt) is int existing) return existing;
            var user = await _users.FindByNameAsync(userName)
                ?? throw new BillingException(401, "The signed-in user no longer exists.");
            var email = string.IsNullOrWhiteSpace(user.Email) ? userName : user.Email!;
            var local = email.Split('@')[0];
            var created = await _gw.Write("CreateCustomer",
                () => C.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = email, Reference = reference }
                    }
                }, MaxioGateway.WriteOptions, writeCt),
                async () =>
                {
                    var id = await FindCustomerId(reference, readCt);
                    return id is null ? null : new CustomerResponse { Customer = new Customer { Id = id } };
                });
            return created.Customer.Id ?? throw new BillingException(502, "The billing provider returned no customer id.");
        }, writeCt);
    }

    // ---------------------------------------------------------------- subscriptions

    private static bool IsLive(SubscriptionState? s) =>
        s is not null && s != SubscriptionState.Canceled && s != SubscriptionState.Expired && s != SubscriptionState.FailedToCreate;

    private static SubscriptionDto ToDto(Subscription s, string? note = null)
    {
        var balance = s.BalanceInCents;
        return new SubscriptionDto(
            s.Id ?? 0, s.State?.Value, s.Product?.Handle, s.Product?.Name,
            balance is null ? null : balance <= 0,
            balance is null ? null : Math.Max(balance.Value, 0) / 100m,
            s.CurrentPeriodEndsAt, s.NextAssessmentAt,
            s.CancelAtEndOfPeriod == true, s.CreatedAt, note);
    }

    private async Task<Subscription> ReadSub(int id, CancellationToken ct)
    {
        var r = await _gw.Read("ReadSubscription", () => C.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return r.Subscription ?? throw new BillingException(502, "The billing provider returned no subscription.");
    }

    /// <summary>The subscription, only if it belongs to the caller; another shopper's id looks like a missing one.</summary>
    private async Task<Subscription> LoadOwned(string userName, int id, CancellationToken ct)
    {
        Subscription s;
        try { s = await ReadSub(id, ct); }
        catch (BillingException ex) when (ex.Status == 404) { throw new BillingException(404, "Subscription not found."); }
        if (!string.Equals(s.Customer?.Reference, Reference(userName), StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return s;
    }

    private async Task<Subscription?> FindLiveSubscription(int customerId, string planHandle, CancellationToken ct)
    {
        for (var page = 1; page <= MAX_SUBSCRIPTION_PAGES; page++)
        {
            var batch = await _gw.Read("ListSubscriptions", () => C.Subscriptions.ListSubscriptions(
                new ListSubscriptionsRequest { CustomerId = customerId, Page = page, PerPage = PAGE_SIZE }, cancellationToken: ct));
            foreach (var item in batch)
            {
                var s = item.Subscription;
                if (s is not null && IsLive(s.State)
                    && string.Equals(s.Product?.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
                    return s;
            }
            if (batch.Count < PAGE_SIZE) return null;
        }
        throw new BillingException(502, "The subscription list is too large to check; try again later.");
    }

    public async Task<SubscriptionDto> Subscribe(string userName, string? planHandle, CancellationToken requestAborted)
    {
        using var read = MaxioGateway.ReadScope(requestAborted);
        using var write = MaxioGateway.WriteScope();
        var plan = await OfferedPlanByHandle(planHandle, read.Token);
        var handle = plan.Handle!;
        var customerId = await EnsureCustomer(userName, read.Token, write.Token);

        return await _turns.Take($"subscribe|{customerId}|{handle.ToLowerInvariant()}", async () =>
        {
            if (await FindLiveSubscription(customerId, handle, read.Token) is { } existing)
                return ToDto(existing, "You already hold a subscription to this plan.");

            var site = await _gw.Read("ReadSite", () => C.Sites.ReadSite(cancellationToken: read.Token));
            var method = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            var created = await _gw.Write("CreateSubscription",
                () => C.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription { ProductHandle = handle, CustomerId = customerId, PaymentCollectionMethod = method }
                    }
                }, MaxioGateway.WriteOptions, write.Token),
                async () =>
                {
                    var s = await FindLiveSubscription(customerId, handle, read.Token);
                    return s is null ? null : new SubscriptionResponse { Subscription = s };
                });
            return ToDto(created.Subscription ?? throw new BillingException(502, "The billing provider returned no subscription."));
        }, write.Token);
    }

    public async Task<SubscriptionDto> GetSubscription(string userName, int id, CancellationToken requestAborted)
    {
        using var read = MaxioGateway.ReadScope(requestAborted);
        var s = await LoadOwned(userName, id, read.Token);
        var dto = ToDto(s);
        if (dto.Paid is null) throw new BillingException(502, "The billing provider did not report the subscription's balance.");
        return dto;
    }

    /// <summary>Shared shape of pause / resume / cancel: a repeat is a record already in the target state.</summary>
    private async Task<SubscriptionDto> MoveState(string userName, int id, string operation, Func<Subscription, bool> alreadyThere,
        Func<CancellationToken, Task<SubscriptionResponse>> write, CancellationToken requestAborted)
    {
        using var read = MaxioGateway.ReadScope(requestAborted);
        using var wr = MaxioGateway.WriteScope();
        await LoadOwned(userName, id, read.Token);
        return await _turns.Take("sub|" + id, async () =>
        {
            var current = await ReadSub(id, read.Token);
            if (alreadyThere(current)) return ToDto(current);
            var done = await _gw.Write(operation, () => write(wr.Token), async () =>
            {
                var s = await ReadSub(id, read.Token);
                return alreadyThere(s) ? new SubscriptionResponse { Subscription = s } : null;
            });
            return ToDto(done.Subscription ?? await ReadSub(id, read.Token));
        }, wr.Token);
    }

    public Task<SubscriptionDto> Pause(string userName, int id, CancellationToken ct) =>
        MoveState(userName, id, "PauseSubscription", s => s.State == SubscriptionState.OnHold,
            w => C.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, MaxioGateway.WriteOptions, w), ct);

    public Task<SubscriptionDto> Resume(string userName, int id, CancellationToken ct) =>
        MoveState(userName, id, "ResumeSubscription", s => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing,
            w => C.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, MaxioGateway.WriteOptions, w), ct);

    public Task<SubscriptionDto> Cancel(string userName, int id, CancellationToken ct) =>
        MoveState(userName, id, "CancelSubscription", s => s.State == SubscriptionState.Canceled,
            w => C.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, MaxioGateway.WriteOptions, w), ct);

    private Task<SubscriptionResponse> Reactivate(int id, CancellationToken read, CancellationToken write) =>
        _gw.Write("ReactivateSubscription",
            () => C.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
            }, MaxioGateway.WriteOptions, write),
            async () =>
            {
                var s = await ReadSub(id, read);
                return IsLive(s.State) ? new SubscriptionResponse { Subscription = s } : null;
            });

    public async Task<SubscriptionDto> Restart(string userName, int id, CancellationToken requestAborted)
    {
        using var read = MaxioGateway.ReadScope(requestAborted);
        using var wr = MaxioGateway.WriteScope();
        await LoadOwned(userName, id, read.Token);
        return await _turns.Take("sub|" + id, async () =>
        {
            var current = await ReadSub(id, read.Token);
            if (current.State == SubscriptionState.Canceled)
            {
                var done = await Reactivate(id, read.Token, wr.Token);
                return ToDto(done.Subscription ?? await ReadSub(id, read.Token));
            }
            if (!IsLive(current.State))
                throw new BillingException(409, $"A subscription in state '{current.State?.Value}' cannot be restarted.");
            if (current.CancelAtEndOfPeriod == true || current.DelayedCancelAt is not null)
            {
                await _gw.Write("CancelDelayedCancellation",
                    () => C.SubscriptionStatus.CancelDelayedCancellation(new CancelDelayedCancellationRequest { SubscriptionId = id }, MaxioGateway.WriteOptions, wr.Token),
                    async () =>
                    {
                        var s = await ReadSub(id, read.Token);
                        return s.CancelAtEndOfPeriod != true && s.DelayedCancelAt is null ? new DelayedCancellationResponse() : null;
                    });
                return ToDto(await ReadSub(id, read.Token));
            }
            return ToDto(current);
        }, wr.Token);
    }

    public async Task<SubscriptionDto> Switch(string userName, int id, string? planHandle, CancellationToken requestAborted)
    {
        using var read = MaxioGateway.ReadScope(requestAborted);
        using var wr = MaxioGateway.WriteScope();
        var target = await OfferedPlanByHandle(planHandle, read.Token);
        var handle = target.Handle!;
        await LoadOwned(userName, id, read.Token);
        return await _turns.Take("sub|" + id, async () =>
        {
            bool OnTarget(Subscription s) => string.Equals(s.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase);
            async Task<SubscriptionResponse?> Reread()
            {
                var s = await ReadSub(id, read.Token);
                return OnTarget(s) ? new SubscriptionResponse { Subscription = s } : null;
            }

            var current = await ReadSub(id, read.Token);
            var wasCanceled = current.State == SubscriptionState.Canceled;
            if (OnTarget(current) && !wasCanceled) return ToDto(current);

            if (!wasCanceled && (current.State == SubscriptionState.Active || current.State == SubscriptionState.Trialing))
            {
                var moved = await _gw.Write("MigrateSubscriptionProduct",
                    () => C.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = handle } }
                    }, MaxioGateway.WriteOptions, wr.Token), Reread);
                return ToDto(moved.Subscription ?? await ReadSub(id, read.Token));
            }

            // Any other state, a cancelled subscription included: change the product with the update call.
            if (!OnTarget(current))
            {
                await _gw.Write("UpdateSubscription.ProductHandle",
                    () => C.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } }
                    }, MaxioGateway.WriteOptions, wr.Token), Reread);
            }
            // Switching puts the shopper on the new plan: a cancelled subscription is brought back with it.
            if (wasCanceled) await Reactivate(id, read.Token, wr.Token);
            return ToDto(await ReadSub(id, read.Token));
        }, wr.Token);
    }

    // ---------------------------------------------------------------- usage

    public async Task<UsageResponse> Usage(string userName, int id, string? dateText, CancellationToken requestAborted)
    {
        if (!DateTime.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, formatted YYYY-MM-DD.");
        using var read = MaxioGateway.ReadScope(requestAborted);
        var ct = read.Token;
        await LoadOwned(userName, id, ct);
        var components = await _gw.Read("ListSubscriptionComponents", () => C.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));

        var result = new List<ComponentUsageDto>();
        foreach (var item in components)
        {
            var comp = item.Component;
            if (comp?.ComponentId is not int componentId || comp.Kind != ComponentKind.MeteredComponent) continue;

            var rows = new List<UsageRow>();
            var truncated = true;
            decimal total = 0;
            for (var page = 1; page <= MAX_USAGE_PAGES; page++)
            {
                var batch = await _gw.Read("ListUsages", () => C.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = componentId,
                    // a wide window of whole days; the exact day is picked below
                    SinceDate = new DateTimeOffset(day.AddDays(-1), TimeSpan.Zero),
                    UntilDate = new DateTimeOffset(day.AddDays(1), TimeSpan.Zero),
                    Page = page,
                    PerPage = PAGE_SIZE
                }, cancellationToken: ct));
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u?.CreatedAt is not { } at || at.Date != day.Date) continue;
                    string? text = null;
                    if (u.Quantity is { } q)
                    {
                        if (q.TryGetInt(out var qi)) { text = qi.ToString(CultureInfo.InvariantCulture); total += qi; }
                        else if (q.TryGetString(out var qs))
                        {
                            text = qs;
                            if (decimal.TryParse(qs, NumberStyles.Any, CultureInfo.InvariantCulture, out var qd)) total += qd;
                        }
                    }
                    rows.Add(new UsageRow(u.Id, text, u.Memo, at));
                }
                if (batch.Count < PAGE_SIZE) { truncated = false; break; }
            }
            result.Add(new ComponentUsageDto(componentId, comp.ComponentHandle, comp.Name, comp.UnitName, total, rows, truncated));
        }
        return new UsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result);
    }

    // ---------------------------------------------------------------- staff: plans

    public async Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, string? brand, CancellationToken requestAborted)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (monthlyPrice is null || monthlyPrice <= 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
            throw new BillingException(400, "monthlyPrice must be greater than zero with at most two decimals.");
        if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "brand is required.");

        var catalogBrand = (await _brands.ListAsync(requestAborted))
            .FirstOrDefault(b => string.Equals(b.Brand, brand.Trim(), StringComparison.OrdinalIgnoreCase));
        if (catalogBrand is null) throw new BillingException(422, $"Brand '{brand}' is not one of the shop's catalog brands.");

        using var read = MaxioGateway.ReadScope(requestAborted);
        using var wr = MaxioGateway.WriteScope();
        var familyId = await _turns.Take("family|" + catalogBrand.Brand.ToLowerInvariant(), async () =>
        {
            async Task<ProductFamily?> Find()
            {
                var list = await _gw.Read("ListProductFamilies", () => C.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: read.Token));
                return list.Select(f => f.ProductFamily).FirstOrDefault(f => f is not null && f.ArchivedAt is null
                    && string.Equals(f.Name, catalogBrand.Brand, StringComparison.OrdinalIgnoreCase));
            }
            if (await Find() is { Id: int existing }) return existing;
            var created = await _gw.Write("CreateProductFamily",
                () => C.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = catalogBrand.Brand } }
                }, MaxioGateway.WriteOptions, wr.Token),
                async () => await Find() is { } f ? new ProductFamilyResponse { ProductFamily = f } : null);
            return created.ProductFamily?.Id ?? throw new BillingException(502, "The billing provider returned no product family.");
        }, wr.Token);

        var product = await _gw.Write<ProductResponse>("CreateProduct",
            () => C.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name.Trim(),
                        Handle = MakeHandle(name),
                        Description = name.Trim(),
                        PriceInCents = (long)(monthlyPrice.Value * 100m),
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month
                    }
                }
            }, MaxioGateway.WriteOptions, wr.Token), null);
        return ToPlan(product.Product);
    }

    private static string MakeHandle(string name)
    {
        var slug = new string(name.Trim().ToLowerInvariant().Select(ch => char.IsAsciiLetterOrDigit(ch) ? ch : '-').ToArray());
        slug = System.Text.RegularExpressions.Regex.Replace(slug, "-{2,}", "-").Trim('-');
        if (slug.Length > 40) slug = slug[..40].TrimEnd('-');
        if (slug.Length == 0) slug = "plan";
        return slug + "-" + Guid.NewGuid().ToString("N")[..8];
    }

    // ---------------------------------------------------------------- staff: currency prices

    public async Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken requestAborted)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "currency is required.");
        if (price is null || price <= 0) throw new BillingException(400, "price must be greater than zero.");
        var code = currency.Trim().ToUpperInvariant();
        using var read = MaxioGateway.ReadScope(requestAborted);
        using var wr = MaxioGateway.WriteScope();
        var ct = read.Token;

        var (plans, truncated) = await OfferedPlans(ct);
        var plan = plans.FirstOrDefault(p => p.Id == planId);
        if (plan is null)
            throw truncated ? new BillingException(502, "The plan list is too large to check; try again later.")
                            : new BillingException(404, $"Plan {planId} is not offered.");

        var site = await _gw.Read("ReadSite", () => C.Sites.ReadSite(cancellationToken: ct));
        var allowed = site.Site.NonPrimaryCurrencies ?? [];
        if (!allowed.Any(c => string.Equals(c, code, StringComparison.OrdinalIgnoreCase)))
            throw new BillingException(422, $"Currency '{code}' is not enabled on the billing site (enabled non-primary currencies: {(allowed.Count == 0 ? "none" : string.Join(", ", allowed))}).");

        var pricePointId = plan.DefaultProductPricePointId
            ?? throw new BillingException(422, "The plan has no default price point to price.");

        async Task<CurrencyPrice?> Existing()
        {
            var pp = await _gw.Read("ReadProductPricePoint", () => C.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = planId,
                PricePointId = pricePointId,
                CurrencyPrices = true
            }, cancellationToken: ct));
            return pp.PricePoint?.CurrencyPrices?.FirstOrDefault(c =>
                string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);
        }
        decimal Amount(CurrencyPrice c) => (decimal)(c.Price ?? 0);

        return await _turns.Take($"currency|{planId}|{code}", async () =>
        {
            var existing = await Existing();
            if (existing is not null && Amount(existing) == price) return new CurrencyPriceDto(planId, code, Amount(existing), existing.FormattedPrice);

            async Task<CurrencyPricesResponse?> Reconcile()
            {
                var e = await Existing();
                return e is not null && Amount(e) == price ? new CurrencyPricesResponse { CurrencyPrices = [e] } : null;
            }
            CurrencyPricesResponse? done = null;
            if (existing is null)
            {
                // the create call takes whole currency units; a fractional price is set exactly by the update that follows
                done = await _gw.Write("CreateProductCurrencyPrices",
                    () => C.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice { Currency = code, Price = (int)decimal.Round(price.Value, MidpointRounding.AwayFromZero), Role = CurrencyPriceRole.Baseline }]
                        }
                    }, MaxioGateway.WriteOptions, wr.Token), async () => await Existing() is not null ? new CurrencyPricesResponse { CurrencyPrices = [(await Existing())!] } : null);
                existing = done.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase)) ?? await Existing();
            }
            if (existing is not null && Amount(existing) != price)
            {
                done = await _gw.Write("UpdateProductCurrencyPrices",
                    () => C.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = [new UpdateCurrencyPrice { Id = existing.Id!.Value, Price = (double)price.Value }]
                        }
                    }, MaxioGateway.WriteOptions, wr.Token), Reconcile);
            }
            var saved = done?.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase))
                        ?? await Existing();
            return new CurrencyPriceDto(planId, code, saved is null ? price.Value : Amount(saved), saved?.FormattedPrice);
        }, wr.Token);
    }

    // ---------------------------------------------------------------- staff: next billing date

    public async Task<NextBillingDateDto> SetNextBillingDate(int id, string? dateText, CancellationToken requestAborted)
    {
        if (!DateTime.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, formatted YYYY-MM-DD.");
        using var read = MaxioGateway.ReadScope(requestAborted);
        using var wr = MaxioGateway.WriteScope();

        Subscription sub;
        try { sub = await ReadSub(id, read.Token); }
        catch (BillingException ex) when (ex.Status == 404) { throw new BillingException(404, "Subscription not found."); }
        if (sub.Customer?.Reference is not { } cref || !cref.StartsWith(REFERENCE_PREFIX, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw new BillingException(409, $"A subscription in state '{sub.State?.Value}' is not billed on a date.");
        var anchor = sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt
            ?? throw new BillingException(409, "The subscription has no upcoming billing to move.");
        var today = DateTimeOffset.UtcNow.ToOffset(anchor.Offset).Date;
        if (day.Date <= today) throw new BillingException(422, "date must be a future date.");

        bool IsOnDay(Subscription s) => (s.NextAssessmentAt ?? s.CurrentPeriodEndsAt)?.Date == day.Date;
        return await _turns.Take("sub|" + id, async () =>
        {
            var current = await ReadSub(id, read.Token);
            if (!IsOnDay(current))
            {
                // the instant on that date, at the subscription's current time of day, in the site's offset
                var at = new DateTimeOffset(day.Date + anchor.TimeOfDay, anchor.Offset);
                await _gw.Write("UpdateSubscription.NextBillingAt",
                    () => C.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
                    }, MaxioGateway.WriteOptions, wr.Token),
                    async () =>
                    {
                        var s = await ReadSub(id, read.Token);
                        return IsOnDay(s) ? new SubscriptionResponse { Subscription = s } : null;
                    });
                // verify against the record: Maxio rolls over dates it cannot honour
                current = await ReadSub(id, read.Token);
                if (!IsOnDay(current))
                    throw new BillingException(502, "The billing provider did not move the billing date to the requested day.");
            }
            var next = current.NextAssessmentAt ?? current.CurrentPeriodEndsAt;
            return new NextBillingDateDto(id, next!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), current.State?.Value);
        }, wr.Token);
    }
}
