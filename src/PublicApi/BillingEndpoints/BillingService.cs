using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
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

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>All Maxio calls of the PublicApi go through here. Maxio is the system of record; nothing is cached locally.</summary>
public class BillingService
{
    public const string BrandFamilyPrefix = "eshop-brand-";
    private const int PageSize = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    // Concurrent identical subscribe requests (double click) share one Maxio write within this process.
    private static readonly ConcurrentDictionary<string, Lazy<Task<SubscriptionDto>>> InFlightSubscribes = new();
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IRepository<CatalogBrand> _brands;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, UserManager<ApplicationUser> users,
        IRepository<CatalogBrand> brands, ILogger<BillingService> logger)
    {
        _client = client;
        _users = users;
        _brands = brands;
        _logger = logger;
    }

    // ---------- plumbing ----------

    private async Task<T> Run<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await call(cts.Token);
        }
        catch (ApiException<RawError> ex)
        {
            throw Translate(ex, ex.Error.ReadAsString());
        }
        catch (ApiException ex)
        {
            throw Translate(ex, DescribeTyped(ex));
        }
        catch (SdkTimeoutException ex)
        {
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new BillingException(502, "The billing system could not be reached.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or were rejected");
            throw new BillingException(502, "The billing system is not available.", ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time.");
        }
    }

    // Typed error bodies (e.g. 422 error lists) are only reachable on the concrete {Operation}Error type,
    // which differs per operation; read the generic message list defensively here.
    private static string DescribeTyped(ApiException ex)
    {
        var t = ex.GetType();
        if (!t.IsGenericType) return "";
        var err = t.GetProperty("Error")?.GetValue(ex);
        if (err == null) return "";
        foreach (var m in err.GetType().GetMethods().Where(m => m.Name.StartsWith("TryGet") && m.GetParameters().Length == 1))
        {
            var args = new object?[] { null };
            if (m.Invoke(err, args) is true && args[0] != null)
            {
                var v = args[0]!;
                if (v is RawError r) return r.ReadAsString();
                var errors = v.GetType().GetProperty("Errors")?.GetValue(v);
                if (errors is System.Collections.IEnumerable e && errors is not string)
                    return string.Join("; ", e.Cast<object>().Select(o => o.ToString()));
                if (errors != null) return errors.ToString() ?? "";
                return v.ToString() ?? "";
            }
        }
        return "";
    }

    private BillingException Translate(ApiException ex, string body)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Maxio refused {Method} -> HTTP {Status}: {Body}", ex.Method, status, body);
        var reason = string.IsNullOrWhiteSpace(body) ? "no detail" : (body.Length > 500 ? body[..500] : body);
        if (status == 404) return new BillingException(404, $"Not found in the billing system: {reason}", ex);
        if (status is 401 or 403 or 429 || status >= 500)
            return new BillingException(502, "The billing system is not available right now.", ex);
        return new BillingException(status == 422 ? 422 : 400, $"The billing system refused the request: {reason}", ex);
    }

    private static T Require<T>(T? value, string what) where T : class =>
        value ?? throw new BillingException(502, $"The billing system returned no {what}.");

    // ---------- identity ----------

    private sealed record Shopper(string Id, string UserName, string Email);

    private async Task<Shopper> GetShopper(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name;
        if (string.IsNullOrEmpty(name)) throw new BillingException(401, "Sign in to use billing.");
        var user = await _users.FindByNameAsync(name) ?? throw new BillingException(401, "Unknown user.");
        return new Shopper(user.Id, name, user.Email ?? user.UserName ?? name);
    }

    private async Task<int> EnsureCustomer(Shopper shopper, CancellationToken ct)
    {
        var gate = Gates.GetOrAdd("customer:" + shopper.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var existing = await FindCustomer(shopper.Id, ct);
            if (existing != null) return existing.Value;
            try
            {
                var local = shopper.Email.Split('@')[0];
                var created = await Run(c => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = local,
                            LastName = "Shopper",
                            Email = shopper.Email,
                            Reference = shopper.Id
                        }
                    }
                }, NoRetry, c), ct);
                return created.Customer?.Id ?? throw new BillingException(502, "The billing system returned no customer id.");
            }
            catch (BillingException) // reference may already exist (another instance / earlier attempt): re-read
            {
                var again = await FindCustomer(shopper.Id, ct);
                if (again != null) return again.Value;
                throw;
            }
        }
        finally { gate.Release(); }
    }

    private async Task<int?> FindCustomer(string reference, CancellationToken ct)
    {
        try
        {
            var r = await Run(c => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: c), ct);
            return r.Customer?.Id;
        }
        catch (BillingException ex) when (ex.StatusCode == 404) { return null; }
    }

    private async Task<Subscription> LoadOwned(ClaimsPrincipal principal, int subscriptionId, CancellationToken ct)
    {
        var shopper = await GetShopper(principal);
        try
        {
            var r = await Run(c => _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: c), ct);
            var sub = Require(r.Subscription, "subscription");
            if (sub.Customer?.Reference != shopper.Id)
                throw new BillingException(404, "Subscription not found.");
            return sub;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw new BillingException(404, "Subscription not found.");
        }
    }

    // ---------- plans ----------

    private async Task<List<Product>> ListOfferedProducts(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; ; page++)
        {
            if (page > MaxPages)
                throw new BillingException(502, "Too many plans to list completely.");
            var p = page;
            var batch = await Run(c => _client.Products.ListProducts(
                new ListProductsRequest { Page = p, PerPage = PageSize }, cancellationToken: c), ct);
            if (batch.Count == 0) break;
            all.AddRange(batch.Select(b => b.Product).Where(x => x != null).Select(x => x!));
            if (batch.Count < PageSize) break;
        }
        return all.Where(p => p.ArchivedAt == null).ToList();
    }

    private async Task<Product> RequireOfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var plan = (await ListOfferedProducts(ct)).FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        return plan ?? throw new BillingException(404, $"Plan '{handle}' is not available.");
    }

    private static PlanDto ToDto(Product p) => new(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", p.PriceInCents ?? 0, p.Interval,
        p.IntervalUnit?.Value, p.ProductFamily?.Name, p.ProductFamily?.Handle);

    public async Task<ListPlansResponse> ListPlans(CancellationToken ct) =>
        new((await ListOfferedProducts(ct)).Select(ToDto).ToList());

    // ---------- subscriptions ----------

    private async Task<SubscriptionDto> ToDto(Subscription s, bool withPaid, CancellationToken ct)
    {
        bool? paid = null;
        if (withPaid) paid = await ComputePaid(s, ct);
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value, s.Product?.Handle, s.Product?.Name, paid, s.BalanceInCents,
            s.NextAssessmentAt, s.CurrentPeriodEndsAt);
    }

    private async Task<bool> ComputePaid(Subscription s, CancellationToken ct)
    {
        var owed = s.BalanceInCents ?? 0;
        decimal open = 0;
        var id = s.Id ?? throw new BillingException(502, "Subscription has no id.");
        for (var page = 1; ; page++)
        {
            if (page > 20) throw new BillingException(502, "Could not determine payment status completely.");
            var p = page;
            var inv = await Run(c => _client.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = id, Status = InvoiceStatus.Open, Page = p, PerPage = 20
            }, cancellationToken: c), ct);
            foreach (var i in inv.Invoices)
                if (decimal.TryParse(i.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) open += d;
            if (inv.Invoices.Count < 20) break;
        }
        return owed == 0 && open == 0;
    }

    public Task<SubscriptionDto> Subscribe(ClaimsPrincipal principal, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        var userName = principal.Identity?.Name ?? "";
        var key = $"subscribe:{userName}:{planHandle}";
        var lazy = InFlightSubscribes.GetOrAdd(key, _ => new Lazy<Task<SubscriptionDto>>(
            () => SubscribeCore(principal, planHandle, CancellationToken.None)));
        return Finish(key, lazy, ct);
    }

    private static async Task<SubscriptionDto> Finish(string key, Lazy<Task<SubscriptionDto>> lazy, CancellationToken ct)
    {
        try { return await lazy.Value.WaitAsync(ct); }
        finally
        {
            if (lazy.Value.IsCompleted)
                InFlightSubscribes.TryRemove(new KeyValuePair<string, Lazy<Task<SubscriptionDto>>>(key, lazy));
        }
    }

    private async Task<SubscriptionDto> SubscribeCore(ClaimsPrincipal principal, string planHandle, CancellationToken ct)
    {
        var shopper = await GetShopper(principal);
        await RequireOfferedPlan(planHandle, ct);
        var customerId = await EnsureCustomer(shopper, ct);
        var site = await Run(c => _client.Sites.ReadSite(cancellationToken: c), ct);
        var method = site.Site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var reference = "eshop-sub-" + Guid.NewGuid().ToString("N");
        SubscriptionResponse created;
        try
        {
            created = await Run(c => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = planHandle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = method,
                        Reference = reference
                    }
                }
            }, NoRetry, c), ct);
        }
        catch (BillingException ex) when (ex.StatusCode >= 502)
        {
            // Unknown outcome: the write may have landed. Re-read by the reference we sent.
            var found = await TryFind(reference, ct);
            if (found == null) throw;
            created = found;
        }
        var sub = Require(created.Subscription, "subscription");
        _logger.LogInformation("Subscribed {User} to {Plan} as {Sub}", shopper.UserName, planHandle, sub.Id);
        return await ToDto(sub, true, ct);
    }

    private async Task<SubscriptionResponse?> TryFind(string reference, CancellationToken ct)
    {
        try
        {
            return await Run(c => _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: c), ct);
        }
        catch (BillingException) { return null; }
    }

    public async Task<SubscriptionDto> Get(ClaimsPrincipal principal, int id, CancellationToken ct)
    {
        var s = await LoadOwned(principal, id, ct);
        return await ToDto(s, true, ct);
    }

    private static async Task<T> Serialized<T>(int subscriptionId, Func<Task<T>> work, CancellationToken ct)
    {
        var gate = Gates.GetOrAdd("sub:" + subscriptionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try { return await work(); }
        finally { gate.Release(); }
    }

    private static bool Is(Subscription s, SubscriptionState st) => s.State != null && s.State == st;

    public Task<SubscriptionDto> Pause(ClaimsPrincipal principal, int id, CancellationToken ct) =>
        Serialized(id, async () =>
        {
            var s = await LoadOwned(principal, id, ct);
            if (Is(s, SubscriptionState.OnHold)) return await ToDto(s, true, ct);
            if (!(Is(s, SubscriptionState.Active) || Is(s, SubscriptionState.Trialing)))
                throw new BillingException(409, $"A subscription in state '{s.State?.Value}' cannot be paused.");
            if (s.NextAssessmentAt != null && s.NextAssessmentAt - DateTimeOffset.UtcNow < TimeSpan.FromHours(24))
                throw new BillingException(409, "A subscription cannot be paused within 24 hours of its next billing.");
            var r = await Run(c => _client.SubscriptionStatus.PauseSubscription(
                new PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, c), ct);
            return await ToDto(Require(r.Subscription, "subscription"), true, ct);
        }, ct);

    public Task<SubscriptionDto> Resume(ClaimsPrincipal principal, int id, CancellationToken ct) =>
        Serialized(id, async () =>
        {
            var s = await LoadOwned(principal, id, ct);
            if (!Is(s, SubscriptionState.OnHold))
                throw new BillingException(409, $"Only a paused subscription can be resumed (state is '{s.State?.Value}').");
            var r = await Run(c => _client.SubscriptionStatus.ResumeSubscription(
                new ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, c), ct);
            return await ToDto(Require(r.Subscription, "subscription"), true, ct);
        }, ct);

    public Task<SubscriptionDto> Cancel(ClaimsPrincipal principal, int id, CancellationToken ct) =>
        Serialized(id, async () =>
        {
            var s = await LoadOwned(principal, id, ct);
            if (Is(s, SubscriptionState.Canceled)) return await ToDto(s, true, ct);
            var r = await Run(c => _client.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest { SubscriptionId = id }, NoRetry, c), ct);
            return await ToDto(Require(r.Subscription, "subscription"), true, ct);
        }, ct);

    private static bool Restartable(Subscription s) =>
        Is(s, SubscriptionState.Canceled) || Is(s, SubscriptionState.Unpaid) || Is(s, SubscriptionState.TrialEnded);

    private async Task<Subscription> Reactivate(int id, CancellationToken ct)
    {
        var r = await Run(c => _client.SubscriptionStatus.ReactivateSubscription(
            new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, NoRetry, c), ct);
        return Require(r.Subscription, "subscription");
    }

    public Task<SubscriptionDto> Restart(ClaimsPrincipal principal, int id, CancellationToken ct) =>
        Serialized(id, async () =>
        {
            var s = await LoadOwned(principal, id, ct);
            if (!Is(s, SubscriptionState.Canceled))
                throw new BillingException(409, $"Only a cancelled subscription can be restarted (state is '{s.State?.Value}').");
            return await ToDto(await Reactivate(id, ct), true, ct);
        }, ct);

    public Task<SubscriptionDto> Switch(ClaimsPrincipal principal, int id, string? planHandle, CancellationToken ct) =>
        Serialized(id, async () =>
        {
            var s = await LoadOwned(principal, id, ct);
            await RequireOfferedPlan(planHandle, ct);
            if (s.Product?.Handle == planHandle && !Restartable(s) && !Is(s, SubscriptionState.OnHold))
                throw new BillingException(409, "The subscription is already on that plan.");
            if (Restartable(s)) s = await Reactivate(id, ct);
            else if (Is(s, SubscriptionState.OnHold))
            {
                var rr = await Run(c => _client.SubscriptionStatus.ResumeSubscription(
                    new ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, c), ct);
                s = Require(rr.Subscription, "subscription");
            }
            else if (!(Is(s, SubscriptionState.Active) || Is(s, SubscriptionState.Trialing)))
                throw new BillingException(409, $"A subscription in state '{s.State?.Value}' cannot be switched.");

            if (s.Product?.Handle == planHandle) return await ToDto(s, true, ct);
            var r = await Run(c => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = planHandle }
                }
            }, NoRetry, c), ct);
            var migrated = Require(r.Subscription, "subscription");
            if (migrated.Product?.Handle != planHandle)
                throw new BillingException(502, "The billing system did not switch the plan.");
            return await ToDto(migrated, true, ct);
        }, ct);

    // ---------- usage ----------

    public async Task<UsageResponse> Usage(ClaimsPrincipal principal, int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required as YYYY-MM-DD.");
        await LoadOwned(principal, id, ct);
        var comps = await Run(c => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: c), ct);
        var result = new List<UsageComponentDto>();
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var metered = comps.Select(x => x.Component)
            .Where(x => x?.ComponentId != null && x.Kind == ComponentKind.MeteredComponent).ToList();
        foreach (var comp in metered)
        {
            var componentId = comp!.ComponentId!.Value;
            decimal total = 0;
            for (var page = 1; ; page++)
            {
                if (page > 100) throw new BillingException(502, "Usage is too large to read completely.");
                var p = page;
                var batch = await Run(c => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = componentId,
                    SinceDate = since,
                    UntilDate = since.AddDays(1),
                    Page = p,
                    PerPage = PageSize
                }, cancellationToken: c), ct);
                foreach (var u in batch.Select(b => b.Usage).Where(u => u != null))
                {
                    if (u!.CreatedAt != null && DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                    if (u.Quantity != null && u.Quantity.TryGetInt(out var qi)) total += qi;
                    else if (u.Quantity != null && u.Quantity.TryGetString(out var qs) &&
                             decimal.TryParse(qs, NumberStyles.Any, CultureInfo.InvariantCulture, out var qd)) total += qd;
                }
                if (batch.Count < PageSize) break;
            }
            result.Add(new UsageComponentDto(componentId, comp.Name, comp.ComponentHandle, total));
        }
        return new UsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result.Sum(r => r.Quantity), result);
    }

    // ---------- staff ----------

    private static string Slug(string s) =>
        Regex.Replace(s.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    public async Task<PlanDto> CreatePlan(CreatePlanRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Name)) throw new BillingException(400, "name is required.");
        if (req.MonthlyPrice is null || req.MonthlyPrice <= 0) throw new BillingException(400, "monthlyPrice must be positive.");
        if (req.BrandId is null) throw new BillingException(400, "brandId is required.");
        var brand = await _brands.GetByIdAsync(req.BrandId.Value, ct)
            ?? throw new BillingException(400, $"Brand {req.BrandId} is not a brand of this shop.");
        var cents = (long)Math.Round(req.MonthlyPrice.Value * 100m, MidpointRounding.AwayFromZero);
        var familyHandle = BrandFamilyPrefix + brand.Id;
        await EnsureFamily(familyHandle, brand.Brand, ct);
        var name = req.Name.Trim();
        var handle = $"{Slug(name)}-{familyHandle}";
        var r = await Run(c => _client.Products.CreateProduct(new CreateProductRequest
        {
            ProductFamilyId = "handle:" + familyHandle,
            Body = new CreateOrUpdateProductRequest
            {
                Product = new CreateOrUpdateProduct
                {
                    Name = name,
                    Handle = handle,
                    Description = name,
                    PriceInCents = cents,
                    Interval = 1,
                    IntervalUnit = IntervalUnit.Month
                }
            }
        }, NoRetry, c), ct);
        return ToDto(Require(r.Product, "product"));
    }

    private async Task EnsureFamily(string handle, string name, CancellationToken ct)
    {
        var gate = Gates.GetOrAdd("family:" + handle, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (await FamilyExists(handle, ct)) return;
            try
            {
                await Run(c => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = name, Handle = handle }
                    }
                }, NoRetry, c), ct);
            }
            catch (BillingException)
            {
                if (!await FamilyExists(handle, ct)) throw;
            }
        }
        finally { gate.Release(); }
    }

    private async Task<bool> FamilyExists(string handle, CancellationToken ct)
    {
        var list = await Run(c => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: c), ct);
        return list.Any(f => f.ProductFamily?.Handle == handle);
    }

    public async Task<List<CurrencyPriceDto>> SetCurrencyPrice(int planId, CurrencyPriceRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Currency)) throw new BillingException(400, "currency is required.");
        if (req.Price is null || req.Price <= 0) throw new BillingException(400, "price must be positive.");
        var currency = req.Currency.Trim().ToUpperInvariant();
        var product = Require((await Run(c => _client.Products.ReadProduct(
            new ReadProductRequest { ProductId = planId }, cancellationToken: c), ct)).Product, "product");
        var pricePointId = product.DefaultProductPricePointId
            ?? throw new BillingException(409, "The plan has no default price point.");
        var site = Require((await Run(c => _client.Sites.ReadSite(cancellationToken: c), ct)).Site, "site");
        if (site.NonPrimaryCurrencies == null || !site.NonPrimaryCurrencies.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(400, $"Currency '{currency}' is not enabled for this shop.");

        var points = await Run(c => _client.ProductPricePoints.ListProductPricePoints(new ListProductPricePointsRequest
        {
            ProductId = planId, CurrencyPrices = true, PerPage = PageSize
        }, cancellationToken: c), ct);
        var existing = points.PricePoints.FirstOrDefault(p => p.Id == pricePointId)?.CurrencyPrices?
            .Where(cp => string.Equals(cp.Currency, currency, StringComparison.OrdinalIgnoreCase)).ToList()
            ?? new List<CurrencyPrice>();

        CurrencyPricesResponse r;
        if (existing.Count > 0)
        {
            r = await Run(c => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
            {
                ProductPricePointId = pricePointId,
                Body = new UpdateCurrencyPricesRequest
                {
                    CurrencyPrices = existing.Where(e => e.Id != null)
                        .Select(e => new UpdateCurrencyPrice { Id = e.Id!.Value, Price = (double)req.Price.Value }).ToList()
                }
            }, NoRetry, c), ct);
        }
        else
        {
            r = await Run(c => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = pricePointId,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = new[]
                    {
                        new CreateProductCurrencyPrice
                        {
                            Currency = currency, Price = (int)Math.Round(req.Price.Value), Role = CurrencyPriceRole.Baseline
                        }
                    }
                }
            }, NoRetry, c), ct);
        }
        return r.CurrencyPrices.Select(p => new CurrencyPriceDto(p.Currency, p.Price, p.FormattedPrice)).ToList();
    }

    public async Task<SubscriptionDto> SetNextBillingDate(int id, DateOnly? date, CancellationToken ct)
    {
        if (date is null) throw new BillingException(400, "date is required (YYYY-MM-DD).");
        if (date <= DateOnly.FromDateTime(DateTime.UtcNow)) throw new BillingException(400, "date must be in the future.");
        return await Serialized(id, async () =>
        {
            Subscription s;
            try
            {
                s = Require((await Run(c => _client.Subscriptions.ReadSubscription(
                    new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: c), ct)).Subscription, "subscription");
            }
            catch (BillingException ex) when (ex.StatusCode == 404) { throw new BillingException(404, "Subscription not found."); }
            if (!(Is(s, SubscriptionState.Active) || Is(s, SubscriptionState.Trialing) || Is(s, SubscriptionState.PastDue)))
                throw new BillingException(409, $"A subscription in state '{s.State?.Value}' is not billed, so it has no next billing date.");
            var at = new DateTimeOffset(date.Value.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
            var r = await Run(c => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
            }, NoRetry, c), ct);
            return await ToDto(Require(r.Subscription, "subscription"), false, ct);
        }, ct);
    }
}
