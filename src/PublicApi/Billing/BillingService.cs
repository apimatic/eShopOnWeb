using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio. The app refuses only malformed input and subscriptions the caller
/// does not own; everything else is judged by Maxio and its refusal is returned as the caller's 4xx.
/// </summary>
public class BillingService
{
    private const int PerPage = 200;
    private const int MaxPages = 25;
    private const string BrandHandlePrefix = "eshop-brand-";
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ClaimExpiry = TimeSpan.FromMinutes(2);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly IMemoryCache _cache;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, CatalogContext db, IMemoryCache cache, ILogger<BillingService> logger)
    {
        _client = client;
        _db = db;
        _cache = cache;
        _logger = logger;
    }

    // ---------------------------------------------------------------- boundary

    /// <summary>One total budget for every SDK call an endpoint makes.</summary>
    private static async Task<T> Bounded<T>(CancellationToken ct, Func<CancellationToken, Task<T>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(RequestBudget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time.");
        }
    }

    private async Task<T> Call<T, TE>(Func<Task<T>> f, Func<TE, string> describe, bool write = false) where TE : ApiError
    {
        try
        {
            return await f();
        }
        catch (ApiException<TE> ex)
        {
            throw Refused(ex.StatusCode, describe(ex.Error), ex);
        }
        catch (Exception ex) when (ex is not BillingException)
        {
            throw Translate(ex, write);
        }
    }

    private async Task<T> CallRaw<T>(Func<Task<T>> f, bool write = false)
    {
        try
        {
            return await f();
        }
        catch (ApiException<RawError> ex)
        {
            var text = ex.Error.ReadAsString();
            throw Refused(ex.StatusCode, text.Length > 500 ? text[..500] : text, ex);
        }
        catch (Exception ex) when (ex is not BillingException)
        {
            throw Translate(ex, write);
        }
    }

    private BillingException Refused(HttpStatusCode status, string reason, Exception inner)
    {
        var mapped = BillingException.MapProviderStatus(status);
        if (mapped >= 500)
        {
            _logger.LogError("Maxio answered {Status}", (int)status);
            reason = (int)status is 401 or 403
                ? "The billing system rejected this application's credentials."
                : "The billing system failed to process the request.";
        }
        else
        {
            _logger.LogWarning("Maxio refused the request with {Status}", (int)status);
        }
        if (string.IsNullOrWhiteSpace(reason)) reason = "The billing system refused the request.";
        return new BillingException(mapped, reason, false, inner);
    }

    private BillingException Translate(Exception ex, bool write)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
                _logger.LogError("Maxio sent an unreadable body (status {Status})", (int)rde.StatusCode);
                // an unreadable 2xx on a write: the write may have landed
                return new BillingException(502, "The billing system returned a response that could not be processed.",
                    write && (int)rde.StatusCode < 300, ex);
            case ApiException api:
                return Refused(api.StatusCode, "The billing system refused the request.", ex);
            case SdkTimeoutException:
                _logger.LogError("Maxio attempt timed out");
                return new BillingException(504, "The billing system did not answer in time.", write, ex);
            case SdkConnectionException:
                _logger.LogError("Maxio unreachable");
                return new BillingException(502, "The billing system is unreachable.", write, ex);
            case AuthSchemeException:
                _logger.LogError("Maxio credentials missing or could not be applied");
                return new BillingException(502, "The billing system rejected this application's credentials.", false, ex);
            case OperationCanceledException:
                throw ex;
            default:
                _logger.LogError(ex, "Unexpected billing error");
                return new BillingException(500, "Unexpected billing error.", false, ex);
        }
    }

    // ---------------------------------------------------------------- claims

    private async Task ClaimAsync(string key, string conflictMessage)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            _db.BillingClaims.Add(new BillingClaim { Key = key, ClaimedAt = DateTimeOffset.UtcNow });
            try
            {
                await _db.SaveChangesAsync();
                return;
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
            {
                _db.ChangeTracker.Clear();
                var existing = await _db.BillingClaims.FirstOrDefaultAsync(c => c.Key == key);
                if (attempt == 0 && existing != null && DateTimeOffset.UtcNow - existing.ClaimedAt > ClaimExpiry)
                {
                    // a claim whose owner never released it (crash): expire it and try once more
                    _db.BillingClaims.Remove(existing);
                    try { await _db.SaveChangesAsync(); } catch (Exception) { _db.ChangeTracker.Clear(); }
                    continue;
                }
                throw new BillingException(409, conflictMessage, false, ex);
            }
        }
        throw new BillingException(409, conflictMessage);
    }

    private async Task ReleaseAsync(string key)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var existing = await _db.BillingClaims.FirstOrDefaultAsync(c => c.Key == key);
            if (existing != null)
            {
                _db.BillingClaims.Remove(existing);
                await _db.SaveChangesAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release billing claim; it will expire");
        }
    }

    // ---------------------------------------------------------------- shared reads

    private static SubscriptionDto ToDto(Subscription s, bool? paid = null) => new(
        s.Id, s.State?.Value, s.Product?.Handle, s.Product?.Name, s.BalanceInCents,
        s.CurrentPeriodEndsAt, s.NextAssessmentAt, paid);

    private async Task<Subscription> ReadSubscription(int id, CancellationToken ct)
    {
        var r = await CallRaw(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
    }

    private async Task<Subscription> ReadOwned(int id, string shopper, CancellationToken ct)
    {
        var sub = await ReadSubscription(id, ct);
        if (!string.Equals(sub.Customer?.Reference, shopper, StringComparison.Ordinal))
        {
            throw new BillingException(403, "This subscription does not belong to you.");
        }
        return sub;
    }

    // ---------------------------------------------------------------- 1. plans

    public Task<ListPlansResponse> ListPlans(CancellationToken ct) => Bounded(ct, async t =>
    {
        var plans = new List<PlanDto>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MaxPages) { truncated = true; break; }
            var batch = await CallRaw(() => _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PerPage }, cancellationToken: t));
            foreach (var item in batch)
            {
                var p = item.Product;
                if (p == null) continue;
                int? brandId = null;
                var fh = p.ProductFamily?.Handle;
                if (fh != null && fh.StartsWith(BrandHandlePrefix, StringComparison.Ordinal) && int.TryParse(fh[BrandHandlePrefix.Length..], out var b)) brandId = b;
                plans.Add(new PlanDto(p.Id, p.Handle, p.Name, p.Description, p.PriceInCents, p.ProductFamily?.Name, brandId));
            }
            if (batch.Count < PerPage) break;
        }
        return new ListPlansResponse(plans, truncated);
    });

    // ---------------------------------------------------------------- 2. subscribe

    public Task<SubscriptionDto> Subscribe(string shopper, string? planHandle, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        var customerId = await EnsureCustomer(shopper, t);
        var method = await CollectionMethodForCardlessSignup(t);

        var key = $"sub:{shopper}:{planHandle}";
        await ClaimAsync(key, "A subscription to this plan is already being created for you.");
        var token = Guid.NewGuid().ToString("N");
        try
        {
            SubscriptionResponse created;
            try
            {
                created = await Call<SubscriptionResponse, CreateSubscriptionError>(() => _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = method,
                                Reference = token,
                            },
                        },
                    }, cancellationToken: t), BillingErrors.Describe, write: true);
            }
            catch (BillingException ex) when (ex.OutcomeUnknown)
            {
                // the write may have landed: settle by looking it up by the reference we sent
                var found = await FindByReference(token);
                if (found?.Subscription != null) return ToDto(found.Subscription);
                throw new BillingException(502, "The billing system did not confirm the subscription; nothing was found for this request, please retry.", false, ex);
            }
            var sub = created.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
            return ToDto(sub);
        }
        finally
        {
            await ReleaseAsync(key);
        }
    });

    private async Task<SubscriptionResponse?> FindByReference(string reference)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            return await Call<SubscriptionResponse, FindSubscriptionError>(
                () => _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: cts.Token), BillingErrors.Describe);
        }
        catch (BillingException ex) when (ex.Status == 404)
        {
            return null;
        }
        catch (BillingException ex)
        {
            throw new BillingException(504, "The outcome of the request is unknown; check your subscriptions before retrying.", true, ex);
        }
    }

    private async Task<CollectionMethod> CollectionMethodForCardlessSignup(CancellationToken ct)
    {
        if (!_cache.TryGetValue("maxio-site-architecture", out bool relationship))
        {
            var site = await CallRaw(() => _client.Sites.ReadSite(cancellationToken: ct));
            relationship = site.Site.RelationshipInvoicingEnabled == true;
            _cache.Set("maxio-site-architecture", relationship, TimeSpan.FromMinutes(10));
        }
        return relationship ? CollectionMethod.Remittance : CollectionMethod.Invoice;
    }

    private async Task<int> EnsureCustomer(string shopper, CancellationToken ct)
    {
        var existing = await FindCustomer(shopper, ct);
        if (existing != null) return existing.Value;

        var key = $"cust:{shopper}";
        await ClaimAsync(key, "Your billing account is being set up; please retry.");
        try
        {
            existing = await FindCustomer(shopper, ct);   // another caller may have finished before our claim
            if (existing != null) return existing.Value;

            var email = shopper.Contains('@') ? shopper : $"{shopper}@eshop.invalid";
            var local = shopper.Contains('@') ? shopper[..shopper.IndexOf('@')] : shopper;
            try
            {
                var created = await Call<CustomerResponse, CreateCustomerError>(() => _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = email, Reference = shopper },
                        },
                    }, cancellationToken: ct), BillingErrors.Describe, write: true);
                return created.Customer.Id ?? throw new BillingException(502, "The billing system returned no customer id.");
            }
            catch (BillingException ex) when (ex.OutcomeUnknown)
            {
                var found = await FindCustomer(shopper, ct);
                if (found != null) return found.Value;
                throw new BillingException(502, "The billing system did not confirm your billing account; please retry.", false, ex);
            }
        }
        finally
        {
            await ReleaseAsync(key);
        }
    }

    private async Task<int?> FindCustomer(string shopper, CancellationToken ct)
    {
        try
        {
            var r = await CallRaw(() => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = shopper }, cancellationToken: ct));
            return r.Customer?.Id;
        }
        catch (BillingException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- 3. subscription page

    public Task<SubscriptionDto> GetSubscription(string shopper, int id, CancellationToken ct) => Bounded(ct, async t =>
    {
        var sub = await ReadOwned(id, shopper, t);
        if (sub.BalanceInCents == null) throw new BillingException(502, "The billing system did not report a balance for this subscription.");
        var paid = sub.BalanceInCents <= 0;
        if (paid)
        {
            var open = await CallRaw(() => _client.Invoices.ListInvoices(
                new ListInvoicesRequest { SubscriptionId = id, Status = InvoiceStatus.Open, PerPage = PerPage }, cancellationToken: t));
            paid = !open.Invoices.Any(i => i.SubscriptionId == null || i.SubscriptionId == id);
        }
        return ToDto(sub, paid);
    });

    // ---------------------------------------------------------------- 4/5. status changes

    private async Task<SubscriptionDto> Transition(string shopper, int id, CancellationToken ct,
        Func<CancellationToken, Task<SubscriptionResponse>> write, Func<Subscription, bool> reached)
    {
        await ReadOwned(id, shopper, ct);
        try
        {
            var r = await write(ct);
            return ToDto(r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription."));
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            // settle: read the subscription back and compare with the state the write aimed for
            var now = await ReadSubscription(id, ct);
            if (reached(now)) return ToDto(now);
            throw new BillingException(504, "The outcome of the request is unknown; check the subscription before retrying.", true, ex);
        }
    }

    private static bool IsActive(Subscription s) => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing;

    public Task<SubscriptionDto> Pause(string shopper, int id, CancellationToken ct) => Bounded(ct, t => Transition(shopper, id, t,
        c => Call<SubscriptionResponse, PauseSubscriptionError>(() => _client.SubscriptionStatus.PauseSubscription(
            new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: c), BillingErrors.Describe, true),
        s => s.State == SubscriptionState.OnHold));

    public Task<SubscriptionDto> Resume(string shopper, int id, CancellationToken ct) => Bounded(ct, t => Transition(shopper, id, t,
        c => Call<SubscriptionResponse, ResumeSubscriptionError>(() => _client.SubscriptionStatus.ResumeSubscription(
            new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: c), BillingErrors.Describe, true),
        IsActive));

    public Task<SubscriptionDto> Cancel(string shopper, int id, CancellationToken ct) => Bounded(ct, t => Transition(shopper, id, t,
        c => Call<SubscriptionResponse, CancelSubscriptionError>(() => _client.SubscriptionStatus.CancelSubscription(
            new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: c), BillingErrors.Describe, true),
        s => s.State == SubscriptionState.Canceled));

    public Task<SubscriptionDto> Restart(string shopper, int id, CancellationToken ct) => Bounded(ct, t => Transition(shopper, id, t,
        c => Call<SubscriptionResponse, ReactivateSubscriptionError>(() => _client.SubscriptionStatus.ReactivateSubscription(
            new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
            }, cancellationToken: c), BillingErrors.Describe, true),
        IsActive));

    // ---------------------------------------------------------------- 6. switch plan

    public Task<SubscriptionDto> Switch(string shopper, int id, string? planHandle, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        var before = await ReadOwned(id, shopper, t);
        var wasCancelled = before.State == SubscriptionState.Canceled;

        var switched = await Transition(shopper, id, t,
            c => Call<SubscriptionResponse, UpdateSubscriptionError>(() => _client.Subscriptions.UpdateSubscription(
                new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = planHandle } },
                }, cancellationToken: c), BillingErrors.Describe, true),
            s => string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal));

        // Switching puts the shopper on the new plan: a cancelled subscription is brought back on it.
        return wasCancelled ? await Restart(shopper, id, t) : switched;
    });

    // ---------------------------------------------------------------- 7. usage for a day

    public static bool TryParseDate(string? text, out DateTime date) =>
        DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    public Task<DailyUsageResponse> UsageForDay(string shopper, int id, string? dateText, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (!TryParseDate(dateText, out var day)) throw new BillingException(400, "date must be a calendar date in the form YYYY-MM-DD.");
        await ReadOwned(id, shopper, t);

        var components = await CallRaw(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t));

        var since = new DateTimeOffset(day, TimeSpan.Zero);
        var result = new List<ComponentUsageDto>();
        foreach (var c in components.Select(x => x.Component).Where(x => x?.ComponentId != null && x.Kind == ComponentKind.MeteredComponent))
        {
            var entries = new List<UsageEntryDto>();
            decimal total = 0;
            var truncated = false;
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) { truncated = true; break; }
                var batch = await CallRaw(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = c!.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = since.AddDays(1), // until_date is exclusive: [day, day+1)
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: t));
                foreach (var u in batch.Select(b => b.Usage).Where(u => u != null))
                {
                    string? q = null;
                    if (u!.Quantity != null)
                    {
                        if (u.Quantity.TryGetString(out var qs)) q = qs;
                        else if (u.Quantity.TryGetInt(out var qi)) q = qi.ToString(CultureInfo.InvariantCulture);
                    }
                    if (q != null && decimal.TryParse(q, NumberStyles.Any, CultureInfo.InvariantCulture, out var qd)) total += qd;
                    entries.Add(new UsageEntryDto(u.Id, q, u.Memo, u.CreatedAt));
                }
                if (batch.Count < PerPage) break;
            }
            result.Add(new ComponentUsageDto(c!.ComponentId, c.Name, c.UnitName, total, entries, truncated));
        }
        return new DailyUsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result);
    });

    // ---------------------------------------------------------------- 8. new plans (staff)

    public Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, int? brandId, Func<int, Task<string?>> brandNameLookup, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (monthlyPrice == null || monthlyPrice <= 0) throw new BillingException(400, "monthlyPrice must be a positive amount.");
        if (brandId == null) throw new BillingException(400, "brandId is required.");
        var cents = decimal.Round(monthlyPrice.Value * 100m, 0, MidpointRounding.AwayFromZero);
        if (cents <= 0 || cents > long.MaxValue / 2) throw new BillingException(400, "monthlyPrice is out of range.");
        var brandName = await brandNameLookup(brandId.Value);
        if (brandName == null) throw new BillingException(400, "brandId does not name a brand in the catalog.");

        var familyHandle = await EnsureFamily(brandId.Value, brandName, t);
        var handle = $"{Slug(name)}-{brandId}";

        var key = $"plan:{handle}";
        await ClaimAsync(key, "A plan with this name is already being created.");
        try
        {
            ProductResponse created;
            try
            {
                created = await Call<ProductResponse, CreateProductError>(() => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = $"handle:{familyHandle}",
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Description = name.Trim(),
                            PriceInCents = (long)cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            Handle = handle,
                        },
                    },
                }, cancellationToken: t), BillingErrors.Describe, true);
            }
            catch (BillingException ex) when (ex.OutcomeUnknown)
            {
                try
                {
                    created = await CallRaw(() => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t));
                }
                catch (BillingException)
                {
                    throw new BillingException(504, "The outcome of the request is unknown; list the plans before retrying.", true, ex);
                }
            }
            var p = created.Product;
            return new PlanDto(p.Id, p.Handle, p.Name, p.Description, p.PriceInCents, brandName, brandId);
        }
        finally
        {
            await ReleaseAsync(key);
        }
    });

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
        {
            if (ch is (>= 'a' and <= 'z') or (>= '0' and <= '9')) sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        var s = sb.ToString().Trim('-');
        return s.Length == 0 ? "plan" : s;
    }

    private async Task<string> EnsureFamily(int brandId, string brandName, CancellationToken ct)
    {
        var handle = $"{BrandHandlePrefix}{brandId}";
        if (await FamilyExists(handle, ct)) return handle;

        var key = $"family:{handle}";
        try
        {
            await ClaimAsync(key, "The brand is being set up; please retry.");
        }
        catch (BillingException ex) when (ex.Status == 409)
        {
            if (await FamilyExists(handle, ct)) return handle;
            throw;
        }
        try
        {
            if (await FamilyExists(handle, ct)) return handle;
            try
            {
                await Call<ProductFamilyResponse, CreateProductFamilyError>(() => _client.ProductFamilies.CreateProductFamily(
                    new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName, Handle = handle } },
                    }, cancellationToken: ct), BillingErrors.Describe, true);
            }
            catch (BillingException ex) when (ex.OutcomeUnknown)
            {
                if (!await FamilyExists(handle, ct)) throw new BillingException(504, "The outcome of the request is unknown; retry.", true, ex);
            }
            return handle;
        }
        finally
        {
            await ReleaseAsync(key);
        }
    }

    private async Task<bool> FamilyExists(string handle, CancellationToken ct)
    {
        var families = await CallRaw(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
        return families.Any(f => string.Equals(f.ProductFamily?.Handle, handle, StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- 9. currency price (staff)

    public Task<CurrencyPriceDto> AddCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "currency is required.");
        if (price == null || price <= 0) throw new BillingException(400, "price must be a positive amount.");
        var units = CurrencyPriceUnits(price.Value);
        var cur = currency.Trim().ToUpperInvariant();

        var product = await CallRaw(() => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: t));
        var pricePointId = product.Product.DefaultProductPricePointId
            ?? throw new BillingException(502, "The plan has no default price point.");

        var key = $"ccy:{planId}:{cur}";
        await ClaimAsync(key, "A price in this currency is already being added to this plan.");
        try
        {
            CurrencyPricesResponse created;
            try
            {
                created = await Call<CurrencyPricesResponse, CreateProductCurrencyPricesError>(() => _client.ProductPricePoints.CreateProductCurrencyPrices(
                    new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice { Currency = cur, Price = units, Role = CurrencyPriceRole.Baseline }],
                        },
                    }, cancellationToken: t), BillingErrors.Describe, true);
            }
            catch (BillingException ex) when (ex.OutcomeUnknown)
            {
                var read = await CallRaw(() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                {
                    ProductId = planId,
                    PricePointId = pricePointId,
                    CurrencyPrices = true,
                }, cancellationToken: t));
                var found = read.PricePoint.CurrencyPrices?.FirstOrDefault(c => c.Currency == cur);
                if (found == null) throw new BillingException(504, "The outcome of the request is unknown; read the plan's prices before retrying.", true, ex);
                return new CurrencyPriceDto(found.Currency, found.Price, found.FormattedPrice);
            }
            var added = created.CurrencyPrices.FirstOrDefault(c => c.Currency == cur) ?? created.CurrencyPrices.FirstOrDefault();
            return new CurrencyPriceDto(added?.Currency, added?.Price, added?.FormattedPrice);
        }
        finally
        {
            await ReleaseAsync(key);
        }
    });

    /// <summary>The SDK declares the currency price as a whole number.</summary>
    private static int CurrencyPriceUnits(decimal price)
    {
        if (price != decimal.Truncate(price) || price > int.MaxValue)
            throw new BillingException(400, "price must be a whole number in the currency's units.");
        return (int)price;
    }

    // ---------------------------------------------------------------- 10. next billing date (staff)

    public Task<SubscriptionDto> SetNextBillingDate(int id, string? dateText, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (!TryParseDate(dateText, out var day)) throw new BillingException(400, "date must be a calendar date in the form YYYY-MM-DD.");
        var at = new DateTimeOffset(day.Year, day.Month, day.Day, 12, 0, 0, TimeSpan.Zero);
        try
        {
            var r = await Call<SubscriptionResponse, UpdateSubscriptionError>(() => _client.Subscriptions.UpdateSubscription(
                new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
                }, cancellationToken: t), BillingErrors.Describe, true);
            return ToDto(r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription."));
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            var now = await ReadSubscription(id, t);
            if (now.CurrentPeriodEndsAt?.UtcDateTime.Date == day.Date) return ToDto(now);
            throw new BillingException(504, "The outcome of the request is unknown; check the subscription before retrying.", true, ex);
        }
    });
}
