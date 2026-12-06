using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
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
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class BillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan SettleBudget = TimeSpan.FromSeconds(10);
    private const string CustomerReferencePrefix = "eshop:";
    private const string PlanHandlePrefix = "eshop-";

    private readonly MaxioGateway _maxio;
    private readonly BillingClaims _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioGateway maxio, BillingClaims claims, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<BillingService> logger)
    {
        _maxio = maxio;
        _claims = claims;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    private static CancellationTokenSource Budget(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        return cts;
    }

    private static string CallerReference(string userName) => CustomerReferencePrefix + userName.Trim().ToLowerInvariant();

    private static bool Live(SubscriptionState? s) =>
        s is not null && s != SubscriptionState.Canceled && s != SubscriptionState.Expired && s != SubscriptionState.FailedToCreate;

    private static bool Running(Subscription s) => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing;

    // ------------------------------------------------------------------ paging

    private static async Task<(List<T> Items, bool Truncated)> Walk<T>(Func<int, Task<IReadOnlyList<T>>> page)
    {
        var all = new List<T>();
        for (var p = 1; p <= MaxPages; p++)
        {
            var items = await page(p);
            all.AddRange(items);
            if (items.Count < PageSize) return (all, false);
        }
        return (all, true);
    }

    // ------------------------------------------------------------------ plans (feature 1)

    private async Task<(List<Product> Plans, bool Truncated)> OfferedPlans(CancellationToken ct)
    {
        var (all, truncated) = await Walk<ProductResponse>(p => _maxio.Read(
            (c, t) => c.Products.ListProducts(new ListProductsRequest { Page = p, PerPage = PageSize }, cancellationToken: t), ct));
        var plans = all.Select(r => r.Product)
            .Where(x => x.ArchivedAt is null && x.RequireCreditCard != true && !string.IsNullOrEmpty(x.Handle))
            .ToList();
        return (plans, truncated);
    }

    private static PlanDto ToDto(Product p) => new(
        p.Id ?? 0, p.Handle ?? "", p.Name ?? "", p.Description,
        p.PriceInCents is null ? null : p.PriceInCents / 100m, p.Interval, p.IntervalUnit?.ToString(), p.ProductFamily?.Name);

    public async Task<PlansResponse> ListPlans(CancellationToken ct)
    {
        using var b = Budget(ct);
        var (plans, truncated) = await OfferedPlans(b.Token);
        return new PlansResponse(plans.Select(ToDto).ToList(), truncated);
    }

    private async Task<Product> ResolveOfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var (plans, truncated) = await OfferedPlans(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan is not null) return plan;
        if (truncated) throw new BillingException(503, "The plan catalog is too large to verify the plan.");
        throw new BillingException(404, $"Plan '{handle}' is not one you can subscribe to.");
    }

    // ------------------------------------------------------------------ customer / ownership

    private async Task<Customer> EnsureCustomer(string userName, CancellationToken ct)
    {
        var reference = CallerReference(userName);
        var existing = await FindCustomer(reference, ct);
        if (existing is not null) return existing;

        var user = await _users.FindByNameAsync(userName);
        var email = user?.Email ?? (userName.Contains('@') ? userName : "");
        if (string.IsNullOrWhiteSpace(email))
            throw new BillingException(400, "Your account has no email address, so a billing customer cannot be created.");
        var local = email.Split('@')[0];
        var first = string.IsNullOrWhiteSpace(local) ? "Shopper" : local;

        await using var claim = await _claims.ClaimAsync($"customer:{reference}", null, ct);
        try
        {
            var created = await _maxio.Write((c, t) => c.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = first, LastName = "Customer", Email = email, Reference = reference },
                },
            }, MaxioGateway.WriteOptions, t), ct);
            return created.Customer;
        }
        catch (MaxioUnknownOutcomeException)
        {
            using var settle = new CancellationTokenSource(SettleBudget);
            var found = await FindCustomer(reference, settle.Token);
            return found ?? throw new BillingException(503, "Creating your billing customer may or may not have completed; please retry shortly.");
        }
    }

    private async Task<Customer?> FindCustomer(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _maxio.Read((c, t) => c.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: t), ct);
            return r.Customer;
        }
        catch (BillingException e) when (e.FromMaxio && e.Status == 404)
        {
            return null;
        }
    }

    private async Task<Subscription> ReadSubscription(int id, CancellationToken ct)
    {
        var r = await _maxio.Read((c, t) => c.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), ct);
        return r.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
    }

    /// <summary>Reads a subscription and proves it belongs to the caller; anything else is a 404.</summary>
    private async Task<Subscription> ReadOwned(string userName, int id, CancellationToken ct)
    {
        Subscription sub;
        try
        {
            sub = await ReadSubscription(id, ct);
        }
        catch (BillingException e) when (e.FromMaxio && e.Status == 404)
        {
            throw NotYours(id);
        }
        if (!string.Equals(sub.Customer?.Reference, CallerReference(userName), StringComparison.Ordinal))
            throw NotYours(id);
        return sub;
    }

    private static BillingException NotYours(int id) => new(404, $"Subscription {id} was not found.");

    // ------------------------------------------------------------------ subscribe (feature 2)

    public async Task<SubscriptionDto> Subscribe(string userName, string? planHandle, CancellationToken ct)
    {
        using var b = Budget(ct);
        var t = b.Token;
        var plan = await ResolveOfferedPlan(planHandle, t);
        var reference = CallerReference(userName);
        var site = (await _maxio.Read((c, tk) => c.Sites.ReadSite(cancellationToken: tk), t)).Site;
        var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var token = $"eshop-sub-{Guid.NewGuid():N}";
        await using var claim = await _claims.ClaimAsync($"subscribe:{reference}:{plan.Handle}", token, t);

        var customer = await EnsureCustomer(userName, t);
        if (customer.Id is null) throw new BillingException(502, "Maxio returned a customer without an id.");

        // a shopper may hold many plans, but not two live subscriptions to the same plan
        var (subs, truncated) = await Walk<SubscriptionResponse>(p => _maxio.Read((c, tk) => c.Subscriptions.ListSubscriptions(
            new ListSubscriptionsRequest { Page = p, PerPage = PageSize, CustomerId = customer.Id }, cancellationToken: tk), t));
        if (subs.Any(s => s.Subscription?.Product?.Handle == plan.Handle && Live(s.Subscription.State)))
            throw new BillingException(409, $"You already have a live subscription to '{plan.Handle}'.");
        if (truncated) throw new BillingException(503, "Cannot verify your existing subscriptions right now.");

        Subscription created;
        try
        {
            created = (await _maxio.Write((c, tk) => c.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customer.Id,
                        PaymentCollectionMethod = method,
                        Reference = token,
                    },
                },
            }, MaxioGateway.WriteOptions, tk), t)).Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
        }
        catch (MaxioUnknownOutcomeException)
        {
            using var settle = new CancellationTokenSource(SettleBudget);
            Subscription? found;
            try
            {
                found = (await _maxio.Read((c, tk) => c.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = token }, cancellationToken: tk), settle.Token)).Subscription;
            }
            catch (BillingException)
            {
                found = null;
            }
            created = found ?? throw new BillingException(503,
                "Creating the subscription may or may not have completed; check your subscriptions before retrying.");
        }
        _logger.LogInformation("Subscription {Id} created on {Plan} in state {State}", created.Id, plan.Handle, created.State);
        return await Describe(created.Id ?? 0, t);
    }

    // ------------------------------------------------------------------ subscription page (feature 3)

    private async Task<SubscriptionDto> Describe(int id, CancellationToken ct) => await ToDto(await ReadSubscription(id, ct), ct);

    private async Task<SubscriptionDto> ToDto(Subscription sub, CancellationToken ct)
    {
        if (sub.BalanceInCents is null) throw new BillingException(502, "Maxio did not report a balance, so paid cannot be determined.");
        var paid = sub.BalanceInCents <= 0 && !await HasOpenInvoice(sub.Id ?? 0, ct);
        return new SubscriptionDto(sub.Id ?? 0, sub.State?.ToString() ?? "", sub.Product?.Handle, sub.Product?.Name, paid,
            sub.BalanceInCents.Value, sub.NextAssessmentAt, sub.CanceledAt);
    }

    private async Task<bool> HasOpenInvoice(int subscriptionId, CancellationToken ct)
    {
        for (var p = 1; p <= MaxPages; p++)
        {
            var page = (await _maxio.Read((c, t) => c.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = subscriptionId, Status = InvoiceStatus.Open, Page = p, PerPage = PageSize,
            }, cancellationToken: t), ct)).Invoices;
            foreach (var inv in page)
            {
                if (inv.Status != InvoiceStatus.Open) continue;
                if (!decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) || due > 0) return true;
            }
            if (page.Count < PageSize) return false;
        }
        throw new BillingException(502, "Cannot determine whether the subscription is paid.");
    }

    public async Task<SubscriptionDto> GetSubscription(string userName, int id, CancellationToken ct)
    {
        using var b = Budget(ct);
        var sub = await ReadOwned(userName, id, b.Token);
        return await ToDto(sub, b.Token);
    }

    // ------------------------------------------------------------------ status changes (features 4, 5)

    /// <summary>
    /// One status write on an owned subscription: ownership, precondition, claim, SDK call, and on an
    /// unknown outcome a re-read that settles it.
    /// </summary>
    private async Task<SubscriptionDto> Change(string userName, int id, Func<Subscription, string?> refuse,
        Func<CancellationToken, Task<Subscription?>> write, Func<Subscription, bool> done, CancellationToken ct)
    {
        using var b = Budget(ct);
        var t = b.Token;
        var sub = await ReadOwned(userName, id, t);
        if (refuse(sub) is { } reason) throw new BillingException(409, reason);
        await using var claim = await _claims.ClaimAsync($"sub:{id}", null, t);
        var result = await Settled(id, write, done, t);
        _logger.LogInformation("Subscription {Id} is now {State}", id, result.State);
        return await ToDto(await ReadSubscription(id, t), t);
    }

    private async Task<Subscription> Settled(int id, Func<CancellationToken, Task<Subscription?>> write,
        Func<Subscription, bool> done, CancellationToken t)
    {
        try
        {
            return await write(t) ?? throw new BillingException(502, "Maxio returned no subscription.");
        }
        catch (MaxioUnknownOutcomeException)
        {
            using var settle = new CancellationTokenSource(SettleBudget);
            Subscription? now = null;
            try { now = await ReadSubscription(id, settle.Token); } catch (BillingException) { }
            if (now is not null && done(now)) return now;
            throw new BillingException(503, "The change may or may not have been applied; check the subscription before retrying.");
        }
    }

    public Task<SubscriptionDto> Pause(string userName, int id, CancellationToken ct) => Change(userName, id,
        s => s.State == SubscriptionState.OnHold ? "The subscription is already paused."
            : Running(s) ? null
            : $"A subscription in state '{s.State}' cannot be paused.",
        async t => (await _maxio.Write((c, tk) => c.SubscriptionStatus.PauseSubscription(
            new PauseSubscriptionRequest { SubscriptionId = id }, MaxioGateway.WriteOptions, tk), t)).Subscription,
        s => s.State == SubscriptionState.OnHold, ct);

    public Task<SubscriptionDto> Resume(string userName, int id, CancellationToken ct) => Change(userName, id,
        s => s.State == SubscriptionState.OnHold ? null : "Only a paused subscription can be resumed.",
        async t => (await _maxio.Write((c, tk) => c.SubscriptionStatus.ResumeSubscription(
            new ResumeSubscriptionRequest { SubscriptionId = id }, MaxioGateway.WriteOptions, tk), t)).Subscription,
        s => s.State != SubscriptionState.OnHold, ct);

    public Task<SubscriptionDto> Cancel(string userName, int id, CancellationToken ct) => Change(userName, id,
        s => s.State == SubscriptionState.Canceled ? "The subscription is already cancelled."
            : Live(s.State) ? null : $"A subscription in state '{s.State}' cannot be cancelled.",
        async t => (await _maxio.Write((c, tk) => c.SubscriptionStatus.CancelSubscription(
            new CancelSubscriptionRequest
            {
                SubscriptionId = id,
                Body = new CancellationRequest { Subscription = new CancellationOptions() },
            }, MaxioGateway.WriteOptions, tk), t)).Subscription,
        s => s.State == SubscriptionState.Canceled, ct);

    public Task<SubscriptionDto> Restart(string userName, int id, CancellationToken ct) => Change(userName, id,
        s => s.State == SubscriptionState.Canceled ? null : "Only a cancelled subscription can be restarted.",
        t => Reactivate(id, t), Running, ct);

    private async Task<Subscription?> Reactivate(int id, CancellationToken t) =>
        (await _maxio.Write((c, tk) => c.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
        }, MaxioGateway.WriteOptions, tk), t)).Subscription;

    // ------------------------------------------------------------------ switch (feature 6)

    public async Task<SubscriptionDto> Switch(string userName, int id, string? planHandle, CancellationToken ct)
    {
        using var b = Budget(ct);
        var t = b.Token;
        var plan = await ResolveOfferedPlan(planHandle, t);
        var sub = await ReadOwned(userName, id, t);
        if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase) && Running(sub))
            throw new BillingException(409, $"The subscription is already on '{plan.Handle}'.");

        var state = sub.State;
        var reactivating = state == SubscriptionState.Canceled || state == SubscriptionState.TrialEnded || state == SubscriptionState.Unpaid;
        if (!Running(sub) && state != SubscriptionState.OnHold && !reactivating)
            throw new BillingException(409, $"A subscription in state '{state}' cannot be switched.");

        await using var claim = await _claims.ClaimAsync($"sub:{id}", null, t);
        Func<Subscription, bool> onPlan = s => Running(s) && s.Product?.Handle == plan.Handle;

        if (state == SubscriptionState.OnHold)
            await Settled(id, async tk => (await _maxio.Write((c, k) => c.SubscriptionStatus.ResumeSubscription(
                new ResumeSubscriptionRequest { SubscriptionId = id }, MaxioGateway.WriteOptions, k), tk)).Subscription,
                s => s.State != SubscriptionState.OnHold, t);

        if (reactivating)
        {
            // change the plan first, then reactivate onto it, so the old plan is never charged
            await Settled(id, async tk => (await _maxio.Write((c, k) => c.Subscriptions.UpdateSubscription(
                new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } },
                }, MaxioGateway.WriteOptions, k), tk)).Subscription,
                s => s.Product?.Handle == plan.Handle, t);
            await Settled(id, tk => Reactivate(id, tk), Running, t);
        }
        else
        {
            await Settled(id, async tk => (await _maxio.Write((c, k) => c.SubscriptionProducts.MigrateSubscriptionProduct(
                new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = false },
                    },
                }, MaxioGateway.WriteOptions, k), tk)).Subscription,
                onPlan, t);
        }

        var after = await ReadSubscription(id, t);
        if (!onPlan(after))
            throw new BillingException(502,
                $"The switch did not complete: the subscription is '{after.State}' on '{after.Product?.Handle}'.");
        return await ToDto(after, t);
    }

    // ------------------------------------------------------------------ usage for a day (feature 7)

    public async Task<DayUsageResponse> UsageForDay(string userName, int id, string? dateText, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, in the form YYYY-MM-DD.");
        using var b = Budget(ct);
        var t = b.Token;
        await ReadOwned(userName, id, t);

        var components = await _maxio.Read((c, tk) => c.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: tk), t);
        var metered = components.Select(x => x.Component)
            .Where(x => x.ComponentId is not null && x.Kind == ComponentKind.MeteredComponent).ToList();

        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        var result = new List<ComponentUsageDto>();
        foreach (var comp in metered)
        {
            var componentId = comp.ComponentId!.Value;
            var (rows, truncated) = await Walk<MaxioAdvancedBilling.Models.UsageResponse>(p => _maxio.Read((c, tk) => c.SubscriptionComponents.ListUsages(
                new ListUsagesRequest
                {
                    SubscriptionIdOrReference = MaxioAdvancedBilling.Models.AnyOf.SubscriptionIdOrReference.Int(id),
                    ComponentId = MaxioAdvancedBilling.Models.AnyOf.ComponentIdModel.Int(componentId),
                    SinceDate = since,
                    UntilDate = until,
                    Page = p,
                    PerPage = PageSize,
                }, cancellationToken: tk), t));
            // until_date is inclusive at midnight: keep only entries stamped on the requested day
            var entries = rows.Select(r => r.Usage)
                .Where(u => u.CreatedAt is not null && DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) == day)
                .Select(u => new UsageEntryDto(u.Id, QuantityText(u.Quantity), u.CreatedAt, u.Memo))
                .ToList();
            result.Add(new ComponentUsageDto(componentId, comp.Name, comp.UnitName, entries, truncated));
        }
        return new DayUsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, result.Any(r => r.Truncated));
    }

    private static string? QuantityText(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q) =>
        q is null ? null : q.TryGetString(out var s) ? s : q.TryGetInt(out var i) ? i.ToString(CultureInfo.InvariantCulture) : null;

    // ------------------------------------------------------------------ admin: plans (feature 8)

    private static string Slug(string s)
    {
        var slug = Regex.Replace(s.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return slug.Length > 60 ? slug[..60].Trim('-') : slug;
    }

    public async Task<PlanDto> CreatePlan(CreatePlanRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Name)) throw new BillingException(400, "name is required.");
        if (string.IsNullOrWhiteSpace(req.Brand)) throw new BillingException(400, "brand is required.");
        if (req.MonthlyPrice is null || req.MonthlyPrice < 0 || decimal.Round(req.MonthlyPrice.Value, 2) != req.MonthlyPrice)
            throw new BillingException(400, "monthlyPrice is required: a non-negative amount with at most 2 decimals.");
        var slug = Slug(req.Name);
        if (slug.Length == 0) throw new BillingException(400, "name must contain letters or digits.");

        var brandName = req.Brand.Trim();
        var brand = (await _brands.ListAsync(ct)).FirstOrDefault(x => string.Equals(x.Brand.Trim(), brandName, StringComparison.OrdinalIgnoreCase))
            ?? throw new BillingException(400, $"Brand '{brandName}' is not one of the shop's catalog brands.");

        using var b = Budget(ct);
        var t = b.Token;
        var familyId = await EnsureFamily(brand, t);
        var handle = $"{PlanHandlePrefix}{brand.Id}-{slug}";

        if (await FindProductByHandle(handle, t) is not null)
            throw new BillingException(409, $"A plan named '{req.Name}' already exists for brand '{brand.Brand}'.");

        await using var claim = await _claims.ClaimAsync($"plan:{brand.Id}:{slug}", null, t);
        Product created;
        try
        {
            created = (await _maxio.Write((c, tk) => c.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = req.Name.Trim(),
                        Handle = handle,
                        Description = req.Name.Trim(),
                        PriceInCents = (long)(req.MonthlyPrice.Value * 100m),
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        RequireCreditCard = false,
                    },
                },
            }, MaxioGateway.WriteOptions, tk), t)).Product;
        }
        catch (MaxioUnknownOutcomeException)
        {
            using var settle = new CancellationTokenSource(SettleBudget);
            Product? found = null;
            try { found = await FindProductByHandle(handle, settle.Token); } catch (BillingException) { }
            created = found ?? throw new BillingException(503, "Creating the plan may or may not have completed; list the plans before retrying.");
        }
        return ToDto(created);
    }

    private async Task<Product?> FindProductByHandle(string handle, CancellationToken ct)
    {
        try
        {
            return (await _maxio.Read((c, t) => c.Products.ReadProductByHandle(
                new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t), ct)).Product;
        }
        catch (BillingException e) when (e.FromMaxio && e.Status == 404)
        {
            return null;
        }
    }

    private async Task<int> EnsureFamily(CatalogBrand brand, CancellationToken ct)
    {
        var handle = $"{PlanHandlePrefix}brand-{brand.Id}";
        var id = await FindFamily(handle, ct);
        if (id is not null) return id.Value;

        await using var claim = await _claims.ClaimAsync($"family:{brand.Id}", null, ct);
        try
        {
            var created = await _maxio.Write((c, t) => c.ProductFamilies.CreateProductFamily(
                new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle } },
                }, MaxioGateway.WriteOptions, t), ct);
            return created.ProductFamily?.Id ?? throw new BillingException(502, "Maxio returned a product family without an id.");
        }
        catch (MaxioUnknownOutcomeException)
        {
            using var settle = new CancellationTokenSource(SettleBudget);
            return await FindFamily(handle, settle.Token)
                ?? throw new BillingException(503, "Creating the brand's product family may or may not have completed; retry shortly.");
        }
    }

    private async Task<int?> FindFamily(string handle, CancellationToken ct)
    {
        var list = await _maxio.Read((c, t) => c.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t), ct);
        return list.Select(x => x.ProductFamily).FirstOrDefault(f => f?.Handle == handle)?.Id;
    }

    // ------------------------------------------------------------------ admin: currency price (feature 9)

    public async Task<CurrencyPriceDto> AddCurrencyPrice(int planId, CurrencyPriceRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Currency)) throw new BillingException(400, "currency is required.");
        // the SDK carries a currency price as a whole number of currency units (CreateProductCurrencyPrice.Price is an int)
        if (req.Price is null || req.Price < 0 || decimal.Truncate(req.Price.Value) != req.Price || req.Price > int.MaxValue)
            throw new BillingException(400, "price is required: a non-negative whole amount of the currency.");
        var currency = req.Currency.Trim().ToUpperInvariant();

        using var b = Budget(ct);
        var t = b.Token;
        var (plans, _) = await OfferedPlans(t);
        var plan = plans.FirstOrDefault(p => p.Id == planId) ?? throw new BillingException(404, $"Plan {planId} was not found.");
        var pricePointId = plan.DefaultProductPricePointId ?? throw new BillingException(409, "The plan has no default price point.");

        var site = (await _maxio.Read((c, tk) => c.Sites.ReadSite(cancellationToken: tk), t)).Site;
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(400, $"{currency} is the shop's main currency; the plan price already covers it.");
        if (site.NonPrimaryCurrencies is null || !site.NonPrimaryCurrencies.Any(c => string.Equals(c, currency, StringComparison.OrdinalIgnoreCase)))
            throw new BillingException(400, $"{currency} is not a currency enabled for this shop (main currency {site.Currency}; additional: {string.Join(',', site.NonPrimaryCurrencies ?? new string[0])}).");

        var point = await ReadPricePoint(planId, pricePointId, t);
        if (point.CurrencyPrices?.Any(p => string.Equals(p.Currency, currency, StringComparison.OrdinalIgnoreCase)) == true)
            throw new BillingException(409, $"The plan already has a {currency} price.");

        await using var claim = await _claims.ClaimAsync($"currency:{planId}:{currency}", null, t);
        try
        {
            await _maxio.Write((c, tk) => c.ProductPricePoints.CreateProductCurrencyPrices(
                new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new[]
                        {
                            new CreateProductCurrencyPrice { Currency = currency, Price = (int)req.Price.Value, Role = CurrencyPriceRole.Baseline },
                        },
                    },
                }, MaxioGateway.WriteOptions, tk), t);
        }
        catch (MaxioUnknownOutcomeException) { /* settled by the read-back below */ }

        using var settle = new CancellationTokenSource(SettleBudget);
        CurrencyPrice? stored;
        try
        {
            stored = (await ReadPricePoint(planId, pricePointId, settle.Token)).CurrencyPrices?
                .FirstOrDefault(p => string.Equals(p.Currency, currency, StringComparison.OrdinalIgnoreCase));
        }
        catch (BillingException)
        {
            throw new BillingException(503, "The currency price may or may not have been saved; read the plan's prices before retrying.");
        }
        if (stored is null)
            throw new BillingException(503, "The currency price may or may not have been saved; read the plan's prices before retrying.");
        if (stored.Price is { } sp && Math.Abs((decimal)sp - req.Price.Value) > 0.001m)
            throw new BillingException(502, $"Maxio stored {stored.FormattedPrice ?? sp.ToString(CultureInfo.InvariantCulture)} instead of the requested {req.Price}.");
        return new CurrencyPriceDto(planId, pricePointId, currency, req.Price.Value, stored.FormattedPrice);
    }

    private async Task<ProductPricePoint> ReadPricePoint(int productId, int pricePointId, CancellationToken ct) =>
        (await _maxio.Read((c, t) => c.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = MaxioAdvancedBilling.Models.AnyOf.ProductIdModel.Int(productId),
            PricePointId = MaxioAdvancedBilling.Models.AnyOf.PricePointIdModel.Int(pricePointId),
            CurrencyPrices = true,
        }, cancellationToken: t), ct)).PricePoint;

    // ------------------------------------------------------------------ admin: next billing date (feature 10)

    public async Task<NextBillingDateDto> SetNextBillingDate(int id, string? dateText, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, in the form YYYY-MM-DD.");
        using var b = Budget(ct);
        var t = b.Token;
        Subscription sub;
        try { sub = await ReadSubscription(id, t); }
        catch (BillingException e) when (e.FromMaxio && e.Status == 404) { throw new BillingException(404, $"Subscription {id} was not found."); }

        if (!Running(sub))
            throw new BillingException(409, $"The next billing date of a subscription in state '{sub.State}' cannot be set.");
        if (!string.IsNullOrEmpty(sub.SnapDay))
            throw new BillingException(409, "This subscription bills on a calendar day (snap day); its billing date cannot be set directly.");
        var current = sub.NextAssessmentAt ?? throw new BillingException(409, "The subscription has no next billing date to move.");
        if (DateOnly.FromDateTime(current.DateTime) == day) return new NextBillingDateDto(id, current);

        // keep the subscription's own time of day and offset so the date lands on the requested calendar day
        var target = new DateTimeOffset(day.ToDateTime(TimeOnly.FromDateTime(current.DateTime)), current.Offset);
        if (target <= DateTimeOffset.UtcNow) throw new BillingException(400, "The next billing date must be in the future.");

        await using var claim = await _claims.ClaimAsync($"sub:{id}", null, t);
        await Settled(id, async tk => (await _maxio.Write((c, k) => c.Subscriptions.UpdateSubscription(
            new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } },
            }, MaxioGateway.WriteOptions, k), tk)).Subscription,
            s => s.NextAssessmentAt is { } n && DateOnly.FromDateTime(n.DateTime) == day, t);

        var confirmed = await ReadSubscription(id, t);
        if (confirmed.NextAssessmentAt is not { } next || DateOnly.FromDateTime(next.DateTime) != day)
            throw new BillingException(502, $"Maxio did not apply the date; the subscription will next be billed on {confirmed.NextAssessmentAt:yyyy-MM-dd}.");
        _logger.LogInformation("Subscription {Id} next billing moved to {Date}", id, day);
        return new NextBillingDateDto(id, confirmed.NextAssessmentAt);
    }
}
