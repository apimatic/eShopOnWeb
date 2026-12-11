using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int PlanId, string Handle, string Name, decimal MonthlyPrice, int? BrandId, string? Brand);

public record SubscriptionDto(int SubscriptionId, string? State, string? PlanHandle, string? PlanName,
    DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextBillingAt, DateTimeOffset? CanceledAt);

public record SubscriptionDetailDto(int SubscriptionId, string? State, string? PlanHandle, string? PlanName,
    DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextBillingAt, DateTimeOffset? CanceledAt, bool Paid)
    : SubscriptionDto(SubscriptionId, State, PlanHandle, PlanName, CurrentPeriodEndsAt, NextBillingAt, CanceledAt);

public record UsageEntryDto(long? Id, decimal Quantity, string? Memo, DateTimeOffset? CreatedAt);

public record ComponentUsageDto(int ComponentId, string? Name, string? Handle, decimal TotalQuantity, IReadOnlyList<UsageEntryDto> Entries);

public record DayUsageDto(string Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated, IReadOnlyList<int> TruncatedComponents);

public record CurrencyPriceDto(int PlanId, string Currency, int Price);

/// <summary>
/// All Maxio-backed billing behaviour. Maxio is the system of record: the only state this app keeps is the
/// mapping "JWT user name == Maxio customer reference".
/// </summary>
public class MaxioBillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 25;
    private static readonly Regex BrandHandle = new(@"^brand-(\d+)$", RegexOptions.Compiled);

    private readonly MaxioAdvancedBillingClient _maxio;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly Converge _converge;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient maxio, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, Converge converge, ILogger<MaxioBillingService> logger)
    {
        _maxio = maxio;
        _brands = brands;
        _users = users;
        _converge = converge;
        _logger = logger;
    }

    // ------------------------------------------------------------------ plans

    private static int? BrandIdOf(Product p) =>
        p.ProductFamily?.Handle is { } h && BrandHandle.Match(h) is { Success: true } m ? int.Parse(m.Groups[1].Value) : null;

    private async Task<(List<Product> Items, bool Truncated)> AllProducts(CancellationToken ct)
    {
        var items = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _maxio.Products.ListProducts(
                new MaxioAdvancedBilling.Requests.Products.ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: ct);
            items.AddRange(batch.Select(b => b.Product).OfType<Product>());
            if (batch.Count < PageSize) return (items, false);
        }
        return (items, true);
    }

    private PlanDto ToPlan(Product p, IReadOnlyDictionary<int, string> brandNames)
    {
        var brandId = BrandIdOf(p);
        string? brand = null;
        if (brandId is int id) brandNames.TryGetValue(id, out brand);
        return new PlanDto(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", (p.PriceInCents ?? 0) / 100m, brandId, brand);
    }

    private async Task<Dictionary<int, string>> BrandNames(CancellationToken ct) =>
        (await _brands.ListAsync(ct)).ToDictionary(b => b.Id, b => b.Brand);

    /// <summary>The plans a shopper may subscribe to: not archived and not needing a card.</summary>
    public async Task<(IReadOnlyList<PlanDto> Plans, bool Truncated)> ListPlans(CancellationToken ct)
    {
        var (products, truncated) = await AllProducts(ct);
        var names = await BrandNames(ct);
        var plans = products
            .Where(p => p.ArchivedAt == null && p.RequireCreditCard != true)
            .Select(p => ToPlan(p, names)).ToList();
        return (plans, truncated);
    }

    /// <summary>A handle a shopper may subscribe or switch to must be one the plan list offers.</summary>
    private async Task<PlanDto> RequireOfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw BillingException.BadRequest("A plan handle is required.");
        var (plans, truncated) = await ListPlans(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan != null) return plan;
        if (truncated) throw BillingException.Unprocessable("The plan list is incomplete; try again later.");
        throw BillingException.BadRequest($"'{handle}' is not a plan you can subscribe to.");
    }

    // ------------------------------------------------------------------ admin: plans

    public async Task<(PlanDto Plan, bool Created)> CreatePlan(string? name, decimal? monthlyPrice, int? brandId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw BillingException.BadRequest("A plan name is required.");
        if (monthlyPrice is null || monthlyPrice <= 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
            throw BillingException.BadRequest("monthlyPrice must be a positive amount with at most 2 decimals.");
        if (brandId is null) throw BillingException.BadRequest("A brand is required.");

        var brands = await _brands.ListAsync(ct);
        var brand = brands.FirstOrDefault(b => b.Id == brandId);
        if (brand == null) throw BillingException.BadRequest($"Brand {brandId} is not in the shop's catalog.");

        var priceInCents = decimal.ToInt64(monthlyPrice.Value * 100m);
        var familyHandle = $"brand-{brand.Id}";
        var productHandle = $"{brand.Id}-{Slug(name!)}";

        var family = await _converge.Once($"family:{familyHandle}",
            async c =>
            {
                var all = await _maxio.ProductFamilies.ListProductFamilies(
                    new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: c);
                return all.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == familyHandle);
            },
            async c => (await _maxio.ProductFamilies.CreateProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = familyHandle },
                    },
                }, cancellationToken: c)).ProductFamily!,
            ct);

        var created = false;
        var product = await _converge.Once($"product:{productHandle}",
            async c => await FindProductByHandle(productHandle, c),
            async c =>
            {
                created = true;
                return (await _maxio.Products.CreateProduct(new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
                {
                    ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name!.Trim(),
                            Description = name.Trim(),
                            Handle = productHandle,
                            PriceInCents = priceInCents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false,
                        },
                    },
                }, cancellationToken: c)).Product!;
            }, ct);

        if (!created && (product.PriceInCents != priceInCents || BrandIdOf(product) != brand.Id))
            throw BillingException.Conflict($"A plan named '{name}' already exists for this brand with a different price.");

        var names = brands.ToDictionary(b => b.Id, b => b.Brand);
        return (ToPlan(product, names), created);
    }

    private async Task<Product?> FindProductByHandle(string handle, CancellationToken ct)
    {
        try
        {
            return (await _maxio.Products.ReadProductByHandle(
                new MaxioAdvancedBilling.Requests.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct)).Product;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<CurrencyPriceDto> AddCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw BillingException.BadRequest("A currency is required.");
        if (price is null || price <= 0 || price != decimal.Truncate(price.Value) || price > int.MaxValue)
            throw BillingException.BadRequest("price must be a positive whole number.");
        currency = currency.Trim().ToUpperInvariant();
        if (!Regex.IsMatch(currency, "^[A-Z]{3}$")) throw BillingException.BadRequest("currency must be a 3-letter ISO code.");
        var wholePrice = (int)price.Value;

        var product = await ReadProduct(planId, ct);
        if (product.ArchivedAt != null) throw BillingException.NotFound($"Plan {planId} is archived.");
        var pricePointId = product.DefaultProductPricePointId
            ?? throw BillingException.Unprocessable("The plan has no default price point.");

        var site = (await _maxio.Sites.ReadSite(cancellationToken: ct)).Site;
        if (string.Equals(site?.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw BillingException.BadRequest($"{currency} is the site's own currency; the plan's monthly price already sets it.");

        async Task<CurrencyPrice?> FindPrice(CancellationToken c)
        {
            var pp = await _maxio.ProductPricePoints.ReadProductPricePoint(new MaxioAdvancedBilling.Requests.ProductPricePoints.ReadProductPricePointRequest
            {
                ProductId = planId,
                PricePointId = pricePointId,
                CurrencyPrices = true,
            }, cancellationToken: c);
            return pp.PricePoint?.CurrencyPrices?.FirstOrDefault(p => string.Equals(p.Currency, currency, StringComparison.OrdinalIgnoreCase));
        }

        var created = false;
        var existing = await _converge.Once($"currency:{pricePointId}:{currency}", FindPrice,
            async c =>
            {
                created = true;
                var made = await _maxio.ProductPricePoints.CreateProductCurrencyPrices(
                    new MaxioAdvancedBilling.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices =
                            [
                                new CreateProductCurrencyPrice { Currency = currency, Price = wholePrice, Role = CurrencyPriceRole.Baseline },
                            ],
                        },
                    }, cancellationToken: c);
                return made.CurrencyPrices.FirstOrDefault(p => string.Equals(p.Currency, currency, StringComparison.OrdinalIgnoreCase))
                    ?? new CurrencyPrice { Currency = currency, Price = wholePrice };
            }, ct);

        if (!created && existing.Price is double have && Math.Abs(have - wholePrice) > 0.0001)
            throw BillingException.Conflict($"The plan already has a {currency} price of {have.ToString(CultureInfo.InvariantCulture)}.");
        return new CurrencyPriceDto(planId, currency, wholePrice);
    }

    private async Task<Product> ReadProduct(int planId, CancellationToken ct)
    {
        try
        {
            return (await _maxio.Products.ReadProduct(new MaxioAdvancedBilling.Requests.Products.ReadProductRequest { ProductId = planId }, cancellationToken: ct)).Product
                ?? throw BillingException.NotFound($"Plan {planId} was not found.");
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw BillingException.NotFound($"Plan {planId} was not found.");
        }
    }

    private static string Slug(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s.Trim().ToLowerInvariant())
            sb.Append(char.IsAsciiLetterOrDigit(ch) ? ch : '-');
        var slug = Regex.Replace(sb.ToString(), "-+", "-").Trim('-');
        return slug.Length == 0 ? "plan" : slug;
    }

    // ------------------------------------------------------------------ customers & subscribe

    private async Task<Customer> FindOrCreateCustomer(string userName, CancellationToken ct)
    {
        var user = await _users.FindByNameAsync(userName);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email)) email = userName.Contains('@') ? userName : $"{Slug(userName)}@shop.invalid";
        var local = email.Split('@')[0];

        return await _converge.Once($"customer:{userName}",
            async c =>
            {
                try
                {
                    return (await _maxio.Customers.ReadCustomerByReference(
                        new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = userName }, cancellationToken: c)).Customer;
                }
                catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }
            },
            async c => (await _maxio.Customers.CreateCustomer(new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = email, Reference = userName },
                },
            }, cancellationToken: c)).Customer!,
            ct);
    }

    public async Task<SubscriptionDto> Subscribe(string userName, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedPlan(planHandle, ct);
        await FindOrCreateCustomer(userName, ct);

        var site = (await _maxio.Sites.ReadSite(cancellationToken: ct)).Site;
        var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var reference = $"{userName}:{plan.Handle}";

        var sub = await _converge.Once($"subscription:{reference}",
            async c =>
            {
                try
                {
                    return (await _maxio.Subscriptions.FindSubscription(
                        new MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: c)).Subscription;
                }
                catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }
            },
            async c => (await _maxio.Subscriptions.CreateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerReference = userName,
                        PaymentCollectionMethod = method,
                        Reference = reference,
                    },
                },
            }, cancellationToken: c)).Subscription!,
            ct);

        if (sub.Customer?.Reference != userName)
            throw BillingException.Conflict("That subscription reference is already in use.");
        if (sub.State == SubscriptionState.Canceled)
            throw BillingException.Conflict("You already have a cancelled subscription to this plan; restart it instead.");
        return Summarize(sub);
    }

    // ------------------------------------------------------------------ reading & ownership

    private static SubscriptionDto Summarize(Subscription s) => new(s.Id ?? 0, s.State?.Value, s.Product?.Handle, s.Product?.Name,
        s.CurrentPeriodEndsAt, s.NextAssessmentAt, s.CanceledAt);

    private async Task<Subscription> Read(int id, CancellationToken ct)
    {
        try
        {
            return (await _maxio.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription
                ?? throw BillingException.NotFound($"Subscription {id} was not found.");
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw BillingException.NotFound($"Subscription {id} was not found.");
        }
    }

    /// <summary>Shared guard: a shopper only reaches subscriptions of their own customer.</summary>
    private async Task<Subscription> ReadOwned(string userName, int id, CancellationToken ct)
    {
        var sub = await Read(id, ct);
        if (!string.Equals(sub.Customer?.Reference, userName, StringComparison.Ordinal))
            throw BillingException.NotFound($"Subscription {id} was not found.");
        return sub;
    }

    public async Task<SubscriptionDetailDto> GetSubscription(string userName, int id, CancellationToken ct)
    {
        var sub = await ReadOwned(userName, id, ct);
        var paid = await IsPaid(sub, ct);
        var s = Summarize(sub);
        return new SubscriptionDetailDto(s.SubscriptionId, s.State, s.PlanHandle, s.PlanName, s.CurrentPeriodEndsAt, s.NextBillingAt, s.CanceledAt, paid);
    }

    private async Task<bool> IsPaid(Subscription sub, CancellationToken ct)
    {
        if ((sub.BalanceInCents ?? 0) > 0) return false;
        for (var page = 1; page <= 50; page++)
        {
            var batch = (await _maxio.Invoices.ListInvoices(new MaxioAdvancedBilling.Requests.Invoices.ListInvoicesRequest
            {
                SubscriptionId = sub.Id,
                Page = page,
                PerPage = PageSize,
            }, cancellationToken: ct)).Invoices;
            foreach (var inv in batch)
            {
                if (inv.Status is { } st && (st == InvoiceStatus.Voided || st == InvoiceStatus.Canceled || st == InvoiceStatus.Draft)) continue;
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0) return false;
            }
            if (batch.Count < PageSize) return true;
        }
        throw BillingException.Unprocessable("Too many invoices to determine whether the subscription is paid.");
    }

    // ------------------------------------------------------------------ pause / resume / cancel / restart

    private static bool Is(Subscription s, SubscriptionState state) => s.State == state;

    public async Task<SubscriptionDto> Pause(string userName, int id, CancellationToken ct)
    {
        var sub = await ReadOwned(userName, id, ct);
        if (Is(sub, SubscriptionState.OnHold)) return Summarize(sub);
        return await Act(userName, id, s => Is(s, SubscriptionState.OnHold), async c => await _maxio.SubscriptionStatus.PauseSubscription(
            new MaxioAdvancedBilling.Requests.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: c), ct);
    }

    public async Task<SubscriptionDto> Resume(string userName, int id, CancellationToken ct)
    {
        var sub = await ReadOwned(userName, id, ct);
        if (Is(sub, SubscriptionState.Active) || Is(sub, SubscriptionState.Trialing)) return Summarize(sub);
        if (!Is(sub, SubscriptionState.OnHold))
            throw BillingException.Conflict($"Only a paused subscription can be resumed (this one is {sub.State?.Value}).");
        return await Act(userName, id, s => Is(s, SubscriptionState.Active) || Is(s, SubscriptionState.Trialing), async c => await _maxio.SubscriptionStatus.ResumeSubscription(
            new MaxioAdvancedBilling.Requests.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: c), ct);
    }

    public async Task<SubscriptionDto> Cancel(string userName, int id, CancellationToken ct)
    {
        var sub = await ReadOwned(userName, id, ct);
        if (Is(sub, SubscriptionState.Canceled)) return Summarize(sub);
        return await Act(userName, id, s => Is(s, SubscriptionState.Canceled), async c => await _maxio.SubscriptionStatus.CancelSubscription(
            new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: c), ct);
    }

    public async Task<SubscriptionDto> Restart(string userName, int id, CancellationToken ct)
    {
        var sub = await ReadOwned(userName, id, ct);
        if (Is(sub, SubscriptionState.Active) || Is(sub, SubscriptionState.Trialing)) return Summarize(sub);
        if (!Is(sub, SubscriptionState.Canceled) && !Is(sub, SubscriptionState.Unpaid) && !Is(sub, SubscriptionState.TrialEnded))
            throw BillingException.Conflict($"A subscription that is {sub.State?.Value} cannot be restarted.");
        return await Act(userName, id, s => Is(s, SubscriptionState.Active) || Is(s, SubscriptionState.Trialing), async c => await _maxio.SubscriptionStatus.ReactivateSubscription(
            new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true) },
            }, cancellationToken: c), ct);
    }

    /// <summary>
    /// Runs a state-changing call; if it is refused or its outcome is unknown, the subscription Maxio holds
    /// decides: already in the wanted state is the success, otherwise the original failure stands.
    /// </summary>
    private async Task<SubscriptionDto> Act(string userName, int id, Func<Subscription, bool> done,
        Func<CancellationToken, Task<SubscriptionResponse>> call, CancellationToken ct)
    {
        try
        {
            var resp = await call(ct);
            if (resp.Subscription is { } s && done(s)) return Summarize(s);
            var after = await Read(id, ct);
            if (done(after)) return Summarize(after);
            throw BillingException.Unprocessable($"Maxio did not move the subscription to the requested state (it is {after.State?.Value}).");
        }
        catch (Exception ex) when (ex is SdkConnectionException || ex is ApiException { StatusCode: >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError })
        {
            var after = await ReadOwned(userName, id, ct);
            if (done(after)) return Summarize(after);
            throw;
        }
    }

    // ------------------------------------------------------------------ switch plan

    public async Task<SubscriptionDto> Switch(string userName, int id, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedPlan(planHandle, ct);
        var sub = await ReadOwned(userName, id, ct);
        if (sub.Product?.Handle == plan.Handle) return Summarize(sub);

        async Task Change(CancellationToken c)
        {
            if (Is(sub, SubscriptionState.Active) || Is(sub, SubscriptionState.Trialing))
            {
                await _maxio.SubscriptionProducts.MigrateSubscriptionProduct(new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle },
                    },
                }, cancellationToken: c);
            }
            else
            {
                // Migration is refused unless the subscription is active or trialing (cancelled, on hold, ...).
                await _maxio.Subscriptions.UpdateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } },
                }, cancellationToken: c);
            }
        }

        try
        {
            await Change(ct);
        }
        catch (Exception ex) when (ex is SdkConnectionException || ex is ApiException { StatusCode: >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError })
        {
            var landed = await ReadOwned(userName, id, ct);
            if (landed.Product?.Handle == plan.Handle) return Summarize(landed);
            throw;
        }

        var after = await ReadOwned(userName, id, ct);
        if (after.Product?.Handle != plan.Handle)
            throw BillingException.Unprocessable($"Maxio did not switch the subscription to '{plan.Handle}'.");
        return Summarize(after);
    }

    // ------------------------------------------------------------------ usage for a day

    public async Task<DayUsageDto> UsageForDay(string userName, int id, DateOnly day, CancellationToken ct)
    {
        await ReadOwned(userName, id, ct);

        var components = (await _maxio.SubscriptionComponents.ListSubscriptionComponents(
                new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct))
            .Select(c => c.Component).OfType<SubscriptionComponent>()
            .Where(c => c.Kind == ComponentKind.MeteredComponent && c.ComponentId != null)
            .ToList();

        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        var result = new List<ComponentUsageDto>();
        var truncatedIds = new List<int>();

        foreach (var comp in components)
        {
            var entries = new List<UsageEntryDto>();
            var complete = false;
            for (var page = 1; page <= MaxPages && !complete; page++)
            {
                var batch = await _maxio.SubscriptionComponents.ListUsages(new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(comp.ComponentId!.Value),
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PageSize,
                }, cancellationToken: ct);
                foreach (var u in batch.Select(b => b.Usage).OfType<Usage>())
                {
                    // Maxio reads date filters as site-zone midnights and includes the end midnight: keep only day D.
                    if (u.CreatedAt is { } at && DateOnly.FromDateTime(at.DateTime) != day) continue;
                    entries.Add(new UsageEntryDto(u.Id, QuantityOf(u.Quantity), u.Memo, u.CreatedAt));
                }
                complete = batch.Count < PageSize;
            }
            if (!complete) truncatedIds.Add(comp.ComponentId!.Value);
            result.Add(new ComponentUsageDto(comp.ComponentId!.Value, comp.Name, comp.ComponentHandle, entries.Sum(e => e.Quantity), entries));
        }

        return new DayUsageDto(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncatedIds.Count > 0, truncatedIds);
    }

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ------------------------------------------------------------------ admin: next billing date

    public async Task<SubscriptionDto> SetNextBillingDate(int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw BillingException.BadRequest("date must be a real calendar date formatted yyyy-MM-dd.");

        var sub = await Read(id, ct);
        if (!(Is(sub, SubscriptionState.Active) || Is(sub, SubscriptionState.Trialing) || Is(sub, SubscriptionState.PastDue)))
            throw BillingException.Conflict($"The subscription is {sub.State?.Value}; only a renewing subscription has a next billing date.");

        var offset = (sub.CurrentPeriodEndsAt ?? sub.NextAssessmentAt)?.Offset ?? TimeSpan.Zero;
        var target = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
        if (target <= DateTimeOffset.UtcNow) throw BillingException.BadRequest("The next billing date must be in the future.");

        bool Landed(Subscription s) => (s.NextAssessmentAt ?? s.CurrentPeriodEndsAt) is { } at
            && DateOnly.FromDateTime(at.DateTime) == day;

        try
        {
            await _maxio.Subscriptions.UpdateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } },
            }, cancellationToken: ct);
        }
        catch (Exception ex) when (ex is SdkConnectionException || ex is ApiException { StatusCode: >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError })
        {
            var landed = await Read(id, ct);
            if (Landed(landed)) return Summarize(landed);
            throw;
        }

        var after = await Read(id, ct);
        if (!Landed(after))
            throw BillingException.Unprocessable("Maxio did not apply the new next billing date.");
        return Summarize(after);
    }
}
