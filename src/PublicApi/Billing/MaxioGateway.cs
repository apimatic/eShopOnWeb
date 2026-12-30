using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Every call to Maxio. Business rules, ownership, repeats and error translation live here so that
/// each endpoint stays thin. Subscriptions are tied to the JWT identity through the Maxio customer
/// <c>reference</c> ("eshop:" + user name).
/// </summary>
public class MaxioGateway
{
    private const int PER_PAGE = 200;
    private const int MAX_PLAN_PAGES = 50;
    private const int MAX_INVOICE_PAGES = 25;
    private const int MAX_USAGE_PAGES = 25;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    // One shared retries-off RequestOptions: every write is sent once.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private static readonly string[] Live = { "active", "trialing" };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly ILogger<MaxioGateway> _logger;
    private readonly SemaphoreSlim _siteLimit = new(4, 4); // Maxio queues more than 4 concurrent calls per site
    private readonly SemaphoreSlim[] _turns = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public MaxioGateway(MaxioAdvancedBillingClient client, ILogger<MaxioGateway> logger)
    {
        _client = client;
        _logger = logger;
    }

    public static string OwnerKey(string userName) => "eshop:" + userName.Trim().ToLowerInvariant();

    // ------------------------------------------------------------------ plans

    public async Task<PlanListResult> ListPlansAsync(CancellationToken ct)
    {
        using var cts = Deadline(ct, write: false);
        var (products, truncated) = await WalkProductsAsync(cts.Token);
        return new PlanListResult(products.Where(IsOffered).Select(ToPlan).ToList(), truncated);
    }

    private static bool IsOffered(Product p) =>
        p.ArchivedAt == null && !string.IsNullOrWhiteSpace(p.Handle) && p.RequireCreditCard != true;

    private static PlanDto ToPlan(Product p) =>
        new(p.Id, p.Handle, p.Name, p.Description, (p.PriceInCents ?? 0) / 100m, p.ProductFamily?.Name,
            p.Interval, p.IntervalUnit?.Value);

    private async Task<(List<Product> Products, bool Truncated)> WalkProductsAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MAX_PLAN_PAGES; page++)
        {
            var p = page;
            var batch = await Read(() => _client.Products.ListProducts(new ListProductsRequest { Page = p, PerPage = PER_PAGE }, cancellationToken: ct));
            all.AddRange(batch.Select(b => b.Product).Where(x => x != null)!);
            if (batch.Count < PER_PAGE) return (all, false);
        }
        return (all, true);
    }

    /// <summary>The offered plan with this handle, from a fresh walk. 404 when absent, 503 when the walk was cut short.</summary>
    private async Task<Product> RequireOfferedByHandleAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "A plan handle is required.");
        var (products, truncated) = await WalkProductsAsync(ct);
        var plan = products.FirstOrDefault(p => IsOffered(p) && string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan != null) return plan;
        if (truncated) throw new BillingException(503, "The plan catalog is too large to verify the plan; try again later.");
        throw new BillingException(404, $"Unknown plan '{handle}'. Use GET /api/plans to see the plans you can subscribe to.");
    }

    private async Task<Product> RequireOfferedByIdAsync(long planId, CancellationToken ct)
    {
        var (products, truncated) = await WalkProductsAsync(ct);
        var plan = products.FirstOrDefault(p => IsOffered(p) && p.Id == planId);
        if (plan != null) return plan;
        if (truncated) throw new BillingException(503, "The plan catalog is too large to verify the plan; try again later.");
        throw new BillingException(404, $"Unknown plan {planId}.");
    }

    // ------------------------------------------------------------------ customer

    private async Task<Customer?> FindCustomerAsync(string owner, CancellationToken ct)
    {
        try
        {
            var resp = await Read(() => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = owner }, cancellationToken: ct));
            return resp.Customer;
        }
        catch (BillingException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    private async Task<Customer> EnsureCustomerAsync(string owner, string userName, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(owner, ct);
        if (existing != null) return existing;

        var email = userName.Contains('@') ? userName.Trim() : userName.Trim() + "@eshop.local";
        var first = email[..email.IndexOf('@')];
        var body = new CreateCustomerRequest
        {
            Customer = new CreateCustomer { FirstName = first, LastName = first, Email = email, Reference = owner }
        };
        try
        {
            var created = await Write(
                () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest { Body = body }, SendOnce, ct),
                (CreateCustomerError e) => e.TryGetCustomerErrorResponseModel(out var m) ? m.Errors?.ToString() : null);
            return created.Customer;
        }
        catch (BillingException ex) when (ex.OutcomeUnknown || ex.Status == 422)
        {
            // dropped connection, or "reference already taken": the customer may exist now.
            var again = await FindCustomerAsync(owner, ct);
            if (again != null) return again;
            throw;
        }
    }

    // ------------------------------------------------------------------ subscribe

    public async Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(string userName, string? planHandle, CancellationToken ct)
    {
        using var cts = Deadline(ct, write: true);
        var token = cts.Token;
        var owner = OwnerKey(userName);
        var plan = await RequireOfferedByHandleAsync(planHandle, token); // invariant: handle must be offered
        return await Turn("sub:" + owner + ":" + plan.Handle!.ToLowerInvariant(), async () =>
        {
            var customer = await EnsureCustomerAsync(owner, userName, token);
            var customerId = customer.Id ?? throw new BillingException(502, "Billing system returned a customer without an id.");

            // A shopper holds one live subscription per plan, several plans at once: a second request is a repeat.
            var held = await FindLiveAsync(customerId, owner, plan.Handle!, token);
            if (held != null) return (ToDto(held), false);

            var body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = plan.Handle,
                    CustomerId = customerId,
                    PaymentCollectionMethod = await CollectionMethodAsync(token),
                }
            };
            try
            {
                var created = await Write(
                    () => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest { Body = body }, SendOnce, token),
                    (CreateSubscriptionError e) => e.TryGetErrorListResponseModel(out var m) ? Join(m) : null);
                return (ToDto(created.Subscription), true);
            }
            catch (BillingException ex) when (ex.OutcomeUnknown)
            {
                var found = await FindLiveAsync(customerId, owner, plan.Handle!, token);
                if (found != null) return (ToDto(found), false);
                throw;
            }
        });
    }

    private async Task<CollectionMethod> CollectionMethodAsync(CancellationToken ct)
    {
        // No card details: the subscription is billed on invoice (or remittance), never by card.
        var site = await Read(() => _client.Sites.ReadSite(cancellationToken: ct));
        return site.Site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
    }

    private async Task<Subscription?> FindLiveAsync(int customerId, string owner, string handle, CancellationToken ct)
    {
        var subs = await Read(
            () => _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct));
        return subs.Select(s => s.Subscription).FirstOrDefault(s =>
            s != null && s.Customer?.Reference == owner
            && string.Equals(s.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase)
            && !Is(s, "canceled", "expired", "failed_to_create"));
    }

    // ------------------------------------------------------------------ read subscription

    public async Task<SubscriptionDto> GetSubscriptionAsync(string userName, int id, CancellationToken ct)
    {
        using var cts = Deadline(ct, write: false);
        var sub = await LoadOwnedAsync(OwnerKey(userName), id, cts.Token);
        var paid = await IsPaidAsync(sub, cts.Token);
        return ToDto(sub) with { Paid = paid };
    }

    private async Task<Subscription> LoadOwnedAsync(string owner, int id, CancellationToken ct)
    {
        Subscription? sub;
        try
        {
            sub = (await Read(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct))).Subscription;
        }
        catch (BillingException ex) when (ex.Status == 404)
        {
            throw NotYours(id);
        }
        // someone else's subscription answers exactly like a missing one
        if (sub == null || sub.Customer?.Reference != owner) throw NotYours(id);
        return sub;
    }

    private static BillingException NotYours(int id) => new(404, $"Subscription {id} was not found.");

    private async Task<bool> IsPaidAsync(Subscription sub, CancellationToken ct)
    {
        if (sub.BalanceInCents is long b && b != 0) return false;
        if (Is(sub, "past_due", "unpaid", "soft_failure")) return false;

        var complete = false;
        for (var page = 1; page <= MAX_INVOICE_PAGES; page++)
        {
            var p = page;
            var resp = await Read(() => _client.Invoices.ListInvoices(
                new ListInvoicesRequest { SubscriptionId = sub.Id, Page = p, PerPage = PER_PAGE }, cancellationToken: ct));
            foreach (var inv in resp.Invoices)
            {
                var status = inv.Status?.Value;
                if (status is "open" or "pending" or "processing"
                    && decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return false;
            }
            if (resp.Invoices.Count < PER_PAGE) { complete = true; break; }
        }
        // `paid` is never asserted true from partial data
        if (!complete) throw new BillingException(503, "Too many invoices to confirm that the subscription is paid; try again later.");
        return true;
    }

    // ------------------------------------------------------------------ pause / resume / cancel / restart

    public Task<SubscriptionDto> PauseAsync(string userName, int id, CancellationToken ct) =>
        Transition(userName, id, ct,
            done: s => Is(s, "on_hold"),
            guard: s => Is(s, "active", "trialing", "soft_failure", "past_due") ? null : $"A subscription in state '{St(s)}' cannot be paused.",
            write: t => Write(
                () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, SendOnce, t),
                (PauseSubscriptionError e) => e.TryGetErrorListResponseModel(out var m) ? Join(m) : null));

    public Task<SubscriptionDto> ResumeAsync(string userName, int id, CancellationToken ct) =>
        Transition(userName, id, ct,
            done: s => Is(s, Live),
            guard: s => Is(s, "on_hold") ? null : $"A subscription in state '{St(s)}' cannot be resumed; only a paused subscription can.",
            write: t => Write(
                () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, SendOnce, t),
                (ResumeSubscriptionError e) => e.TryGetErrorListResponseModel(out var m) ? Join(m) : null));

    public Task<SubscriptionDto> CancelAsync(string userName, int id, CancellationToken ct) =>
        Transition(userName, id, ct,
            done: s => Is(s, "canceled"),
            guard: s => Is(s, "expired") ? "The subscription has already expired." : null,
            write: t => Write(
                () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, SendOnce, t),
                (CancelSubscriptionError e) => e.TryGetCancelSubscriptionErrorResponse(out var m) ? CancelReason(m) : null));

    public Task<SubscriptionDto> RestartAsync(string userName, int id, CancellationToken ct) =>
        Transition(userName, id, ct,
            done: s => Is(s, Live),
            guard: s => Is(s, "canceled", "unpaid", "trial_ended") ? null
                : Is(s, "on_hold") ? "The subscription is paused; resume it instead."
                : $"A subscription in state '{St(s)}' cannot be restarted; only a cancelled subscription can.",
            write: t => ReactivateAsync(id, t));

    private Task<SubscriptionResponse> ReactivateAsync(int id, CancellationToken t) =>
        Write(
            () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, SendOnce, t),
            (ReactivateSubscriptionError e) => e.TryGetErrorListResponseModel(out var m) ? Join(m) : null);

    /// <summary>
    /// A state change on the caller's own subscription. When the record is already in the target state the
    /// request is a repeat and the record is the answer; otherwise the write is sent once, and after a
    /// dropped call the record is read once more.
    /// </summary>
    private async Task<SubscriptionDto> Transition(string userName, int id, CancellationToken ct,
        Func<Subscription, bool> done, Func<Subscription, string?> guard,
        Func<CancellationToken, Task<SubscriptionResponse>> write)
    {
        using var cts = Deadline(ct, write: true);
        var token = cts.Token;
        var owner = OwnerKey(userName);
        return await Turn("sub-id:" + id, async () =>
        {
            var sub = await LoadOwnedAsync(owner, id, token);
            if (done(sub)) return ToDto(sub);
            var refusal = guard(sub);
            if (refusal != null) throw new BillingException(409, refusal);
            try
            {
                var resp = await write(token);
                return ToDto(resp.Subscription);
            }
            catch (BillingException ex) when (ex.OutcomeUnknown)
            {
                var now = await LoadOwnedAsync(owner, id, token);
                if (done(now)) return ToDto(now);
                throw;
            }
        });
    }

    // ------------------------------------------------------------------ switch plan

    public async Task<SubscriptionDto> SwitchAsync(string userName, int id, string? newHandle, CancellationToken ct)
    {
        using var cts = Deadline(ct, write: true);
        var token = cts.Token;
        var owner = OwnerKey(userName);
        var plan = await RequireOfferedByHandleAsync(newHandle, token); // invariant: new plan must be offered
        var handle = plan.Handle!;
        return await Turn("sub-id:" + id, async () =>
        {
            var sub = await LoadOwnedAsync(owner, id, token);
            bool OnNewPlan(Subscription s) => Is(s, Live) && string.Equals(s.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase);
            if (OnNewPlan(sub)) return ToDto(sub);

            try
            {
                if (Is(sub, "canceled"))
                    await ReactivateAsync(id, token); // a cancelled subscription is restarted first
                else if (!Is(sub, Live))
                    throw new BillingException(409, $"A subscription in state '{St(sub)}' cannot be switched to another plan.");

                var body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = handle }
                };
                var resp = await Write(
                    () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest { SubscriptionId = id, Body = body }, SendOnce, token),
                    (MigrateSubscriptionProductError e) => e.TryGetErrorListResponseModel(out var m) ? Join(m) : null);
                return ToDto(resp.Subscription);
            }
            catch (BillingException ex) when (ex.OutcomeUnknown)
            {
                var now = await LoadOwnedAsync(owner, id, token);
                if (OnNewPlan(now)) return ToDto(now);
                throw;
            }
        });
    }

    // ------------------------------------------------------------------ usage for a day

    public async Task<UsageResult> UsageAsync(string userName, int id, DateTime day, CancellationToken ct)
    {
        using var cts = Deadline(ct, write: false);
        var token = cts.Token;
        var sub = await LoadOwnedAsync(OwnerKey(userName), id, token);
        var components = await Read(
            () => _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: token));

        var since = new DateTimeOffset(day.Date, TimeSpan.Zero);
        var until = since.AddDays(1);
        var result = new List<UsageComponentDto>();
        var truncated = false;
        foreach (var c in components.Select(x => x.Component).Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent))
        {
            var componentId = c!.ComponentId!.Value;
            decimal total = 0;
            var complete = false;
            for (var page = 1; page <= MAX_USAGE_PAGES; page++)
            {
                var p = page;
                var batch = await Read(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdCloneComponentPricePoint.Int(componentId),
                    SinceDate = since,
                    UntilDate = until,
                    Page = p,
                    PerPage = PER_PAGE,
                }, cancellationToken: token));
                foreach (var u in batch.Select(b => b.Usage).Where(u => u != null))
                {
                    if (u!.CreatedAt is DateTimeOffset at && at.Date != day.Date) continue;
                    total += QuantityOf(u.Quantity);
                }
                if (batch.Count < PER_PAGE) { complete = true; break; }
            }
            truncated |= !complete;
            result.Add(new UsageComponentDto(componentId, c.ComponentHandle, c.Name, c.UnitName, total));
        }
        return new UsageResult(sub.Id ?? id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
    }

    private static decimal QuantityOf(QuantityAllocationPreviewItem? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ------------------------------------------------------------------ admin: new plan

    public async Task<PlanDto> CreatePlanAsync(string name, decimal monthlyPrice, string brand, CancellationToken ct)
    {
        using var cts = Deadline(ct, write: true);
        var token = cts.Token;
        var cents = decimal.Round(monthlyPrice * 100m, 0);
        if (cents != monthlyPrice * 100m) throw new BillingException(422, "monthlyPrice can have at most 2 decimals.");

        return await Turn("plan:" + brand.ToLowerInvariant() + ":" + name.ToLowerInvariant(), async () =>
        {
            var family = await FindOrCreateFamilyAsync(brand, token);
            var familyId = family.Id?.ToString(CultureInfo.InvariantCulture) ?? throw new BillingException(502, "Billing system returned a plan family without an id.");

            bool Matches(Product p) => p.ArchivedAt == null && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase);
            var (existing, truncated) = await WalkFamilyProductsAsync(familyId, token);
            if (existing.Any(Matches)) throw new BillingException(409, $"A plan named '{name}' already exists for brand '{brand}'.");
            if (truncated) throw new BillingException(503, "Too many plans in this brand to verify the name is free.");

            var body = new CreateOrUpdateProductRequest
            {
                Product = new CreateOrUpdateProduct
                {
                    Name = name,
                    Description = name,
                    Handle = Slug(brand + " " + name),
                    RequireCreditCard = false, // shoppers subscribe without card details
                    PriceInCents = (long)cents,
                    Interval = 1,
                    IntervalUnit = IntervalUnit.Month,
                }
            };
            try
            {
                var created = await Write(
                    () => _client.Products.CreateProduct(new CreateProductRequest { ProductFamilyId = familyId, Body = body }, SendOnce, token),
                    (CreateProductError e) => e.TryGetErrorListResponseModel(out var m) ? Join(m) : null);
                return ToPlan(created.Product);
            }
            catch (BillingException ex) when (ex.OutcomeUnknown)
            {
                var (after, _) = await WalkFamilyProductsAsync(familyId, token);
                var hit = after.FirstOrDefault(p => Matches(p) && p.PriceInCents == (long)cents && p.Interval == 1);
                if (hit != null) return ToPlan(hit);
                throw;
            }
        });
    }

    private async Task<ProductFamily> FindOrCreateFamilyAsync(string brand, CancellationToken ct)
    {
        ProductFamily? Find(IEnumerable<ProductFamilyResponse> list) => list.Select(f => f.ProductFamily)
            .FirstOrDefault(f => f != null && f.ArchivedAt == null && string.Equals(f.Name, brand, StringComparison.OrdinalIgnoreCase));

        var families = await Read(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
        var found = Find(families);
        if (found != null) return found;
        try
        {
            var body = new MaxioAdvancedBilling.Models.CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand } };
            var created = await Write(
                () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest { Body = body }, SendOnce, ct),
                (CreateProductFamilyError e) => e.TryGetErrorListResponseModel(out var m) ? Join(m) : null);
            return created.ProductFamily;
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            families = await Read(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
            return Find(families) ?? throw ex;
        }
    }

    private async Task<(List<Product> Products, bool Truncated)> WalkFamilyProductsAsync(string familyId, CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MAX_PLAN_PAGES; page++)
        {
            var p = page;
            var batch = await Read(
                () => _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest { ProductFamilyId = familyId, Page = p, PerPage = PER_PAGE }, cancellationToken: ct),
                (ListProductsForProductFamilyError e) => e.TryGetString(out var s) ? s : null);
            all.AddRange(batch.Select(b => b.Product).Where(x => x != null)!);
            if (batch.Count < PER_PAGE) return (all, false);
        }
        return (all, true);
    }

    // ------------------------------------------------------------------ admin: currency price

    public async Task<CurrencyPriceResult> SetCurrencyPriceAsync(long planId, string? currency, decimal price, CancellationToken ct)
    {
        using var cts = Deadline(ct, write: true);
        var token = cts.Token;
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "currency is required.");
        if (price <= 0) throw new BillingException(422, "price must be greater than zero.");
        var ccy = currency.Trim().ToUpperInvariant();

        var plan = await RequireOfferedByIdAsync(planId, token); // invariant: planId must be an offered plan
        return await Turn("ccy:" + planId + ":" + ccy, async () =>
        {
            var site = (await Read(() => _client.Sites.ReadSite(cancellationToken: token))).Site;
            var legal = site?.NonPrimaryCurrencies ?? new List<string>();
            if (string.Equals(site?.Currency, ccy, StringComparison.OrdinalIgnoreCase))
                throw new BillingException(422, $"{ccy} is the site's primary currency; the plan's price is already in it.");
            if (!legal.Contains(ccy, StringComparer.OrdinalIgnoreCase))
                throw new BillingException(422, $"Currency {ccy} is not enabled for the billing site. Enabled: {(legal.Count == 0 ? "none" : string.Join(", ", legal))}.");

            var pricePointId = plan.DefaultProductPricePointId ?? throw new BillingException(422, "The plan has no default price point to price.");
            if (plan.TrialPriceInCents is > 0 || plan.InitialChargeInCents is > 0)
                throw new BillingException(422, "The plan has a trial price or setup fee; pricing it in another currency is not supported.");

            async Task<CurrencyPrice?> CurrentAsync()
            {
                var pp = await Read(() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                {
                    ProductId = MaxioAdvancedBilling.Models.AnyOf.ProductId.Int((int)planId),
                    PricePointId = PricePointIdCloneComponentPricePoint.Int(pricePointId),
                    CurrencyPrices = true,
                }, cancellationToken: token));
                return pp.PricePoint.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, ccy, StringComparison.OrdinalIgnoreCase));
            }

            bool Same(CurrencyPrice? c) => c?.Price is double p && (decimal)p == price;

            var existing = await CurrentAsync();
            if (Same(existing)) return new CurrencyPriceResult(planId, ccy, price, existing!.Role?.Value);

            try
            {
                if (existing?.Id is int existingId)
                {
                    var body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<UpdateCurrencyPrice> { new() { Id = existingId, Price = (double)price } }
                    };
                    await Write(
                        () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest { ProductPricePointId = pricePointId, Body = body }, SendOnce, token),
                        (UpdateProductCurrencyPricesError e) => e.TryGetErrorArrayMapResponseModel(out var m) ? ArrayMap(m) : null);
                }
                else
                {
                    if (price != decimal.Truncate(price))
                        throw new BillingException(422, "A new currency price must be a whole number of currency units.");
                    var body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<CreateProductCurrencyPrice> { new() { Currency = ccy, Price = (int)price, Role = CurrencyPriceRole.Baseline } }
                    };
                    await Write(
                        () => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest { ProductPricePointId = pricePointId, Body = body }, SendOnce, token),
                        (CreateProductCurrencyPricesError e) => e.TryGetErrorArrayMapResponseModel(out var m) ? ArrayMap(m) : null);
                }
            }
            catch (BillingException ex) when (ex.OutcomeUnknown)
            {
                var after = await CurrentAsync();
                if (Same(after)) return new CurrencyPriceResult(planId, ccy, price, after!.Role?.Value);
                throw;
            }

            var saved = await CurrentAsync();
            return new CurrencyPriceResult(planId, ccy, saved?.Price is double sp ? (decimal)sp : price, saved?.Role?.Value);
        });
    }

    // ------------------------------------------------------------------ admin: next billing date

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, DateTime date, CancellationToken ct)
    {
        using var cts = Deadline(ct, write: true);
        var token = cts.Token;
        return await Turn("sub-id:" + id, async () =>
        {
            async Task<Subscription> ReadAsync()
            {
                try
                {
                    return (await Read(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: token))).Subscription
                        ?? throw NotYours(id);
                }
                catch (BillingException ex) when (ex.Status == 404) { throw NotYours(id); }
            }

            var sub = await ReadAsync();

            // the site's UTC offset is read off a timestamp Maxio already returned for this subscription
            var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
            var today = DateTimeOffset.UtcNow.ToOffset(offset).Date;
            bool AtDate(Subscription s) => s.CurrentPeriodEndsAt is DateTimeOffset e && e.Date == date.Date;

            if (AtDate(sub) && Is(sub, Live)) return ToDto(sub);
            if (date.Date <= today) throw new BillingException(422, "The next billing date must be in the future.");
            if (!Is(sub, Live)) throw new BillingException(409, $"A subscription in state '{St(sub)}' has no next billing date to move.");

            var body = new UpdateSubscriptionRequest
            {
                Subscription = new UpdateSubscription { NextBillingAt = new DateTimeOffset(date.Date.AddHours(12), offset) }
            };
            try
            {
                var resp = await Write(
                    () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest { SubscriptionId = id, Body = body }, SendOnce, token),
                    (UpdateSubscriptionError e) => e.TryGetErrorListResponseModel(out var m) ? Join(m) : null);
                return ToDto(resp.Subscription);
            }
            catch (BillingException ex) when (ex.OutcomeUnknown)
            {
                var now = await ReadAsync();
                if (AtDate(now)) return ToDto(now);
                throw;
            }
        });
    }

    // ------------------------------------------------------------------ plumbing

    private static string Slug(string text) =>
        System.Text.RegularExpressions.Regex.Replace(text.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    private static bool Is(Subscription s, params string[] states) => s.State?.Value is string v && states.Contains(v);
    private static string St(Subscription s) => s.State?.Value ?? "unknown";

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        State = s.State?.Value,
        PlanId = s.Product?.Id,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        BalanceInCents = s.BalanceInCents,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt?.ToString("O", CultureInfo.InvariantCulture),
        CanceledAt = s.CanceledAt?.ToString("O", CultureInfo.InvariantCulture),
    };

    private static string Join(ErrorListResponseModel m) => string.Join("; ", m.Errors);

    private static string? ArrayMap(ErrorArrayMapResponseModel m) =>
        m.Errors == null ? null : string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}"));

    private static string? CancelReason(CancelSubscriptionErrorResponse r) =>
        r.TryGetErrorListResponseModel(out var l) ? Join(l)
        : r.TryGetSingleErrorResponseModel(out var s) ? s.Error : null;

    /// <summary>A read's budget follows the caller; a write runs on the budget alone so a hang-up never cuts it.</summary>
    private static CancellationTokenSource Deadline(CancellationToken requestAborted, bool write)
    {
        var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        return cts;
    }

    private async Task<T> Turn<T>(string key, Func<Task<T>> work)
    {
        var gate = _turns[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_turns.Length];
        await gate.WaitAsync();
        try { return await work(); }
        finally { gate.Release(); }
    }

    // Reads: the client's retries stay on. Writes: SendOnce is passed by the caller.
    private Task<T> Read<T>(Func<Task<T>> call) => Run<T, RawError>(call, null, write: false);
    private Task<T> Read<T, TError>(Func<Task<T>> call, Func<TError, string?> reason) where TError : class => Run(call, reason, write: false);
    private Task<T> Write<T, TError>(Func<Task<T>> call, Func<TError, string?> reason) where TError : class => Run(call, reason, write: true);

    private async Task<T> Run<T, TError>(Func<Task<T>> call, Func<TError, string?>? reason, bool write) where TError : class
    {
        await _siteLimit.WaitAsync();
        try
        {
            return await call();
        }
        catch (ApiException<TError> ex)
        {
            string? why = null;
            try { why = reason?.Invoke(ex.Error); } catch (Exception) { /* a reason is a nicety */ }
            throw FromStatus((int)ex.StatusCode, why, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            if (status is >= 200 and < 300)
                throw new BillingException(502, "The billing system answered with a response that could not be read; the outcome is unknown.", write, ex);
            throw FromStatus(status, null, ex);
        }
        catch (ApiException ex)
        {
            throw FromStatus((int)ex.StatusCode, null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new BillingException(504, write ? "The billing system did not answer in time; the outcome is unknown." : "The billing system did not answer in time.", write, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio call failed to connect");
            throw new BillingException(502, write ? "The billing system could not be reached; the outcome is unknown." : "The billing system could not be reached.", write, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are not usable");
            throw new BillingException(502, "The billing system rejected the service credentials.", false, ex);
        }
        finally
        {
            _siteLimit.Release();
        }
    }

    private BillingException FromStatus(int status, string? reason, Exception inner)
    {
        if (status is 401 or 403)
        {
            _logger.LogError(inner, "Maxio rejected the service credentials ({Status})", status);
            return new BillingException(502, "The billing system rejected the service credentials.", false, inner);
        }
        if (status == 429) return new BillingException(503, "The billing system is busy; try again shortly.", false, inner);
        if (status >= 500)
        {
            _logger.LogError(inner, "Maxio answered {Status}", status);
            return new BillingException(502, "The billing system failed to process the request.", false, inner);
        }
        _logger.LogWarning("Maxio refused a request with {Status}: {Reason}", status, reason);
        var text = string.IsNullOrWhiteSpace(reason) ? $"The billing system refused the request (HTTP {status})." : reason!;
        return new BillingException(status == 404 ? 404 : status == 409 ? 409 : 422, text, false, inner);
    }
}
