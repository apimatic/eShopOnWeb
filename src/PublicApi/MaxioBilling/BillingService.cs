using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using ProductsReq = MaxioAdvancedBilling.Requests.Products;
using FamiliesReq = MaxioAdvancedBilling.Requests.ProductFamilies;
using CustomersReq = MaxioAdvancedBilling.Requests.Customers;
using SubsReq = MaxioAdvancedBilling.Requests.Subscriptions;
using StatusReq = MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MigrateReq = MaxioAdvancedBilling.Requests.SubscriptionProducts;
using CompReq = MaxioAdvancedBilling.Requests.SubscriptionComponents;
using PricePointReq = MaxioAdvancedBilling.Requests.ProductPricePoints;
using InvoicesReq = MaxioAdvancedBilling.Requests.Invoices;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

/// <summary>
/// All Maxio calls of the billing endpoints. Scoped: one instance per request, sharing one call budget.
/// Failures surface as <see cref="BillingException"/> (an HTTP status plus a caller-safe reason).
/// </summary>
public class BillingService
{
    private const int PAGE_SIZE = 200;
    private const int MAX_PAGES = 50;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly ILogger<BillingService> _logger;
    private CancellationToken _ct;

    public BillingService(MaxioAdvancedBillingClient client, CatalogContext db, ILogger<BillingService> logger)
    {
        _client = client;
        _db = db;
        _logger = logger;
    }

    /// <summary>Starts the total budget for this request (linked to the caller's cancellation).</summary>
    public BillingService Begin(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        _ct = cts.Token; // the source expires on its own once the budget is spent
        return this;
    }

    // ------------------------------------------------------------------ error boundary

    private static string Join(IEnumerable<string>? errors)
    {
        var text = string.Join("; ", errors ?? []);
        return string.IsNullOrWhiteSpace(text) ? "no details" : text;
    }

    private static string RawText(RawError raw)
    {
        var text = raw.ReadAsString();
        return string.IsNullOrWhiteSpace(text) ? "no details" : (text.Length > 300 ? text[..300] : text);
    }

    private static BillingException FromStatus(int status, string detail, Exception ex)
    {
        // Our credentials / our quota are not the caller's fault.
        if (status is 401 or 403) return new BillingException(502, "The billing provider rejected this application's credentials.", ex);
        if (status == 429) return new BillingException(429, "The billing provider is rate limiting requests; retry shortly.", ex);
        if (status == 404) return new BillingException(404, "Not found at the billing provider: " + detail, ex);
        if (status is 400 or 422) return new BillingException(422, "The billing provider refused the request: " + detail, ex);
        if (status is >= 400 and < 500) return new BillingException(status, "The billing provider refused the request: " + detail, ex);
        return new BillingException(502, "The billing provider failed (HTTP " + status + ").", ex);
    }

    /// <summary>
    /// One catch ladder for every Maxio call. A write passes <paramref name="reconcile"/>: when the connection fails
    /// the write may still have landed, so state is re-read and the outcome settled before returning.
    /// </summary>
    private async Task<T> Call<T>(string operation, Func<CancellationToken, Task<T>> call, Func<CancellationToken, Task<T?>>? reconcile = null)
        where T : class
    {
        try
        {
            return await call(_ct);
        }
        catch (ApiException<CreateProductError> ex) { throw Typed(operation, ex, ex.Error.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : Raw(ex.Error)); }
        catch (ApiException<CreateProductFamilyError> ex) { throw Typed(operation, ex, ex.Error.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : Raw(ex.Error)); }
        catch (ApiException<CreateCustomerError> ex) { throw Typed(operation, ex, ex.Error.TryGetCustomerErrorResponse1(out var b) ? Describe(b) : Raw(ex.Error)); }
        catch (ApiException<CreateSubscriptionError> ex) { throw Typed(operation, ex, ex.Error.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : Raw(ex.Error)); }
        catch (ApiException<UpdateSubscriptionError> ex) { throw Typed(operation, ex, ex.Error.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : Raw(ex.Error)); }
        catch (ApiException<PauseSubscriptionError> ex) { throw Typed(operation, ex, ex.Error.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : Raw(ex.Error)); }
        catch (ApiException<ResumeSubscriptionError> ex) { throw Typed(operation, ex, ex.Error.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : Raw(ex.Error)); }
        catch (ApiException<ReactivateSubscriptionError> ex) { throw Typed(operation, ex, ex.Error.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : Raw(ex.Error)); }
        catch (ApiException<MigrateSubscriptionProductError> ex) { throw Typed(operation, ex, ex.Error.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : Raw(ex.Error)); }
        catch (ApiException<CancelSubscriptionError> ex)
        {
            string detail = ex.Error.TryGetCancelSubscriptionErrorResponse(out var b)
                ? (b.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : "no details")
                : Raw(ex.Error);
            throw Typed(operation, ex, detail);
        }
        catch (ApiException<CreateProductCurrencyPricesError> ex) { throw Typed(operation, ex, ex.Error.TryGetErrorArrayMapResponse1(out var b) ? Describe(b) : Raw(ex.Error)); }
        catch (ApiException<UpdateProductCurrencyPricesError> ex) { throw Typed(operation, ex, ex.Error.TryGetErrorArrayMapResponse1(out var b) ? Describe(b) : Raw(ex.Error)); }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning("Maxio {Operation} answered HTTP {Status}", operation, (int)ex.StatusCode);
            throw FromStatus((int)ex.StatusCode, RawText(ex.Error), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} returned an unreadable body (HTTP {Status})", operation, (int)ex.StatusCode);
            throw ((int)ex.StatusCode is >= 400 and < 500)
                ? FromStatus((int)ex.StatusCode, "no details", ex)
                : new BillingException(502, "The billing provider returned a response that could not be processed.", ex);
        }
        catch (ApiException ex) // any other typed error we did not list
        {
            _logger.LogWarning("Maxio {Operation} answered HTTP {Status}", operation, (int)ex.StatusCode);
            throw FromStatus((int)ex.StatusCode, "no details", ex);
        }
        catch (SdkConnectionException ex) // includes SdkTimeoutException
        {
            _logger.LogError(ex, "Maxio {Operation}: no usable response", operation);
            if (reconcile != null)
            {
                T? settled = null;
                try { settled = await Call(operation + ".reconcile", reconcile!, null); }
                catch (BillingException) { /* still unknown */ }
                if (settled != null) return settled;
                throw new BillingException(502, "The billing provider did not answer and the outcome could not be confirmed. Check the subscription before retrying.", ex);
            }
            throw new BillingException(504, "The billing provider did not answer in time.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials unavailable");
            throw new BillingException(502, "The billing provider credentials are not available.", ex);
        }
    }

    private BillingException Typed(string operation, ApiException ex, string detail)
    {
        _logger.LogWarning("Maxio {Operation} answered HTTP {Status}: {Detail}", operation, (int)ex.StatusCode, detail);
        return FromStatus((int)ex.StatusCode, detail, ex);
    }

    private static string Raw(ApiError error) => error.TryGetRawError(out var raw) ? RawText(raw) : "no details";

    private static string Describe(ErrorArrayMapResponse1 body) =>
        body.Errors == null ? "no details" : string.Join("; ", body.Errors.Select(kv => kv.Key + ": " + kv.Value));

    private static string Describe(CustomerErrorResponse1 body) =>
        body.Errors == null ? "no details" : (body.Errors.ToString() ?? "no details");

    private static BillingException Fail(int status, string message) => new(status, message);

    private static bool Is(SubscriptionState? state, SubscriptionState expected) => state != null && state == expected;

    // ------------------------------------------------------------------ plans

    private async Task<(List<Product> Products, bool Truncated)> ListActiveProducts()
    {
        var all = new List<Product>();
        for (int page = 1; page <= MAX_PAGES; page++)
        {
            var p = page;
            var batch = await Call("ListProducts", ct => _client.Products.ListProducts(new ProductsReq.ListProductsRequest { Page = p, PerPage = PAGE_SIZE }, cancellationToken: ct));
            all.AddRange(batch.Select(b => b.Product).Where(x => x != null && x.ArchivedAt == null)!);
            if (batch.Count < PAGE_SIZE) return (all, false);
        }
        return (all, true);
    }

    private static PlanDto ToPlan(Product p) =>
        new(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", p.Description, (p.PriceInCents ?? 0) / 100m, p.ProductFamily?.Name);

    /// <summary>Feature 1.</summary>
    public async Task<PlanListResponse> ListPlans()
    {
        var (products, truncated) = await ListActiveProducts();
        return new PlanListResponse(products.Select(ToPlan).ToList(), truncated);
    }

    /// <summary>Invariant I2: a handle must be one of the plans this app offers (active products).</summary>
    private async Task<Product> RequireOfferedPlan(string? handle)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw Fail(400, "planHandle is required.");
        var (products, _) = await ListActiveProducts();
        var plan = products.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        return plan ?? throw Fail(404, $"There is no plan with handle '{handle}' that can be subscribed to.");
    }

    // ------------------------------------------------------------------ customers / ownership

    private async Task<int> GetOrCreateCustomer(string userName)
    {
        try
        {
            var found = await Call("ReadCustomerByReference", ct => _client.Customers.ReadCustomerByReference(new CustomersReq.ReadCustomerByReferenceRequest { Reference = userName }, cancellationToken: ct));
            if (found.Customer.Id is int id) return id;
        }
        catch (BillingException ex) when (ex.Status == 404) { /* no customer yet */ }

        var at = userName.IndexOf('@');
        if (at <= 0) throw Fail(400, "A billing account cannot be created for this user: the user name is not an email address.");
        var local = userName[..at];
        var created = await Call("CreateCustomer", ct => _client.Customers.CreateCustomer(new CustomersReq.CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = userName, Reference = userName }
            }
        }, cancellationToken: ct), ct => _client.Customers.ReadCustomerByReference(new CustomersReq.ReadCustomerByReferenceRequest { Reference = userName }, cancellationToken: ct)!);
        return created.Customer.Id ?? throw Fail(502, "The billing provider returned a customer without an id.");
    }

    /// <summary>Invariant I3: the subscription must belong to the caller; unknown and foreign ids look the same.</summary>
    private async Task<Subscription> LoadOwned(string userName, int subscriptionId)
    {
        var sub = await LoadAny(subscriptionId);
        if (!string.Equals(sub.Customer?.Reference, userName, StringComparison.Ordinal))
            throw Fail(404, $"Subscription {subscriptionId} was not found.");
        return sub;
    }

    private async Task<Subscription> LoadAny(int subscriptionId)
    {
        try
        {
            var r = await Call("ReadSubscription", ct => _client.Subscriptions.ReadSubscription(new SubsReq.ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct));
            return r.Subscription ?? throw Fail(502, "The billing provider returned an empty subscription.");
        }
        catch (BillingException ex) when (ex.Status == 404)
        {
            throw Fail(404, $"Subscription {subscriptionId} was not found.");
        }
    }

    private async Task<SubscriptionDto> ToDto(Subscription s)
    {
        if (s.Id == null) throw Fail(502, "The billing provider returned a subscription without an id.");
        return new SubscriptionDto(s.Id.Value, s.State?.Value ?? "unknown", s.Product?.Handle, s.Product?.Name, await IsPaid(s));
    }

    /// <summary>paid = nothing owed: balance is not positive and no open invoice has an amount due.</summary>
    private async Task<bool> IsPaid(Subscription s)
    {
        if (s.BalanceInCents == null) throw Fail(502, "The billing provider did not report this subscription's balance.");
        if (s.BalanceInCents > 0) return false;
        for (int page = 1; page <= 10; page++)
        {
            var p = page;
            var r = await Call("ListInvoices", ct => _client.Invoices.ListInvoices(new InvoicesReq.ListInvoicesRequest { SubscriptionId = s.Id, Status = InvoiceStatus.Open, Page = p, PerPage = 100 }, cancellationToken: ct));
            foreach (var inv in r.Invoices)
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0) return false;
            if (r.Invoices.Count < 100) break;
        }
        return true;
    }

    // ------------------------------------------------------------------ features 2/3

    /// <summary>Feature 2. claim, then the Maxio call, then release.</summary>
    public async Task<SubscriptionDto> Subscribe(string userName, string? planHandle)
    {
        var plan = await RequireOfferedPlan(planHandle);
        var handle = plan.Handle!;
        var claim = new SubscriptionClaim { UserName = userName, PlanHandle = handle, Reference = "eshop-" + Guid.NewGuid().ToString("N") };
        try
        {
            _db.SubscriptionClaims.Add(claim);
            await _db.SaveChangesAsync(_ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw Fail(409, "A subscription to this plan is already being created for this user.");
        }

        try
        {
            var site = await Call("ReadSite", ct => _client.Sites.ReadSite(cancellationToken: ct));
            var method = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            var customerId = await GetOrCreateCustomer(userName);
            var created = await Call("CreateSubscription", ct => _client.Subscriptions.CreateSubscription(new SubsReq.CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = handle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = method,
                        Reference = claim.Reference
                    }
                }
            }, cancellationToken: ct), async ct =>
            {
                var list = await _client.Subscriptions.ListSubscriptions(new SubsReq.ListSubscriptionsRequest { CustomerId = customerId, PerPage = 200 }, cancellationToken: ct);
                return list.FirstOrDefault(x => x.Subscription?.Reference == claim.Reference);
            });
            return await ToDto(created.Subscription ?? throw Fail(502, "The billing provider returned an empty subscription."));
        }
        finally
        {
            try
            {
                _db.SubscriptionClaims.Remove(claim);
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not release subscription claim");
            }
        }
    }

    /// <summary>Feature 3.</summary>
    public async Task<SubscriptionDto> GetSubscription(string userName, int id) => await ToDto(await LoadOwned(userName, id));

    // ------------------------------------------------------------------ features 4/5: state transitions

    private Func<CancellationToken, Task<SubscriptionResponse?>> Settle(int id, Func<Subscription, bool> expected) => async ct =>
    {
        var r = await _client.Subscriptions.ReadSubscription(new SubsReq.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
        return r.Subscription != null && expected(r.Subscription) ? r : null;
    };

    public async Task<SubscriptionDto> Pause(string userName, int id)
    {
        var s = await LoadOwned(userName, id);
        if (Is(s.State, SubscriptionState.OnHold)) throw Fail(409, "The subscription is already paused.");
        if (!(Is(s.State, SubscriptionState.Active) || Is(s.State, SubscriptionState.Trialing)))
            throw Fail(409, $"A subscription that is {s.State?.Value} cannot be paused.");
        var r = await Call("PauseSubscription", ct => _client.SubscriptionStatus.PauseSubscription(new StatusReq.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            Settle(id, x => Is(x.State, SubscriptionState.OnHold)));
        return await ToDto(r.Subscription!);
    }

    public async Task<SubscriptionDto> Resume(string userName, int id)
    {
        var s = await LoadOwned(userName, id);
        if (!Is(s.State, SubscriptionState.OnHold)) throw Fail(409, $"Only a paused subscription can be resumed; this one is {s.State?.Value}.");
        var r = await Call("ResumeSubscription", ct => _client.SubscriptionStatus.ResumeSubscription(new StatusReq.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            Settle(id, x => !Is(x.State, SubscriptionState.OnHold)));
        return await ToDto(r.Subscription!);
    }

    public async Task<SubscriptionDto> Cancel(string userName, int id)
    {
        var s = await LoadOwned(userName, id);
        if (Is(s.State, SubscriptionState.Canceled)) throw Fail(409, "The subscription is already cancelled.");
        var r = await Call("CancelSubscription", ct => _client.SubscriptionStatus.CancelSubscription(new StatusReq.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            Settle(id, x => Is(x.State, SubscriptionState.Canceled)));
        return await ToDto(r.Subscription!);
    }

    public async Task<SubscriptionDto> Restart(string userName, int id)
    {
        var s = await LoadOwned(userName, id);
        if (!Is(s.State, SubscriptionState.Canceled)) throw Fail(409, $"Only a cancelled subscription can be restarted; this one is {s.State?.Value}.");
        return await Reactivate(id);
    }

    private async Task<SubscriptionDto> Reactivate(int id)
    {
        var r = await Call("ReactivateSubscription", ct => _client.SubscriptionStatus.ReactivateSubscription(new StatusReq.ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            // the default would forgive the balance the shopper owed when they cancelled
            Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
        }, cancellationToken: ct), Settle(id, x => !Is(x.State, SubscriptionState.Canceled)));
        return await ToDto(r.Subscription!);
    }

    // ------------------------------------------------------------------ feature 6

    public async Task<SubscriptionDto> Switch(string userName, int id, string? planHandle)
    {
        var s = await LoadOwned(userName, id);
        var plan = await RequireOfferedPlan(planHandle);
        var target = plan.Handle!;
        if (string.Equals(s.Product?.Handle, target, StringComparison.Ordinal))
            throw Fail(409, "The subscription is already on that plan.");

        bool Switched(Subscription x) => string.Equals(x.Product?.Handle, target, StringComparison.Ordinal);

        if (Is(s.State, SubscriptionState.Active) || Is(s.State, SubscriptionState.Trialing))
        {
            var r = await Call("MigrateSubscriptionProduct", ct => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateReq.MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = target } }
            }, cancellationToken: ct), Settle(id, Switched));
            return await ToDto(r.Subscription!);
        }

        // Maxio only migrates active/trialing subscriptions: change the product directly, immediately.
        var upd = await Call("UpdateSubscription", ct => _client.Subscriptions.UpdateSubscription(new SubsReq.UpdateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = target } }
        }, cancellationToken: ct), Settle(id, Switched));

        // a cancelled (or otherwise ended) subscription is brought back so the shopper is on the new plan.
        if (Is(s.State, SubscriptionState.Canceled) || Is(s.State, SubscriptionState.Unpaid) || Is(s.State, SubscriptionState.TrialEnded))
            return await Reactivate(id);
        return await ToDto(upd.Subscription!);
    }

    // ------------------------------------------------------------------ feature 7

    public async Task<UsageResponse> Usage(string userName, int id, string? date)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw Fail(400, "date is required and must be formatted YYYY-MM-DD.");
        await LoadOwned(userName, id);

        var comps = await Call("ListSubscriptionComponents", ct => _client.SubscriptionComponents.ListSubscriptionComponents(new CompReq.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        var metered = comps.Select(c => c.Component).Where(c => c?.ComponentId != null &&
            (c.Kind == ComponentKind.MeteredComponent || c.Kind == ComponentKind.PrepaidUsageComponent)).ToList();

        // The provider's bounds are midnight-inclusive in the site's time zone: ask wide, then keep the exact local day.
        var start = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var end = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        var result = new List<ComponentUsageDto>();
        bool anyTruncated = false;
        foreach (var c in metered)
        {
            int cid = c!.ComponentId!.Value;
            var entries = new List<UsageEntryDto>();
            decimal total = 0;
            bool truncated = false;
            for (int page = 1; page <= MAX_PAGES; page++)
            {
                var p = page;
                var batch = await Call("ListUsages", ct => _client.SubscriptionComponents.ListUsages(new CompReq.ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = cid,
                    SinceDate = start,
                    UntilDate = end,
                    Page = p,
                    PerPage = PAGE_SIZE
                }, cancellationToken: ct));
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u?.CreatedAt == null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                    string? q = u.Quantity == null ? null : u.Quantity.TryGetInt(out var qi) ? qi.ToString(CultureInfo.InvariantCulture)
                        : u.Quantity.TryGetString(out var qs) ? qs : null;
                    if (q != null && decimal.TryParse(q, NumberStyles.Number, CultureInfo.InvariantCulture, out var qd)) total += qd;
                    entries.Add(new UsageEntryDto(u.Id, q, u.Memo, u.CreatedAt));
                }
                if (batch.Count < PAGE_SIZE) break;
                if (page == MAX_PAGES) truncated = true;
            }
            anyTruncated |= truncated;
            result.Add(new ComponentUsageDto(cid, c.Name, c.UnitName, entries, total, truncated));
        }
        return new UsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, anyTruncated);
    }

    // ------------------------------------------------------------------ feature 8

    private static string Slug(string s) => Regex.Replace(s.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    public async Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, string? brand, IReadRepository<CatalogBrand> brands)
    {
        if (string.IsNullOrWhiteSpace(name)) throw Fail(400, "name is required.");
        if (monthlyPrice == null || monthlyPrice < 0) throw Fail(400, "monthlyPrice is required and cannot be negative.");
        if (string.IsNullOrWhiteSpace(brand)) throw Fail(400, "brand is required.");

        // Invariant I1: the brand must be one of the catalog's brands.
        var catalogBrand = (await brands.ListAsync(_ct)).FirstOrDefault(b => string.Equals(b.Brand, brand.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw Fail(422, $"'{brand}' is not a brand in the catalog.");

        name = name.Trim();
        var claim = new PlanClaim { BrandId = catalogBrand.Id, NormalizedName = name.ToLowerInvariant() };
        try
        {
            _db.PlanClaims.Add(claim);
            await _db.SaveChangesAsync(_ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw Fail(409, "A plan with this name is already being created for this brand.");
        }

        try
        {
            var familyHandle = $"eshop-brand-{catalogBrand.Id}";
            var families = await Call("ListProductFamilies", ct => _client.ProductFamilies.ListProductFamilies(new FamiliesReq.ListProductFamiliesRequest(), cancellationToken: ct));
            if (!families.Any(f => f.ProductFamily?.Handle == familyHandle))
            {
                await Call("CreateProductFamily", ct => _client.ProductFamilies.CreateProductFamily(new FamiliesReq.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = catalogBrand.Brand, Handle = familyHandle } }
                }, cancellationToken: ct), async ct =>
                {
                    var again = await _client.ProductFamilies.ListProductFamilies(new FamiliesReq.ListProductFamiliesRequest(), cancellationToken: ct);
                    return again.FirstOrDefault(f => f.ProductFamily?.Handle == familyHandle);
                });
            }

            var productHandle = $"eshop-{catalogBrand.Id}-{Slug(name)}-{Guid.NewGuid().ToString("N")[..8]}";
            var created = await Call("CreateProduct", ct => _client.Products.CreateProduct(new ProductsReq.CreateProductRequest
            {
                ProductFamilyId = "handle:" + familyHandle,
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name,
                        Description = name,
                        Handle = productHandle,
                        PriceInCents = (long)Math.Round(monthlyPrice.Value * 100m, MidpointRounding.AwayFromZero),
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month
                    }
                }
            }, cancellationToken: ct), ct => _client.Products.ReadProductByHandle(new ProductsReq.ReadProductByHandleRequest { ApiHandle = productHandle }, cancellationToken: ct)!);
            return ToPlan(created.Product);
        }
        finally
        {
            try { _db.PlanClaims.Remove(claim); await _db.SaveChangesAsync(CancellationToken.None); }
            catch (Exception ex) { _logger.LogError(ex, "Could not release plan claim"); }
        }
    }

    // ------------------------------------------------------------------ feature 9

    public async Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currency, decimal? price)
    {
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$")) throw Fail(400, "currency must be a three-letter code.");
        if (price == null || price <= 0) throw Fail(400, "price is required and must be greater than zero.");
        currency = currency.Trim().ToUpperInvariant();

        var product = await ReadPlan(planId);
        if (product.ArchivedAt != null) throw Fail(409, "The plan is archived.");
        if (product.DefaultProductPricePointId is not int pricePointId) throw Fail(409, "The plan has no default price point.");

        var site = await Call("ReadSite", ct => _client.Sites.ReadSite(cancellationToken: ct));
        if (!(site.Site.NonPrimaryCurrencies ?? []).Any(c => string.Equals(c, currency, StringComparison.OrdinalIgnoreCase)))
            throw Fail(400, $"{currency} is not a currency this site can price in.");

        var pp = await ReadPricePoint(planId, pricePointId);
        if (pp.Type == PricePointType.Custom) throw Fail(409, "Currency prices cannot be set on a custom price point.");

        var existing = pp.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        bool whole = price.Value == decimal.Truncate(price.Value);

        if (existing?.Id is int existingId)
        {
            await Update(pricePointId, existingId, (double)price.Value);
        }
        else
        {
            var cur = currency;
            await Call("CreateProductCurrencyPrices", ct => _client.ProductPricePoints.CreateProductCurrencyPrices(new PricePointReq.CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = pricePointId,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = [new CreateProductCurrencyPrice { Currency = cur, Price = (int)Math.Round(price.Value, MidpointRounding.AwayFromZero), Role = CurrencyPriceRole.Baseline }]
                }
            }, cancellationToken: ct), async ct =>
            {
                var re = await _client.ProductPricePoints.ReadProductPricePoint(new PricePointReq.ReadProductPricePointRequest { ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true }, cancellationToken: ct);
                var hit = re.PricePoint.CurrencyPrices?.Where(c => string.Equals(c.Currency, cur, StringComparison.OrdinalIgnoreCase)).ToList();
                return hit is { Count: > 0 } ? new CurrencyPricesResponse { CurrencyPrices = hit } : null;
            });
            if (!whole)
            {
                var again = await ReadPricePoint(planId, pricePointId);
                var made = again.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
                if (made?.Id is int madeId) await Update(pricePointId, madeId, (double)price.Value);
            }
        }

        var final = await ReadPricePoint(planId, pricePointId);
        var stored = final.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        if (stored?.Price is not double sp || Math.Abs((decimal)sp - price.Value) > 0.005m)
            throw Fail(502, "The billing provider did not store the requested price.");
        return new CurrencyPriceDto(planId, currency, price.Value);
    }

    private Task<CurrencyPricesResponse> Update(int pricePointId, int currencyPriceId, double price) =>
        Call("UpdateProductCurrencyPrices", ct => _client.ProductPricePoints.UpdateProductCurrencyPrices(new PricePointReq.UpdateProductCurrencyPricesRequest
        {
            ProductPricePointId = pricePointId,
            Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = currencyPriceId, Price = price }] }
        }, cancellationToken: ct));

    private async Task<Product> ReadPlan(int planId)
    {
        try { return (await Call("ReadProduct", ct => _client.Products.ReadProduct(new ProductsReq.ReadProductRequest { ProductId = planId }, cancellationToken: ct))).Product; }
        catch (BillingException ex) when (ex.Status == 404) { throw Fail(404, $"Plan {planId} was not found."); }
    }

    private async Task<ProductPricePoint> ReadPricePoint(int planId, int pricePointId) =>
        (await Call("ReadProductPricePoint", ct => _client.ProductPricePoints.ReadProductPricePoint(new PricePointReq.ReadProductPricePointRequest
        { ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true }, cancellationToken: ct))).PricePoint;

    // ------------------------------------------------------------------ feature 10

    public async Task<NextBillingDateDto> SetNextBillingDate(int id, string? date)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw Fail(400, "date is required and must be formatted YYYY-MM-DD.");
        if (day < DateOnly.FromDateTime(DateTime.UtcNow)) throw Fail(400, "The next billing date cannot be in the past.");

        var s = await LoadAny(id);
        bool renewing = Is(s.State, SubscriptionState.Active) || Is(s.State, SubscriptionState.Trialing)
            || Is(s.State, SubscriptionState.PastDue) || Is(s.State, SubscriptionState.SoftFailure);
        if (!renewing) throw Fail(409, $"A subscription that is {s.State?.Value} is not billed on a schedule, so a billing date cannot be set.");

        var target = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        await Call("UpdateSubscription", ct => _client.Subscriptions.UpdateSubscription(new SubsReq.UpdateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
        }, cancellationToken: ct), Settle(id, x => x.CurrentPeriodEndsAt != null && Math.Abs((x.CurrentPeriodEndsAt.Value - target).TotalHours) <= 24));

        var after = await LoadAny(id);
        if (after.CurrentPeriodEndsAt == null || Math.Abs((after.CurrentPeriodEndsAt.Value - target).TotalHours) > 24)
            throw Fail(502, "The billing provider did not apply the new billing date.");
        return new NextBillingDateDto(id, after.State?.Value ?? "unknown", day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }
}
