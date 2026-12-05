using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models.Enums;
using M = MaxioAdvancedBilling.Models;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one place that talks to Maxio. Every SDK failure is converted to a <see cref="BillingException"/>
/// (a 4xx with a reason, or a 5xx when the provider/transport failed).
/// </summary>
public class MaxioBillingService
{
    public const string FamilyHandlePrefix = "eshopweb-brand-";
    private const int PlanPageCap = 25;
    private const int UsagePageCap = 25;
    private const int InvoicePageCap = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(40);
    private static readonly TimeSpan ClaimStale = TimeSpan.FromMinutes(5);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> CustomerLocks = new();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly CatalogContext _db;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, UserManager<ApplicationUser> userManager,
        IReadRepository<CatalogBrand> brands, CatalogContext db, IMemoryCache cache, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _userManager = userManager;
        _brands = brands;
        _db = db;
        _cache = cache;
        _logger = logger;
    }

    private static readonly MaxioAdvancedBilling.Core.RequestOptions NoRetry = new() { MaxRetries = 0 };

    // ---------------------------------------------------------------- error boundary

    private CancellationTokenSource Deadline(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }

    private static string? Join(IEnumerable<string>? errors) =>
        errors == null ? null : string.Join("; ", errors);

    /// <summary>Maps a provider HTTP status to the status we answer with.</summary>
    private static BillingException FromProvider(HttpStatusCode status, string? detail, Exception inner)
    {
        var code = (int)status;
        var reason = string.IsNullOrWhiteSpace(detail) ? $"Billing provider answered {code}." : detail!;
        if (code == 404) return new BillingException(404, "Not found at the billing provider: " + reason, inner);
        if (code == 422 || code == 400) return new BillingException(422, reason, inner);
        if (code == 409) return new BillingException(409, reason, inner);
        if (code == 401 || code == 403) return new BillingException(502, "Billing provider is unavailable.", inner);
        if (code == 429) return new BillingException(503, "Billing provider is temporarily unavailable.", inner);
        if (code >= 400 && code < 500) return new BillingException(422, reason, inner);
        return new BillingException(502, "Billing provider failed.", inner);
    }

    private static string Raw(RawError raw)
    {
        var s = raw.ReadAsString();
        if (string.IsNullOrWhiteSpace(s)) return "";
        s = s.Trim();
        return s.Length > 300 ? s[..300] : s;
    }

    /// <summary>Runs a Case-B call (no typed error body).</summary>
    private async Task<T> RunB<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var cts = Deadline(ct);
        try
        {
            return await call(cts.Token);
        }
        catch (ApiException<RawError> ex) { throw FromProvider(ex.StatusCode, Raw(ex.Error), ex); }
        catch (ResponseDeserializationException ex) { throw Unreadable(ex); }
        catch (SdkTimeoutException ex) { throw new BillingException(504, "Billing provider did not answer in time.", ex); }
        catch (SdkConnectionException ex) { throw new BillingException(502, "Billing provider is unreachable.", ex); }
        catch (AuthSchemeException ex) { _logger.LogError(ex, "Maxio credentials rejected"); throw new BillingException(502, "Billing provider is unavailable.", ex); }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !ct.IsCancellationRequested)
        { throw new BillingException(504, "Billing provider did not answer in time."); }
    }

    /// <summary>Runs a Case-A call whose typed 422 body is an error list.</summary>
    private async Task<T> RunA<T, TError>(Func<CancellationToken, Task<T>> call, Func<TError, string?> describe, CancellationToken ct)
        where TError : ApiError
    {
        using var cts = Deadline(ct);
        try
        {
            return await call(cts.Token);
        }
        catch (ApiException<TError> ex)
        {
            var detail = describe(ex.Error);
            if (string.IsNullOrWhiteSpace(detail) && ex.Error.TryGetRawError(out var raw)) detail = Raw(raw);
            throw FromProvider(ex.StatusCode, detail, ex);
        }
        catch (ResponseDeserializationException ex) { throw Unreadable(ex); }
        catch (SdkTimeoutException ex) { throw new BillingException(504, "Billing provider did not answer in time.", ex); }
        catch (SdkConnectionException ex) { throw new BillingException(502, "Billing provider is unreachable.", ex); }
        catch (AuthSchemeException ex) { _logger.LogError(ex, "Maxio credentials rejected"); throw new BillingException(502, "Billing provider is unavailable.", ex); }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !ct.IsCancellationRequested)
        { throw new BillingException(504, "Billing provider did not answer in time."); }
    }

    private BillingException Unreadable(ResponseDeserializationException ex)
    {
        _logger.LogError(ex, "Maxio returned an unreadable body (status {Status})", (int)ex.StatusCode);
        var code = (int)ex.StatusCode;
        return code >= 200 && code < 300
            ? new BillingException(502, "The billing provider's answer could not be processed; the outcome is unknown.", ex)
            : FromProvider(ex.StatusCode, null, ex);
    }

    // ---------------------------------------------------------------- site info

    private sealed record SiteInfo(bool RelationshipInvoicing, string Currency, IReadOnlyList<string> NonPrimary);

    private async Task<SiteInfo> GetSiteAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("maxio-site", out SiteInfo? cached) && cached != null) return cached;
        var site = await RunB(c => _client.Sites.ReadSite(cancellationToken: c), ct);
        var info = new SiteInfo(site.Site?.RelationshipInvoicingEnabled == true, site.Site?.Currency ?? "USD",
            (IReadOnlyList<string>?)site.Site?.NonPrimaryCurrencies ?? Array.Empty<string>());
        _cache.Set("maxio-site", info, TimeSpan.FromMinutes(5));
        return info;
    }

    // ---------------------------------------------------------------- account link

    public static string ReferenceFor(string userName) => "eshopweb:" + userName.Trim().ToLowerInvariant();

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await RunB(c => _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: c), ct);
            // the lookup must be exact: only a customer carrying our reference counts
            return r.Customer?.Reference == reference ? r.Customer.Id : null;
        }
        catch (BillingException ex) when (ex.StatusCode == 404 && ex.InnerException is ApiException<RawError>)
        {
            return null;
        }
    }

    /// <summary>
    /// The shopper's Maxio customer: looked up by reference first and created only when absent. Details come from
    /// the identity store, never from the caller. Concurrent first requests converge on one record.
    /// </summary>
    public async Task<int> GetOrCreateCustomerIdAsync(string userName, CancellationToken ct)
    {
        var reference = ReferenceFor(userName);
        var existing = await FindCustomerIdAsync(reference, ct);
        if (existing.HasValue) return existing.Value;

        var gate = CustomerLocks.GetOrAdd(reference, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            existing = await FindCustomerIdAsync(reference, ct);
            if (existing.HasValue) return existing.Value;

            var user = await _userManager.FindByNameAsync(userName);
            var email = user?.Email;
            if (string.IsNullOrWhiteSpace(email)) email = userName.Contains('@') ? userName : null;
            if (string.IsNullOrWhiteSpace(email))
                throw new BillingException(422, "Your account has no email address, which billing needs.");
            var local = email.Split('@')[0];

            int? createdId = null;
            try
            {
                var created = await RunA<M.CustomerResponse, CreateCustomerError>(c => _client.Customers.CreateCustomer(
                    new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                    {
                        Body = new M.CreateCustomerRequest
                        {
                            Customer = new M.CreateCustomer
                            {
                                FirstName = local,
                                LastName = "Shopper",
                                Email = email,
                                Reference = reference,
                            }
                        }
                    }, NoRetry, c),
                    e => e.TryGetCustomerErrorResponse1(out var b) ? (b.Errors != null && b.Errors.TryGetListOfString(out var l) ? Join(l) : "the customer details were rejected") : null, ct);
                createdId = created.Customer?.Id;
            }
            catch (BillingException ex) when (ex.StatusCode is 422 or 409 or 502 or 504)
            {
                // reference taken, or outcome unknown: whatever landed is found by the same reference below
                _logger.LogWarning("CreateCustomer for a shopper did not confirm ({Status}); re-reading by reference", ex.StatusCode);
            }

            var found = await FindCustomerIdAsync(reference, ct);
            if (found.HasValue)
            {
                if (createdId.HasValue && createdId.Value != found.Value)
                {
                    // two records were made by a race: keep the one the reference finds, drop ours (it has no subscriptions)
                    try { await RunB(async c => { await _client.Customers.DeleteCustomer(new MaxioAdvancedBilling.Requests.Customers.DeleteCustomerRequest { Id = createdId.Value }, NoRetry, c); return 0; }, ct); }
                    catch (BillingException) { _logger.LogWarning("Could not remove a duplicate customer record"); }
                }
                return found.Value;
            }
            if (createdId.HasValue) return createdId.Value;
            throw new BillingException(502, "Could not create the billing customer.");
        }
        finally
        {
            gate.Release();
        }
    }

    // ---------------------------------------------------------------- claims

    private async Task<string> ClaimAsync(string key, string conflictMessage)
    {
        var existing = await _db.BillingClaims.FindAsync(key);
        if (existing != null)
        {
            if (existing.ClaimedAtUtc >= DateTime.UtcNow - ClaimStale)
            {
                _db.ChangeTracker.Clear();
                throw new BillingException(409, conflictMessage);
            }
            // a claim whose holder never released it: expire it, then claim again (still guarded by the primary key)
            _db.BillingClaims.Remove(existing);
            await _db.SaveChangesAsync();
        }
        try
        {
            _db.BillingClaims.Add(new BillingClaim { Key = key, ClaimedAtUtc = DateTime.UtcNow });
            await _db.SaveChangesAsync();
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _db.ChangeTracker.Clear();
            throw new BillingException(409, conflictMessage);
        }
        return key;
    }

    private async Task ReleaseAsync(string key)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var claim = await _db.BillingClaims.FindAsync(key);
            if (claim != null)
            {
                _db.BillingClaims.Remove(claim);
                await _db.SaveChangesAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release billing claim; it will expire");
        }
    }

    // ---------------------------------------------------------------- plan catalog

    public sealed record PlanInfo(int Id, string Handle, string Name, int BrandId, string Brand, decimal MonthlyPrice, string? Description);

    public sealed record PlanCatalog(IReadOnlyList<PlanInfo> Plans, bool Truncated);

    private static int? BrandIdOf(string? familyHandle) =>
        familyHandle != null && familyHandle.StartsWith(FamilyHandlePrefix, StringComparison.Ordinal)
        && int.TryParse(familyHandle[FamilyHandlePrefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    /// <summary>The plans this app offers: non-archived products in the brand families it created.</summary>
    public async Task<PlanCatalog> GetPlanCatalogAsync(CancellationToken ct)
    {
        var brands = (await _brands.ListAsync(ct)).ToDictionary(b => b.Id, b => b.Brand);
        var families = await RunB(c => _client.ProductFamilies.ListProductFamilies(
            new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: c), ct);

        var plans = new List<PlanInfo>();
        var truncated = false;
        foreach (var f in families)
        {
            var handle = f.ProductFamily?.Handle;
            var brandId = BrandIdOf(handle);
            if (brandId == null || f.ProductFamily?.ArchivedAt != null) continue;
            var page = 1;
            while (true)
            {
                var p = page;
                List<M.ProductResponse> products;
                try
                {
                    products = (await RunA<IReadOnlyList<M.ProductResponse>, ListProductsForProductFamilyError>(c =>
                        _client.ProductFamilies.ListProductsForProductFamily(new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                        {
                            ProductFamilyId = "handle:" + handle,
                            Page = p,
                            PerPage = 200,
                        }, cancellationToken: c), e => e.TryGetString(out var s) ? s : null, ct)).ToList();
                }
                catch (BillingException ex) when (ex.StatusCode == 404) { break; }
                foreach (var pr in products)
                {
                    var prod = pr.Product;
                    if (prod == null || prod.ArchivedAt != null || prod.Id == null || string.IsNullOrEmpty(prod.Handle)) continue;
                    plans.Add(new PlanInfo(prod.Id.Value, prod.Handle, prod.Name ?? prod.Handle, brandId.Value,
                        brands.TryGetValue(brandId.Value, out var bn) ? bn : (f.ProductFamily?.Name ?? handle!),
                        (prod.PriceInCents ?? 0) / 100m, prod.Description));
                }
                if (products.Count < 200) break;
                if (++page > PlanPageCap) { truncated = true; break; }
            }
        }
        return new PlanCatalog(plans, truncated);
    }

    private async Task<PlanInfo> RequireOfferedByHandleAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "A plan handle is required.");
        var catalog = await GetPlanCatalogAsync(ct);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan != null) return plan;
        if (catalog.Truncated) throw new BillingException(503, "The plan catalog is too large to verify this plan.");
        throw new BillingException(404, "No such plan is offered.");
    }

    // ---------------------------------------------------------------- subscriptions: read + ownership

    private static int ParseId(string id) =>
        int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : throw new BillingException(400, "The subscription id must be a number.");

    private async Task<M.Subscription> ReadOwnedAsync(string userName, int id, CancellationToken ct)
    {
        M.Subscription? sub;
        try
        {
            sub = (await RunB(c => _client.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: c), ct)).Subscription;
        }
        catch (BillingException ex) when (ex.StatusCode == 404) { throw NotFoundSubscription(); }
        if (sub == null || sub.Customer?.Reference != ReferenceFor(userName)) throw NotFoundSubscription();
        return sub;
    }

    private static BillingException NotFoundSubscription() => new(404, "Subscription not found.");

    private async Task<M.Subscription> ReadAnyAsync(int id, CancellationToken ct)
    {
        try
        {
            var sub = (await RunB(c => _client.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: c), ct)).Subscription;
            return sub ?? throw NotFoundSubscription();
        }
        catch (BillingException ex) when (ex.StatusCode == 404) { throw NotFoundSubscription(); }
    }

    public sealed record SubscriptionView(int Id, string? State, string? PlanHandle, string? PlanName, int? PlanId, string? Brand,
        bool Paid, bool PaidCheckComplete, long BalanceInCents, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? CanceledAt, DateTimeOffset? OnHoldAt);

    private static readonly string[] OwingStates = { "past_due", "unpaid", "soft_failure", "suspended" };

    private async Task<SubscriptionView> ToViewAsync(M.Subscription s, CancellationToken ct)
    {
        var balance = s.BalanceInCents ?? 0;
        var state = s.State?.Value;
        var owes = balance > 0 || (state != null && OwingStates.Contains(state));
        var complete = true;
        if (!owes)
        {
            var site = await GetSiteAsync(ct);
            if (site.RelationshipInvoicing && s.Id != null)
            {
                foreach (var status in new[] { InvoiceStatus.Open, InvoiceStatus.Processing })
                {
                    var page = 1;
                    while (!owes)
                    {
                        var p = page; var st = status;
                        var resp = await RunB(c => _client.Invoices.ListInvoices(new MaxioAdvancedBilling.Requests.Invoices.ListInvoicesRequest
                        {
                            SubscriptionId = s.Id, Status = st, Page = p, PerPage = 200
                        }, cancellationToken: c), ct);
                        if (resp.Invoices.Any(i => decimal.TryParse(i.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0))
                            owes = true;
                        if (resp.Invoices.Count < 200) break;
                        if (++page > InvoicePageCap) { complete = false; owes = true; break; }
                    }
                    if (owes) break;
                }
            }
        }
        var brandId = BrandIdOf(s.Product?.ProductFamily?.Handle);
        string? brand = null;
        if (brandId != null)
            brand = (await _brands.GetByIdAsync(brandId.Value, ct))?.Brand ?? s.Product?.ProductFamily?.Name;
        return new SubscriptionView(s.Id ?? 0, state, s.Product?.Handle, s.Product?.Name, s.Product?.Id, brand,
            !owes, complete, balance, s.CurrentPeriodEndsAt, s.CanceledAt, s.OnHoldAt);
    }

    public async Task<SubscriptionView> GetSubscriptionAsync(string userName, string id, CancellationToken ct)
    {
        var sub = await ReadOwnedAsync(userName, ParseId(id), ct);
        return await ToViewAsync(sub, ct);
    }

    // ---------------------------------------------------------------- subscribe

    public async Task<SubscriptionView> SubscribeAsync(string userName, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedByHandleAsync(planHandle, ct);
        var customerId = await GetOrCreateCustomerIdAsync(userName, ct);
        var site = await GetSiteAsync(ct);
        var reference = ReferenceFor(userName);

        var claim = await ClaimAsync($"subscribe:{reference}:{plan.Handle}", "A subscription to this plan is already being created.");
        try
        {
            var current = await RunB(c => _client.Customers.ListCustomerSubscriptions(
                new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: c), ct);
            if (current.Any(x => x.Subscription?.Product?.Handle == plan.Handle
                && x.Subscription.State != null && x.Subscription.State.Value is not ("canceled" or "expired")))
                throw new BillingException(409, "You already hold a subscription to this plan.");

            var token = Guid.NewGuid().ToString("N");
            M.SubscriptionResponse created;
            try
            {
                created = await RunA<M.SubscriptionResponse, CreateSubscriptionError>(c => _client.Subscriptions.CreateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new M.CreateSubscriptionRequest
                        {
                            Subscription = new M.CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = site.RelationshipInvoicing ? CollectionMethod.Remittance : CollectionMethod.Invoice,
                                Reference = token,
                            }
                        }
                    }, NoRetry, c),
                    e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null, ct);
            }
            catch (BillingException ex) when (ex.StatusCode is 502 or 504)
            {
                // outcome unknown: the write may have landed. Settle by the reference we sent.
                var found = await FindByReferenceAsync(token, ct);
                if (found == null) throw;
                created = new M.SubscriptionResponse { Subscription = found };
            }
            return await ToViewAsync(created.Subscription ?? throw new BillingException(502, "Billing provider returned no subscription."), ct);
        }
        finally
        {
            await ReleaseAsync(claim);
        }
    }

    private async Task<M.Subscription?> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await RunA<M.SubscriptionResponse, FindSubscriptionError>(c => _client.Subscriptions.FindSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: c),
                e => null, ct);
            return r.Subscription?.Reference == reference ? r.Subscription : null;
        }
        catch (BillingException) { return null; }
    }

    // ---------------------------------------------------------------- state changes

    /// <summary>Runs a subscription write; when the connection fails the subscription is re-read and the intended outcome confirmed.</summary>
    private async Task<SubscriptionView> ChangeAsync(string userName, string id, Func<M.Subscription, BillingException?> precheck,
        Func<int, CancellationToken, Task<M.SubscriptionResponse>> write, Func<M.Subscription, bool> confirmed, CancellationToken ct)
    {
        var subId = ParseId(id);
        var current = await ReadOwnedAsync(userName, subId, ct);
        var refuse = precheck(current);
        if (refuse != null) throw refuse;
        M.SubscriptionResponse resp;
        try
        {
            resp = await write(subId, ct);
        }
        catch (BillingException ex) when (ex.StatusCode is 502 or 504)
        {
            var reread = await ReadAnyAsync(subId, ct);
            if (!confirmed(reread)) throw new BillingException(ex.StatusCode, "The billing provider did not confirm the change; its outcome is unknown.", ex);
            resp = new M.SubscriptionResponse { Subscription = reread };
        }
        var sub = resp.Subscription ?? await ReadAnyAsync(subId, ct);
        return await ToViewAsync(sub, ct);
    }

    private static string St(M.Subscription s) => s.State?.Value ?? "";

    public Task<SubscriptionView> PauseAsync(string userName, string id, CancellationToken ct) =>
        ChangeAsync(userName, id,
            s => St(s) is "canceled" or "expired" ? new BillingException(409, "A cancelled subscription cannot be paused.")
               : St(s) == "on_hold" ? new BillingException(409, "The subscription is already paused.") : null,
            (sid, c) => RunA<M.SubscriptionResponse, PauseSubscriptionError>(t => _client.SubscriptionStatus.PauseSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = sid }, NoRetry, t),
                e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null, c),
            s => St(s) == "on_hold", ct);

    public Task<SubscriptionView> ResumeAsync(string userName, string id, CancellationToken ct) =>
        ChangeAsync(userName, id,
            s => St(s) != "on_hold" ? new BillingException(409, "Only a paused subscription can be resumed.") : null,
            (sid, c) => RunA<M.SubscriptionResponse, ResumeSubscriptionError>(t => _client.SubscriptionStatus.ResumeSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = sid }, NoRetry, t),
                e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null, c),
            s => St(s) != "on_hold", ct);

    public Task<SubscriptionView> CancelAsync(string userName, string id, CancellationToken ct) =>
        ChangeAsync(userName, id,
            s => St(s) is "canceled" or "expired" ? new BillingException(409, "The subscription is already cancelled.") : null,
            (sid, c) => RunA<M.SubscriptionResponse, CancelSubscriptionError>(t => _client.SubscriptionStatus.CancelSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest
                {
                    SubscriptionId = sid,
                    Body = new M.CancellationRequest { Subscription = new M.CancellationOptions() }
                }, NoRetry, t),
                e => e.TryGetCancelSubscriptionErrorResponse(out var b) ? (b.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : b.TryGetSingleErrorResponse1(out var one) ? one.Error : null) : null, c),
            s => St(s) == "canceled", ct);

    public Task<SubscriptionView> RestartAsync(string userName, string id, CancellationToken ct) =>
        ChangeAsync(userName, id,
            s => St(s) is not ("canceled" or "unpaid" or "trial_ended") ? new BillingException(409, "Only a cancelled subscription can be restarted.") : null,
            (sid, c) => RunA<M.SubscriptionResponse, ReactivateSubscriptionError>(t => _client.SubscriptionStatus.ReactivateSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = sid,
                    Body = new M.ReactivateSubscriptionRequest { PreserveBalance = true }
                }, NoRetry, t),
                e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null, c),
            s => St(s) is not ("canceled" or "unpaid" or "trial_ended"), ct);

    public async Task<SubscriptionView> SwitchAsync(string userName, string id, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedByHandleAsync(planHandle, ct);
        var wasCancelled = false;
        return await ChangeAsync(userName, id,
            s =>
            {
                wasCancelled = St(s) == "canceled";
                return s.Product?.Handle == plan.Handle && !wasCancelled ? new BillingException(409, "The subscription is already on this plan.") : null;
            },
            async (sid, c) =>
            {
                var updated = await RunA<M.SubscriptionResponse, UpdateSubscriptionError>(t => _client.Subscriptions.UpdateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = sid,
                        Body = new M.UpdateSubscriptionRequest { Subscription = new M.UpdateSubscription { ProductHandle = plan.Handle } }
                    }, NoRetry, t),
                    e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null, c);
                if (!wasCancelled) return updated;
                // a cancelled subscription is moved onto the new plan and brought back, so the shopper really is on it
                return await RunA<M.SubscriptionResponse, ReactivateSubscriptionError>(t => _client.SubscriptionStatus.ReactivateSubscription(
                    new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest
                    {
                        SubscriptionId = sid,
                        Body = new M.ReactivateSubscriptionRequest { PreserveBalance = true }
                    }, NoRetry, t),
                    e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null, c);
            },
            s => s.Product?.Handle == plan.Handle && (!wasCancelled || St(s) != "canceled"), ct);
    }

    // ---------------------------------------------------------------- usage for a day

    public sealed record UsageEntry(long? Id, string Quantity, string? Memo, DateTimeOffset? CreatedAt);
    public sealed record ComponentUsage(int ComponentId, string? Handle, string? Name, string? Unit, decimal Total, IReadOnlyList<UsageEntry> Entries);
    public sealed record DayUsage(int SubscriptionId, string Date, IReadOnlyList<ComponentUsage> Components, bool Truncated);

    public async Task<DayUsage> GetUsageAsync(string userName, string id, string? date, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, as YYYY-MM-DD.");
        var subId = ParseId(id);
        await ReadOwnedAsync(userName, subId, ct);

        var comps = await RunB(c => _client.SubscriptionComponents.ListSubscriptionComponents(
            new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = subId }, cancellationToken: c), ct);

        var result = new List<ComponentUsage>();
        var truncated = false;
        var since = new DateTimeOffset(day, TimeSpan.Zero);
        var until = since.AddDays(1);
        foreach (var cr in comps)
        {
            var comp = cr.Component;
            if (comp?.ComponentId == null || comp.Kind != ComponentKind.MeteredComponent) continue;
            var entries = new List<UsageEntry>();
            var page = 1;
            while (true)
            {
                var p = page; var cid = comp.ComponentId.Value;
                var usages = await RunB(c => _client.SubscriptionComponents.ListUsages(new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = MaxioAdvancedBilling.Models.AnyOf.SubscriptionIdOrReference.Int(subId),
                    ComponentId = MaxioAdvancedBilling.Models.AnyOf.ComponentIdModel.Int(cid),
                    SinceDate = since,
                    UntilDate = until,
                    Page = p,
                    PerPage = 200,
                }, cancellationToken: c), ct);
                foreach (var u in usages)
                {
                    var uu = u.Usage;
                    // keep only usage stamped on the requested calendar day (in the site's own offset)
                    if (uu.CreatedAt == null || uu.CreatedAt.Value.Date != day.Date) continue;
                    entries.Add(new UsageEntry(uu.Id, QuantityText(uu.Quantity), uu.Memo, uu.CreatedAt));
                }
                if (usages.Count < 200) break;
                if (++page > UsagePageCap) { truncated = true; break; }
            }
            var total = entries.Sum(e => decimal.TryParse(e.Quantity, NumberStyles.Number, CultureInfo.InvariantCulture, out var q) ? q : 0m);
            result.Add(new ComponentUsage(comp.ComponentId.Value, comp.ComponentHandle, comp.Name, comp.UnitName, total, entries));
        }
        return new DayUsage(subId, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
    }

    private static string QuantityText(M.AnyOf.Quantity1? q)
    {
        if (q == null) return "0";
        if (q.TryGetString(out var s)) return s;
        if (q.TryGetInt(out var i)) return i.ToString(CultureInfo.InvariantCulture);
        return "0";
    }

    // ---------------------------------------------------------------- staff: plans

    public async Task<PlanInfo> CreatePlanAsync(string? name, decimal? monthlyPrice, string? brand, int? brandId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (monthlyPrice == null || monthlyPrice <= 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice.Value)
            throw new BillingException(400, "monthlyPrice must be greater than zero with at most two decimals.");
        if ((string.IsNullOrWhiteSpace(brand)) == (brandId == null))
            throw new BillingException(400, "Give exactly one of brand (name) or brandId.");

        var brands = await _brands.ListAsync(ct);
        var match = brandId != null
            ? brands.FirstOrDefault(b => b.Id == brandId)
            : brands.FirstOrDefault(b => string.Equals(b.Brand, brand!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match == null) throw new BillingException(400, "The brand is not one of the catalog's brands.");

        var handle = $"eshopweb-b{match.Id}-{Slug(name)}";
        var familyHandle = FamilyHandlePrefix + match.Id.ToString(CultureInfo.InvariantCulture);
        var claim = await ClaimAsync($"plan:{handle}", "This plan is already being created.");
        try
        {
            await EnsureFamilyAsync(familyHandle, match.Brand, ct);
            var cents = (long)decimal.Round(monthlyPrice.Value * 100m);
            M.ProductResponse created;
            try
            {
                created = await RunA<M.ProductResponse, CreateProductError>(c => _client.Products.CreateProduct(
                    new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
                    {
                        ProductFamilyId = "handle:" + familyHandle,
                        Body = new M.CreateOrUpdateProductRequest
                        {
                            Product = new M.CreateOrUpdateProduct
                            {
                                Name = name.Trim(),
                                Description = name.Trim(),
                                Handle = handle,
                                PriceInCents = cents,
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                                RequireCreditCard = false,
                            }
                        }
                    }, NoRetry, c),
                    e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null, ct);
            }
            catch (BillingException ex) when (ex.StatusCode is 502 or 504)
            {
                var found = await TryReadProductAsync(handle, ct);
                if (found == null) throw;
                created = new M.ProductResponse { Product = found };
            }
            var p = created.Product ?? throw new BillingException(502, "Billing provider returned no plan.");
            return new PlanInfo(p.Id ?? 0, p.Handle ?? handle, p.Name ?? name, match.Id, match.Brand, (p.PriceInCents ?? cents) / 100m, p.Description);
        }
        catch (BillingException ex) when (ex.StatusCode == 422)
        {
            if (await TryReadProductAsync(handle, ct) != null)
                throw new BillingException(409, "A plan with this name already exists for the brand.", ex);
            throw;
        }
        finally
        {
            await ReleaseAsync(claim);
        }
    }

    private async Task<M.Product?> TryReadProductAsync(string handle, CancellationToken ct)
    {
        try
        {
            return (await RunB(c => _client.Products.ReadProductByHandle(
                new MaxioAdvancedBilling.Requests.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: c), ct)).Product;
        }
        catch (BillingException ex) when (ex.StatusCode == 404) { return null; }
    }

    private async Task EnsureFamilyAsync(string familyHandle, string brandName, CancellationToken ct)
    {
        async Task<bool> ExistsAsync()
        {
            var fams = await RunB(c => _client.ProductFamilies.ListProductFamilies(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: c), ct);
            return fams.Any(f => f.ProductFamily?.Handle == familyHandle && f.ProductFamily.ArchivedAt == null);
        }
        if (await ExistsAsync()) return;
        try
        {
            await RunA<M.ProductFamilyResponse, CreateProductFamilyError>(c => _client.ProductFamilies.CreateProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new M.CreateProductFamilyRequest
                    {
                        ProductFamily = new M.CreateProductFamily { Name = brandName, Handle = familyHandle }
                    }
                }, NoRetry, c),
                e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null, ct);
        }
        catch (BillingException ex) when (ex.StatusCode is 422 or 502 or 504)
        {
            if (!await ExistsAsync()) throw;   // taken or landed: fine when the re-read finds it
        }
    }

    private static string Slug(string name)
    {
        var chars = name.Trim().ToLowerInvariant().Select(ch => (ch is >= 'a' and <= 'z') || (ch is >= '0' and <= '9') ? ch : '-').ToArray();
        var s = string.Join("-", new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        return s.Length == 0 ? "plan" : s;
    }

    // ---------------------------------------------------------------- staff: currency price

    public sealed record CurrencyPriceView(int PlanId, string Currency, decimal Price);

    public async Task<CurrencyPriceView> SetCurrencyPriceAsync(string planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (!int.TryParse(planId, NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
            throw new BillingException(400, "The plan id must be a number.");
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3 || !currency.Trim().All(char.IsLetter))
            throw new BillingException(400, "currency must be a three-letter ISO code.");
        if (price == null || price <= 0) throw new BillingException(400, "price must be greater than zero.");
        var cur = currency.Trim().ToUpperInvariant();

        var catalog = await GetPlanCatalogAsync(ct);
        var plan = catalog.Plans.FirstOrDefault(p => p.Id == pid);
        if (plan == null)
            throw catalog.Truncated ? new BillingException(503, "The plan catalog is too large to verify this plan.") : new BillingException(404, "No such plan is offered.");

        var site = await GetSiteAsync(ct);
        if (string.Equals(cur, site.Currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{cur} is the shop's main currency; the plan's own price is already in it.");
        // when the site lists extra currencies the code must be one of them; when it lists none, Maxio's own refusal is the answer
        if (site.NonPrimary.Count > 0 && !site.NonPrimary.Any(c => string.Equals(c, cur, StringComparison.OrdinalIgnoreCase)))
            throw new BillingException(422, $"{cur} is not a currency this shop's billing site supports.");

        var product = (await RunB(c => _client.Products.ReadProduct(new MaxioAdvancedBilling.Requests.Products.ReadProductRequest { ProductId = pid }, cancellationToken: c), ct)).Product;
        var pricePointId = product?.DefaultProductPricePointId ?? throw new BillingException(422, "The plan has no default price point.");

        var claim = await ClaimAsync($"currency:{pid}:{cur}", "This currency price is already being set.");
        try
        {
            return await WriteCurrencyPriceAsync(pid, pricePointId, cur, price.Value, ct);
        }
        finally
        {
            await ReleaseAsync(claim);
        }
    }

    private async Task<(M.ProductPricePoint Point, M.CurrencyPrice? Existing)> ReadCurrencyPriceAsync(int productId, int pricePointId, string cur, CancellationToken ct)
    {
        var pp = (await RunB(c => _client.ProductPricePoints.ReadProductPricePoint(new MaxioAdvancedBilling.Requests.ProductPricePoints.ReadProductPricePointRequest
        {
            ProductId = MaxioAdvancedBilling.Models.AnyOf.ProductIdModel.Int(productId),
            PricePointId = MaxioAdvancedBilling.Models.AnyOf.PricePointIdModel.Int(pricePointId),
            CurrencyPrices = true,
        }, cancellationToken: c), ct)).PricePoint;
        var existing = pp.CurrencyPrices?.FirstOrDefault(p => string.Equals(p.Currency, cur, StringComparison.OrdinalIgnoreCase));
        return (pp, existing);
    }

    private async Task<CurrencyPriceView> WriteCurrencyPriceAsync(int productId, int pricePointId, string cur, decimal price, CancellationToken ct)
    {
        var (point, existing) = await ReadCurrencyPriceAsync(productId, pricePointId, cur, ct);
        if (existing?.Id != null)
        {
            await RunA<M.CurrencyPricesResponse, UpdateProductCurrencyPricesError>(c => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                new MaxioAdvancedBilling.Requests.ProductPricePoints.UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new M.UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = new[] { new M.UpdateCurrencyPrice { Id = existing.Id.Value, Price = (double)price } }
                    }
                }, NoRetry, c), CurrencyErr, ct);
        }
        else
        {
            await RunA<M.CurrencyPricesResponse, CreateProductCurrencyPricesError>(c => _client.ProductPricePoints.CreateProductCurrencyPrices(
                new MaxioAdvancedBilling.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new M.CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new[] { new M.CreateProductCurrencyPrice { Currency = cur, Price = (int)decimal.Round(price), Role = CurrencyPriceRole.Baseline } }
                    }
                }, NoRetry, c), CurrencyErr, ct);
            if (decimal.Round(price) != price)
            {
                var (_, made) = await ReadCurrencyPriceAsync(productId, pricePointId, cur, ct);
                if (made?.Id != null)
                    await RunA<M.CurrencyPricesResponse, UpdateProductCurrencyPricesError>(c => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                        new MaxioAdvancedBilling.Requests.ProductPricePoints.UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new M.UpdateCurrencyPricesRequest { CurrencyPrices = new[] { new M.UpdateCurrencyPrice { Id = made.Id.Value, Price = (double)price } } }
                        }, NoRetry, c), CurrencyErr, ct);
            }
        }
        var (_, after) = await ReadCurrencyPriceAsync(productId, pricePointId, cur, ct);
        if (after?.Price == null || (decimal)after.Price.Value != price)
            throw new BillingException(409, "The billing provider did not store that price as sent.");
        return new CurrencyPriceView(productId, cur, price);
    }

    private static string? MapErrors(M.ErrorArrayMapResponse1 b) =>
        b.Errors == null ? null : string.Join("; ", b.Errors.Select(kv => kv.Key + ": " + kv.Value.ToString()));

    private static string? CurrencyErr(UpdateProductCurrencyPricesError e) =>
        e.TryGetErrorArrayMapResponse1(out var b) ? MapErrors(b) : null;

    private static string? CurrencyErr(CreateProductCurrencyPricesError e) =>
        e.TryGetErrorArrayMapResponse1(out var b) ? MapErrors(b) : null;

    // ---------------------------------------------------------------- staff: next billing date

    public sealed record NextBilling(int SubscriptionId, string Date, DateTimeOffset? CurrentPeriodEndsAt);

    public async Task<NextBilling> SetNextBillingDateAsync(string id, string? date, CancellationToken ct)
    {
        var subId = ParseId(id);
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, as YYYY-MM-DD.");
        var sub = await ReadAnyAsync(subId, ct);
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var today = DateTimeOffset.UtcNow.ToOffset(offset).Date;
        if (day.Date <= today) throw new BillingException(400, "The next billing date must be in the future.");
        if (St(sub) is "canceled" or "expired") throw new BillingException(409, "A cancelled subscription is not billed.");

        var at = new DateTimeOffset(day.Date.AddHours(12), offset);
        M.SubscriptionResponse resp;
        try
        {
            resp = await RunA<M.SubscriptionResponse, UpdateSubscriptionError>(c => _client.Subscriptions.UpdateSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = subId,
                    Body = new M.UpdateSubscriptionRequest { Subscription = new M.UpdateSubscription { NextBillingAt = at } }
                }, NoRetry, c),
                e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null, ct);
        }
        catch (BillingException ex) when (ex.StatusCode is 502 or 504)
        {
            resp = new M.SubscriptionResponse { Subscription = await ReadAnyAsync(subId, ct) };
        }
        var after = await ReadAnyAsync(subId, ct);
        if (after.CurrentPeriodEndsAt == null || after.CurrentPeriodEndsAt.Value.ToOffset(offset).Date != day.Date)
            throw new BillingException(409, "The billing provider did not move the next billing date as requested.");
        return new NextBilling(subId, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), after.CurrentPeriodEndsAt);
    }
}
