using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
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
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MaxioSubscription = MaxioAdvancedBilling.Models.Subscription;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio (the system of record; the app persists nothing).
/// A plan is a Maxio product, its brand is the product family "eshop-brand-{CatalogBrand.Id}", the shopper is the
/// Maxio customer whose reference is the JWT user name.
/// </summary>
public class BillingService
{
    private const string FamilyPrefix = "eshop-brand-";
    private const int PerPage = 200;
    private const int MaxPages = 50;

    private readonly MaxioGateway _maxio;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IRepository<CatalogBrand> _brands;

    public BillingService(MaxioGateway maxio, UserManager<ApplicationUser> users, IRepository<CatalogBrand> brands)
    {
        _maxio = maxio;
        _users = users;
        _brands = brands;
    }

    // ---------------------------------------------------------------- plans

    public Task<List<PlanDto>> ListPlans(CancellationToken ct) =>
        _maxio.Run(async t =>
        {
            var products = await ListOffered(t);
            var brandNames = (await _brands.ListAsync(t)).ToDictionary(b => b.Id, b => b.Brand);
            return products.Select(p => ToPlan(p, brandNames)).ToList();
        }, ct);

    public Task<PlanDto> CreatePlan(CreatePlanRequest request, CancellationToken ct) =>
        _maxio.Run(async t =>
        {
            if (string.IsNullOrWhiteSpace(request.Name))
                throw BillingException.BadRequest("name is required.");
            if (request.Price is null || request.Price < 0 || decimal.Round(request.Price.Value, 2) != request.Price.Value)
                throw BillingException.BadRequest("price must be a non-negative monthly amount with at most 2 decimals.");

            var brand = await ResolveBrand(request, t);
            var name = request.Name.Trim();
            var cents = (long)Math.Round(request.Price.Value * 100m, MidpointRounding.AwayFromZero);
            var handle = $"{Slug(name)}-b{brand.Id}";
            var familyHandle = FamilyPrefix + brand.Id;

            var product = await _maxio.Converge.Once<Product>($"plan:{brand.Id}:{handle}",
                async c =>
                {
                    var found = (await MaxioGateway.OrNull(() => _maxio.Client.Products.ReadProductByHandle(
                        new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: c)))?.Product;
                    if (found is null) return null;
                    if (found.ProductFamily?.Handle != familyHandle || found.PriceInCents != cents)
                        throw BillingException.Conflict("A plan with this name already exists for the brand with a different price.");
                    return found;
                },
                async c =>
                {
                    await EnsureFamily(brand, c);
                    var created = await _maxio.Client.Products.CreateProduct(new CreateProductRequest
                    {
                        ProductFamilyId = "handle:" + familyHandle,
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = name,
                                Description = name,
                                Handle = handle,
                                PriceInCents = cents,
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                                RequireCreditCard = false,
                            },
                        },
                    }, MaxioGateway.NoRetry, c);
                    return created.Product ?? throw new BillingException(502, "The billing system returned an unusable answer.");
                }, t);

            return ToPlan(product, new Dictionary<int, string> { [brand.Id] = brand.Brand });
        }, ct, write: true);

    public Task<CurrencyPriceResponse> SetCurrencyPrice(int planId, CurrencyPriceRequest request, CancellationToken ct) =>
        _maxio.Run(async t =>
        {
            var currency = request.Currency?.Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(currency) || currency.Length != 3 || !currency.All(char.IsLetter))
                throw BillingException.BadRequest("currency must be a 3-letter ISO 4217 code.");
            if (request.Price is null || request.Price < 0)
                throw BillingException.BadRequest("price must be a non-negative amount.");
            var price = request.Price.Value;

            var product = (await _maxio.Client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: t)).Product;
            if (product is null || product.ArchivedAt is not null || product.ProductFamily?.Handle?.StartsWith(FamilyPrefix, StringComparison.Ordinal) != true)
                throw BillingException.NotFound("No such plan.");

            var site = (await _maxio.Client.Sites.ReadSite(cancellationToken: t)).Site;
            if (string.Equals(site?.Currency, currency, StringComparison.OrdinalIgnoreCase))
                throw BillingException.BadRequest($"{currency} is the shop's primary currency; the plan's own price already is in it.");
            // whether the site has enabled this currency is Maxio's call: its refusal is passed on with its reason

            var pricePointId = product.DefaultProductPricePointId
                ?? throw new BillingException(502, "The plan has no default price point.");

            async Task<CurrencyPrice?> FindPrice(CancellationToken c)
            {
                for (var page = 1; page <= 10; page++)
                {
                    var points = (await _maxio.Client.ProductPricePoints.ListProductPricePoints(new ListProductPricePointsRequest
                    {
                        ProductId = planId,
                        CurrencyPrices = true,
                        Page = page,
                        PerPage = 10,
                    }, cancellationToken: c)).PricePoints;
                    var point = points.FirstOrDefault(p => p.Id == pricePointId);
                    if (point is not null)
                        return point.CurrencyPrices?.FirstOrDefault(cp => string.Equals(cp.Currency, currency, StringComparison.OrdinalIgnoreCase));
                    if (points.Count < 10) return null;
                }
                throw new BillingException(502, "Could not read the plan's price points.");
            }

            bool Equal(CurrencyPrice? cp) => cp?.Price is { } p && (decimal)p == price;

            var done = await _maxio.Converge.Once<CurrencyPrice>($"cprice:{planId}:{currency}",
                async c => Equal(await FindPrice(c)) ? await FindPrice(c) : null,
                async c =>
                {
                    var existing = await FindPrice(c);
                    if (existing is null)
                    {
                        await _maxio.Client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices =
                                [
                                    new CreateProductCurrencyPrice
                                    {
                                        Currency = currency,
                                        Price = (int)Math.Round(price, MidpointRounding.AwayFromZero),
                                        Role = CurrencyPriceRole.Baseline,
                                    },
                                ],
                            },
                        }, MaxioGateway.NoRetry, c);
                        existing = await FindPrice(c);
                    }

                    if (existing?.Id is { } id && !Equal(existing))
                    {
                        await _maxio.Client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = [new UpdateCurrencyPrice { Id = id, Price = (double)price }],
                            },
                        }, MaxioGateway.NoRetry, c);
                        existing = await FindPrice(c);
                    }

                    return existing ?? throw new BillingException(502, "The currency price could not be confirmed.");
                }, t);

            return new CurrencyPriceResponse { PlanId = planId, Currency = currency, Price = (decimal)(done.Price ?? 0) };
        }, ct, write: true);

    // ---------------------------------------------------------------- subscriptions

    public Task<(SubscriptionDto Subscription, bool Created)> Subscribe(string user, string? planHandle, CancellationToken ct) =>
        _maxio.Run(async t =>
        {
            if (string.IsNullOrWhiteSpace(planHandle))
                throw BillingException.BadRequest("planHandle is required.");
            var handle = planHandle.Trim();
            var plan = (await ListOffered(t)).FirstOrDefault(p => p.Handle == handle)
                ?? throw BillingException.NotFound("No such plan is offered.");

            var customerRef = CustomerRef(user);
            var customer = await _maxio.Converge.Once<Customer>($"customer:{customerRef}",
                async c => (await MaxioGateway.OrNull(() => _maxio.Client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = customerRef }, cancellationToken: c)))?.Customer is { } found
                    && found.Reference == customerRef ? found : null,
                async c =>
                {
                    var (first, last, email) = await CustomerNames(user);
                    var created = await _maxio.Client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer { FirstName = first, LastName = last, Email = email, Reference = customerRef },
                        },
                    }, MaxioGateway.NoRetry, c);
                    return created.Customer ?? throw new BillingException(502, "The billing system returned an unusable answer.");
                }, t);
            var customerId = customer.Id ?? throw new BillingException(502, "The billing system returned an unusable answer.");

            var key = $"eshop:{customerRef}:{handle}";
            var created = false;
            var sub = await _maxio.Converge.Once<MaxioSubscription>($"sub:{key}",
                async c =>
                {
                    var found = (await MaxioGateway.OrNull(() => _maxio.Client.Subscriptions.FindSubscription(
                        new FindSubscriptionRequest { Reference = key }, cancellationToken: c)))?.Subscription;
                    return found?.Reference == key ? found : null;
                },
                async c =>
                {
                    var method = await _maxio.GetCollectionMethod(c);
                    var response = await _maxio.Client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = handle,
                                CustomerId = customerId,
                                Reference = key,
                                PaymentCollectionMethod = method,
                            },
                        },
                    }, MaxioGateway.NoRetry, c);
                    created = true;
                    return response.Subscription ?? throw new BillingException(502, "The billing system returned an unusable answer.");
                }, t);

            if (!created && (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Expired))
                throw BillingException.Conflict("Your subscription to this plan was cancelled; restart it instead of subscribing again.");

            return (ToDto(sub, null), created);
        }, ct, write: true);

    public Task<SubscriptionDto> Get(string user, int id, CancellationToken ct) =>
        _maxio.Run(async t =>
        {
            var sub = await LoadOwned(user, id, t);
            return ToDto(sub, await IsPaid(sub, t));
        }, ct);

    public Task<SubscriptionDto> Pause(string user, int id, CancellationToken ct) =>
        _maxio.Run(async t =>
        {
            var current = await LoadOwned(user, id, t);
            if (current.State != SubscriptionState.OnHold && current.State != SubscriptionState.Active && current.State != SubscriptionState.Trialing)
                throw BillingException.Conflict($"A subscription that is {StateOf(current)} cannot be paused.");
            var sub = await _maxio.Converge.Once<MaxioSubscription>($"pause:{id}",
                async c => (await Read(id, c)) is { } s && s.State == SubscriptionState.OnHold ? s : null,
                async c => (await _maxio.Client.SubscriptionStatus.PauseSubscription(
                    new PauseSubscriptionRequest { SubscriptionId = id }, MaxioGateway.NoRetry, c)).Subscription
                    ?? throw new BillingException(502, "The billing system returned an unusable answer."), t);
            return ToDto(sub, null);
        }, ct, write: true);

    public Task<SubscriptionDto> Resume(string user, int id, CancellationToken ct) =>
        _maxio.Run(async t =>
        {
            var current = await LoadOwned(user, id, t);
            if (current.State != SubscriptionState.OnHold && current.PreviousState != SubscriptionState.OnHold)
                throw BillingException.Conflict($"A subscription that is {StateOf(current)} is not paused.");
            var sub = await _maxio.Converge.Once<MaxioSubscription>($"resume:{id}",
                async c => (await Read(id, c)) is { } s && s.State != SubscriptionState.OnHold && s.PreviousState == SubscriptionState.OnHold ? s : null,
                async c => (await _maxio.Client.SubscriptionStatus.ResumeSubscription(
                    new ResumeSubscriptionRequest { SubscriptionId = id }, MaxioGateway.NoRetry, c)).Subscription
                    ?? throw new BillingException(502, "The billing system returned an unusable answer."), t);
            return ToDto(sub, null);
        }, ct, write: true);

    public Task<SubscriptionDto> Cancel(string user, int id, CancellationToken ct) =>
        _maxio.Run(async t =>
        {
            await LoadOwned(user, id, t);
            var sub = await _maxio.Converge.Once<MaxioSubscription>($"cancel:{id}",
                async c => (await Read(id, c)) is { } s && s.State == SubscriptionState.Canceled ? s : null,
                async c => (await _maxio.Client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = id }, MaxioGateway.NoRetry, c)).Subscription
                    ?? throw new BillingException(502, "The billing system returned an unusable answer."), t);
            return ToDto(sub, null);
        }, ct, write: true);

    public Task<SubscriptionDto> Restart(string user, int id, CancellationToken ct) =>
        _maxio.Run(async t =>
        {
            var current = await LoadOwned(user, id, t);
            var restartable = current.State == SubscriptionState.Canceled;
            var wasRestarted = (current.State == SubscriptionState.Active || current.State == SubscriptionState.Trialing)
                && current.PreviousState == SubscriptionState.Canceled;
            if (!restartable && !wasRestarted)
                throw BillingException.Conflict($"A subscription that is {StateOf(current)} is not cancelled, so it cannot be restarted.");
            var sub = await _maxio.Converge.Once<MaxioSubscription>($"restart:{id}",
                async c => (await Read(id, c)) is { } s
                    && (s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing)
                    && s.PreviousState == SubscriptionState.Canceled ? s : null,
                async c => (await _maxio.Client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new ReactivateSubscriptionRequest { Resume = true, PreserveBalance = true },
                }, MaxioGateway.NoRetry, c)).Subscription
                    ?? throw new BillingException(502, "The billing system returned an unusable answer."), t);
            return ToDto(sub, null);
        }, ct, write: true);

    public Task<SubscriptionDto> Switch(string user, int id, string? planHandle, CancellationToken ct) =>
        _maxio.Run(async t =>
        {
            if (string.IsNullOrWhiteSpace(planHandle))
                throw BillingException.BadRequest("planHandle is required.");
            var handle = planHandle.Trim();
            var current = await LoadOwned(user, id, t);
            if ((await ListOffered(t)).All(p => p.Handle != handle))
                throw BillingException.NotFound("No such plan is offered.");

            var sub = await _maxio.Converge.Once<MaxioSubscription>($"switch:{id}:{handle}",
                async c => (await Read(id, c)) is { } s && s.Product?.Handle == handle ? s : null,
                async c =>
                {
                    var now = await Read(id, c) ?? current;
                    if (now.State == SubscriptionState.Active || now.State == SubscriptionState.Trialing)
                    {
                        return (await _maxio.Client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = handle },
                            },
                        }, MaxioGateway.NoRetry, c)).Subscription
                            ?? throw new BillingException(502, "The billing system returned an unusable answer.");
                    }

                    // Not migratable (cancelled, paused, ...): change the product on the subscription itself.
                    return (await _maxio.Client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest
                        {
                            Subscription = new UpdateSubscription { ProductHandle = handle },
                        },
                    }, MaxioGateway.NoRetry, c)).Subscription
                        ?? throw new BillingException(502, "The billing system returned an unusable answer.");
                }, t);
            return ToDto(sub, null);
        }, ct, write: true);

    public Task<DayUsageResponse> UsageForDay(string user, int id, string? date, CancellationToken ct) =>
        _maxio.Run(async t =>
        {
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw BillingException.BadRequest("date is required, as YYYY-MM-DD.");
            await LoadOwned(user, id, t);

            // since_date / until_date are each "midnight of the date": [day, day + 1) covers exactly one day.
            var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var until = since.AddDays(1);

            var components = new List<SubscriptionComponent>();
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) throw new BillingException(502, "Too many components to read.");
                var list = (await _maxio.Client.SubscriptionComponents.ListSubscriptionComponentsForSite(
                    new ListSubscriptionComponentsForSiteRequest { SubscriptionIds = [id], Page = page, PerPage = PerPage },
                    cancellationToken: t)).SubscriptionsComponents;
                if (list.Count == 0) break;
                components.AddRange(list);
                if (list.Count < PerPage) break;
            }

            var response = new DayUsageResponse { SubscriptionId = id, Date = date! };
            foreach (var component in components.Where(c => c.Kind == ComponentKind.MeteredComponent && c.ComponentId is not null))
            {
                var dto = new ComponentUsageDto
                {
                    ComponentId = component.ComponentId!.Value,
                    ComponentHandle = component.ComponentHandle,
                    Name = component.Name,
                    UnitName = component.UnitName,
                };
                for (var page = 1; ; page++)
                {
                    if (page > MaxPages) throw new BillingException(502, "Too many usage records to read.");
                    var usages = await _maxio.Client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = component.ComponentId.Value,
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PerPage,
                    }, cancellationToken: t);
                    foreach (var u in usages.Select(x => x.Usage).Where(x => x is not null))
                    {
                        // keep only what was recorded on the picked day, by the timestamp's own (site) offset
                        if (u!.CreatedAt is { } at && DateOnly.FromDateTime(at.DateTime) != day) continue;
                        var quantity = QuantityOf(u.Quantity);
                        dto.Usages.Add(new UsageEntryDto { Id = u.Id, Quantity = quantity, Memo = u.Memo, RecordedAt = u.CreatedAt });
                        if (decimal.TryParse(quantity, NumberStyles.Any, CultureInfo.InvariantCulture, out var q)) dto.Total += q;
                    }
                    if (usages.Count < PerPage) break;
                }
                response.Components.Add(dto);
            }

            return response;
        }, ct);

    public Task<SubscriptionDto> SetNextBillingDate(int id, string? date, CancellationToken ct) =>
        _maxio.Run(async t =>
        {
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw BillingException.BadRequest("date is required, as a real calendar date YYYY-MM-DD.");

            var current = await Read(id, t) ?? throw BillingException.NotFound("No such subscription.");
            var offset = (current.NextAssessmentAt ?? current.CurrentPeriodEndsAt)?.Offset ?? TimeSpan.Zero;
            var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
            if (day <= today)
                throw BillingException.BadRequest("date must be in the future.");
            if (current.State != SubscriptionState.Active && current.State != SubscriptionState.Trialing
                && current.State != SubscriptionState.PastDue && current.State != SubscriptionState.SoftFailure)
                throw BillingException.Conflict($"A subscription that is {StateOf(current)} has no billing date to move.");

            bool IsDone(MaxioSubscription s) =>
                s.NextAssessmentAt is { } n && DateOnly.FromDateTime(n.DateTime) == day;

            var sub = await _maxio.Converge.Once<MaxioSubscription>($"nbd:{id}:{date}",
                async c => (await Read(id, c)) is { } s && IsDone(s) ? s : null,
                async c =>
                {
                    // noon on that date at the subscription's own offset (a date without a time is read as noon site time)
                    var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
                    await _maxio.Client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
                    }, MaxioGateway.NoRetry, c);
                    var after = await Read(id, c) ?? throw new BillingException(502, "The billing date could not be confirmed.");
                    if (!IsDone(after))
                        throw new BillingException(422, "The billing system did not accept that billing date.");
                    return after;
                }, t);
            return ToDto(sub, null);
        }, ct, write: true);

    // ---------------------------------------------------------------- helpers

    private static string CustomerRef(string user) => user.Trim().ToLowerInvariant();

    private async Task<(string First, string Last, string Email)> CustomerNames(string user)
    {
        var account = await _users.FindByNameAsync(user);
        var email = account?.Email;
        if (string.IsNullOrWhiteSpace(email) && user.Contains('@')) email = user;
        if (string.IsNullOrWhiteSpace(email))
            throw new BillingException(422, "Your account has no email address, which billing needs.");
        var local = email.Split('@')[0];
        return (string.IsNullOrWhiteSpace(local) ? user : local, user, email);
    }

    private async Task<MaxioSubscription?> Read(int id, CancellationToken ct) =>
        (await MaxioGateway.OrNull(() => _maxio.Client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)))?.Subscription;

    /// <summary>The caller's own subscription, or 404 (a stranger's subscription is not revealed).</summary>
    private async Task<MaxioSubscription> LoadOwned(string user, int id, CancellationToken ct)
    {
        var sub = await Read(id, ct);
        if (sub is null || sub.Customer?.Reference != CustomerRef(user))
            throw BillingException.NotFound("No such subscription.");
        return sub;
    }

    private async Task<List<Product>> ListOffered(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; ; page++)
        {
            if (page > 100) throw new BillingException(502, "Too many plans to read.");
            var list = await _maxio.Client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PerPage }, cancellationToken: ct);
            if (list.Count == 0) break;
            all.AddRange(list.Select(x => x.Product).Where(p => p is not null && p.ArchivedAt is null && p.RequireCreditCard != true && !string.IsNullOrEmpty(p.Handle))!);
            if (list.Count < PerPage) break;
        }
        return all;
    }

    private async Task<bool> IsPaid(MaxioSubscription sub, CancellationToken ct)
    {
        if (sub.BalanceInCents is > 0) return false;
        for (var page = 1; ; page++)
        {
            if (page > MaxPages) throw new BillingException(502, "Too many invoices to read.");
            var invoices = (await _maxio.Client.Invoices.ListInvoices(
                new ListInvoicesRequest { SubscriptionId = sub.Id, Page = page, PerPage = PerPage }, cancellationToken: ct)).Invoices;
            foreach (var i in invoices)
            {
                var open = i.Status == InvoiceStatus.Open || i.Status == InvoiceStatus.Pending || i.Status == InvoiceStatus.Processing;
                if (open && decimal.TryParse(i.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return false;
            }
            if (invoices.Count < PerPage) break;
        }
        return true;
    }

    private async Task<CatalogBrand> ResolveBrand(CreatePlanRequest request, CancellationToken ct)
    {
        CatalogBrand? brand = null;
        if (request.BrandId is { } id)
            brand = await _brands.GetByIdAsync(id, ct);
        else if (!string.IsNullOrWhiteSpace(request.Brand))
            brand = (await _brands.ListAsync(ct)).FirstOrDefault(b => string.Equals(b.Brand, request.Brand.Trim(), StringComparison.OrdinalIgnoreCase));
        else
            throw BillingException.BadRequest("brandId (or brand) is required.");
        return brand ?? throw BillingException.BadRequest("brand is not one of the brands in the catalog.");
    }

    private async Task EnsureFamily(CatalogBrand brand, CancellationToken ct)
    {
        var handle = FamilyPrefix + brand.Id;
        await _maxio.Converge.Once<ProductFamily>($"family:{brand.Id}",
            async c =>
            {
                var families = await _maxio.Client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: c);
                return families.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle);
            },
            async c => (await _maxio.Client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest
                {
                    ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle },
                },
            }, MaxioGateway.NoRetry, c)).ProductFamily
                ?? throw new BillingException(502, "The billing system returned an unusable answer."), ct);
    }

    private static PlanDto ToPlan(Product p, IReadOnlyDictionary<int, string> brandNames)
    {
        int? brandId = null;
        string? brand = null;
        var family = p.ProductFamily?.Handle;
        if (family is not null && family.StartsWith(FamilyPrefix, StringComparison.Ordinal)
            && int.TryParse(family[FamilyPrefix.Length..], out var bid) && brandNames.TryGetValue(bid, out var name))
        {
            brandId = bid;
            brand = name;
        }

        return new PlanDto
        {
            Id = p.Id,
            Handle = p.Handle,
            Name = p.Name,
            Price = (p.PriceInCents ?? 0) / 100m,
            Interval = p.Interval,
            IntervalUnit = p.IntervalUnit?.Value,
            BrandId = brandId,
            Brand = brand,
        };
    }

    private static SubscriptionDto ToDto(MaxioSubscription s, bool? paid) => new()
    {
        SubscriptionId = s.Id ?? 0,
        State = s.State?.Value,
        PlanId = s.Product?.Id,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        Balance = (s.BalanceInCents ?? 0) / 100m,
        Paid = paid,
        NextBillingAt = s.NextAssessmentAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };

    private static string StateOf(MaxioSubscription s) => (s.State?.Value ?? "in an unknown state").Replace('_', ' ');

    private static string? QuantityOf(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q) =>
        q is null ? null
        : q.TryGetInt(out var i) ? i.ToString(CultureInfo.InvariantCulture)
        : q.TryGetString(out var s) ? s
        : null;

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.ToLowerInvariant())
            sb.Append(char.IsAsciiLetterOrDigit(ch) ? ch : '-');
        var slug = Regex.Replace(sb.ToString(), "-+", "-").Trim('-');
        return slug.Length == 0 ? "plan" : slug;
    }
}
