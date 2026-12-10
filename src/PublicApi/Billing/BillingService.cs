using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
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

/// <summary>An app-level refusal: carries the status and the reason given to the caller.</summary>
public class BillingException : Exception
{
    public int Status { get; }
    public BillingException(int status, string reason) : base(reason) { Status = status; }
}

public record PlanDto(int PlanId, string Handle, string Name, decimal MonthlyPrice, long PriceInCents,
    int? Interval, string? IntervalUnit, int BrandId, string Brand);

public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(int SubscriptionId, string? State, string? PlanHandle, string? PlanName, int? PlanId,
    bool Paid, string? PaidCheck, DateTimeOffset? NextBillingAt);

public record UsageEntryDto(long? UsageId, DateTimeOffset? CreatedAt, decimal Quantity, string? Memo);
public record ComponentUsageDto(int ComponentId, string? Name, string? Unit, IReadOnlyList<UsageEntryDto> Entries, decimal TotalQuantity);
public record UsageDto(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated, IReadOnlyList<int> TruncatedComponents);

public class BillingService
{
    private const string BRAND_FAMILY_PREFIX = "eshop-brand-";
    private const int PER_PAGE = 200;
    private static readonly SubscriptionState[] NotScheduledStates =
    {
        SubscriptionState.Canceled, SubscriptionState.Expired, SubscriptionState.OnHold, SubscriptionState.Paused,
        SubscriptionState.AwaitingSignup, SubscriptionState.Pending, SubscriptionState.FailedToCreate
    };
    private static readonly System.Collections.Generic.HashSet<SubscriptionState> NotScheduled = new(NotScheduledStates);
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(60);

    // Identical requests in flight share one Maxio write and the same result.
    private static readonly ConcurrentDictionary<string, Lazy<Task<object>>> InFlight = new();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IRepository<CatalogBrand> _brands;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, UserManager<ApplicationUser> userManager,
        IRepository<CatalogBrand> brands, ILogger<BillingService> logger)
    {
        _client = client;
        _userManager = userManager;
        _brands = brands;
        _logger = logger;
    }

    // ---------- error boundary ----------

    public async Task<T> Guard<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (BillingException) { throw; }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            var reason = Reason(ex);
            _logger.LogWarning("Maxio refused {Method} ({Status}): {Reason}", ex.Method, status, reason);
            if (ex is ResponseDeserializationException && status is >= 200 and < 300)
                throw new BillingException(502, "Billing system returned an unreadable response.");
            if (status is 401 or 403) throw new BillingException(503, "Billing system is misconfigured.");
            if (status == 429) throw new BillingException(503, "Billing system is busy, try again later.");
            if (status >= 500) throw new BillingException(502, "Billing system error.");
            throw new BillingException(status == 404 ? 404 : status == 422 ? 422 : 409, reason);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio timed out");
            throw new BillingException(503, "Billing system did not answer in time.");
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Maxio call failed");
            throw new BillingException(503, "Billing system is unavailable.");
        }
    }

    private static string Reason(ApiException ex)
    {
        string? msg = ex switch
        {
            ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? ListMsg(l) : null,
            ApiException<UpdateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? ListMsg(l) : null,
            ApiException<PauseSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? ListMsg(l) : null,
            ApiException<ResumeSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? ListMsg(l) : null,
            ApiException<ReactivateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? ListMsg(l) : null,
            ApiException<MigrateSubscriptionProductError> e => e.Error.TryGetErrorListResponse1(out var l) ? ListMsg(l) : null,
            ApiException<CreateProductError> e => e.Error.TryGetErrorListResponse1(out var l) ? ListMsg(l) : null,
            ApiException<CreateProductFamilyError> e => e.Error.TryGetErrorListResponse1(out var l) ? ListMsg(l) : null,
            ApiException<CancelSubscriptionError> e => e.Error.TryGetCancelSubscriptionErrorResponse(out var c)
                && c.TryGetErrorListResponse1(out var cl) ? ListMsg(cl) : null,
            ApiException<CreateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var m)
                && m.Errors != null ? string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}")) : null,
            ApiException<UpdateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var m)
                && m.Errors != null ? string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}")) : null,
            ApiException<RawError> e => SafeRaw(e.Error),
            _ => null
        };
        return string.IsNullOrWhiteSpace(msg) ? $"Billing system refused the request (HTTP {(int)ex.StatusCode})." : msg!;
    }

    private static string? ListMsg(ErrorListResponse1? l) => l == null ? null : string.Join("; ", l.Errors);

    private static string? SafeRaw(RawError r)
    {
        try { var s = r.ReadAsString(); return s.Length > 300 ? s[..300] : s; } catch { return null; }
    }

    /// <summary>Concurrent identical writes share one Maxio write; each caller gets the same result (or failure).</summary>
    public async Task<T> Coalesce<T>(string key, Func<CancellationToken, Task<T>> write) where T : class
    {
        var lazy = InFlight.GetOrAdd(key, k => new Lazy<Task<object>>(() => Task.Run(async () =>
        {
            using var cts = new CancellationTokenSource(WriteBudget); // write budget ignores caller aborts
            try { return (object)await write(cts.Token); }
            finally { InFlight.TryRemove(key, out _); }
        })));
        return (T)await lazy.Value;
    }

    // ---------- identity / ownership ----------

    public async Task<ApplicationUser> CurrentUserAsync(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name;
        var user = string.IsNullOrEmpty(name) ? null : await _userManager.FindByNameAsync(name);
        return user ?? throw new BillingException(401, "Unknown user.");
    }

    private async Task<Subscription> OwnedAsync(ClaimsPrincipal principal, int subscriptionId, CancellationToken ct)
    {
        var user = await CurrentUserAsync(principal);
        return await OwnedAsync(user, subscriptionId, ct);
    }

    private async Task<Subscription> OwnedAsync(ApplicationUser user, int subscriptionId, CancellationToken ct)
    {
        Subscription? sub = null;
        try
        {
            sub = (await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }
        if (sub?.Customer?.Reference == null || sub.Customer.Reference != user.Id)
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<Subscription> ReadAsync(int id, CancellationToken ct) =>
        (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription
        ?? throw new BillingException(502, "Billing system returned no subscription.");

    private static bool IsPaused(Subscription s) => s.State == SubscriptionState.OnHold || s.State == SubscriptionState.Paused;
    private static bool Ended(Subscription s) => s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired
        || s.State == SubscriptionState.FailedToCreate;

    // ---------- plans ----------

    private async Task<(List<Product> Products, bool Truncated)> ListProductsAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= 50; page++)
        {
            var batch = await _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PER_PAGE }, cancellationToken: ct);
            all.AddRange(batch.Select(b => b.Product!).Where(p => p != null));
            if (batch.Count < PER_PAGE) return (all, false);
        }
        return (all, true);
    }

    private static int? BrandIdOf(Product p)
    {
        var h = p.ProductFamily?.Handle;
        return h != null && h.StartsWith(BRAND_FAMILY_PREFIX) && int.TryParse(h[BRAND_FAMILY_PREFIX.Length..], out var id) ? id : null;
    }

    private async Task<(List<PlanDto> Plans, bool Truncated)> OfferedAsync(CancellationToken ct)
    {
        var brands = (await _brands.ListAsync(ct)).ToDictionary(b => b.Id, b => b.Brand);
        var (products, truncated) = await ListProductsAsync(ct);
        var plans = new List<PlanDto>();
        foreach (var p in products)
        {
            var bid = BrandIdOf(p);
            if (bid == null || !brands.TryGetValue(bid.Value, out var bname) || p.ArchivedAt != null || p.Id == null || p.Handle == null) continue;
            plans.Add(new PlanDto(p.Id.Value, p.Handle, p.Name ?? p.Handle, (p.PriceInCents ?? 0) / 100m, p.PriceInCents ?? 0,
                p.Interval, p.IntervalUnit?.ToString(), bid.Value, bname));
        }
        return (plans, truncated);
    }

    private async Task<PlanDto> RequireOfferedByHandleAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var (plans, truncated) = await OfferedAsync(ct);
        var plan = plans.FirstOrDefault(p => p.Handle == handle);
        if (plan == null)
            throw truncated ? new BillingException(503, "Plan catalog too large to verify.") : new BillingException(422, "Unknown plan handle.");
        return plan;
    }

    public Task<PlanListDto> ListPlans(CancellationToken ct) => Guard(async () =>
    {
        var (plans, truncated) = await OfferedAsync(ct);
        return new PlanListDto(plans, truncated);
    });

    // ---------- subscribe ----------

    public Task<SubscriptionDto> Subscribe(ClaimsPrincipal principal, string? planHandle, CancellationToken readCt) => Guard(async () =>
    {
        var user = await CurrentUserAsync(principal);
        var plan = await RequireOfferedByHandleAsync(planHandle, readCt);
        return await Coalesce($"sub:{user.Id}:{plan.Handle}", async ct =>
        {
            var customerId = await EnsureCustomerAsync(user, ct);
            // The provider may already hold the duplicate: return the live subscription on that plan.
            var existing = await FindLiveAsync(customerId, plan.Handle, ct);
            if (existing != null) return await ToDto(existing, ct);
            var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
            var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            try
            {
                var created = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method
                        }
                    }
                }, cancellationToken: ct);
                return await ToDto(created.Subscription!, ct);
            }
            catch (SdkConnectionException)
            {
                // outcome unknown: re-read by customer + product
                var found = await FindLiveAsync(customerId, plan.Handle, ct);
                if (found != null) return await ToDto(found, ct);
                throw;
            }
        });
    });

    private async Task<int> EnsureCustomerAsync(ApplicationUser user, CancellationToken ct)
    {
        try
        {
            var c = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = user.Id }, cancellationToken: ct);
            if (c.Customer?.Id != null) return c.Customer.Id.Value;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }
        var name = user.UserName ?? user.Email ?? "shopper";
        try
        {
            var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = name,
                        LastName = name,
                        Email = user.Email ?? user.UserName ?? "unknown@example.com",
                        Reference = user.Id
                    }
                }
            }, cancellationToken: ct);
            return created.Customer?.Id ?? throw new BillingException(502, "Billing system returned no customer.");
        }
        catch (Exception ex) when (ex is SdkConnectionException || ex is ApiException { StatusCode: HttpStatusCode.UnprocessableEntity })
        {
            // outcome unknown / duplicate reference: the customer may exist now
            var c = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = user.Id }, cancellationToken: ct);
            return c.Customer?.Id ?? throw new BillingException(502, "Billing system returned no customer.");
        }
    }

    private async Task<Subscription?> FindLiveAsync(int customerId, string planHandle, CancellationToken ct)
    {
        var subs = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return subs.Select(s => s.Subscription).FirstOrDefault(s => s != null && !Ended(s) && s.Product?.Handle == planHandle);
    }

    // ---------- read ----------

    public Task<SubscriptionDto> GetSubscription(ClaimsPrincipal principal, int id, CancellationToken ct) => Guard(async () =>
        await ToDto(await OwnedAsync(principal, id, ct), ct));

    private async Task<SubscriptionDto> ToDto(Subscription s, CancellationToken ct)
    {
        var (paid, check) = await ComputePaid(s, ct);
        return new SubscriptionDto(s.Id ?? 0, s.State?.ToString(), s.Product?.Handle, s.Product?.Name, s.Product?.Id, paid, check, s.NextAssessmentAt);
    }

    private async Task<(bool Paid, string? Check)> ComputePaid(Subscription s, CancellationToken ct)
    {
        if (s.BalanceInCents > 0) return (false, null);
        if (s.State == SubscriptionState.PastDue || s.State == SubscriptionState.Unpaid
            || s.State == SubscriptionState.SoftFailure || s.State == SubscriptionState.Suspended) return (false, null);
        if (s.Id == null) return (false, "incomplete");
        for (var page = 1; page <= 20; page++)
        {
            var resp = await _client.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = s.Id, Status = InvoiceStatus.Open, Page = page, PerPage = PER_PAGE
            }, cancellationToken: ct);
            foreach (var inv in resp.Invoices)
            {
                if (inv.DueAmount == null) return (false, "incomplete");
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var due) && due > 0) return (false, null);
            }
            if (resp.Invoices.Count < PER_PAGE) return (true, null);
        }
        return (false, "incomplete");
    }

    // ---------- pause / resume / cancel / restart ----------

    public Task<SubscriptionDto> Pause(ClaimsPrincipal principal, int id) => Transition(principal, $"pause:{id}", id,
        s =>
        {
            if (IsPaused(s)) throw new BillingException(409, "Subscription is already paused.");
            if (s.State != SubscriptionState.Active && s.State != SubscriptionState.Trialing)
                throw new BillingException(409, $"A subscription in state '{s.State}' cannot be paused.");
            if (s.NextAssessmentAt != null && s.NextAssessmentAt.Value - DateTimeOffset.UtcNow < TimeSpan.FromHours(24))
                throw new BillingException(409, "A subscription cannot be paused within 24 hours of its next billing date.");
        },
        ct => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
        IsPaused);

    public Task<SubscriptionDto> Resume(ClaimsPrincipal principal, int id) => Transition(principal, $"resume:{id}", id,
        s => { if (!IsPaused(s)) throw new BillingException(409, "Only a paused subscription can be resumed."); },
        ct => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
        s => !IsPaused(s));

    public Task<SubscriptionDto> Cancel(ClaimsPrincipal principal, int id) => Transition(principal, $"cancel:{id}", id,
        s => { if (s.State == SubscriptionState.Canceled) throw new BillingException(409, "Subscription is already canceled."); },
        ct => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
        s => s.State == SubscriptionState.Canceled);

    public Task<SubscriptionDto> Restart(ClaimsPrincipal principal, int id) => Transition(principal, $"restart:{id}", id,
        s => { if (s.State != SubscriptionState.Canceled) throw new BillingException(409, "Only a canceled subscription can be restarted."); },
        ct => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: ct),
        s => s.State != SubscriptionState.Canceled);

    private Task<SubscriptionDto> Transition(ClaimsPrincipal principal, string key, int id, Action<Subscription> precondition,
        Func<CancellationToken, Task<SubscriptionResponse>> call, Func<Subscription, bool> reached) => Guard(async () =>
    {
        var user = await CurrentUserAsync(principal);
        using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        precondition(await OwnedAsync(user, id, readCts.Token));
        return await Coalesce(key, async ct =>
        {
            Subscription result;
            try { result = (await call(ct)).Subscription!; }
            catch (Exception ex) when (ex is SdkConnectionException || ex is ApiException { StatusCode: HttpStatusCode.UnprocessableEntity })
            {
                // unknown outcome / race: settle by re-reading the state
                var current = await ReadAsync(id, ct);
                if (!reached(current)) throw;
                result = current;
            }
            return await ToDto(result, ct);
        });
    });

    // ---------- switch ----------

    public Task<SubscriptionDto> Switch(ClaimsPrincipal principal, int id, string? planHandle) => Guard(async () =>
    {
        var user = await CurrentUserAsync(principal);
        using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var sub = await OwnedAsync(user, id, readCts.Token);
        var plan = await RequireOfferedByHandleAsync(planHandle, readCts.Token);
        if (sub.Product?.Handle == plan.Handle) throw new BillingException(409, "Subscription is already on this plan.");
        return await Coalesce($"switch:{id}:{plan.Handle}", async ct =>
        {
            try
            {
                if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing)
                    await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                        }
                    }, cancellationToken: ct);
                else
                    await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
                    }, cancellationToken: ct);
            }
            catch (SdkConnectionException)
            {
                if ((await ReadAsync(id, ct)).Product?.Handle != plan.Handle) throw;
            }
            var after = await ReadAsync(id, ct);
            if (after.Product?.Handle != plan.Handle)
                throw new BillingException(409, "The billing system did not switch the subscription to the requested plan.");
            return await ToDto(after, ct);
        });
    });

    // ---------- usage ----------

    public Task<UsageDto> Usage(ClaimsPrincipal principal, int id, string? date, CancellationToken ct) => Guard(async () =>
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be YYYY-MM-DD.");
        await OwnedAsync(principal, id, ct);
        var comps = await _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct);
        var result = new List<ComponentUsageDto>();
        var truncated = new List<int>();
        var since = new DateTimeOffset(day.AddDays(-1), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2), TimeSpan.Zero);
        foreach (var c in comps.Select(x => x.Component).Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent))
        {
            var entries = new List<UsageEntryDto>();
            var done = false;
            for (var page = 1; page <= 100 && !done; page++)
            {
                var batch = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = c!.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PER_PAGE
                }, cancellationToken: ct);
                foreach (var u in batch.Select(b => b.Usage).Where(u => u?.CreatedAt != null && u.CreatedAt.Value.Date == day.Date))
                    entries.Add(new UsageEntryDto(u!.Id, u.CreatedAt, QuantityOf(u.Quantity), u.Memo));
                if (batch.Count < PER_PAGE) done = true;
            }
            if (!done) truncated.Add(c!.ComponentId!.Value);
            result.Add(new ComponentUsageDto(c!.ComponentId!.Value, c.Name, c.UnitName, entries, entries.Sum(e => e.Quantity)));
        }
        return new UsageDto(id, day.ToString("yyyy-MM-dd"), result, truncated.Count > 0, truncated);
    });

    private static decimal QuantityOf(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---------- admin: plans ----------

    private static string PlanHandleFor(int brandId, string name)
    {
        var slug = new string(name.Trim().ToLowerInvariant().Select(ch => char.IsAsciiLetterOrDigit(ch) ? ch : '-').ToArray()).Trim('-');
        if (slug.Length > 40) slug = slug[..40];
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{brandId}:{name.Trim().ToLowerInvariant()}")))[..6].ToLowerInvariant();
        return $"eshop-{brandId}-{slug}-{hash}";
    }

    public Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, int? brandId, CancellationToken readCt) => Guard(async () =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (monthlyPrice == null || monthlyPrice < 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
            throw new BillingException(400, "monthlyPrice must be a non-negative amount with at most 2 decimals.");
        if (brandId == null) throw new BillingException(400, "brandId is required.");
        var brand = await _brands.GetByIdAsync(brandId.Value, readCt);
        if (brand == null) throw new BillingException(422, "brandId is not a brand in the catalog.");
        var cents = (long)(monthlyPrice.Value * 100m);
        return await Coalesce($"plan:{brand.Id}:{name.Trim().ToLowerInvariant()}", async ct =>
        {
            var familyHandle = BRAND_FAMILY_PREFIX + brand.Id;
            var families = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct);
            if (!families.Any(f => f.ProductFamily?.Handle == familyHandle))
            {
                try
                {
                    await _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest
                        {
                            ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = familyHandle }
                        }
                    }, cancellationToken: ct);
                }
                catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity) { /* already exists */ }
            }
            Product? p;
            try
            {
                p = (await _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = "handle:" + familyHandle,
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Description = name.Trim(),
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false,
                            Handle = PlanHandleFor(brand.Id, name)
                        }
                    }
                }, cancellationToken: ct)).Product;
            }
            catch (Exception ex) when (ex is SdkConnectionException || ex is ApiException { StatusCode: HttpStatusCode.UnprocessableEntity })
            {
                // unknown outcome, or the provider already holds this plan: re-read it by its handle
                var (products, _) = await ListProductsAsync(ct);
                p = products.FirstOrDefault(x => x.Handle == PlanHandleFor(brand.Id, name) && x.ProductFamily?.Handle == familyHandle);
                if (p == null) throw;
            }
            if (p?.Id == null || p.Handle == null) throw new BillingException(502, "Billing system returned no product.");
            return new PlanDto(p.Id.Value, p.Handle, p.Name ?? name, (p.PriceInCents ?? cents) / 100m, p.PriceInCents ?? cents,
                p.Interval, p.IntervalUnit?.ToString(), brand.Id, brand.Brand);
        });
    });

    public Task<object> AddCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken readCt) => Guard(async () =>
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "currency is required.");
        if (price == null || price < 0) throw new BillingException(400, "price must be a non-negative amount.");
        if (price != decimal.Truncate(price.Value))
            throw new BillingException(422, "price must be a whole number of the currency's unit.");
        var code = currency.Trim().ToUpperInvariant();
        var (plans, truncated) = await OfferedAsync(readCt);
        if (!plans.Any(p => p.PlanId == planId))
            throw truncated ? new BillingException(503, "Plan catalog too large to verify.") : new BillingException(404, "Plan not found.");
        var site = (await _client.Sites.ReadSite(cancellationToken: readCt)).Site;
        if (site?.NonPrimaryCurrencies == null || !site.NonPrimaryCurrencies.Contains(code) || code == site.Currency)
            throw new BillingException(422, "Currency is not enabled for pricing on the billing site.");
        var product = (await _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: readCt)).Product;
        var ppId = product?.DefaultProductPricePointId ?? throw new BillingException(422, "Plan has no default price point.");
        return await Coalesce<object>($"curr:{planId}:{code}", async ct =>
        {
            var pp = (await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = planId, PricePointId = ppId, CurrencyPrices = true
            }, cancellationToken: ct)).PricePoint;
            if (pp?.Type == PricePointType.Custom) throw new BillingException(422, "Custom price points cannot be priced in another currency.");
            if (pp?.TrialPriceInCents > 0 || pp?.InitialChargeInCents > 0)
                throw new BillingException(422, "Plan has a trial or initial price; it cannot be priced from this endpoint.");
            var existing = pp?.CurrencyPrices?.FirstOrDefault(c => c.Currency == code);
            CurrencyPricesResponse resp;
            if (existing?.Id != null)
                resp = await _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = ppId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = existing.Id.Value, Price = (double)price.Value } }
                    }
                }, cancellationToken: ct);
            else
                resp = await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = ppId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new[] { new CreateProductCurrencyPrice { Currency = code, Price = (int)price.Value, Role = CurrencyPriceRole.Baseline } }
                    }
                }, cancellationToken: ct);
            return (object)new
            {
                planId,
                currencyPrices = resp.CurrencyPrices.Select(c => new { c.Currency, c.Price, c.FormattedPrice }).ToList()
            };
        });
    });

    // ---------- admin: next billing date ----------

    public Task<SubscriptionDto> SetNextBillingDate(int id, string? date, CancellationToken readCt) => Guard(async () =>
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be YYYY-MM-DD.");
        Subscription sub;
        try { sub = await ReadAsync(id, readCt); }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { throw new BillingException(404, "Subscription not found."); }
        if (sub.NextAssessmentAt == null) throw new BillingException(409, "Subscription has no next billing date to move.");
        if (sub.State == null || NotScheduled.Contains(sub.State))
            throw new BillingException(409, $"A subscription in state '{sub.State}' is not billed on a schedule.");
        var current = sub.NextAssessmentAt.Value;
        var today = DateTimeOffset.UtcNow.ToOffset(current.Offset).Date;
        if (day.Date <= today) throw new BillingException(422, "date must be in the future.");
        var target = new DateTimeOffset(day.Date + current.TimeOfDay, current.Offset);
        return await Coalesce($"nbd:{id}:{date}", async ct =>
        {
            try
            {
                await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
                }, cancellationToken: ct);
            }
            catch (SdkConnectionException) { /* settled by the re-read below */ }
            var after = await ReadAsync(id, ct);
            if (after.NextAssessmentAt?.Date != day.Date && after.CurrentPeriodEndsAt?.Date != day.Date)
                throw new BillingException(409, "The billing system did not apply the requested date.");
            return await ToDto(after, ct);
        });
    });
}
