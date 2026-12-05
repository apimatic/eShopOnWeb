using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(int Id, string Handle, string Name, long PriceInCents, int? Interval, string? IntervalUnit, string Brand);
public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int Id, string State, string? PlanHandle, string? PlanName, bool? Paid, DateTimeOffset? CurrentPeriodEndsAt);
public record UsageRowDto(int ComponentId, string? ComponentName, decimal Quantity);
public record UsageDto(int SubscriptionId, string Date, IReadOnlyList<UsageRowDto> Components, decimal Total, bool Truncated);
public record CurrencyPriceDto(int PlanId, string Currency, string? FormattedPrice, double? Price);

/// <summary>
/// All calls to Maxio. Every SDK call goes through <c>Run</c>, the single boundary that bounds the call,
/// turns SDK failures into <see cref="MaxioApiException"/> and settles writes whose outcome is unknown.
/// </summary>
public class MaxioBilling
{
    private const int PerPage = 200;
    private const int MaxPages = 25;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBilling> _logger;

    public MaxioBilling(MaxioAdvancedBillingClient client, CatalogContext db, UserManager<ApplicationUser> users,
        ILogger<MaxioBilling> logger)
    {
        _client = client;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // ------------------------------------------------------------------ error boundary

    private static MaxioApiException Fail(int status, string message, Exception? inner = null) => new(status, message, inner);

    private static string Describe(ErrorListResponse1 e) => string.Join("; ", e.Errors);

    /// <summary>Maps a Maxio refusal to the status the caller gets; 401/403/429 are ours, not the caller's.</summary>
    private static MaxioApiException Map(int status, string reason, Exception inner)
    {
        var text = string.IsNullOrWhiteSpace(reason) ? null : reason;
        if (status is 401 or 403) return Fail(502, "Billing provider unavailable.", inner);
        if (status == 429) return Fail(503, "Billing provider is busy, try again later.", inner);
        if (status == 404) return Fail(404, text ?? "Not found at the billing provider.", inner);
        if (status == 422) return Fail(409, text ?? "The billing provider refused the request.", inner);
        if (status is >= 400 and < 500) return Fail(status, text ?? "The billing provider refused the request.", inner);
        return Fail(502, "Billing provider error.", inner);
    }

    /// <summary>Case B operation (RawError).</summary>
    private async Task<T> Run<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct) where T : class
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await call(cts.Token);
        }
        catch (ApiException<RawError> ex)
        {
            throw Map((int)ex.StatusCode, SafeRaw(ex.Error), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw Unreadable(ex);
        }
        catch (AuthSchemeException ex)
        {
            throw Fail(502, "Billing provider credentials are missing or rejected.", ex);
        }
        catch (Exception ex) when (IsTransport(ex, ct))
        {
            throw Fail(504, "The billing provider did not answer in time.", ex);
        }
    }

    /// <summary>Case A operation with typed error <typeparamref name="TError"/>. <paramref name="reconcile"/> settles a write whose outcome is unknown.</summary>
    private async Task<T> Run<T, TError>(Func<CancellationToken, Task<T>> call, Func<TError, string?> describe, CancellationToken ct,
        Func<CancellationToken, Task<T?>>? reconcile = null) where T : class where TError : ApiError
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await call(cts.Token);
        }
        catch (ApiException<TError> ex)
        {
            string? reason = describe(ex.Error);
            if (reason == null && ex.Error.TryGetRawError(out var raw)) reason = SafeRaw(raw);
            throw Map((int)ex.StatusCode, reason ?? string.Empty, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw Unreadable(ex);
        }
        catch (AuthSchemeException ex)
        {
            throw Fail(502, "Billing provider credentials are missing or rejected.", ex);
        }
        catch (Exception ex) when (IsTransport(ex, ct))
        {
            // the write may still have landed: re-read provider state before answering
            _logger.LogError(ex, "Maxio write did not complete; settling the outcome");
            if (reconcile != null)
            {
                try
                {
                    using var rc = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    rc.CancelAfter(TimeSpan.FromSeconds(15));
                    var found = await reconcile(rc.Token);
                    if (found != null) return found;
                }
                catch (Exception rex) when (!ct.IsCancellationRequested)
                {
                    _logger.LogError(rex, "Could not re-read Maxio to settle an unknown outcome");
                }
            }
            throw Fail(504, "The billing provider did not answer in time; the outcome of the request is unknown.", ex);
        }
    }

    private static MaxioApiException Unreadable(ResponseDeserializationException ex)
    {
        var status = (int)ex.StatusCode;
        if (status is >= 400 and < 500 && status is not (401 or 403 or 429))
            return Map(status, string.Empty, ex);
        return Fail(502, "Billing provider returned a response that could not be processed.", ex);
    }

    private static bool IsTransport(Exception ex, CancellationToken callerToken)
        => ex is SdkConnectionException || (ex is OperationCanceledException && !callerToken.IsCancellationRequested);

    private static string SafeRaw(RawError raw)
    {
        try
        {
            var text = raw.ReadAsString();
            return text.Length > 300 ? text[..300] : text;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool IsNotFound(MaxioApiException e) => e.StatusCode == 404;

    // ------------------------------------------------------------------ claims (duplicate prevention)

    private async Task<bool> TryClaim(string key, CancellationToken ct)
    {
        try
        {
            _db.MaxioClaims.Add(new MaxioClaim { Key = Trim(key) });
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    private async Task Release(string key)
    {
        try
        {
            var claim = await _db.MaxioClaims.FindAsync(Trim(key));
            if (claim != null)
            {
                _db.MaxioClaims.Remove(claim);
                await _db.SaveChangesAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not release claim {Key}", key);
            _db.ChangeTracker.Clear();
        }
    }

    private static string Trim(string key) => key.Length > 256 ? key[..256] : key;

    // ------------------------------------------------------------------ site, plans

    private async Task<Site> ReadSite(CancellationToken ct)
    {
        var r = await Run(t => _client.Sites.ReadSite(cancellationToken: t), ct);
        return r.Site;
    }

    private async Task<(List<PlanDto> Plans, bool Truncated)> OfferedPlans(CancellationToken ct)
    {
        var brands = (await _db.CatalogBrands.AsNoTracking().Select(b => b.Brand).ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var plans = new List<PlanDto>();
        bool truncated = false;
        for (int page = 1; ; page++)
        {
            if (page > MaxPages) { truncated = true; break; }
            var current = page;
            var batch = await Run(t => _client.Products.ListProducts(
                new ListProductsRequest { Page = current, PerPage = PerPage }, cancellationToken: t), ct);
            foreach (var pr in batch)
            {
                var p = pr.Product;
                if (p?.Id == null || p.Handle == null || p.ArchivedAt != null || p.RequireCreditCard == true) continue;
                var brand = p.ProductFamily?.Name;
                if (brand == null || !brands.Contains(brand)) continue;
                plans.Add(new PlanDto(p.Id.Value, p.Handle, p.Name ?? p.Handle, p.PriceInCents ?? 0, p.Interval,
                    p.IntervalUnit?.Value, brand));
            }
            if (batch.Count < PerPage) break;
        }
        return (plans, truncated);
    }

    public async Task<PlanListDto> ListPlans(CancellationToken ct)
    {
        var (plans, truncated) = await OfferedPlans(ct);
        return new PlanListDto(plans, truncated);
    }

    private async Task<PlanDto> RequireOfferedPlanByHandle(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw Fail(400, "A plan handle is required.");
        var (plans, truncated) = await OfferedPlans(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan != null) return plan;
        if (truncated) throw Fail(503, "Could not confirm the plan is offered; try again later.");
        throw Fail(422, "plan not offered");
    }

    // ------------------------------------------------------------------ customer & ownership

    private async Task<int?> FindCustomer(string shopper, CancellationToken ct)
    {
        try
        {
            var found = await Run(t => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = shopper }, cancellationToken: t), ct);
            return found.Customer.Id;
        }
        catch (MaxioApiException e) when (IsNotFound(e))
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomer(string shopper, CancellationToken ct)
    {
        var id = await FindCustomer(shopper, ct);
        if (id.HasValue) return id.Value;

        var claimKey = "customer:" + shopper;
        if (!await TryClaim(claimKey, ct))
        {
            // another request is creating this customer: wait for it instead of creating a second one
            for (int i = 0; i < 10; i++)
            {
                await Task.Delay(500, ct);
                id = await FindCustomer(shopper, ct);
                if (id.HasValue) return id.Value;
            }
            throw Fail(409, "customer set-up already in progress");
        }

        try
        {
            var user = await _users.FindByNameAsync(shopper);
            var email = user?.Email;
            if (string.IsNullOrWhiteSpace(email)) throw Fail(422, "The signed-in user has no e-mail address on file.");
            var created = await Run<CustomerResponse, CreateCustomerError>(t => _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = shopper, LastName = "Shopper", Email = email, Reference = shopper }
                    }
                }, cancellationToken: t), _ => null, ct,
                reconcile: async t => await _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = shopper }, cancellationToken: t));
            return created.Customer.Id ?? throw Fail(502, "Billing provider returned no customer id.");
        }
        finally
        {
            await Release(claimKey);
        }
    }

    private async Task<Subscription> Read(int id, CancellationToken ct)
    {
        try
        {
            var r = await Run(t => _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), ct);
            return r.Subscription ?? throw Fail(502, "Billing provider returned no subscription.");
        }
        catch (MaxioApiException e) when (IsNotFound(e))
        {
            throw Fail(404, "subscription not found");
        }
    }

    private async Task<Subscription> Owned(int id, string shopper, CancellationToken ct)
    {
        var s = await Read(id, ct);
        if (!string.Equals(s.Customer?.Reference, shopper, StringComparison.Ordinal)) throw Fail(404, "subscription not found");
        return s;
    }

    private static SubscriptionDto ToDto(Subscription s, bool? paid = null)
        => new(s.Id ?? 0, s.State?.Value ?? "unknown", s.Product?.Handle, s.Product?.Name, paid, s.CurrentPeriodEndsAt);

    private static bool Is(Subscription s, params SubscriptionState[] states)
        => s.State != null && states.Any(x => s.State == x);

    // ------------------------------------------------------------------ F2 subscribe

    public async Task<SubscriptionDto> Subscribe(string shopper, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedPlanByHandle(planHandle, ct);
        var site = await ReadSite(ct);
        var customerId = await EnsureCustomer(shopper, ct);

        var claimKey = $"subscription:{shopper}:{plan.Handle}";
        if (!await TryClaim(claimKey, ct)) throw Fail(409, "subscription request already in progress");
        var reference = "sub-" + Guid.NewGuid().ToString("N");
        try
        {
            // the same plan twice while a live subscription exists (checked under the claim)
            var existing = await Run(t => _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: t), ct);
            if (existing.Any(e => e.Subscription?.Product?.Handle == plan.Handle
                                  && e.Subscription.State != null
                                  && !Is(e.Subscription, SubscriptionState.Canceled, SubscriptionState.Expired, SubscriptionState.FailedToCreate)))
                throw Fail(409, "already subscribed to this plan");

            var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            var created = await Run<SubscriptionResponse, CreateSubscriptionError>(t => _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                            Reference = reference
                        }
                    }
                }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var l) ? Describe(l) : null, ct,
                reconcile: async t =>
                {
                    try { return await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: t); }
                    catch (ApiException<FindSubscriptionError> fe) when (fe.Error.TryGetNoContent(out _)) { return null; }
                });
            return ToDto(created.Subscription ?? throw Fail(502, "Billing provider returned no subscription."));
        }
        finally
        {
            await Release(claimKey);
        }
    }

    // ------------------------------------------------------------------ F3 read + paid

    public async Task<SubscriptionDto> Get(string shopper, int id, CancellationToken ct)
    {
        var s = await Owned(id, shopper, ct);
        return ToDto(s, await IsPaid(s, ct));
    }

    private async Task<bool> IsPaid(Subscription s, CancellationToken ct)
    {
        if (Is(s, SubscriptionState.PastDue, SubscriptionState.Unpaid, SubscriptionState.SoftFailure)) return false;
        if (s.BalanceInCents is > 0) return false;
        decimal due = 0;
        bool complete = false;
        for (int page = 1; page <= MaxPages; page++)
        {
            var current = page;
            var r = await Run(t => _client.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = s.Id, Status = InvoiceStatus.Open, Page = current, PerPage = PerPage
            }, cancellationToken: t), ct);
            foreach (var inv in r.Invoices)
            {
                if (!string.IsNullOrWhiteSpace(inv.DueAmount))
                    due += decimal.Parse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture);
            }
            if (r.Invoices.Count < PerPage) { complete = true; break; }
        }
        if (!complete) throw Fail(503, "could not determine balance");
        return due <= 0;
    }

    // ------------------------------------------------------------------ F4 / F5 state changes

    public async Task<SubscriptionDto> Pause(string shopper, int id, CancellationToken ct)
    {
        var s = await Owned(id, shopper, ct);
        if (Is(s, SubscriptionState.OnHold)) return ToDto(s);
        if (!Is(s, SubscriptionState.Active, SubscriptionState.Trialing))
            throw Fail(409, $"a {s.State?.Value} subscription cannot be paused");
        var r = await Run<SubscriptionResponse, PauseSubscriptionError>(t => _client.SubscriptionStatus.PauseSubscription(
            new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            e => e.TryGetErrorListResponse1(out var l) ? Describe(l) : null, ct,
            reconcile: t => ReadIf(id, x => Is(x, SubscriptionState.OnHold), t));
        return ToDto(r.Subscription ?? await Read(id, ct));
    }

    public async Task<SubscriptionDto> Resume(string shopper, int id, CancellationToken ct)
    {
        var s = await Owned(id, shopper, ct);
        if (Is(s, SubscriptionState.Active, SubscriptionState.Trialing)) return ToDto(s);
        if (!Is(s, SubscriptionState.OnHold))
            throw Fail(409, Is(s, SubscriptionState.Canceled, SubscriptionState.Expired)
                ? "subscription is cancelled; use restart" : $"a {s.State?.Value} subscription cannot be resumed");
        var r = await Run<SubscriptionResponse, ResumeSubscriptionError>(t => _client.SubscriptionStatus.ResumeSubscription(
            new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            e => e.TryGetErrorListResponse1(out var l) ? Describe(l) : null, ct,
            reconcile: t => ReadIf(id, x => !Is(x, SubscriptionState.OnHold), t));
        return ToDto(r.Subscription ?? await Read(id, ct));
    }

    public async Task<SubscriptionDto> Cancel(string shopper, int id, CancellationToken ct)
    {
        var s = await Owned(id, shopper, ct);
        if (Is(s, SubscriptionState.Canceled)) return ToDto(s);
        var r = await Run<SubscriptionResponse, CancelSubscriptionError>(t => _client.SubscriptionStatus.CancelSubscription(
            new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            e => e.TryGetCancelSubscriptionErrorResponse(out var m) && m.TryGetErrorListResponse1(out var l) ? Describe(l) : null, ct,
            reconcile: t => ReadIf(id, x => Is(x, SubscriptionState.Canceled), t));
        return ToDto(r.Subscription ?? await Read(id, ct));
    }

    public async Task<SubscriptionDto> Restart(string shopper, int id, CancellationToken ct)
    {
        var s = await Owned(id, shopper, ct);
        if (!Is(s, SubscriptionState.Canceled, SubscriptionState.Expired, SubscriptionState.TrialEnded, SubscriptionState.Unpaid))
        {
            if (Is(s, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.OnHold, SubscriptionState.PastDue)) return ToDto(s);
            throw Fail(409, $"a {s.State?.Value} subscription cannot be restarted");
        }
        var r = await Run<SubscriptionResponse, ReactivateSubscriptionError>(t => _client.SubscriptionStatus.ReactivateSubscription(
            new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
            }, cancellationToken: t),
            e => e.TryGetErrorListResponse1(out var l) ? Describe(l) : null, ct,
            reconcile: t => ReadIf(id, x => !Is(x, SubscriptionState.Canceled, SubscriptionState.Expired), t));
        return ToDto(r.Subscription ?? await Read(id, ct));
    }

    private async Task<SubscriptionResponse?> ReadIf(int id, Func<Subscription, bool> pred, CancellationToken t)
    {
        var r = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t);
        return r.Subscription != null && pred(r.Subscription) ? r : null;
    }

    // ------------------------------------------------------------------ F6 switch

    public async Task<SubscriptionDto> Switch(string shopper, int id, string? planHandle, CancellationToken ct)
    {
        var s = await Owned(id, shopper, ct);
        var plan = await RequireOfferedPlanByHandle(planHandle, ct);
        if (string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase)) return ToDto(s);
        await Run<SubscriptionResponse, UpdateSubscriptionError>(t => _client.Subscriptions.UpdateSubscription(
            new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
            }, cancellationToken: t),
            e => e.TryGetErrorListResponse1(out var l) ? Describe(l) : null, ct,
            reconcile: t => ReadIf(id, x => x.Product?.Handle == plan.Handle, t));
        var after = await Read(id, ct);
        if (!string.Equals(after.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
            throw Fail(502, "The billing provider did not move the subscription to the new plan.");
        return ToDto(after);
    }

    // ------------------------------------------------------------------ F7 usage

    public async Task<UsageDto> Usage(string shopper, int id, DateOnly date, CancellationToken ct)
    {
        await Owned(id, shopper, ct);
        var components = await Run(t => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t), ct);
        var since = new DateTimeOffset(date.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(date.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var rows = new List<UsageRowDto>();
        bool truncated = false;
        foreach (var c in components.Select(x => x.Component).Where(x => x?.Id != null && x.Kind == ComponentKind.MeteredComponent))
        {
            var componentId = c!.Id!.Value;
            decimal sum = 0;
            for (int page = 1; ; page++)
            {
                if (page > MaxPages) { truncated = true; break; }
                var current = page;
                var batch = await Run(t => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = componentId,
                    SinceDate = since,
                    UntilDate = until,
                    Page = current,
                    PerPage = PerPage
                }, cancellationToken: t), ct);
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u?.CreatedAt == null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != date) continue;
                    sum += QuantityOf(u.Quantity);
                }
                if (batch.Count < PerPage) break;
            }
            rows.Add(new UsageRowDto(componentId, c.Name, sum));
        }
        return new UsageDto(id, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), rows, rows.Sum(r => r.Quantity), truncated);
    }

    private static decimal QuantityOf(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ------------------------------------------------------------------ F8 plans (staff)

    private static string Slug(string s) => Regex.Replace(s.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    public async Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, string? brand, int? brandId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw Fail(400, "name is required");
        if (monthlyPrice is null || monthlyPrice <= 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
            throw Fail(400, "monthlyPrice must be a positive amount with at most 2 decimals");
        string? brandName;
        if (brandId.HasValue)
            brandName = (await _db.CatalogBrands.AsNoTracking().FirstOrDefaultAsync(b => b.Id == brandId.Value, ct))?.Brand;
        else if (!string.IsNullOrWhiteSpace(brand))
            brandName = (await _db.CatalogBrands.AsNoTracking().ToListAsync(ct))
                .FirstOrDefault(b => string.Equals(b.Brand, brand.Trim(), StringComparison.OrdinalIgnoreCase))?.Brand;
        else throw Fail(400, "brand (or brandId) is required");
        if (brandName == null) throw Fail(422, "brand not in catalog");

        var familyId = await EnsureFamily(brandName, ct);
        var handle = Slug(brandName) + "-" + Slug(name);
        var claimKey = $"plan:{Slug(brandName)}:{Slug(name)}";
        if (!await TryClaim(claimKey, ct)) throw Fail(409, "plan already being created");
        try
        {
            var cents = (long)decimal.Round(monthlyPrice.Value * 100m);
            var created = await Run<ProductResponse, CreateProductError>(t => _client.Products.CreateProduct(
                new CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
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
                }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var l) ? Describe(l) : null, ct,
                reconcile: async t =>
                {
                    try { return await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t); }
                    catch (ApiException<RawError> ne) when ((int)ne.StatusCode == 404) { return null; }
                });
            var p = created.Product ?? throw Fail(502, "Billing provider returned no product.");
            return new PlanDto(p.Id ?? 0, p.Handle ?? handle, p.Name ?? name, p.PriceInCents ?? cents, p.Interval,
                p.IntervalUnit?.Value, brandName);
        }
        finally
        {
            await Release(claimKey);
        }
    }

    private async Task<int> EnsureFamily(string brandName, CancellationToken ct)
    {
        async Task<int?> Find()
        {
            var list = await Run(x => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: x), ct);
            return list.Select(f => f.ProductFamily)
                .FirstOrDefault(f => f?.Name != null && string.Equals(f.Name, brandName, StringComparison.OrdinalIgnoreCase))?.Id;
        }

        var id = await Find();
        if (id.HasValue) return id.Value;
        var claimKey = "family:" + Slug(brandName);
        if (!await TryClaim(claimKey, ct))
        {
            for (int i = 0; i < 10; i++)
            {
                await Task.Delay(500, ct);
                id = await Find();
                if (id.HasValue) return id.Value;
            }
            throw Fail(409, "plan already being created");
        }
        try
        {
            var created = await Run<ProductFamilyResponse, CreateProductFamilyError>(t => _client.ProductFamilies.CreateProductFamily(
                new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName } }
                }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var l) ? Describe(l) : null, ct,
                reconcile: async t =>
                {
                    var list = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t);
                    return list.FirstOrDefault(f => string.Equals(f.ProductFamily?.Name, brandName, StringComparison.OrdinalIgnoreCase));
                });
            return created.ProductFamily?.Id ?? throw Fail(502, "Billing provider returned no product family.");
        }
        finally
        {
            await Release(claimKey);
        }
    }

    // ------------------------------------------------------------------ F9 currency price (staff)

    public async Task<CurrencyPriceDto> AddCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw Fail(400, "currency is required");
        currency = currency.Trim().ToUpperInvariant();
        if (price is null || price <= 0 || price != decimal.Truncate(price.Value) || price > int.MaxValue)
            throw Fail(400, "price must be a positive whole number");

        ProductResponse product;
        try
        {
            product = await Run(t => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: t), ct);
        }
        catch (MaxioApiException e) when (IsNotFound(e)) { throw Fail(404, "plan not found"); }
        var (offered, truncated) = await OfferedPlans(ct);
        if (offered.All(p => p.Id != planId))
            throw Fail(truncated ? 503 : 404, truncated ? "Could not confirm the plan is offered; try again later." : "plan not found");
        var pricePointId = product.Product?.DefaultProductPricePointId ?? throw Fail(502, "Plan has no default price point.");

        var site = await ReadSite(ct);
        if (site.NonPrimaryCurrencies == null || !site.NonPrimaryCurrencies.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw Fail(422, "currency not enabled on site");

        var claimKey = $"currency:{planId}:{currency}";
        if (!await TryClaim(claimKey, ct)) throw Fail(409, "currency price already being set");
        try
        {
            var r = await Run<CurrencyPricesResponse, CreateProductCurrencyPricesError>(t => _client.ProductPricePoints.CreateProductCurrencyPrices(
                new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new[]
                        {
                            new CreateProductCurrencyPrice { Currency = currency, Price = (int)price.Value, Role = CurrencyPriceRole.Baseline }
                        }
                    }
                }, cancellationToken: t), _ => null, ct);
            var cp = r.CurrencyPrices.FirstOrDefault(x => string.Equals(x.Currency, currency, StringComparison.OrdinalIgnoreCase));
            return new CurrencyPriceDto(planId, currency, cp?.FormattedPrice, cp?.Price);
        }
        finally
        {
            await Release(claimKey);
        }
    }

    // ------------------------------------------------------------------ F10 next billing date (staff)

    public async Task<SubscriptionDto> SetNextBillingDate(int id, DateOnly date, DateOnly today, CancellationToken ct)
    {
        var s = await Read(id, ct);
        if (!Is(s, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue))
            throw Fail(409, "subscription will not renew in this state");
        if (date <= today) throw Fail(400, "next billing date must be in the future");
        var offset = s.CurrentPeriodEndsAt?.Offset ?? s.CreatedAt?.Offset ?? TimeSpan.Zero;
        var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), offset);
        await Run<SubscriptionResponse, UpdateSubscriptionError>(t => _client.Subscriptions.UpdateSubscription(
            new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
            }, cancellationToken: t),
            e => e.TryGetErrorListResponse1(out var l) ? Describe(l) : null, ct,
            reconcile: t => ReadIf(id, x => x.CurrentPeriodEndsAt != null && DateOnly.FromDateTime(x.CurrentPeriodEndsAt.Value.DateTime) == date, t));
        var after = await Read(id, ct);
        if (after.CurrentPeriodEndsAt == null || DateOnly.FromDateTime(after.CurrentPeriodEndsAt.Value.DateTime) != date)
            throw Fail(502, "The billing provider did not set the requested billing date.");
        return ToDto(after);
    }
}
