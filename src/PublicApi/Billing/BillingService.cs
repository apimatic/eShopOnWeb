using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// All calls to Maxio. Maxio is the system of record: a plan is a Maxio product (its brand is the product family
/// "brand-{CatalogBrand.Id}"), a shopper is a Maxio customer (reference "eshop:{user name}").
/// </summary>
public partial class BillingService
{
    private const int PageSize = 200;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(90);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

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

    // ------------------------------------------------------------------ shopper

    public Task<PlanListDto> ListPlansAsync(CancellationToken ct) => Bounded(ct, async t =>
    {
        var (products, truncated) = await OfferedProductsAsync(t);
        var brands = (await _brands.ListAsync(t)).ToDictionary(b => b.Id, b => b.Brand);
        var site = await ReadSiteAsync(t);
        return new PlanListDto(products.Select(p => ToPlan(p, brands, site.Currency)).ToList(), truncated);
    });

    public Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        var plan = await RequireOfferedPlanAsync(planHandle.Trim(), t);
        var site = await ReadSiteAsync(t);
        var reference = CustomerReference(userName);
        var customerId = await EnsureCustomerAsync(userName, reference, t);

        return await WithClaim($"sub:{reference}:{plan.Handle}", "You are already subscribing to this plan.", async () =>
        {
            var existing = await Call("ListCustomerSubscriptions",
                (o, c) => _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, o, c), t);
            if (existing.Any(s => s.Subscription?.Product?.Handle == plan.Handle && IsLive(s.Subscription.State)))
                throw new BillingException(409, "You already have a live subscription to this plan.");

            var subReference = Guid.NewGuid().ToString("N");
            var body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = plan.Handle,
                    CustomerId = customerId,
                    Reference = subReference,
                    // No card is taken, so the collection method must be one that needs none; which exist depends on the site.
                    PaymentCollectionMethod = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice,
                },
            };
            var created = await Write<SubscriptionResponse, CreateSubscriptionError>("CreateSubscription",
                (o, c) => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest { Body = body }, o, c),
                e => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null, t,
                settle: async () =>
                {
                    try { return await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = subReference }, NoRetry, t); }
                    catch (ApiException ex) when ((int)ex.StatusCode == 404) { return null; }
                });
            var sub = created.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
            return await ToDtoAsync(sub, site, t);
        }, allowWait: false, t);
    });

    public Task<SubscriptionDto> GetAsync(string userName, int subscriptionId, CancellationToken ct) => Bounded(ct, async t =>
    {
        var sub = await ReadOwnedAsync(userName, subscriptionId, t);
        return await ToDtoAsync(sub, await ReadSiteAsync(t), t);
    });

    public Task<SubscriptionDto> PauseAsync(string userName, int subscriptionId, CancellationToken ct) => Bounded(ct, async t =>
    {
        var sub = await ReadOwnedAsync(userName, subscriptionId, t);
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw new BillingException(409, $"A subscription that is {StateText(sub)} cannot be paused; only active subscriptions can.");
        if (sub.NextAssessmentAt is DateTimeOffset next && next - DateTimeOffset.UtcNow < TimeSpan.FromHours(24))
            throw new BillingException(409, "A subscription cannot be paused within 24 hours of its next billing.");
        var r = await Write<SubscriptionResponse, PauseSubscriptionError>("PauseSubscription",
            (o, c) => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = subscriptionId }, o, c),
            e => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null, t, conflictStatus: 409,
            settle: SettleState(subscriptionId, t, s => s == SubscriptionState.OnHold));
        return await ToDtoAsync(r.Subscription ?? throw new BillingException(502, "Maxio returned no subscription."), await ReadSiteAsync(t), t);
    });

    public Task<SubscriptionDto> ResumeAsync(string userName, int subscriptionId, CancellationToken ct) => Bounded(ct, async t =>
    {
        var sub = await ReadOwnedAsync(userName, subscriptionId, t);
        if (sub.State != SubscriptionState.OnHold)
            throw new BillingException(409, $"A subscription that is {StateText(sub)} cannot be resumed; only paused subscriptions can.");
        var r = await Write<SubscriptionResponse, ResumeSubscriptionError>("ResumeSubscription",
            (o, c) => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = subscriptionId }, o, c),
            e => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null, t, conflictStatus: 409,
            settle: SettleState(subscriptionId, t, s => s != SubscriptionState.OnHold));
        return await ToDtoAsync(r.Subscription ?? throw new BillingException(502, "Maxio returned no subscription."), await ReadSiteAsync(t), t);
    });

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct) => Bounded(ct, async t =>
    {
        var sub = await ReadOwnedAsync(userName, subscriptionId, t);
        if (sub.State == SubscriptionState.Canceled) throw new BillingException(409, "The subscription is already cancelled.");
        if (!IsLive(sub.State) && sub.State != SubscriptionState.OnHold)
            throw new BillingException(409, $"A subscription that is {StateText(sub)} cannot be cancelled.");
        var r = await Write<SubscriptionResponse, CancelSubscriptionError>("CancelSubscription",
            (o, c) => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, o, c),
            e => e.TryGetCancelSubscriptionErrorResponse(out var x)
                ? (x.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : x.TryGetSingleErrorResponse1(out var s) ? s.Error : null)
                : null, t, conflictStatus: 409,
            settle: SettleState(subscriptionId, t, s => s == SubscriptionState.Canceled));
        return await ToDtoAsync(r.Subscription ?? throw new BillingException(502, "Maxio returned no subscription."), await ReadSiteAsync(t), t);
    });

    public Task<SubscriptionDto> RestartAsync(string userName, int subscriptionId, CancellationToken ct) => Bounded(ct, async t =>
    {
        var sub = await ReadOwnedAsync(userName, subscriptionId, t);
        if (sub.State != SubscriptionState.Canceled)
            throw new BillingException(409, $"Only a cancelled subscription can be restarted; this one is {StateText(sub)}.");
        var r = await Write<SubscriptionResponse, ReactivateSubscriptionError>("ReactivateSubscription",
            (o, c) => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = subscriptionId,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true, IncludeTrial = false },
            }, o, c),
            e => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null, t, conflictStatus: 409,
            settle: SettleState(subscriptionId, t, s => s != SubscriptionState.Canceled));
        return await ToDtoAsync(r.Subscription ?? throw new BillingException(502, "Maxio returned no subscription."), await ReadSiteAsync(t), t);
    });

    public Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string? planHandle, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        var sub = await ReadOwnedAsync(userName, subscriptionId, t);
        var plan = await RequireOfferedPlanAsync(planHandle.Trim(), t);
        if (sub.Product?.Handle == plan.Handle) throw new BillingException(409, "The subscription is already on that plan.");
        if (sub.State == SubscriptionState.Pending || sub.State == SubscriptionState.FailedToCreate
            || sub.State == SubscriptionState.Assessing || sub.State == SubscriptionState.Expired)
            throw new BillingException(409, $"A subscription that is {StateText(sub)} cannot be switched.");

        var body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } };
        await Write<SubscriptionResponse, UpdateSubscriptionError>("UpdateSubscription",
            (o, c) => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest { SubscriptionId = subscriptionId, Body = body }, o, c),
            e => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null, t, conflictStatus: 409,
            settle: async () =>
            {
                var again = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, null, t);
                return again.Subscription?.Product?.Handle == plan.Handle ? again : null;
            });

        var after = await ReadOwnedAsync(userName, subscriptionId, t);
        if (after.Product?.Handle != plan.Handle)
            throw new BillingException(502, "Maxio did not move the subscription to the new plan.");
        return await ToDtoAsync(after, await ReadSiteAsync(t), t);
    });

    public Task<UsageDto> UsageAsync(string userName, int subscriptionId, string? date, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, as YYYY-MM-DD.");
        var sub = await ReadOwnedAsync(userName, subscriptionId, t);
        var offset = AccountOffset(sub);

        var components = await Call("ListSubscriptionComponents",
            (o, c) => _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = subscriptionId }, o, c), t);
        var truncated = false;
        var result = new List<UsageComponentDto>();
        foreach (var comp in components.Select(c => c.Component).Where(c => c != null && c.Kind == ComponentKind.MeteredComponent && c.ComponentId != null))
        {
            decimal total = 0;
            var page = 1;
            while (true)
            {
                var pageNo = page;
                var usages = await Call("ListUsages", (o, c) => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = subscriptionId,
                    ComponentId = comp!.ComponentId!.Value,
                    // Calendar days on the billing account's calendar: day D, and the day after it.
                    SinceDate = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset),
                    UntilDate = new DateTimeOffset(day.AddDays(1).ToDateTime(new TimeOnly(12, 0)), offset),
                    Page = pageNo,
                    PerPage = PageSize,
                }, o, c), t);
                foreach (var u in usages.Select(x => x.Usage).Where(x => x != null))
                {
                    if (u!.CreatedAt is DateTimeOffset at && DateOnly.FromDateTime(at.ToOffset(offset).DateTime) != day) continue;
                    total += QuantityOf(u.Quantity);
                }
                if (usages.Count < PageSize) break;
                if (++page > 50) { truncated = true; break; }
            }
            result.Add(new UsageComponentDto(comp!.ComponentId, comp.ComponentHandle, comp.Name, comp.UnitName, total));
        }
        return new UsageDto(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result.Sum(r => r.Total), result, truncated);
    });

    // -------------------------------------------------------------------- staff

    public Task<PlanDto> CreatePlanAsync(string? name, decimal monthlyPrice, int brandId, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "A plan needs a name.");
        if (monthlyPrice <= 0 || monthlyPrice > 10_000_000m) throw new BillingException(400, "monthlyPrice must be greater than zero.");
        var cents = monthlyPrice * 100m;
        if (cents != decimal.Truncate(cents)) throw new BillingException(400, "monthlyPrice can have at most two decimals.");
        var brand = await _brands.GetByIdAsync(brandId, t);
        if (brand == null) throw new BillingException(400, $"Brand {brandId} is not in the shop's catalog.");

        var handle = $"p{brandId}-{Slug(name)}";
        var site = await ReadSiteAsync(t);
        var family = await WithClaim($"family:{brandId}", $"Brand {brandId} is being set up; try again.", async () =>
            await FindFamilyAsync(FamilyHandle(brandId), t) ?? await CreateFamilyAsync(FamilyHandle(brandId), brand.Brand, t), allowWait: true, t);

        var product = await WithClaim($"plan:{handle}", "A plan with that name is already being created.", () =>
            CreateProductAsync(handle, name.Trim(), (long)cents, family, t), allowWait: false, t);

        return ToPlan(product, new Dictionary<int, string> { [brand.Id] = brand.Brand }, site.Currency);
    });

    public Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string? currency, decimal price, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "currency is required.");
        if (price <= 0) throw new BillingException(400, "price must be greater than zero.");
        var code = currency.Trim().ToUpperInvariant();
        var site = await ReadSiteAsync(t);
        if (string.Equals(site.Currency, code, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(409, $"{code} is the plan's own currency; its price is the plan's monthly price.");
        if (site.NonPrimaryCurrencies == null || !site.NonPrimaryCurrencies.Contains(code, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(400, $"{code} is not a currency enabled on the billing site.");

        var (products, truncated) = await OfferedProductsAsync(t);
        var product = products.FirstOrDefault(p => p.Id == planId);
        if (product == null)
            throw new BillingException(truncated ? 502 : 404, truncated ? "The plan list is incomplete; try again." : $"There is no plan {planId}.");
        if (product.DefaultProductPricePointId is not int pricePointId)
            throw new BillingException(502, "Maxio returned the plan without a default price point.");

        return await WithClaim($"ccy:{pricePointId}:{code}", "A price for that currency is being set.", async () =>
        {
            var existing = await FindCurrencyPriceAsync(planId, pricePointId, code, t);
            if (existing?.Id is int existingId)
                await UpdateCurrencyPriceAsync(existingId, pricePointId, price, t);
            else
            {
                // Create takes a whole number only, so the exact value is then set with the update operation.
                await CreateCurrencyPriceAsync(pricePointId, code, price, t);
                var created = await FindCurrencyPriceAsync(planId, pricePointId, code, t)
                    ?? throw new BillingException(502, "Maxio did not confirm the new currency price.");
                if (created.Price != (double)price && created.Id is int createdId)
                    await UpdateCurrencyPriceAsync(createdId, pricePointId, price, t);
            }
            var check = await FindCurrencyPriceAsync(planId, pricePointId, code, t);
            if (check?.Price is not double recorded || Math.Abs(recorded - (double)price) > 0.0001)
                throw new BillingException(502, "Maxio did not record the requested currency price.");
            return new CurrencyPriceDto(planId, code, (decimal)recorded);
        }, allowWait: false, t);
    });

    public Task<NextBillingDateDto> SetNextBillingDateAsync(int subscriptionId, string? date, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, as YYYY-MM-DD.");
        var read = await Call("ReadSubscription",
            (o, c) => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, o, c), t,
            notFound: "There is no such subscription.");
        var s = read.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
        if (s.State != SubscriptionState.Active && s.State != SubscriptionState.Trialing)
            throw new BillingException(409, $"A subscription that is {StateText(s)} is not billed on a schedule, so its next billing date cannot be set.");
        var offset = AccountOffset(s);
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
        if (day <= today) throw new BillingException(400, "The next billing date must be after today.");

        // Noon on the requested day in the billing account's zone: the same calendar day for the account.
        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
        await Write<SubscriptionResponse, UpdateSubscriptionError>("UpdateSubscription",
            (o, c) => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = subscriptionId,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
            }, o, c),
            e => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null, t, conflictStatus: 409,
            settle: async () =>
            {
                var again = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, null, t);
                return BillsOn(again.Subscription, day) ? again : null;
            });

        var after = await Call("ReadSubscription",
            (o, c) => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, o, c), t);
        if (!BillsOn(after.Subscription, day))
            throw new BillingException(502, "Maxio did not schedule billing for that date.");
        return new NextBillingDateDto(subscriptionId, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    });
}
