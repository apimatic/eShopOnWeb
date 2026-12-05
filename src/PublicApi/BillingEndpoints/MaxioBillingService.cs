using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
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
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// All Maxio calls of the billing endpoints. Maxio is the system of record: nothing about a subscription is stored locally.
/// Ownership: the Maxio customer's <c>reference</c> is the caller's JWT user name.
/// </summary>
public class MaxioBillingService
{
    /// <summary>Total time one HTTP request may spend on Maxio calls.</summary>
    public static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(30);

    private const int PageSize = 200;
    private const int MaxProductPages = 50;
    private const int MaxInvoicePages = 10;
    private const int MaxUsagePages = 10;

    // In-flight claims (claim -> SDK call -> release). Process-local; Maxio's own state check backs it up across processes.
    private static readonly ConcurrentDictionary<string, DateTime> Claims = new();
    private static readonly TimeSpan ClaimExpiry = TimeSpan.FromMinutes(2);

    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, UserManager<ApplicationUser> userManager,
        ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _userManager = userManager;
        _logger = logger;
    }

    // ---------------------------------------------------------------- error boundary

    private static string Js(object o) => System.Text.Json.JsonSerializer.Serialize(o);

    private static string? ListMsg(ErrorListResponse1? l) => l == null ? null : string.Join("; ", l.Errors);

    private async Task<T> Call<T, TErr>(Func<Task<T>> call, Func<TErr, string?>? describe = null,
        Func<Task<T?>>? settle = null) where TErr : class
    {
        try
        {
            return await call();
        }
        catch (ApiException<TErr> ex)
        {
            string? reason = null;
            try
            {
                reason = describe?.Invoke(ex.Error);
                if (string.IsNullOrWhiteSpace(reason))
                {
                    if (ex.Error is RawError raw) reason = raw.ReadAsString();
                    else if (ex.Error is ApiError ae && ae.TryGetRawError(out var r2)) reason = r2.ReadAsString();
                }
            }
            catch (Exception) { /* unreadable detail: keep the status only */ }
            throw Translate((int)ex.StatusCode, reason);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogWarning(ex, "Maxio returned an unreadable body (HTTP {Status})", (int)ex.StatusCode);
            if ((int)ex.StatusCode is >= 200 and < 300 && settle != null)
            {
                var settled = await settle();
                if (settled != null) return settled;
            }
            throw new BillingException(502, "The billing system returned a response that could not be processed.");
        }
        catch (ApiException ex)
        {
            throw Translate((int)ex.StatusCode, null);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio unreachable or timed out");
            if (settle != null)
            {
                T? settled = default;
                try { settled = await settle(); } catch (Exception) { /* outcome stays unknown */ }
                if (settled != null) return settled;
            }
            var timedOut = ex is SdkTimeoutException;
            throw new BillingException(timedOut ? 504 : 503,
                settle != null
                    ? "The billing system did not answer; the outcome of the request is unknown, check the subscription before retrying."
                    : "The billing system did not answer in time.");
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are not usable");
            throw new BillingException(502, "The billing system is unavailable.");
        }
    }

    private BillingException Translate(int status, string? reason)
    {
        _logger.LogWarning("Maxio refused a call: HTTP {Status} {Reason}", status, reason);
        if (status is 401 or 403 or 429 || status >= 500)
            return new BillingException(502, "The billing system is unavailable.");
        if (status == 404)
            return new BillingException(404, string.IsNullOrWhiteSpace(reason) ? "Not found in the billing system." : Trim(reason));
        return new BillingException(422, string.IsNullOrWhiteSpace(reason) ? $"The billing system refused the request (HTTP {status})." : Trim(reason));
    }

    private static string Trim(string s) => s.Length > 400 ? s[..400] : s;

    private static bool TryClaim(string key)
    {
        var now = DateTime.UtcNow;
        foreach (var stale in Claims.Where(c => now - c.Value > ClaimExpiry).Select(c => c.Key).ToList())
            Claims.TryRemove(stale, out _);
        return Claims.TryAdd(key, now);
    }

    private static void Release(string key) => Claims.TryRemove(key, out _);

    // ---------------------------------------------------------------- plans

    private static bool IsOffered(Product p) =>
        p.ArchivedAt == null && p.RequireCreditCard != true && !string.IsNullOrEmpty(p.Handle);

    private static PlanDto ToPlan(Product p, string? currency) => new()
    {
        Id = p.Id ?? 0,
        Handle = p.Handle ?? "",
        Name = p.Name ?? "",
        MonthlyPrice = (p.PriceInCents ?? 0) / 100m,
        Currency = currency,
        Brand = p.ProductFamily?.Name
    };

    private async Task<string?> SiteCurrency(CancellationToken ct)
    {
        var site = await Call<SiteResponse, RawError>(() => _client.Sites.ReadSite(cancellationToken: ct));
        return site.Site?.Currency;
    }

    private async Task<List<Product>> OfferedProducts(CancellationToken ct)
    {
        var result = new List<Product>();
        for (var page = 1; page <= MaxProductPages; page++)
        {
            var p = page;
            var batch = await Call<IReadOnlyList<ProductResponse>, RawError>(() =>
                _client.Products.ListProducts(new ListProductsRequest { Page = p, PerPage = PageSize }, cancellationToken: ct));
            result.AddRange(batch.Where(b => b.Product != null).Select(b => b.Product!).Where(IsOffered));
            if (batch.Count < PageSize) return result;
        }
        throw new BillingException(422, "There are more plans than can be listed.");
    }

    public async Task<List<PlanDto>> ListPlans(CancellationToken ct)
    {
        var currency = await SiteCurrency(ct);
        return (await OfferedProducts(ct)).Select(p => ToPlan(p, currency)).ToList();
    }

    private async Task<Product> OfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "planHandle is required.");
        var plan = (await OfferedProducts(ct)).FirstOrDefault(p =>
            string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        return plan ?? throw new BillingException(422, $"'{handle}' is not a plan that can be subscribed to.");
    }

    // ---------------------------------------------------------------- customers & ownership

    private async Task<int> FindOrCreateCustomer(string username, CancellationToken ct)
    {
        try
        {
            var existing = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = username }, cancellationToken: ct);
            if (existing.Customer?.Id is int id) return id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // no customer yet: create below
        }
        catch (ResponseDeserializationException)
        {
            throw new BillingException(502, "The billing system returned a response that could not be processed.");
        }
        catch (ApiException ex)
        {
            throw Translate((int)ex.StatusCode, null);
        }
        catch (SdkConnectionException ex)
        {
            throw new BillingException(ex is SdkTimeoutException ? 504 : 503, "The billing system did not answer in time.");
        }
        catch (AuthSchemeException)
        {
            throw new BillingException(502, "The billing system is unavailable.");
        }

        var user = await _userManager.FindByNameAsync(username);
        var email = username.Contains('@') ? username : user?.Email;
        if (string.IsNullOrWhiteSpace(email))
            throw new BillingException(422, "The signed-in account has no email address to bill.");
        var local = email.Split('@')[0];
        var created = await Call<CustomerResponse, CreateCustomerError>(
            () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = local,
                        LastName = "Shopper",
                        Email = email,
                        Reference = username
                    }
                }
            }, NoRetry, ct),
            e => e.TryGetCustomerErrorResponse1(out var c) ? Js(c) : null,
            settle: async () => await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = username }, cancellationToken: ct));
        return created.Customer?.Id ?? throw new BillingException(502, "The billing system returned no customer.");
    }

    private async Task<Subscription> ReadSub(int id, CancellationToken ct)
    {
        var r = await Call<SubscriptionResponse, RawError>(() =>
            _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
    }

    /// <summary>Reads the subscription and requires it to belong to the caller; anything else is a 404.</summary>
    private async Task<Subscription> Owned(string username, int id, CancellationToken ct)
    {
        Subscription sub;
        try { sub = await ReadSub(id, ct); }
        catch (BillingException e) when (e.StatusCode == 404) { throw NotYours(); }
        if (!string.Equals(sub.Customer?.Reference, username, StringComparison.OrdinalIgnoreCase))
            throw NotYours();
        return sub;
    }

    private static BillingException NotYours() => new(404, "Subscription not found.");

    // ---------------------------------------------------------------- subscriptions

    private async Task<SubscriptionDto> ToDto(Subscription s, CancellationToken ct)
    {
        var due = (s.BalanceInCents ?? 0) / 100m;
        var openDue = false;
        decimal invoiceDue = 0;
        if (s.Id is int id)
        {
            for (var page = 1; ; page++)
            {
                if (page > MaxInvoicePages)
                    throw new BillingException(422, "Whether this subscription is paid could not be determined.");
                var p = page;
                var invoices = await Call<ListInvoicesResponse, RawError>(() => _client.Invoices.ListInvoices(
                    new ListInvoicesRequest { SubscriptionId = id, Status = InvoiceStatus.Open, Page = p, PerPage = PageSize },
                    cancellationToken: ct));
                foreach (var inv in invoices.Invoices)
                {
                    if (decimal.TryParse(inv.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var d) && d > 0)
                    {
                        openDue = true;
                        invoiceDue += d;
                    }
                }
                if (openDue || invoices.Invoices.Count < PageSize) break;
            }
        }
        return new SubscriptionDto
        {
            Id = s.Id ?? 0,
            State = s.State?.Value,
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            Paid = (s.BalanceInCents ?? 0) == 0 && !openDue,
            BalanceDue = Math.Max(Math.Max(due, 0), invoiceDue),
            NextBillingDate = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
            CanceledAt = s.CanceledAt
        };
    }

    public async Task<SubscriptionDto> Subscribe(string username, string? planHandle, CancellationToken ct)
    {
        var plan = await OfferedPlan(planHandle, ct);
        var key = $"sub:{username.ToLowerInvariant()}:{plan.Handle!.ToLowerInvariant()}";
        if (!TryClaim(key))
            throw new BillingException(409, "A subscription request for this plan is already in progress.");
        try
        {
            var customerId = await FindOrCreateCustomer(username, ct);

            var existing = await Call<IReadOnlyList<SubscriptionResponse>, RawError>(() =>
                _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                    cancellationToken: ct));
            if (existing.Any(e => e.Subscription is { } x &&
                                  string.Equals(x.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase) &&
                                  x.State != SubscriptionState.Canceled))
                throw new BillingException(409, "You already have a subscription to this plan.");

            var site = await Call<SiteResponse, RawError>(() => _client.Sites.ReadSite(cancellationToken: ct));
            var collection = site.Site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            var started = DateTimeOffset.UtcNow.AddMinutes(-1);

            var created = await Call<SubscriptionResponse, CreateSubscriptionError>(
                () => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = collection
                        }
                    }
                }, NoRetry, ct),
                e => e.TryGetErrorListResponse1(out var l) ? ListMsg(l) : null,
                settle: async () =>
                {
                    var after = await _client.Customers.ListCustomerSubscriptions(
                        new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
                    return after.FirstOrDefault(a => a.Subscription is { } x &&
                        string.Equals(x.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase) &&
                        x.State != SubscriptionState.Canceled && x.CreatedAt >= started);
                });
            return await ToDto(created.Subscription ?? throw new BillingException(502, "No subscription returned."), ct);
        }
        finally
        {
            Release(key);
        }
    }

    public async Task<SubscriptionDto> Get(string username, int id, CancellationToken ct) =>
        await ToDto(await Owned(username, id, ct), ct);

    private Func<Task<SubscriptionResponse?>> SettleState(int id, SubscriptionState want, CancellationToken ct) =>
        async () =>
        {
            var r = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
            return r.Subscription?.State == want ? r : null;
        };

    public async Task<SubscriptionDto> Pause(string username, int id, CancellationToken ct)
    {
        var s = await Owned(username, id, ct);
        if (s.State != SubscriptionState.Active && s.State != SubscriptionState.Trialing)
            throw new BillingException(409, $"A subscription that is '{s.State?.Value}' cannot be paused; only active or trialing ones can.");
        if (s.NextAssessmentAt is { } next && next - DateTimeOffset.UtcNow < TimeSpan.FromHours(24))
            throw new BillingException(409, "A subscription cannot be paused within 24 hours of its next billing.");
        var r = await Call<SubscriptionResponse, PauseSubscriptionError>(
            () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, ct),
            e => e.TryGetErrorListResponse1(out var l) ? ListMsg(l) : null,
            SettleState(id, SubscriptionState.OnHold, ct));
        return await ToDto(r.Subscription ?? await ReadSub(id, ct), ct);
    }

    public async Task<SubscriptionDto> Resume(string username, int id, CancellationToken ct)
    {
        var s = await Owned(username, id, ct);
        if (s.State != SubscriptionState.OnHold)
            throw new BillingException(409, $"Only a paused subscription can be resumed; this one is '{s.State?.Value}'.");
        var r = await Call<SubscriptionResponse, ResumeSubscriptionError>(
            () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, ct),
            e => e.TryGetErrorListResponse1(out var l) ? ListMsg(l) : null,
            async () =>
            {
                var x = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
                return x.Subscription?.State != SubscriptionState.OnHold ? x : null;
            });
        return await ToDto(r.Subscription ?? await ReadSub(id, ct), ct);
    }

    public async Task<SubscriptionDto> Cancel(string username, int id, CancellationToken ct)
    {
        var s = await Owned(username, id, ct);
        if (s.State == SubscriptionState.Canceled)
            throw new BillingException(409, "The subscription is already cancelled.");
        var r = await Call<SubscriptionResponse, CancelSubscriptionError>(
            () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, NoRetry, ct),
            e => e.TryGetCancelSubscriptionErrorResponse(out var c) ? Js(c) : null,
            SettleState(id, SubscriptionState.Canceled, ct));
        return await ToDto(r.Subscription ?? await ReadSub(id, ct), ct);
    }

    public async Task<SubscriptionDto> Restart(string username, int id, CancellationToken ct)
    {
        var s = await Owned(username, id, ct);
        if (s.State != SubscriptionState.Canceled)
            throw new BillingException(409, $"Only a cancelled subscription can be restarted; this one is '{s.State?.Value}'.");
        var r = await Call<SubscriptionResponse, ReactivateSubscriptionError>(
            () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, NoRetry, ct),
            e => e.TryGetErrorListResponse1(out var l) ? ListMsg(l) : null,
            async () =>
            {
                var x = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
                return x.Subscription?.State != SubscriptionState.Canceled ? x : null;
            });
        return await ToDto(r.Subscription ?? await ReadSub(id, ct), ct);
    }

    public async Task<SubscriptionDto> Switch(string username, int id, string? planHandle, CancellationToken ct)
    {
        var plan = await OfferedPlan(planHandle, ct);
        var s = await Owned(username, id, ct);
        if (string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(409, "The subscription is already on this plan.");

        Func<Task<SubscriptionResponse?>> settle = async () =>
        {
            var x = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
            return string.Equals(x.Subscription?.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase) ? x : null;
        };

        if (s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing)
        {
            await Call<SubscriptionResponse, MigrateSubscriptionProductError>(
                () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = true }
                    }
                }, NoRetry, ct),
                e => e.TryGetErrorListResponse1(out var l) ? ListMsg(l) : null, settle);
        }
        else
        {
            await Call<SubscriptionResponse, UpdateSubscriptionError>(
                () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest
                    {
                        Subscription = new UpdateSubscription { ProductHandle = plan.Handle, ProductChangeDelayed = false }
                    }
                }, NoRetry, ct),
                e => e.TryGetErrorListResponse1(out var l) ? ListMsg(l) : null, settle);
        }

        // Never answer 200 unless the subscription really is on the new plan.
        var after = await ReadSub(id, ct);
        if (!string.Equals(after.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(409, "The billing system did not move the subscription to the new plan.");
        return await ToDto(after, ct);
    }

    // ---------------------------------------------------------------- usage

    public async Task<UsageDto> Usage(string username, int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required in the form YYYY-MM-DD.");
        await Owned(username, id, ct);

        var components = await Call<IReadOnlyList<SubscriptionComponentResponse>, RawError>(() =>
            _client.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        var metered = components.Where(c => c.Component?.ComponentId != null && c.Component.Kind == ComponentKind.MeteredComponent)
            .Select(c => c.Component!).ToList();

        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        var result = new UsageDto { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        foreach (var comp in metered)
        {
            decimal qty = 0;
            var cid = comp.ComponentId!.Value;
            for (var page = 1; ; page++)
            {
                if (page > MaxUsagePages)
                    throw new BillingException(422, "Usage for that day is more than can be returned.");
                var p = page;
                var batch = await Call<IReadOnlyList<UsageResponse>, RawError>(() => _client.SubscriptionComponents.ListUsages(
                    new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = cid,
                        SinceDate = since,
                        UntilDate = until,
                        Page = p,
                        PerPage = PageSize
                    }, cancellationToken: ct));
                foreach (var u in batch.Select(b => b.Usage).Where(u => u?.CreatedAt != null))
                {
                    if (DateOnly.FromDateTime(u!.CreatedAt!.Value.DateTime) != day) continue;
                    qty += QuantityOf(u);
                }
                if (batch.Count < PageSize) break;
            }
            result.Components.Add(new UsageComponentDto { ComponentId = cid, Name = comp.Name, UnitName = comp.UnitName, Quantity = qty });
        }
        result.TotalQuantity = result.Components.Sum(c => c.Quantity);
        return result;
    }

    private static decimal QuantityOf(Usage u)
    {
        if (u.Quantity == null) return 0;
        if (u.Quantity.TryGetInt(out var i)) return i;
        if (u.Quantity.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---------------------------------------------------------------- staff: plans

    public async Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, string? brand,
        IReadOnlyList<(int Id, string Name)> catalogBrands, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (monthlyPrice is null or <= 0) throw new BillingException(400, "monthlyPrice must be greater than zero.");
        if (decimal.Round(monthlyPrice.Value, 2) != monthlyPrice.Value)
            throw new BillingException(400, "monthlyPrice can have at most two decimals.");
        if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "brand is required.");
        var match = catalogBrands.Where(b => string.Equals(b.Name, brand.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        if (match.Count == 0) throw new BillingException(422, $"'{brand}' is not one of the brands in the catalog.");
        var (brandId, brandName) = match[0];

        var handle = Slug(name);
        if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");
        var key = $"plan:{handle}";
        if (!TryClaim(key)) throw new BillingException(409, "This plan is already being created.");
        try
        {
            var familyHandle = $"brand-{brandId}";
            await EnsureFamily(familyHandle, brandName, ct);

            var cents = (long)decimal.Round(monthlyPrice.Value * 100, 0);
            var created = await Call<ProductResponse, CreateProductError>(
                () => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = $"handle:{familyHandle}",
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Description = name.Trim(),
                            Handle = handle,
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false
                        }
                    }
                }, NoRetry, ct),
                e => e.TryGetErrorListResponse1(out var l) ? ListMsg(l) : null);
            var p = created.Product ?? throw new BillingException(502, "The billing system returned no plan.");
            return ToPlan(p, await SiteCurrency(ct));
        }
        finally
        {
            Release(key);
        }
    }

    private async Task EnsureFamily(string handle, string name, CancellationToken ct)
    {
        var families = await Call<IReadOnlyList<ProductFamilyResponse>, RawError>(() =>
            _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
        if (families.Any(f => string.Equals(f.ProductFamily?.Handle, handle, StringComparison.OrdinalIgnoreCase))) return;
        await Call<ProductFamilyResponse, CreateProductFamilyError>(
            () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = name, Handle = handle } }
            }, NoRetry, ct),
            e => e.TryGetErrorListResponse1(out var l) ? ListMsg(l) : null,
            settle: async () =>
            {
                var again = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct);
                return again.FirstOrDefault(f => string.Equals(f.ProductFamily?.Handle, handle, StringComparison.OrdinalIgnoreCase));
            });
    }

    private static string Slug(string name)
    {
        var chars = name.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) && c < 128 ? c : '-').ToArray();
        return string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    public async Task<object> SetCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "currency is required.");
        if (price is null or <= 0) throw new BillingException(400, "price must be greater than zero.");
        var code = currency.Trim().ToUpperInvariant();

        var product = (await Call<ProductResponse, RawError>(() =>
            _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: ct))).Product;
        if (product?.DefaultProductPricePointId is not int pricePointId)
            throw new BillingException(404, "Plan not found.");

        var site = (await Call<SiteResponse, RawError>(() => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        if (string.Equals(site?.Currency, code, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"'{code}' is the site's own currency; only other currencies can be priced here.");
        // Whether the site can price in this currency is Maxio's call: its refusal is relayed below.

        var key = $"cur:{planId}:{code}";
        if (!TryClaim(key)) throw new BillingException(409, "A price for this currency is already being set.");
        try
        {
            var current = await ReadCurrencyPrices(planId, pricePointId, ct);
            var existing = current.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
            if (existing?.Id is int existingId)
            {
                await UpdatePrice(pricePointId, existingId, price.Value, ct);
            }
            else
            {
                var whole = (int)decimal.Round(price.Value, 0, MidpointRounding.AwayFromZero);
                var created = await Call<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                    () => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = new[]
                            {
                                new CreateProductCurrencyPrice { Currency = code, Price = whole, Role = CurrencyPriceRole.Baseline }
                            }
                        }
                    }, NoRetry, ct),
                    e => e.TryGetErrorArrayMapResponse1(out var m) ? Js(m) : null);
                var made = created.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
                // The create operation takes whole units only; a fractional price is set exactly with an update.
                if (whole != price.Value && made?.Id is int madeId)
                    await UpdatePrice(pricePointId, madeId, price.Value, ct);
            }

            var final = (await ReadCurrencyPrices(planId, pricePointId, ct))
                .FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
            return new { planId, currency = code, price = final?.Price ?? (double)price.Value };
        }
        finally
        {
            Release(key);
        }
    }

    private async Task UpdatePrice(int pricePointId, int currencyPriceId, decimal price, CancellationToken ct)
    {
        await Call<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
            () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
            {
                ProductPricePointId = pricePointId,
                Body = new UpdateCurrencyPricesRequest
                {
                    CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = currencyPriceId, Price = (double)price } }
                }
            }, cancellationToken: ct),
            e => e.TryGetErrorArrayMapResponse1(out var m) ? Js(m) : null);
    }

    private async Task<IReadOnlyList<CurrencyPrice>> ReadCurrencyPrices(int productId, int pricePointId, CancellationToken ct)
    {
        var r = await Call<ProductPricePointResponse, RawError>(() => _client.ProductPricePoints.ReadProductPricePoint(
            new ReadProductPricePointRequest { ProductId = productId, PricePointId = pricePointId, CurrencyPrices = true },
            cancellationToken: ct));
        return r.PricePoint.CurrencyPrices ?? new List<CurrencyPrice>();
    }

    // ---------------------------------------------------------------- staff: next billing date

    public async Task<SubscriptionDto> SetNextBillingDate(int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "nextBillingDate is required in the form YYYY-MM-DD.");
        if (day <= DateOnly.FromDateTime(DateTime.UtcNow))
            throw new BillingException(400, "nextBillingDate must be in the future.");
        var s = await ReadSub(id, ct);
        if (s.State != SubscriptionState.Active && s.State != SubscriptionState.Trialing)
            throw new BillingException(409, $"A subscription that is '{s.State?.Value}' is not billed; its next billing date cannot be set.");
        if (!string.IsNullOrEmpty(s.SnapDay))
            throw new BillingException(409, "This subscription is calendar-billed; its billing date cannot be set directly.");

        // Noon in the site's own offset (taken from the subscription's timestamps) so the date cannot roll over.
        var offset = s.CreatedAt?.Offset ?? s.NextAssessmentAt?.Offset ?? TimeSpan.Zero;
        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
        await Call<SubscriptionResponse, UpdateSubscriptionError>(
            () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
            }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? ListMsg(l) : null);
        return await ToDto(await ReadSub(id, ct), ct);
    }
}
