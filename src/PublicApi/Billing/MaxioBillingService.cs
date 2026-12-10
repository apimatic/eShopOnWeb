using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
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
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>All Maxio calls of the subscription features. Maxio is the system of record.</summary>
public class MaxioBillingService
{
    private const string BRAND_FAMILY_PREFIX = "eshop-brand-";
    private const string CUSTOMER_REF_PREFIX = "eshop:";
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(90);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly ClaimStore _claims;
    private readonly CatalogContext _catalog;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, ClaimStore claims, CatalogContext catalog,
        UserManager<ApplicationUser> users, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _claims = claims;
        _catalog = catalog;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<IReadOnlyList<PlanDto>> ListPlansAsync(CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var products = await ListOfferedProductsAsync(cts.Token);
        var brands = await _catalog.CatalogBrands.AsNoTracking().ToDictionaryAsync(b => b.Id, b => b.Brand, cts.Token);
        var site = await ReadSiteAsync(cts.Token);
        return products.Select(p => ToPlanDto(p, site.Currency, brands)).ToList();
    }

    /// <summary>The plans this app offers: non-archived products in the per-brand families this app creates.</summary>
    private async Task<List<Product>> ListOfferedProductsAsync(CancellationToken ct)
    {
        var result = new List<Product>();
        for (var page = 1; page <= 25; page++)
        {
            var p = page;
            var items = await Run(() => _client.Products.ListProducts(new ListProductsRequest { Page = p, PerPage = 200, IncludeArchived = false }, cancellationToken: ct));
            foreach (var item in items)
            {
                var product = item.Product;
                if (product != null && product.ArchivedAt == null
                    && product.ProductFamily?.Handle?.StartsWith(BRAND_FAMILY_PREFIX, StringComparison.Ordinal) == true)
                    result.Add(product);
            }
            if (items.Count < 200) return result;
        }
        throw new BillingException(HttpStatusCode.BadGateway, "The plan catalog is too large to list completely.");
    }

    private static PlanDto ToPlanDto(Product p, string? currency, IReadOnlyDictionary<int, string> brands)
    {
        int? brandId = null;
        string? brand = null;
        var famHandle = p.ProductFamily?.Handle;
        if (famHandle != null && famHandle.StartsWith(BRAND_FAMILY_PREFIX, StringComparison.Ordinal)
            && int.TryParse(famHandle.AsSpan(BRAND_FAMILY_PREFIX.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        {
            brandId = id;
            brands.TryGetValue(id, out brand);
        }
        return new PlanDto(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", (p.PriceInCents ?? 0) / 100m, currency, brandId, brand);
    }

    private async Task<Product> ReadOfferedProductByHandleAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(HttpStatusCode.BadRequest, "A plan handle is required.");
        var offered = await ListOfferedProductsAsync(ct);
        var match = offered.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        return match ?? throw new BillingException(HttpStatusCode.NotFound, $"There is no plan with handle '{handle.Trim()}'.");
    }

    // ---------------------------------------------------------------- subscribe

    public async Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal user, string? planHandle, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        ct = cts.Token;
        var userName = UserName(user);
        var reference = CustomerReference(userName);
        var plan = await ReadOfferedProductByHandleAsync(planHandle, ct);
        var site = await ReadSiteAsync(ct);
        var method = CollectionMethodFor(site);
        var customerId = await FindOrCreateCustomerAsync(userName, reference, ct);

        await using var claim = await _claims.TakeAsync($"subscribe:{reference}:{plan.Handle}");
        var started = DateTimeOffset.UtcNow.AddMinutes(-2);
        var response = await RunWrite(
            () => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = method,
                    }
                }
            }, cancellationToken: ct),
            ErrorList,
            async () =>
            {
                for (var page = 1; page <= 10; page++)
                {
                    var p = page;
                    var list = await _client.Subscriptions.ListSubscriptions(new ListSubscriptionsRequest { CustomerId = customerId, Page = p, PerPage = 200 }, cancellationToken: ct);
                    var found = list.Select(l => l.Subscription).FirstOrDefault(s => s != null && s.Product?.Handle == plan.Handle && s.CreatedAt >= started);
                    if (found != null) return new SubscriptionResponse { Subscription = found };
                    if (list.Count < 200) break;
                }
                return null;
            });
        var sub = response.Subscription ?? throw new BillingException(HttpStatusCode.BadGateway, "Maxio did not return the new subscription.");
        _logger.LogInformation("Subscription {SubscriptionId} created for plan {Plan}", sub.Id, plan.Handle);
        return await ToSubscriptionDtoAsync(sub, ct);
    }

    private static CollectionMethod CollectionMethodFor(Site site)
    {
        if (site.RelationshipInvoicingEnabled == true) return CollectionMethod.Remittance;
        if (site.RelationshipInvoicingEnabled == false) return CollectionMethod.Invoice;
        if (site.DefaultPaymentCollectionMethod is { } d && !string.Equals(d, "automatic", StringComparison.OrdinalIgnoreCase)
            && CollectionMethod.TryGetKnownValue(d, out var known) && known != null)
            return known;
        throw new BillingException(HttpStatusCode.InternalServerError, "The billing site cannot take subscriptions without a payment method.");
    }

    private async Task<int> FindOrCreateCustomerAsync(string userName, string reference, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(reference, ct);
        if (existing != null) return existing.Value;

        var appUser = await _users.FindByNameAsync(userName);
        var email = appUser?.Email;
        if (string.IsNullOrWhiteSpace(email))
            throw new BillingException(HttpStatusCode.UnprocessableEntity, "Your account has no e-mail address, which billing requires.");
        var first = userName.Split('@')[0];
        await using var claim = await _claims.TakeAsync($"customer:{reference}");
        // after winning the claim, look again: a concurrent caller may have created it just before
        existing = await FindCustomerAsync(reference, ct);
        if (existing != null) return existing.Value;

        var response = await RunWrite(
            () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = first, LastName = "Shopper", Email = email, Reference = reference }
                }
            }, cancellationToken: ct),
            ex => ex is ApiException<CreateCustomerError> a && a.Error.TryGetCustomerErrorResponse1(out var e) ? DescribeBag(e.AdditionalProperties) : null,
            async () =>
            {
                var id = await FindCustomerAsync(reference, ct);
                return id == null ? null : new CustomerResponse { Customer = new Customer { Id = id } };
            });
        return response.Customer?.Id ?? throw new BillingException(HttpStatusCode.BadGateway, "Maxio did not return the customer.");
    }

    private async Task<int?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return r.Customer?.Id;
        }
        catch (ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException ex)
        {
            throw Translate(ex, null);
        }
    }

    // ---------------------------------------------------------------- read

    public async Task<SubscriptionDto> GetSubscriptionAsync(ClaimsPrincipal user, int subscriptionId, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var sub = await OwnedAsync(user, subscriptionId, cts.Token);
        return await ToSubscriptionDtoAsync(sub, cts.Token);
    }

    private async Task<Subscription> OwnedAsync(ClaimsPrincipal user, int subscriptionId, CancellationToken ct)
    {
        var reference = CustomerReference(UserName(user));
        var sub = await ReadSubscriptionAsync(subscriptionId, ct);
        if (!string.Equals(sub.Customer?.Reference, reference, StringComparison.Ordinal))
            throw new BillingException(HttpStatusCode.NotFound, "Subscription not found.");
        return sub;
    }

    private async Task<Subscription> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        var r = await Run(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            notFound: "Subscription not found.");
        return r.Subscription ?? throw new BillingException(HttpStatusCode.BadGateway, "Maxio returned no subscription.");
    }

    private async Task<SubscriptionDto> ToSubscriptionDtoAsync(Subscription s, CancellationToken ct)
    {
        var paid = await IsPaidAsync(s, ct);
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value ?? "", s.Product?.Handle, s.Product?.Name, paid, s.BalanceInCents,
            s.NextAssessmentAt, s.CanceledAt, s.AutomaticallyResumeAt);
    }

    /// <summary>true only when nothing is owed: no balance and no open invoice with money due.</summary>
    private async Task<bool> IsPaidAsync(Subscription s, CancellationToken ct)
    {
        if (s.BalanceInCents is > 0) return false;
        var id = s.Id ?? 0;
        for (var page = 1; page <= 10; page++)
        {
            var p = page;
            var r = await Run(() => _client.Invoices.ListInvoices(new ListInvoicesRequest { SubscriptionId = id, Status = InvoiceStatus.Open, Page = p, PerPage = 200 }, cancellationToken: ct));
            foreach (var inv in r.Invoices)
            {
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return false;
            }
            if (r.Invoices.Count < 200) return true;
        }
        throw new BillingException(HttpStatusCode.BadGateway, "Could not determine whether the subscription is paid.");
    }

    // ---------------------------------------------------------------- state changes

    public async Task<SubscriptionDto> PauseAsync(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        ct = cts.Token;
        var sub = await OwnedAsync(user, id, ct);
        if (!(sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing))
            throw new BillingException(HttpStatusCode.Conflict, $"Only an active subscription can be paused (it is {sub.State?.Value}).");
        await using var claim = await _claims.TakeAsync($"subop:{id}");
        var r = await RunWrite(() => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id, Body = new PauseRequest() }, cancellationToken: ct),
            ErrorList, () => SettleState(id, ct, s => s.State == SubscriptionState.OnHold));
        return await ToSubscriptionDtoAsync(r.Subscription!, ct);
    }

    public async Task<SubscriptionDto> ResumeAsync(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        ct = cts.Token;
        var sub = await OwnedAsync(user, id, ct);
        if (sub.State != SubscriptionState.OnHold)
            throw new BillingException(HttpStatusCode.Conflict, $"Only a paused subscription can be resumed (it is {sub.State?.Value}).");
        await using var claim = await _claims.TakeAsync($"subop:{id}");
        var r = await RunWrite(() => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            ErrorList, () => SettleState(id, ct, s => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing));
        return await ToSubscriptionDtoAsync(r.Subscription!, ct);
    }

    public async Task<SubscriptionDto> CancelAsync(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        ct = cts.Token;
        var sub = await OwnedAsync(user, id, ct);
        if (sub.State == SubscriptionState.Canceled)
            throw new BillingException(HttpStatusCode.Conflict, "The subscription is already cancelled.");
        await using var claim = await _claims.TakeAsync($"subop:{id}");
        var r = await RunWrite(() => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            ErrorList, () => SettleState(id, ct, s => s.State == SubscriptionState.Canceled));
        return await ToSubscriptionDtoAsync(r.Subscription!, ct);
    }

    public async Task<SubscriptionDto> RestartAsync(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        ct = cts.Token;
        var sub = await OwnedAsync(user, id, ct);
        if (sub.State != SubscriptionState.Canceled)
            throw new BillingException(HttpStatusCode.Conflict, $"Only a cancelled subscription can be restarted (it is {sub.State?.Value}).");
        await using var claim = await _claims.TakeAsync($"subop:{id}");
        var after = await ReactivateAsync(id, ct);
        return await ToSubscriptionDtoAsync(after, ct);
    }

    private async Task<Subscription> ReactivateAsync(int id, CancellationToken ct)
    {
        var r = await RunWrite(() => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true), PreserveBalance = true }
            }, cancellationToken: ct),
            ErrorList, () => SettleState(id, ct, s => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing));
        return r.Subscription ?? throw new BillingException(HttpStatusCode.BadGateway, "Maxio returned no subscription.");
    }

    // ---------------------------------------------------------------- switch

    public async Task<SubscriptionDto> SwitchAsync(ClaimsPrincipal user, int id, string? planHandle, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        ct = cts.Token;
        var sub = await OwnedAsync(user, id, ct);
        var target = await ReadOfferedProductByHandleAsync(planHandle, ct);
        var state = sub.State;
        var terminal = state == SubscriptionState.Canceled || state == SubscriptionState.Unpaid || state == SubscriptionState.TrialEnded;
        if (!terminal && string.Equals(sub.Product?.Handle, target.Handle, StringComparison.Ordinal))
            throw new BillingException(HttpStatusCode.Conflict, "The subscription is already on that plan.");

        await using var claim = await _claims.TakeAsync($"subop:{id}");

        if (state == SubscriptionState.Active || state == SubscriptionState.Trialing)
        {
            await MigrateAsync(id, target.Handle!, ct);
        }
        else if (terminal)
        {
            // put the subscription on the new plan, then bring it back to life
            await RunWrite(() => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = target.Handle } }
                }, cancellationToken: ct),
                ErrorList, () => SettleState(id, ct, s => s.Product?.Handle == target.Handle));
            await ReactivateAsync(id, ct);
        }
        else if (state == SubscriptionState.OnHold)
        {
            await RunWrite(() => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
                ErrorList, () => SettleState(id, ct, s => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing));
            await MigrateAsync(id, target.Handle!, ct);
        }
        else
        {
            throw new BillingException(HttpStatusCode.Conflict, $"A subscription that is {state?.Value} cannot be switched to another plan.");
        }

        var final = await ReadSubscriptionAsync(id, ct);
        var active = final.State == SubscriptionState.Active || final.State == SubscriptionState.Trialing;
        if (final.Product?.Handle != target.Handle || !active)
            throw new BillingException(HttpStatusCode.BadGateway, $"Maxio did not leave the subscription active on the new plan (it is {final.State?.Value} on '{final.Product?.Handle}').");
        return await ToSubscriptionDtoAsync(final, ct);
    }

    private Task MigrateAsync(int id, string handle, CancellationToken ct) =>
        RunWrite(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = handle } }
            }, cancellationToken: ct),
            ErrorList, () => SettleState(id, ct, s => s.Product?.Handle == handle));

    // ---------------------------------------------------------------- usage

    public async Task<UsageDayDto> GetUsageAsync(ClaimsPrincipal user, int id, string? dateText, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        ct = cts.Token;
        if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw new BillingException(HttpStatusCode.BadRequest, "date must be given as YYYY-MM-DD.");
        await OwnedAsync(user, id, ct);

        var comps = await Run(() => _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        var metered = comps.Select(c => c.Component).Where(c => c != null && c.Kind == ComponentKind.MeteredComponent && c.ComponentId != null).ToList();
        // a day is [date 00:00, date+1 00:00); the window is wide and the records are filtered to the day below
        var since = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddDays(-1);
        var until = since.AddDays(3);
        var truncated = false;
        var result = new List<ComponentUsageDto>();
        foreach (var comp in metered)
        {
            var entries = new List<Usage>();
            var finished = false;
            for (var page = 1; page <= 25 && !finished; page++)
            {
                var p = page;
                var batch = await Run(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(comp!.ComponentId!.Value),
                    SinceDate = since,
                    UntilDate = until,
                    Page = p,
                    PerPage = 200,
                }, cancellationToken: ct));
                entries.AddRange(batch.Select(b => b.Usage).Where(u => u != null)!);
                if (batch.Count < 200) finished = true;
            }
            if (!finished) truncated = true;
            var onDay = entries.Where(u => u.CreatedAt != null && DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) == date).ToList();
            var dtos = onDay.Select(u => new UsageEntryDto(u.Id, u.CreatedAt, QuantityText(u.Quantity), u.Memo)).ToList();
            var total = onDay.Sum(u => QuantityValue(u.Quantity));
            result.Add(new ComponentUsageDto(comp!.ComponentId!.Value, comp.Name, comp.ComponentHandle, total, dtos));
        }
        return new UsageDayDto(id, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
    }

    private static string? QuantityText(Quantity1? q) =>
        q == null ? null : q.TryGetString(out var s) ? s : q.TryGetInt(out var i) ? i.ToString(CultureInfo.InvariantCulture) : null;

    private static decimal QuantityValue(Quantity1? q) =>
        decimal.TryParse(QuantityText(q), NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : 0m;

    // ---------------------------------------------------------------- staff

    public async Task<PlanDto> AddPlanAsync(BrandPlanInput input, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        ct = cts.Token;
        if (string.IsNullOrWhiteSpace(input.Name))
            throw new BillingException(HttpStatusCode.BadRequest, "name is required.");
        if (input.MonthlyPrice is not > 0)
            throw new BillingException(HttpStatusCode.BadRequest, "monthlyPrice must be greater than zero.");
        var brands = await _catalog.CatalogBrands.AsNoTracking().ToListAsync(ct);
        var brand = input.BrandId != null ? brands.FirstOrDefault(b => b.Id == input.BrandId)
            : !string.IsNullOrWhiteSpace(input.Brand) ? brands.FirstOrDefault(b => string.Equals(b.Brand, input.Brand!.Trim(), StringComparison.OrdinalIgnoreCase))
            : null;
        if (brand == null)
            throw new BillingException(HttpStatusCode.BadRequest, "brand must be one of the brands in the shop's catalog (brandId or brand).");

        var name = input.Name!.Trim();
        var handle = Slug(name);
        if (handle.Length == 0)
            throw new BillingException(HttpStatusCode.BadRequest, "name must contain letters or digits.");
        var cents = (long)Math.Round(input.MonthlyPrice.Value * 100m, 0, MidpointRounding.AwayFromZero);
        var site = await ReadSiteAsync(ct);

        var familyId = await EnsureFamilyAsync(brand.Id, brand.Brand, ct);
        await using var claim = await _claims.TakeAsync($"plan:{handle}");
        var response = await RunWrite(
            () => _client.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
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
                    }
                }
            }, cancellationToken: ct),
            ErrorList,
            async () =>
            {
                try { return await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct); }
                catch (ApiException) { return null; }
            });
        var product = response.Product ?? throw new BillingException(HttpStatusCode.BadGateway, "Maxio did not return the new plan.");
        return new PlanDto(product.Id ?? 0, product.Handle ?? handle, product.Name ?? name, (product.PriceInCents ?? cents) / 100m, site.Currency, brand.Id, brand.Brand);
    }

    private async Task<int> EnsureFamilyAsync(int brandId, string brandName, CancellationToken ct)
    {
        var handle = BRAND_FAMILY_PREFIX + brandId.ToString(CultureInfo.InvariantCulture);
        async Task<int?> Find()
        {
            var list = await Run(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
            return list.Select(f => f.ProductFamily).FirstOrDefault(f => f != null && f.Handle == handle)?.Id;
        }
        var id = await Find();
        if (id != null) return id.Value;
        try
        {
            await using var claim = await _claims.TakeAsync($"family:{handle}");
            var r = await RunWrite(
                () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName, Handle = handle } }
                }, cancellationToken: ct),
                ErrorList,
                async () => { var f = await Find(); return f == null ? null : new ProductFamilyResponse { ProductFamily = new ProductFamily { Id = f } }; });
            return r.ProductFamily?.Id ?? throw new BillingException(HttpStatusCode.BadGateway, "Maxio did not return the product family.");
        }
        catch (BillingException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            // a concurrent request is creating it: take what it made
            return await Find() ?? throw ex;
        }
    }

    public async Task<PlanDto> SetCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        ct = cts.Token;
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
            throw new BillingException(HttpStatusCode.BadRequest, "currency must be a three-letter ISO code.");
        if (price is not > 0)
            throw new BillingException(HttpStatusCode.BadRequest, "price must be greater than zero.");
        var ccy = currency.Trim().ToUpperInvariant();

        var offered = await ListOfferedProductsAsync(ct);
        var product = offered.FirstOrDefault(p => p.Id == planId)
            ?? throw new BillingException(HttpStatusCode.NotFound, "Plan not found.");
        var pricePointId = product.DefaultProductPricePointId
            ?? throw new BillingException(HttpStatusCode.BadGateway, "The plan has no default price point.");
        var site = await ReadSiteAsync(ct);
        if (string.Equals(site.Currency, ccy, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(HttpStatusCode.UnprocessableEntity, $"{ccy} is the site's own currency; the plan's monthly price is already in it.");
        // Whether ccy is defined on the site is left to Maxio, which refuses an undefined currency with its own reason (422).

        async Task<IReadOnlyList<CurrencyPrice>> Read()
        {
            var r = await Run(() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = ProductIdModel.Int(planId),
                PricePointId = PricePointIdModel.Int(pricePointId),
                CurrencyPrices = true
            }, cancellationToken: ct));
            return r.PricePoint?.CurrencyPrices ?? new List<CurrencyPrice>();
        }
        static bool Is(CurrencyPrice c, string ccy) => string.Equals(c.Currency, ccy, StringComparison.OrdinalIgnoreCase);

        await using var claim = await _claims.TakeAsync($"currency:{planId}:{ccy}");
        var existing = (await Read()).FirstOrDefault(c => Is(c, ccy));
        var wanted = (double)Math.Round(price.Value, 2, MidpointRounding.AwayFromZero);

        async Task<CurrencyPricesResponse?> SettleUpdate()
        {
            var row = (await Read()).FirstOrDefault(c => Is(c, ccy));
            return row != null && Math.Abs((row.Price ?? -1) - wanted) < 0.005 ? new CurrencyPricesResponse { CurrencyPrices = new List<CurrencyPrice> { row } } : null;
        }
        Task Update(int rowId) =>
            RunWrite(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest { CurrencyPrices = new List<UpdateCurrencyPrice> { new() { Id = rowId, Price = wanted } } }
                }, cancellationToken: ct),
                ex => ex is ApiException<UpdateProductCurrencyPricesError> a && a.Error.TryGetErrorArrayMapResponse1(out var e) ? DescribeErrors(e.Errors) : null,
                SettleUpdate);

        if (existing?.Id != null)
        {
            await Update(existing.Id.Value);
        }
        else
        {
            await RunWrite(() => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<CreateProductCurrencyPrice> { new() { Currency = ccy, Price = (int)Math.Round(wanted, MidpointRounding.AwayFromZero), Role = CurrencyPriceRole.Baseline } }
                    }
                }, cancellationToken: ct),
                ex => ex is ApiException<CreateProductCurrencyPricesError> a && a.Error.TryGetErrorArrayMapResponse1(out var e) ? DescribeErrors(e.Errors) : null,
                async () => (await Read()).Any(c => Is(c, ccy)) ? new CurrencyPricesResponse { CurrencyPrices = new List<CurrencyPrice>() } : null);

            // read back what Maxio holds: the unit of the created price is not self-evident from the SDK
            var created = (await Read()).FirstOrDefault(c => Is(c, ccy))
                ?? throw new BillingException(HttpStatusCode.BadGateway, "Maxio did not keep the currency price.");
            if (created.Id != null && Math.Abs((created.Price ?? -1) - wanted) >= 0.005)
                await Update(created.Id.Value);
        }

        var all = (await Read()).Where(c => c.Currency != null).Select(c => new CurrencyPriceDto(c.Currency!, (decimal)(c.Price ?? 0))).ToList();
        var stored = all.FirstOrDefault(c => string.Equals(c.Currency, ccy, StringComparison.OrdinalIgnoreCase));
        if (stored == null || Math.Abs((double)stored.Price - wanted) >= 0.005)
            throw new BillingException(HttpStatusCode.BadGateway, "Maxio did not store the requested currency price.");
        return new PlanDto(planId, product.Handle ?? "", product.Name ?? "", (product.PriceInCents ?? 0) / 100m, site.Currency, null, null, all);
    }

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? dateText, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        ct = cts.Token;
        if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw new BillingException(HttpStatusCode.BadRequest, "date must be given as YYYY-MM-DD.");
        if (date <= DateOnly.FromDateTime(DateTime.UtcNow))
            throw new BillingException(HttpStatusCode.BadRequest, "date must be in the future.");
        var sub = await ReadSubscriptionAsync(id, ct);
        if (!(sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing || sub.State == SubscriptionState.PastDue
              || sub.State == SubscriptionState.SoftFailure || sub.State == SubscriptionState.Unpaid))
            throw new BillingException(HttpStatusCode.Conflict, $"A subscription that is {sub.State?.Value} is not billed, so it has no next billing date to set.");

        var instant = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        Func<Subscription, bool> ok = s => s.NextAssessmentAt != null && DateOnly.FromDateTime(s.NextAssessmentAt.Value.DateTime) == date;
        await using var claim = await _claims.TakeAsync($"subop:{id}");
        await RunWrite(() => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = instant } }
            }, cancellationToken: ct),
            ErrorList, () => SettleState(id, ct, ok));
        var after = await ReadSubscriptionAsync(id, ct);
        if (!ok(after))
            throw new BillingException(HttpStatusCode.BadGateway, $"Maxio did not set the next billing date to {date:yyyy-MM-dd}.");
        return await ToSubscriptionDtoAsync(after, ct);
    }

    // ---------------------------------------------------------------- plumbing

    private async Task<Site> ReadSiteAsync(CancellationToken ct)
    {
        var r = await Run(() => _client.Sites.ReadSite(cancellationToken: ct));
        return r.Site ?? throw new BillingException(HttpStatusCode.BadGateway, "Maxio returned no site.");
    }

    private async Task<SubscriptionResponse?> SettleState(int id, CancellationToken ct, Func<Subscription, bool> expected)
    {
        var s = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
        return s.Subscription != null && expected(s.Subscription) ? s : null;
    }

    private static string? ErrorList(ApiException ex)
    {
        string? Join(IReadOnlyList<string> l) => string.Join("; ", l);
        return ex switch
        {
            ApiException<CreateSubscriptionError> a when a.Error.TryGetErrorListResponse1(out var e) => Join(e.Errors),
            ApiException<UpdateSubscriptionError> a when a.Error.TryGetErrorListResponse1(out var e) => Join(e.Errors),
            ApiException<PauseSubscriptionError> a when a.Error.TryGetErrorListResponse1(out var e) => Join(e.Errors),
            ApiException<ResumeSubscriptionError> a when a.Error.TryGetErrorListResponse1(out var e) => Join(e.Errors),
            ApiException<ReactivateSubscriptionError> a when a.Error.TryGetErrorListResponse1(out var e) => Join(e.Errors),
            ApiException<MigrateSubscriptionProductError> a when a.Error.TryGetErrorListResponse1(out var e) => Join(e.Errors),
            ApiException<CreateProductError> a when a.Error.TryGetErrorListResponse1(out var e) => Join(e.Errors),
            ApiException<CreateProductFamilyError> a when a.Error.TryGetErrorListResponse1(out var e) => Join(e.Errors),
            ApiException<CancelSubscriptionError> a when a.Error.TryGetCancelSubscriptionErrorResponse(out var e) => e.ToString(),
            _ => null,
        };
    }

    private static string? DescribeErrors(IReadOnlyDictionary<string, System.Text.Json.JsonElement>? errors) =>
        errors == null ? null : string.Join("; ", errors.Select(kv => $"{kv.Key}: {kv.Value}"));

    private static string? DescribeBag(MaxioAdvancedBilling.Core.Models.AdditionalProperties bag) =>
        bag.TryGetElement("errors", out var el) ? el.ToString() : null;

    private Task<T> Run<T>(Func<Task<T>> call, string? notFound = null) where T : class =>
        RunCore(call, _ => null, null, notFound);

    private Task<T> RunWrite<T>(Func<Task<T>> call, Func<ApiException, string?> describe, Func<Task<T?>> settle) where T : class =>
        RunCore(call, describe, settle, null);

    private async Task<T> RunCore<T>(Func<Task<T>> call, Func<ApiException, string?> describe, Func<Task<T?>>? settle, string? notFound) where T : class
    {
        try
        {
            return await call();
        }
        catch (SdkException ex)
        {
            var unknownOutcome = ex is SdkConnectionException || (ex is ResponseDeserializationException rde && (int)rde.StatusCode < 300);
            if (unknownOutcome && settle != null)
            {
                try
                {
                    var settled = await settle();
                    if (settled != null) return settled;
                }
                catch (SdkException inner)
                {
                    _logger.LogWarning(inner, "Could not settle an unknown write outcome");
                }
                throw new BillingException(HttpStatusCode.BadGateway, "The billing system did not confirm the change; its outcome is unknown. Check the subscription before retrying.", ex);
            }
            throw Translate(ex, ex is ApiException api ? describe(api) : null, notFound);
        }
    }

    private BillingException Translate(Exception ex, string? detail, string? notFound = null)
    {
        if (ex is ApiException api)
        {
            var status = (int)api.StatusCode;
            _logger.LogWarning("Maxio answered {Status} for {Method} {Uri}: {Detail}", status, api.Method, api.RequestUri, detail);
            if (status == 404)
                return new BillingException(HttpStatusCode.NotFound, notFound ?? "Maxio does not know that resource.", ex);
            if (status is 401 or 403)
                return new BillingException(HttpStatusCode.BadGateway, "The billing system is unavailable.", ex);
            if (status == 429)
                return new BillingException(HttpStatusCode.ServiceUnavailable, "The billing system is busy; try again shortly.", ex);
            if (status is >= 400 and < 500)
                return new BillingException((HttpStatusCode)status,
                    detail is { Length: > 0 } ? $"Maxio refused the request: {detail}" : "Maxio refused the request.", ex);
            return new BillingException(HttpStatusCode.BadGateway, "The billing system failed to process the request.", ex);
        }
        _logger.LogError(ex, "Maxio call failed");
        return new BillingException(HttpStatusCode.BadGateway, ex is SdkTimeoutException ? "The billing system did not answer in time." : "The billing system is unreachable.", ex);
    }

    private static CancellationTokenSource Bounded(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }

    private static string UserName(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? throw new BillingException(HttpStatusCode.Unauthorized, "Sign in to use subscriptions.");

    private static string CustomerReference(string userName) => CUSTOMER_REF_PREFIX + userName.ToLowerInvariant();

    private static string Slug(string name)
    {
        var s = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s.Length > 100 ? s[..100].Trim('-') : s;
    }
}
