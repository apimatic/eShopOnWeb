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
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using CancelRequest = MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A refusal the endpoint turns into a 4xx (or 5xx) answer with a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }
    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

public record PlanView(int PlanId, string Handle, string Name, long PriceInCents, decimal Price, int? Interval, string? IntervalUnit, string Brand);

public record PlanList(IReadOnlyList<PlanView> Plans, bool Truncated);

public record SubscriptionView(int SubscriptionId, string State, bool Paid, long BalanceInCents,
    string? PlanHandle, string? PlanName, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextAssessmentAt);

public record UsageEntry(long? Id, DateTimeOffset? RecordedAt, string? Quantity, string? Memo);

public record ComponentUsage(int ComponentId, string? Name, string? UnitName, decimal? TotalQuantity, IReadOnlyList<UsageEntry> Entries, bool Truncated);

public record UsageView(int SubscriptionId, string Date, IReadOnlyList<ComponentUsage> Components);

public record CurrencyPriceView(int PlanId, string Currency, string? FormattedPrice, double? Price);

/// <summary>
/// All Maxio calls of the billing endpoints. One instance per request: the whole request (every Maxio call it makes)
/// shares one 30 second budget on top of the SDK's 10 second per-attempt timeout.
/// </summary>
public class BillingService : IDisposable
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ClaimExpiry = TimeSpan.FromMinutes(2);
    private const int MaxPages = 25;
    private const int PerPage = 200;

    // POSTs and the like must not be resent by the SDK (it resends a POST on 408/425/429/503).
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _maxio;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly IRepository<BillingClaim> _claims;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _logger;
    private readonly CancellationTokenSource _cts;
    private CancellationToken Ct => _cts.Token;

    public BillingService(MaxioAdvancedBillingClient maxio, IReadRepository<CatalogBrand> brands,
        IRepository<BillingClaim> claims, UserManager<ApplicationUser> users, IHttpContextAccessor accessor,
        ILogger<BillingService> logger)
    {
        _maxio = maxio;
        _brands = brands;
        _claims = claims;
        _users = users;
        _logger = logger;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(accessor.HttpContext?.RequestAborted ?? CancellationToken.None);
        _cts.CancelAfter(Budget);
    }

    public void Dispose() => _cts.Dispose();

    // ------------------------------------------------------------------ plans

    public async Task<PlanList> ListPlansAsync(bool includeArchived = false)
    {
        var (plans, truncated) = await OfferedPlansAsync();
        return new PlanList(plans.Select(p => p.View).ToList(), truncated);
    }

    private record OfferedPlan(Product Product, ProductFamily Family)
    {
        public PlanView View => new(Product.Id ?? 0, Product.Handle ?? "", Product.Name ?? "", Product.PriceInCents ?? 0,
            (Product.PriceInCents ?? 0) / 100m, Product.Interval, Product.IntervalUnit?.Value, Family.Name ?? "");
    }

    /// <summary>The plans this application offers: non-archived products of the families named like a catalog brand.</summary>
    private async Task<(List<OfferedPlan> Plans, bool Truncated)> OfferedPlansAsync()
    {
        var brandNames = (await _brands.ListAsync(Ct)).Select(b => b.Brand.Trim().ToLowerInvariant()).ToHashSet();
        var families = await Maxio(() => _maxio.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: Ct),
            (RawError e) => Raw(e));
        var result = new List<OfferedPlan>();
        var truncated = false;
        foreach (var fam in families.Select(f => f.ProductFamily).Where(f => f != null && f.ArchivedAt == null
                     && f.Name != null && brandNames.Contains(f.Name.Trim().ToLowerInvariant())))
        {
            for (var page = 1; ; page++)
            {
                var products = await Maxio(() => _maxio.ProductFamilies.ListProductsForProductFamily(
                        new ListProductsForProductFamilyRequest { ProductFamilyId = fam!.Id!.Value.ToString(CultureInfo.InvariantCulture), Page = page, PerPage = PerPage },
                        cancellationToken: Ct),
                    (MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError e) => e.TryGetString(out var s) ? s : null);
                result.AddRange(products.Select(p => p.Product).Where(p => p != null && p.ArchivedAt == null)
                    .Select(p => new OfferedPlan(p!, fam!)));
                if (products.Count < PerPage) break;
                if (page >= MaxPages) { truncated = true; break; }
            }
        }
        return (result, truncated);
    }

    private async Task<OfferedPlan> RequireOfferedAsync(string? handle)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "A plan handle is required.");
        var (plans, _) = await OfferedPlansAsync();
        return plans.FirstOrDefault(p => string.Equals(p.Product.Handle, handle.Trim(), StringComparison.Ordinal))
               ?? throw new BillingException(404, $"No plan with handle '{handle}' is offered.");
    }

    // ------------------------------------------------------------ subscriptions

    public async Task<SubscriptionView> SubscribeAsync(ClaimsPrincipal user, string? planHandle)
    {
        var caller = Caller(user);
        var plan = await RequireOfferedAsync(planHandle);
        var handle = plan.Product.Handle!;

        var claimKey = $"subscribe:{caller}:{handle}";
        await ClaimAsync(claimKey, "A subscription to this plan is already being created.");
        try
        {
            var site = (await Maxio(() => _maxio.Sites.ReadSite(cancellationToken: Ct), (RawError e) => Raw(e))).Site;
            var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

            var customerExists = true;
            try
            {
                await _maxio.Customers.ReadCustomerByReference(new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = caller }, cancellationToken: Ct);
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                customerExists = false;
            }
            catch (Exception ex) when (ex is SdkException)
            {
                throw Translate(ex);
            }

            var reference = Guid.NewGuid().ToString("N");
            var body = new CreateSubscription
            {
                ProductHandle = handle,
                PaymentCollectionMethod = method,
                Reference = reference,
            };
            if (customerExists)
            {
                body = body with { CustomerReference = caller };
            }
            else
            {
                var email = (await _users.FindByNameAsync(caller))?.Email ?? caller;
                var first = email.Contains('@') ? email[..email.IndexOf('@')] : email;
                body = body with
                {
                    CustomerAttributes = new CustomerAttributes
                    {
                        FirstName = string.IsNullOrWhiteSpace(first) ? "Shopper" : first,
                        LastName = "Shopper",
                        Email = email,
                        Reference = caller,
                    }
                };
            }

            var created = await Maxio(() => _maxio.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest { Body = new CreateSubscriptionRequest { Subscription = body } },
                    NoRetry, Ct),
                (MaxioAdvancedBilling.Errors.CreateSubscriptionError e) => e.TryGetErrorListResponse1(out var l) ? Errors(l) : null,
                settle: async () =>
                {
                    try
                    {
                        return await _maxio.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: CancellationToken.None);
                    }
                    catch { return null; }
                });
            return ToView(created.Subscription);
        }
        finally
        {
            await ReleaseAsync(claimKey);
        }
    }

    public async Task<SubscriptionView> GetSubscriptionAsync(ClaimsPrincipal user, int subscriptionId)
    {
        var sub = await OwnedAsync(user, subscriptionId);
        return ToView(sub);
    }

    public Task<SubscriptionView> PauseAsync(ClaimsPrincipal user, int id) => ChangeStateAsync(user, id,
        allowed: new[] { SubscriptionState.Active, SubscriptionState.Trialing },
        verb: "paused",
        expected: new[] { SubscriptionState.OnHold, SubscriptionState.Paused },
        call: () => Maxio(() => _maxio.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, Ct),
            (MaxioAdvancedBilling.Errors.PauseSubscriptionError e) => e.TryGetErrorListResponse1(out var l) ? Errors(l) : null,
            settle: () => ReadIfStateAsync(id, SubscriptionState.OnHold, SubscriptionState.Paused)));

    public Task<SubscriptionView> ResumeAsync(ClaimsPrincipal user, int id) => ChangeStateAsync(user, id,
        allowed: new[] { SubscriptionState.OnHold, SubscriptionState.Paused },
        verb: "resumed",
        expected: new[] { SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue, SubscriptionState.Unpaid },
        call: () => Maxio(() => _maxio.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, Ct),
            (MaxioAdvancedBilling.Errors.ResumeSubscriptionError e) => e.TryGetErrorListResponse1(out var l) ? Errors(l) : null,
            settle: () => ReadIfStateAsync(id, SubscriptionState.Active, SubscriptionState.Trialing)));

    public Task<SubscriptionView> CancelAsync(ClaimsPrincipal user, int id) => ChangeStateAsync(user, id,
        allowed: null,
        notAllowed: new[] { SubscriptionState.Canceled, SubscriptionState.Expired, SubscriptionState.FailedToCreate },
        verb: "cancelled",
        expected: new[] { SubscriptionState.Canceled },
        call: () => Maxio(() => _maxio.SubscriptionStatus.CancelSubscription(new CancelRequest { SubscriptionId = id }, null, Ct),
            (MaxioAdvancedBilling.Errors.CancelSubscriptionError e) =>
                e.TryGetCancelSubscriptionErrorResponse(out var r) ? Describe(r) : null,
            settle: () => ReadIfStateAsync(id, SubscriptionState.Canceled)));

    public Task<SubscriptionView> RestartAsync(ClaimsPrincipal user, int id) => ChangeStateAsync(user, id,
        allowed: new[] { SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded, SubscriptionState.Expired },
        verb: "restarted",
        expected: null,
        call: () => Maxio(() => _maxio.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, NoRetry, Ct),
            (MaxioAdvancedBilling.Errors.ReactivateSubscriptionError e) => e.TryGetErrorListResponse1(out var l) ? Errors(l) : null,
            settle: () => ReadIfStateAsync(id, SubscriptionState.Active, SubscriptionState.Trialing)));

    private async Task<SubscriptionView> ChangeStateAsync(ClaimsPrincipal user, int id, SubscriptionState[]? allowed, string verb,
        SubscriptionState[]? expected, Func<Task<SubscriptionResponse>> call, SubscriptionState[]? notAllowed = null)
    {
        var sub = await OwnedAsync(user, id);
        var state = sub.State;
        if ((allowed != null && !allowed.Any(a => state == a)) || (notAllowed != null && notAllowed.Any(a => state == a)))
            throw new BillingException(409, $"The subscription is {state?.Value ?? "in an unknown state"} and cannot be {verb}.");
        var response = await call();
        return ToView(response.Subscription);
    }

    public async Task<SubscriptionView> SwitchAsync(ClaimsPrincipal user, int id, string? planHandle)
    {
        var sub = await OwnedAsync(user, id);
        var plan = await RequireOfferedAsync(planHandle);
        var handle = plan.Product.Handle!;
        if (string.Equals(sub.Product?.Handle, handle, StringComparison.Ordinal))
            throw new BillingException(409, "The subscription is already on that plan.");

        var claimKey = $"switch:{id}";
        await ClaimAsync(claimKey, "A plan switch for this subscription is already in progress.");
        try
        {
            SubscriptionResponse response;
            var state = sub.State;
            if (state == SubscriptionState.Active || state == SubscriptionState.Trialing)
            {
                response = await Maxio(() => _maxio.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = handle } },
                        }, NoRetry, Ct),
                    (MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError e) => e.TryGetErrorListResponse1(out var l) ? Errors(l) : null,
                    settle: () => ReadIfProductAsync(id, handle));
            }
            else
            {
                // Any other state (cancelled, on hold, past due, ...): change the product in place; state is kept.
                response = await Maxio(() => _maxio.Subscriptions.UpdateSubscription(
                        new UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } },
                        }, null, Ct),
                    (MaxioAdvancedBilling.Errors.UpdateSubscriptionError e) => e.TryGetErrorListResponse1(out var l) ? Errors(l) : null,
                    settle: () => ReadIfProductAsync(id, handle));
            }
            return ToView(response.Subscription);
        }
        finally
        {
            await ReleaseAsync(claimKey);
        }
    }

    // ------------------------------------------------------------------ usage

    public async Task<UsageView> UsageAsync(ClaimsPrincipal user, int id, string? date)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "'date' is required and must be a valid date in the form YYYY-MM-DD.");
        await OwnedAsync(user, id);

        var components = await Maxio(() => _maxio.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: Ct),
            (RawError e) => Raw(e));
        var metered = components.Select(c => c.Component).Where(c => c != null && c.ArchivedAt == null && c.ComponentId != null
            && (c.Kind == ComponentKind.MeteredComponent || c.Kind == ComponentKind.PrepaidUsageComponent)).ToList();

        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        var result = new List<ComponentUsage>();
        foreach (var comp in metered)
        {
            var entries = new List<UsageEntry>();
            decimal? total = 0;
            var truncated = false;
            for (var page = 1; ; page++)
            {
                var usages = await Maxio(() => _maxio.SubscriptionComponents.ListUsages(
                        new ListUsagesRequest
                        {
                            SubscriptionIdOrReference = id,
                            ComponentId = comp!.ComponentId!.Value,
                            SinceDate = since,
                            UntilDate = until,
                            Page = page,
                            PerPage = PerPage,
                        }, null, Ct),
                    (RawError e) => Raw(e));
                foreach (var u in usages.Select(x => x.Usage).Where(x => x != null))
                {
                    // since/until are date-granular and the upper bound is inclusive of the next midnight:
                    // keep only rows recorded on the requested day.
                    if (u!.CreatedAt == null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                    var qty = QuantityText(u.Quantity);
                    entries.Add(new UsageEntry(u.Id, u.CreatedAt, qty, u.Memo));
                    if (total != null && decimal.TryParse(qty, NumberStyles.Number, CultureInfo.InvariantCulture, out var q)) total += q;
                    else total = null;
                }
                if (usages.Count < PerPage) break;
                if (page >= MaxPages) { truncated = true; break; }
            }
            result.Add(new ComponentUsage(comp!.ComponentId!.Value, comp.Name, comp.UnitName, total, entries, truncated));
        }
        return new UsageView(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result);
    }

    private static string? QuantityText(Quantity1? q)
    {
        if (q == null) return null;
        if (q.TryGetInt(out var i)) return i.ToString(CultureInfo.InvariantCulture);
        return q.TryGetString(out var s) ? s : null;
    }

    // ------------------------------------------------------------------ staff

    public async Task<PlanView> CreatePlanAsync(string? name, decimal? monthlyPrice, int? brandId)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "A plan name is required.");
        if (monthlyPrice == null || monthlyPrice < 0) throw new BillingException(400, "A monthly price of zero or more is required.");
        if (decimal.Round(monthlyPrice.Value, 2) != monthlyPrice.Value) throw new BillingException(400, "The monthly price can have at most two decimals.");
        if (brandId == null) throw new BillingException(400, "A brand is required.");
        var brand = await _brands.GetByIdAsync(brandId.Value, Ct);
        if (brand == null) throw new BillingException(400, $"Brand {brandId} is not in the catalog.");

        var familyId = await FamilyIdForBrandAsync(brand);
        var handle = Slug(name);
        if (handle.Length == 0) throw new BillingException(400, "The plan name must contain letters or digits.");

        var claimKey = $"plan:{handle}";
        await ClaimAsync(claimKey, "A plan with this name is already being created.");
        try
        {
            var response = await Maxio(() => _maxio.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Description = name.Trim(),
                            Handle = handle,
                            PriceInCents = (long)(monthlyPrice.Value * 100m),
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false,
                        },
                    },
                }, NoRetry, Ct),
                (MaxioAdvancedBilling.Errors.CreateProductError e) => e.TryGetErrorListResponse1(out var l) ? Errors(l) : null,
                settle: async () =>
                {
                    try { return await _maxio.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: CancellationToken.None); }
                    catch { return null; }
                },
                conflictOn422: true);
            var p = response.Product;
            return new PlanView(p.Id ?? 0, p.Handle ?? handle, p.Name ?? name, p.PriceInCents ?? 0, (p.PriceInCents ?? 0) / 100m,
                p.Interval, p.IntervalUnit?.Value, brand.Brand);
        }
        finally
        {
            await ReleaseAsync(claimKey);
        }
    }

    private async Task<int> FamilyIdForBrandAsync(CatalogBrand brand)
    {
        async Task<int?> Find()
        {
            var families = await Maxio(() => _maxio.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: Ct),
                (RawError e) => Raw(e));
            return families.Select(f => f.ProductFamily).FirstOrDefault(f => f != null && f.ArchivedAt == null && f.Name != null
                && string.Equals(f.Name.Trim(), brand.Brand.Trim(), StringComparison.OrdinalIgnoreCase))?.Id;
        }

        var id = await Find();
        if (id != null) return id.Value;

        var claimKey = $"family:{brand.Id}";
        await ClaimAsync(claimKey, "The brand's plan family is being created; retry shortly.");
        try
        {
            var created = await Maxio(() => _maxio.ProductFamilies.CreateProductFamily(
                    new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand.Trim() } },
                    }, NoRetry, Ct),
                (MaxioAdvancedBilling.Errors.CreateProductFamilyError e) => e.TryGetErrorListResponse1(out var l) ? Errors(l) : null,
                settle: async () =>
                {
                    var f = await Find();
                    return f == null ? null : new ProductFamilyResponse { ProductFamily = new ProductFamily { Id = f } };
                });
            return created.ProductFamily?.Id ?? throw new BillingException(502, "Maxio did not return the new plan family.");
        }
        finally
        {
            await ReleaseAsync(claimKey);
        }
    }

    public async Task<CurrencyPriceView> SetCurrencyPriceAsync(int planId, string? currency, decimal? price)
    {
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
            throw new BillingException(400, "'currency' must be a three-letter currency code.");
        if (price == null || price <= 0) throw new BillingException(400, "'price' must be greater than zero.");
        var code = currency.Trim().ToUpperInvariant();

        // The plan must be one of the plans this application offers (staff may price any, even card-only, plan).
        var (plans, _) = await OfferedPlansAsync();
        var plan = plans.FirstOrDefault(p => p.Product.Id == planId) ?? throw new BillingException(404, $"Plan {planId} was not found.");

        var site = (await Maxio(() => _maxio.Sites.ReadSite(cancellationToken: Ct), (RawError e) => Raw(e))).Site;
        var secondary = site.NonPrimaryCurrencies ?? new List<string>();
        if (string.Equals(site.Currency, code, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(409, $"{code} is the site's primary currency; the plan price already is in {code}.");
        if (!secondary.Contains(code, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(409, $"{code} is not enabled as a secondary currency on the billing site.");

        var product = (await Maxio(() => _maxio.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: Ct),
            (RawError e) => Raw(e))).Product;
        var pricePointId = product.DefaultProductPricePointId ?? throw new BillingException(409, "The plan has no default price point.");
        var pp = (await Maxio(() => _maxio.ProductPricePoints.ReadProductPricePoint(
                new ReadProductPricePointRequest { ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true }, cancellationToken: Ct),
            (RawError e) => Raw(e))).PricePoint;

        var existing = pp.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
        CurrencyPrice? stored;
        if (existing?.Id != null)
        {
            var updated = await Maxio(() => _maxio.ProductPricePoints.UpdateProductCurrencyPrices(
                    new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest { CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = existing.Id.Value, Price = (double)price.Value } } },
                    }, null, Ct),
                (MaxioAdvancedBilling.Errors.UpdateProductCurrencyPricesError e) => e.TryGetErrorArrayMapResponse1(out var m) ? Describe(m) : null);
            stored = updated.CurrencyPrices?.FirstOrDefault();
        }
        else
        {
            var claimKey = $"currency:{pricePointId}:{code}";
            await ClaimAsync(claimKey, "This currency price is already being set.");
            try
            {
                var created = await Maxio(() => _maxio.ProductPricePoints.CreateProductCurrencyPrices(
                        new CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = new[] { new CreateProductCurrencyPrice { Currency = code, Price = (int)Math.Ceiling(price.Value), Role = CurrencyPriceRole.Baseline } },
                            },
                        }, NoRetry, Ct),
                    (MaxioAdvancedBilling.Errors.CreateProductCurrencyPricesError e) => e.TryGetErrorArrayMapResponse1(out var m) ? Describe(m) : null,
                    settle: async () =>
                    {
                        try
                        {
                            var r = await _maxio.ProductPricePoints.ReadProductPricePoint(
                                new ReadProductPricePointRequest { ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true }, cancellationToken: CancellationToken.None);
                            var c = r.PricePoint.CurrencyPrices?.Where(x => string.Equals(x.Currency, code, StringComparison.OrdinalIgnoreCase)).ToList();
                            return c is { Count: > 0 } ? new CurrencyPricesResponse { CurrencyPrices = c } : null;
                        }
                        catch { return null; }
                    });
                stored = created.CurrencyPrices.FirstOrDefault();
                // The create call only takes whole numbers; set the exact amount with the update call.
                if (stored?.Id != null && price.Value != Math.Ceiling(price.Value))
                {
                    var exact = await Maxio(() => _maxio.ProductPricePoints.UpdateProductCurrencyPrices(
                            new UpdateProductCurrencyPricesRequest
                            {
                                ProductPricePointId = pricePointId,
                                Body = new UpdateCurrencyPricesRequest { CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = stored.Id.Value, Price = (double)price.Value } } },
                            }, null, Ct),
                        (MaxioAdvancedBilling.Errors.UpdateProductCurrencyPricesError e) => e.TryGetErrorArrayMapResponse1(out var m) ? Describe(m) : null);
                    stored = exact.CurrencyPrices?.FirstOrDefault() ?? stored;
                }
            }
            finally
            {
                await ReleaseAsync(claimKey);
            }
        }
        return new CurrencyPriceView(planId, code, stored?.FormattedPrice, stored?.Price);
    }

    public async Task<SubscriptionView> SetNextBillingDateAsync(int id, string? date)
    {
        DateTimeOffset when;
        if (DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            // A bare date means that day: send midday UTC so the site's time zone cannot move it to another date.
            when = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        else if (string.IsNullOrWhiteSpace(date)
                 || !DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.None, out when))
            throw new BillingException(400, "'date' is required and must be a valid date (YYYY-MM-DD).");
        if (when <= DateTimeOffset.UtcNow.AddDays(1))
            throw new BillingException(400, "'date' must be in the future.");

        var sub = await ReadAsync(id);
        if (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Expired || sub.State == SubscriptionState.FailedToCreate)
            throw new BillingException(409, $"The subscription is {sub.State.Value} and is not billed.");
        if (!string.IsNullOrEmpty(sub.SnapDay))
            throw new BillingException(409, "The subscription uses calendar billing; its billing date follows its snap day.");

        var response = await Maxio(() => _maxio.Subscriptions.UpdateSubscription(
                new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = when } },
                }, null, Ct),
            (MaxioAdvancedBilling.Errors.UpdateSubscriptionError e) => e.TryGetErrorListResponse1(out var l) ? Errors(l) : null,
            settle: async () =>
            {
                try
                {
                    var r = await _maxio.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: CancellationToken.None);
                    return r.Subscription?.CurrentPeriodEndsAt?.Date == when.Date ? r : null;
                }
                catch { return null; }
            });
        return ToView(response.Subscription);
    }

    // ---------------------------------------------------------------- helpers

    private static string Caller(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } n ? n : throw new BillingException(401, "The caller could not be identified.");

    private async Task<Subscription> ReadAsync(int id)
    {
        try
        {
            return (await _maxio.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: Ct)).Subscription
                   ?? throw new BillingException(502, "Maxio returned no subscription.");
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new BillingException(404, "Subscription not found.", ex);
        }
        catch (SdkException ex)
        {
            throw Translate(ex);
        }
    }

    /// <summary>Reads the subscription and answers 404 unless it belongs to the caller (same answer as missing).</summary>
    private async Task<Subscription> OwnedAsync(ClaimsPrincipal user, int id)
    {
        var caller = Caller(user);
        var sub = await ReadAsync(id);
        if (!string.Equals(sub.Customer?.Reference, caller, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private SubscriptionView ToView(Subscription? s)
    {
        if (s?.Id == null) throw new BillingException(502, "Maxio returned no subscription.");
        // "Outstanding subscription balance"; unknown is never treated as paid.
        if (s.BalanceInCents == null) throw new BillingException(502, "Maxio did not report the subscription's balance.");
        return new SubscriptionView(s.Id.Value, s.State?.Value ?? "unknown", s.BalanceInCents.Value <= 0, s.BalanceInCents.Value,
            s.Product?.Handle, s.Product?.Name, s.CurrentPeriodEndsAt, s.NextAssessmentAt);
    }

    private async Task<SubscriptionResponse?> ReadIfStateAsync(int id, params SubscriptionState[] states)
    {
        try
        {
            var r = await _maxio.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: CancellationToken.None);
            return r.Subscription?.State != null && states.Any(s => r.Subscription.State == s) ? r : null;
        }
        catch { return null; }
    }

    private async Task<SubscriptionResponse?> ReadIfProductAsync(int id, string handle)
    {
        try
        {
            var r = await _maxio.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: CancellationToken.None);
            return r.Subscription?.Product?.Handle == handle ? r : null;
        }
        catch { return null; }
    }

    private static string Slug(string name)
    {
        var s = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s.Length > 100 ? s[..100].Trim('-') : s;
    }

    private static string Errors(ErrorListResponse1 l) => string.Join("; ", l.Errors);
    private static string? Raw(RawError e)
    {
        var text = e.ReadAsString();
        return string.IsNullOrWhiteSpace(text) ? null : (text.Length > 300 ? text[..300] : text);
    }
    private static string? Describe(CancelSubscriptionErrorResponse r) =>
        r.TryGetErrorListResponse1(out var l) ? Errors(l) : r.TryGetSingleErrorResponse1(out var one) ? one.Error : null;

    private static string? Describe(ErrorArrayMapResponse1 m) =>
        m.Errors == null ? null : string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}"));

    // ------------------------------------------------------------------ claims

    private async Task ClaimAsync(string key, string conflictMessage)
    {
        var existing = await _claims.GetByIdAsync(key, Ct);
        if (existing != null)
        {
            if (DateTimeOffset.UtcNow - existing.ClaimedAt < ClaimExpiry) throw new BillingException(409, conflictMessage);
            await _claims.DeleteAsync(existing, Ct); // stale: its holder died before releasing
        }
        try
        {
            await _claims.AddAsync(new BillingClaim(key, DateTimeOffset.UtcNow), Ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            throw new BillingException(409, conflictMessage, ex);
        }
    }

    private async Task ReleaseAsync(string key)
    {
        try
        {
            var claim = await _claims.GetByIdAsync(key, CancellationToken.None);
            if (claim != null) await _claims.DeleteAsync(claim, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release billing claim {Key}; it expires on its own.", key);
        }
    }

    // ------------------------------------------------------- Maxio call guard

    /// <summary>
    /// Runs one Maxio call and translates every SDK failure into a <see cref="BillingException"/>.
    /// For a write, <paramref name="settle"/> re-reads Maxio when the outcome is unknown (connection failure,
    /// timeout, 5xx) and returns the confirmed result, or null when the write did not land.
    /// </summary>
    private async Task<T> Maxio<T, TError>(Func<Task<T>> call, Func<TError, string?> describe, Func<Task<T?>>? settle = null,
        bool conflictOn422 = false) where T : class
    {
        try
        {
            return await call();
        }
        catch (ApiException<TError> ex) when ((int)ex.StatusCode < 500)
        {
            throw MapStatus(ex.StatusCode, describe(ex.Error), conflictOn422);
        }
        catch (Exception ex) when (ex is SdkException || ex is ApiException)
        {
            if (settle != null && IsUnknownOutcome(ex))
            {
                var confirmed = await settle();
                if (confirmed != null) return confirmed;
            }
            throw Translate(ex, conflictOn422);
        }
    }

    private static bool IsUnknownOutcome(Exception ex) => ex switch
    {
        SdkConnectionException => true,
        ApiException a => (int)a.StatusCode >= 500 || a is ResponseDeserializationException && (int)a.StatusCode < 300,
        _ => false,
    };

    private BillingException Translate(Exception ex, bool conflictOn422 = false)
    {
        _logger.LogWarning(ex, "Maxio call failed");
        return ex switch
        {
            SdkTimeoutException => new BillingException(504, "The billing system did not answer in time; the outcome of the request is unknown.", ex),
            SdkConnectionException => new BillingException(502, "The billing system could not be reached.", ex),
            ResponseDeserializationException r when (int)r.StatusCode < 300 => new BillingException(502, "The billing system's answer could not be understood; the outcome of the request is unknown.", ex),
            ApiException a when (int)a.StatusCode is >= 400 and < 500 => MapStatus(a.StatusCode, null, conflictOn422),
            ApiException => new BillingException(502, "The billing system failed to process the request.", ex),
            AuthSchemeException => new BillingException(502, "The billing system is unavailable.", ex),
            _ => new BillingException(502, "The billing system is unavailable.", ex),
        };
    }

    private static BillingException MapStatus(HttpStatusCode status, string? detail, bool conflictOn422)
    {
        var d = string.IsNullOrWhiteSpace(detail) ? null : detail;
        return (int)status switch
        {
            401 or 403 => new BillingException(502, "The billing system is unavailable."),
            429 => new BillingException(503, "The billing system is busy; retry shortly."),
            404 => new BillingException(404, d ?? "Not found in the billing system."),
            422 => new BillingException(conflictOn422 ? 409 : 422, d ?? "The billing system refused the request."),
            409 => new BillingException(409, d ?? "The billing system refused the request."),
            >= 400 and < 500 => new BillingException(409, d ?? "The billing system refused the request."),
            _ => new BillingException(502, "The billing system failed to process the request."),
        };
    }
}
