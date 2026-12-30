using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using R = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Subscription billing rules; Maxio is the system of record.</summary>
public sealed class BillingService
{
    private const int PerPage = 200;
    private const int MaxPages = 25;

    private readonly MaxioGateway _maxio;
    private readonly Turns _turns;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IReadRepository<CatalogBrand> _brands;

    public BillingService(MaxioGateway maxio, Turns turns, UserManager<ApplicationUser> users,
        IReadRepository<CatalogBrand> brands)
    {
        _maxio = maxio;
        _turns = turns;
        _users = users;
        _brands = brands;
    }

    private static string? Errs(ErrorListResponseModel? m) => m is null ? null : MaxioGateway.Join(m.Errors);

    // ------------------------------------------------------------------ plans

    public async Task<PlanListResponse> ListPlans(CancellationToken ct)
    {
        var (products, truncated) = await ListOfferedProducts(ct);
        return new PlanListResponse(products.Select(ToPlan).ToList(), truncated);
    }

    private async Task<(List<Product> Items, bool Truncated)> ListOfferedProducts(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var p = page;
            var items = await _maxio.Read((c, t) => c.Products.ListProducts(
                new R.Products.ListProductsRequest { Page = p, PerPage = PerPage }, cancellationToken: t), ct);
            all.AddRange(items.Select(i => i.Product));
            if (items.Count < PerPage)
                return (Offered(all), false);
        }
        return (Offered(all), true);

        static List<Product> Offered(List<Product> all) => all
            .Where(p => p.ArchivedAt == null && p.RequireCreditCard != true && !string.IsNullOrEmpty(p.Handle))
            .ToList();
    }

    private static PlanDto ToPlan(Product p) => new(
        p.Id, p.Handle!, p.Name ?? p.Handle!, (p.PriceInCents ?? 0) / 100m, p.Interval,
        p.IntervalUnit?.ToString(), p.ProductFamily?.Name);

    private async Task<Product> RequireOfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "planHandle is required.");
        var (products, truncated) = await ListOfferedProducts(ct);
        var plan = products.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan != null) return plan;
        if (truncated)
            throw new BillingException(503, "The plan catalog is too large to verify the plan right now.");
        throw new BillingException(400, $"'{handle}' is not a plan that can be subscribed to.");
    }

    // ----------------------------------------------------------- subscriptions

    private static bool IsLive(SubscriptionState? s) =>
        s != null && s != SubscriptionState.Canceled && s != SubscriptionState.Expired && s != SubscriptionState.FailedToCreate;

    public async Task<(SubscriptionDto Subscription, bool Created)> Subscribe(string user, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedPlan(planHandle, ct);
        var handle = plan.Handle!;
        return await _turns.Take($"subscribe|{user}|{handle}", async () =>
        {
            var customerId = await GetOrCreateCustomer(user, ct);
            var existing = await FindLiveSubscription(customerId, handle, ct);
            if (existing != null) return (ToSubscription(existing), false);

            var site = (await _maxio.Read((c, t) => c.Sites.ReadSite(cancellationToken: t), ct)).Site;
            if (site.RelationshipInvoicingEnabled is null)
                throw new BillingException(502, "Billing provider returned an incomplete site description.");
            var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

            try
            {
                var created = await _maxio.Write<SubscriptionResponse, CreateSubscriptionError>(
                    (c, o, t) => c.Subscriptions.CreateSubscription(new R.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = method
                            }
                        }
                    }, o, t),
                    e => e.TryGetErrorListResponseModel(out var m) ? Errs(m) : null);
                return (ToSubscription(created.Subscription), true);
            }
            catch (BillingException ex) when (ex.OutcomeUnknown)
            {
                var found = await FindLiveSubscription(customerId, handle, ct);
                if (found != null) return (ToSubscription(found), true);
                throw;
            }
        }, ct);
    }

    private async Task<int> GetOrCreateCustomer(string reference, CancellationToken ct)
    {
        var found = await TryReadCustomer(reference, ct);
        if (found != null) return found.Value;

        var user = await _users.FindByNameAsync(reference);
        var email = user?.Email ?? (reference.Contains('@') ? reference : null);
        if (string.IsNullOrWhiteSpace(email))
            throw new BillingException(422, "The account has no email address, so a billing customer cannot be created.");
        var first = email.Split('@')[0];
        if (string.IsNullOrWhiteSpace(first)) first = "Shopper";

        try
        {
            var created = await _maxio.Write<CustomerResponse, CreateCustomerError>(
                (c, o, t) => c.Customers.CreateCustomer(new R.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = first,
                            LastName = "Shopper",
                            Email = email,
                            Reference = reference
                        }
                    }
                }, o, t),
                e => e.TryGetCustomerErrorResponseModel(out var m) && m.Errors != null
                    ? JsonSerializer.Serialize(m.Errors) : null);
            return created.Customer.Id ?? throw new BillingException(502, "Billing provider returned a customer without an id.");
        }
        catch (BillingException ex) when (ex.OutcomeUnknown || ex.StatusCode == 422)
        {
            var again = await TryReadCustomer(reference, ct);
            if (again != null) return again.Value;
            throw;
        }
    }

    private async Task<int?> TryReadCustomer(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _maxio.Read((c, t) => c.Customers.ReadCustomerByReference(
                new R.Customers.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: t), ct);
            return r.Customer.Reference == reference ? r.Customer.Id : null;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<Subscription?> FindLiveSubscription(int customerId, string handle, CancellationToken ct)
    {
        for (var page = 1; page <= MaxPages; page++)
        {
            var p = page;
            var items = await _maxio.Read((c, t) => c.Subscriptions.ListSubscriptions(
                new R.Subscriptions.ListSubscriptionsRequest { CustomerId = customerId, Page = p, PerPage = PerPage }, cancellationToken: t), ct);
            var hit = items.Select(i => i.Subscription).FirstOrDefault(s =>
                s != null && IsLive(s.State) && s.Product?.Handle == handle);
            if (hit != null) return hit;
            if (items.Count < PerPage) return null;
        }
        throw new BillingException(503, "Too many subscriptions to check for an existing one right now.");
    }

    private static SubscriptionDto ToSubscription(Subscription? s)
    {
        if (s?.Id is null || s.State is null)
            throw new BillingException(502, "Billing provider returned an incomplete subscription.");
        if (s.BalanceInCents is null)
            throw new BillingException(502, "Billing provider did not say whether the subscription is paid.");
        return new SubscriptionDto(s.Id.Value, s.State.ToString(), s.Product?.Handle, s.Product?.Name,
            s.BalanceInCents.Value <= 0, s.CurrentPeriodEndsAt, s.NextAssessmentAt, s.CanceledAt);
    }

    private async Task<Subscription> ReadSubscription(int id, CancellationToken ct)
    {
        try
        {
            var r = await _maxio.Read((c, t) => c.Subscriptions.ReadSubscription(
                new R.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), ct);
            return r.Subscription ?? throw new BillingException(502, "Billing provider returned no subscription.");
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw new BillingException(404, "Subscription not found.");
        }
    }

    /// <summary>Reads a subscription and proves it belongs to the caller; others answer 404 like a missing one.</summary>
    private async Task<Subscription> ReadOwned(string user, int id, CancellationToken ct)
    {
        var s = await ReadSubscription(id, ct);
        if (!string.Equals(s.Customer?.Reference, user, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return s;
    }

    public async Task<SubscriptionDto> Get(string user, int id, CancellationToken ct) =>
        ToSubscription(await ReadOwned(user, id, ct));

    private static bool IsActiveLike(SubscriptionState? s) => s == SubscriptionState.Active || s == SubscriptionState.Trialing;

    /// <summary>Runs a state-changing write; the proving read decides a repeat and an unknown outcome.</summary>
    private Task<SubscriptionDto> Transition(string user, int id, Func<Subscription, bool> alreadyDone,
        Func<Subscription, Task<SubscriptionResponse>> write, CancellationToken ct)
    {
        return _turns.Take($"sub|{id}", async () =>
        {
            var current = await ReadOwned(user, id, ct);
            if (alreadyDone(current)) return ToSubscription(current);
            try
            {
                var r = await write(current);
                return ToSubscription(r.Subscription);
            }
            catch (BillingException ex) when (ex.OutcomeUnknown)
            {
                var after = await ReadOwned(user, id, ct);
                if (alreadyDone(after)) return ToSubscription(after);
                throw;
            }
        }, ct);
    }

    public Task<SubscriptionDto> Pause(string user, int id, CancellationToken ct) =>
        Transition(user, id, s => s.State == SubscriptionState.OnHold,
            _ => _maxio.Write<SubscriptionResponse, PauseSubscriptionError>(
                (c, o, t) => c.SubscriptionStatus.PauseSubscription(new R.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, o, t),
                e => e.TryGetErrorListResponseModel(out var m) ? Errs(m) : null), ct);

    public Task<SubscriptionDto> Resume(string user, int id, CancellationToken ct) =>
        Transition(user, id, s => IsActiveLike(s.State),
            _ => _maxio.Write<SubscriptionResponse, ResumeSubscriptionError>(
                (c, o, t) => c.SubscriptionStatus.ResumeSubscription(new R.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, o, t),
                e => e.TryGetErrorListResponseModel(out var m) ? Errs(m) : null), ct);

    public Task<SubscriptionDto> Cancel(string user, int id, CancellationToken ct) =>
        Transition(user, id, s => s.State == SubscriptionState.Canceled,
            _ => _maxio.Write<SubscriptionResponse, CancelSubscriptionError>(
                (c, o, t) => c.SubscriptionStatus.CancelSubscription(new R.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, o, t),
                e => e.TryGetCancelSubscriptionErrorResponse(out var m) ? JsonSerializer.Serialize(m) : null), ct);

    public Task<SubscriptionDto> Restart(string user, int id, CancellationToken ct) =>
        Transition(user, id, s => IsActiveLike(s.State),
            s =>
            {
                if (s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Unpaid && s.State != SubscriptionState.TrialEnded)
                    throw new BillingException(409, $"Only a cancelled subscription can be restarted (it is {s.State}).");
                return _maxio.Write<SubscriptionResponse, ReactivateSubscriptionError>(
                    (c, o, t) => c.SubscriptionStatus.ReactivateSubscription(new R.SubscriptionStatus.ReactivateSubscriptionOperationRequest { SubscriptionId = id }, o, t),
                    e => e.TryGetErrorListResponseModel(out var m) ? Errs(m) : null);
            }, ct);

    public async Task<SubscriptionDto> Switch(string user, int id, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedPlan(planHandle, ct);
        var handle = plan.Handle!;
        return await Transition(user, id, s => s.Product?.Handle == handle,
            s => IsActiveLike(s.State)
                ? _maxio.Write<SubscriptionResponse, MigrateSubscriptionProductError>(
                    (c, o, t) => c.SubscriptionProducts.MigrateSubscriptionProduct(new R.SubscriptionProducts.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = handle }
                        }
                    }, o, t),
                    e => e.TryGetErrorListResponseModel(out var m) ? Errs(m) : null)
                : _maxio.Write<SubscriptionResponse, UpdateSubscriptionError>(
                    (c, o, t) => c.Subscriptions.UpdateSubscription(new R.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest
                        {
                            Subscription = new UpdateSubscription { ProductHandle = handle }
                        }
                    }, o, t),
                    e => e.TryGetErrorListResponseModel(out var m) ? Errs(m) : null), ct);
    }

    // ------------------------------------------------------------------ usage

    public async Task<UsageResponse> Usage(string user, int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, formatted YYYY-MM-DD.");
        await ReadOwned(user, id, ct);

        var components = await _maxio.Read((c, t) => c.SubscriptionComponents.ListSubscriptionComponents(
            new R.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t), ct);
        var metered = components.Select(c => c.Component)
            .Where(c => c != null && c.Kind == ComponentKind.MeteredComponent && c.ComponentId != null)
            .ToList();

        // Wider than the day: timestamps carry the site's offset, so rows are filtered by their own local date below.
        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var truncated = false;
        var result = new List<UsageComponentDto>();
        foreach (var comp in metered)
        {
            var cid = comp!.ComponentId!.Value;
            decimal sum = 0;
            var done = false;
            for (var page = 1; page <= MaxPages && !done; page++)
            {
                var p = page;
                var items = await _maxio.Read((c, t) => c.SubscriptionComponents.ListUsages(new R.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdCloneComponentPricePoint.Int(cid),
                    SinceDate = since,
                    UntilDate = until,
                    Page = p,
                    PerPage = PerPage
                }, cancellationToken: t), ct);
                foreach (var u in items.Select(i => i.Usage))
                {
                    if (u.CreatedAt is null)
                        throw new BillingException(502, "Billing provider returned a usage entry without a timestamp.");
                    if (DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                    sum += ReadQuantity(u.Quantity);
                }
                if (items.Count < PerPage) done = true;
            }
            if (!done) truncated = true;
            result.Add(new UsageComponentDto(cid, comp.Name, comp.UnitName, sum));
        }
        return new UsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            result.Sum(r => r.Quantity), result, truncated);
    }

    private static decimal ReadQuantity(QuantityAllocationPreviewItem? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        throw new BillingException(502, "Billing provider returned a usage quantity in an unknown form.");
    }

    // -------------------------------------------------------------- admin: plans

    public async Task<(PlanDto Plan, bool Created)> CreatePlan(CreatePlanRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Name)) throw new BillingException(400, "name is required.");
        if (req.MonthlyPrice is null || req.MonthlyPrice <= 0 || decimal.Round(req.MonthlyPrice.Value, 2) != req.MonthlyPrice)
            throw new BillingException(400, "monthlyPrice must be a positive amount with at most 2 decimals.");
        if (string.IsNullOrWhiteSpace(req.Brand)) throw new BillingException(400, "brand is required.");

        var brand = (await _brands.ListAsync(ct)).FirstOrDefault(b =>
            string.Equals(b.Brand, req.Brand.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand is null)
            throw new BillingException(400, $"'{req.Brand}' is not a brand in the catalog.");

        var name = req.Name.Trim();
        var handle = Slug(name);
        if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");
        var cents = (long)decimal.Round(req.MonthlyPrice.Value * 100m);

        return await _turns.Take($"plan|{handle}", async () =>
        {
            var existing = await TryReadProduct(handle, ct);
            if (existing != null) return (ProvePlan(existing, cents, brand.Brand), false);

            var familyId = await GetOrCreateFamily(brand.Brand, ct);
            try
            {
                var created = await _maxio.Write<ProductResponse, CreateProductError>(
                    (c, o, t) => c.Products.CreateProduct(new R.Products.CreateProductRequest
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
                                RequireCreditCard = false
                            }
                        }
                    }, o, t),
                    e => e.TryGetErrorListResponseModel(out var m) ? Errs(m) : null);
                return (ToPlan(created.Product), true);
            }
            catch (BillingException ex) when (ex.OutcomeUnknown)
            {
                var found = await TryReadProduct(handle, ct);
                if (found != null) return (ProvePlan(found, cents, brand.Brand), true);
                throw;
            }
        }, ct);
    }

    private static PlanDto ProvePlan(Product p, long cents, string brand)
    {
        if (p.PriceInCents == cents && p.Interval == 1 && p.IntervalUnit == IntervalUnit.Month
            && string.Equals(p.ProductFamily?.Name, brand, StringComparison.OrdinalIgnoreCase))
            return ToPlan(p);
        throw new BillingException(409, $"A different plan with handle '{p.Handle}' already exists.");
    }

    private async Task<Product?> TryReadProduct(string handle, CancellationToken ct)
    {
        try
        {
            return (await _maxio.Read((c, t) => c.Products.ReadProductByHandle(
                new R.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t), ct)).Product;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<int> GetOrCreateFamily(string brand, CancellationToken ct)
    {
        async Task<int?> Find()
        {
            var fams = await _maxio.Read((c, t) => c.ProductFamilies.ListProductFamilies(
                new R.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: t), ct);
            return fams.Select(f => f.ProductFamily).FirstOrDefault(f =>
                f != null && f.ArchivedAt == null && string.Equals(f.Name, brand, StringComparison.OrdinalIgnoreCase))?.Id;
        }
        var id = await Find();
        if (id != null) return id.Value;
        try
        {
            var created = await _maxio.Write<ProductFamilyResponse, CreateProductFamilyError>(
                (c, o, t) => c.ProductFamilies.CreateProductFamily(new R.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand } }
                }, o, t),
                e => e.TryGetErrorListResponseModel(out var m) ? Errs(m) : null);
            return created.ProductFamily?.Id ?? throw new BillingException(502, "Billing provider returned a product family without an id.");
        }
        catch (BillingException ex) when (ex.OutcomeUnknown || ex.StatusCode == 422)
        {
            var again = await Find();
            if (again != null) return again.Value;
            throw;
        }
    }

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }

    public async Task<(CurrencyPriceDto Price, bool Created)> AddCurrencyPrice(int planId, CurrencyPriceRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Currency)) throw new BillingException(400, "currency is required.");
        if (req.Price is null || req.Price <= 0 || req.Price != decimal.Truncate(req.Price.Value))
            throw new BillingException(400, "price must be a positive whole number of currency units.");
        var currency = req.Currency.Trim().ToUpperInvariant();
        var price = (int)req.Price.Value;

        Product product;
        try
        {
            product = (await _maxio.Read((c, t) => c.Products.ReadProduct(
                new R.Products.ReadProductRequest { ProductId = planId }, cancellationToken: t), ct)).Product;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw new BillingException(404, "Plan not found.");
        }
        if (product.ArchivedAt != null) throw new BillingException(404, "Plan not found.");
        if (product.DefaultProductPricePointId is null)
            throw new BillingException(409, "The plan has no price point to add a currency price to.");
        if ((product.TrialPriceInCents ?? 0) > 0 || (product.InitialChargeInCents ?? 0) > 0)
            throw new BillingException(400, "Plans with a trial or initial charge need currency prices for those too, which is not supported.");
        var ppId = product.DefaultProductPricePointId.Value;

        var site = (await _maxio.Read((c, t) => c.Sites.ReadSite(cancellationToken: t), ct)).Site;
        var legal = site.NonPrimaryCurrencies ?? new List<string>();
        if (!legal.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(400, $"'{currency}' is not a currency the shop can price in (allowed: {string.Join(", ", legal)}).");

        return await _turns.Take($"cur|{ppId}|{currency}", async () =>
        {
            var existing = await ReadCurrencyPrice(planId, ppId, currency, ct);
            if (existing != null) return Resolve(existing, false);
            try
            {
                var created = await _maxio.Write<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                    (c, o, t) => c.ProductPricePoints.CreateProductCurrencyPrices(new R.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = ppId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = new List<CreateProductCurrencyPrice>
                            {
                                new() { Currency = currency, Price = price, Role = CurrencyPriceRole.Baseline }
                            }
                        }
                    }, o, t),
                    e => e.TryGetErrorArrayMapResponseModel(out var m) && m.Errors != null
                        ? JsonSerializer.Serialize(m.Errors) : null);
                var hit = created.CurrencyPrices?.FirstOrDefault(p => string.Equals(p.Currency, currency, StringComparison.OrdinalIgnoreCase));
                return Resolve(hit ?? throw new BillingException(502, "Billing provider did not return the currency price."), true);
            }
            catch (BillingException ex) when (ex.OutcomeUnknown)
            {
                var found = await ReadCurrencyPrice(planId, ppId, currency, ct);
                if (found != null) return Resolve(found, true);
                throw;
            }
        }, ct);

        (CurrencyPriceDto, bool) Resolve(CurrencyPrice p, bool created)
        {
            if (p.Price is null) throw new BillingException(502, "Billing provider returned a currency price without an amount.");
            if ((decimal)p.Price.Value != price)
                throw new BillingException(409, $"The plan already has a {currency} price of {p.Price}.");
            return (new CurrencyPriceDto(planId, currency, (decimal)p.Price.Value), created);
        }
    }

    private async Task<CurrencyPrice?> ReadCurrencyPrice(int planId, int ppId, string currency, CancellationToken ct)
    {
        var r = await _maxio.Read((c, t) => c.ProductPricePoints.ReadProductPricePoint(new R.ProductPricePoints.ReadProductPricePointRequest
        {
            ProductId = ProductId.Int(planId),
            PricePointId = PricePointIdCloneComponentPricePoint.Int(ppId),
            CurrencyPrices = true
        }, cancellationToken: t), ct);
        return r.PricePoint.CurrencyPrices?.FirstOrDefault(p =>
            string.Equals(p.Currency, currency, StringComparison.OrdinalIgnoreCase));
    }

    // ------------------------------------------------- admin: next billing date

    public Task<SubscriptionDto> SetNextBillingDate(int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, formatted YYYY-MM-DD.");
        if (day <= DateOnly.FromDateTime(DateTime.UtcNow))
            throw new BillingException(400, "date must be in the future.");

        return _turns.Take($"sub|{id}", async () =>
        {
            var current = await ReadSubscription(id, ct);
            if (!IsActiveLike(current.State) && current.State != SubscriptionState.PastDue && current.State != SubscriptionState.SoftFailure)
                throw new BillingException(409, $"A {current.State} subscription is not billed, so it has no next billing date to set.");
            if (BillingDay(current) == day) return ToSubscription(current);

            var offset = current.NextAssessmentAt?.Offset ?? current.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
            var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
            try
            {
                await _maxio.Write<SubscriptionResponse, UpdateSubscriptionError>(
                    (c, o, t) => c.Subscriptions.UpdateSubscription(new R.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
                    }, o, t),
                    e => e.TryGetErrorListResponseModel(out var m) ? Errs(m) : null);
            }
            catch (BillingException ex) when (ex.OutcomeUnknown)
            {
                // unknown outcome: the read below decides
            }

            var after = await ReadSubscription(id, ct);
            if (BillingDay(after) != day)
                throw new BillingException(504, "The next billing date could not be confirmed; its outcome is unknown.", true);
            return ToSubscription(after);
        }, ct);
    }

    private static DateOnly? BillingDay(Subscription s)
    {
        var t = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt;
        return t is null ? null : DateOnly.FromDateTime(t.Value.DateTime);
    }
}
