using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Req = MaxioAdvancedBilling.Requests;
using MSub = MaxioAdvancedBilling.Models.Subscription;
using MProduct = MaxioAdvancedBilling.Models.Product;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The one place that talks to Maxio. Maxio is the system of record: customers are tied to shoppers by
/// reference (the Identity user name), and a subscription belongs to a shopper when Maxio lists it
/// under that shopper's customer.
/// </summary>
public class MaxioBillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ClaimExpiry = TimeSpan.FromMinutes(5);
    private const string BrandHandlePrefix = "brand-";

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<MaxioBillingService> _log;

    public MaxioBillingService(MaxioAdvancedBillingClient client, CatalogContext db, UserManager<ApplicationUser> users,
        IReadRepository<CatalogBrand> brands, ILogger<MaxioBillingService> log)
    {
        _client = client;
        _db = db;
        _users = users;
        _brands = brands;
        _log = log;
    }

    // ------------------------------------------------------------------ error boundary

    private static string Join(IEnumerable<string>? errors) => errors == null ? "" : string.Join("; ", errors);

    private static string Reason(ApiException ex)
    {
        string? text = ex switch
        {
            ApiException<RawError> e => Truncate(e.Error.ReadAsString()),
            ApiException<CreateProductError> e => e.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null,
            ApiException<CreateProductFamilyError> e => e.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null,
            ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null,
            ApiException<UpdateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null,
            ApiException<PauseSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null,
            ApiException<ResumeSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null,
            ApiException<ReactivateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null,
            ApiException<CreateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var m) ? Truncate(JsonSerializer.Serialize(m.Errors)) : null,
            ApiException<UpdateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var m) ? Truncate(JsonSerializer.Serialize(m.Errors)) : null,
            _ => null,
        };
        return string.IsNullOrWhiteSpace(text) ? $"Maxio answered HTTP {(int)ex.StatusCode}." : text!;
    }

    private static string Truncate(string s) => s.Length > 500 ? s[..500] : s;

    private MaxioBillingException Translate(ApiException ex)
    {
        var status = (int)ex.StatusCode;
        _log.LogWarning("Maxio refused {Method} {Uri}: HTTP {Status}: {Reason}", ex.Method, ex.RequestUri?.AbsolutePath, status, Reason(ex));
        if (ex is ResponseDeserializationException)
            return new MaxioBillingException(502, "Maxio returned a response that could not be processed.", ex);
        return status switch
        {
            404 => new MaxioBillingException(404, "Maxio could not find it: " + Reason(ex), ex),
            401 or 403 => new MaxioBillingException(502, "The billing system rejected this application's credentials.", ex),
            429 => new MaxioBillingException(503, "The billing system is rate limiting; try again shortly.", ex),
            >= 400 and < 500 => new MaxioBillingException(422, "Maxio refused the request: " + Reason(ex), ex),
            _ => new MaxioBillingException(502, "The billing system failed to process the request.", ex),
        };
    }

    /// <summary>Runs a read, bounded by the total budget, translating SDK failures.</summary>
    private async Task<T> Read<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try { return await call(cts.Token); }
        catch (ApiException ex) { throw Translate(ex); }
        catch (SdkTimeoutException ex) { throw new MaxioBillingException(504, "The billing system did not answer in time.", ex); }
        catch (SdkConnectionException ex) { throw new MaxioBillingException(502, "The billing system is unreachable.", ex); }
        catch (AuthSchemeException ex) { throw new MaxioBillingException(502, "The billing system credentials are missing or rejected.", ex); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new MaxioBillingException(504, "The billing system did not answer in time."); }
    }

    /// <summary>
    /// Runs a write. If the connection fails after Maxio may have acted, the outcome is settled by
    /// re-reading with <paramref name="settle"/> (null = the write did not land) before answering.
    /// </summary>
    private async Task<T> Write<T>(Func<CancellationToken, Task<T>> call, Func<CancellationToken, Task<T?>> settle, CancellationToken ct)
        where T : class
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try { return await call(cts.Token); }
        catch (ApiException ex) { throw Translate(ex); }
        catch (AuthSchemeException ex) { throw new MaxioBillingException(502, "The billing system credentials are missing or rejected.", ex); }
        catch (Exception ex) when (ex is SdkConnectionException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            _log.LogError(ex, "Maxio write outcome unknown; re-reading to settle it");
            try
            {
                using var settleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                settleCts.CancelAfter(TimeSpan.FromSeconds(20));
                var found = await settle(settleCts.Token);
                if (found != null) return found;
            }
            catch (Exception inner) when (inner is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _log.LogError(inner, "Could not settle the unknown outcome of a Maxio write");
            }
            throw new MaxioBillingException(502, "The billing system did not confirm the change; it was not applied as far as could be verified. Check before retrying.", ex);
        }
    }

    // ------------------------------------------------------------------ claims

    private async Task<IAsyncDisposable> Claim(string key)
    {
        key = key.ToLowerInvariant();
        if (key.Length > 256) key = key[..256];
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var claim = new MaxioClaim { Key = key, CreatedUtc = DateTime.UtcNow };
            _db.MaxioClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync();
                return new ClaimRelease(_db, key);
            }
            catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException || ex is InvalidOperationException)
            {
                _db.Entry(claim).State = EntityState.Detached;
                // A claim whose holder died is expired so one crash cannot block the key forever.
                var existing = await _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key);
                if (existing != null && DateTime.UtcNow - existing.CreatedUtc > ClaimExpiry && attempt == 0)
                {
                    await ReleaseClaim(_db, key);
                    continue;
                }
                throw new DuplicateException("Another request for the same billing change is already in progress.");
            }
        }
        throw new DuplicateException("Another request for the same billing change is already in progress.");
    }

    private static async Task ReleaseClaim(CatalogContext db, string key)
    {
        var row = await db.MaxioClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (row != null)
        {
            db.MaxioClaims.Remove(row);
            await db.SaveChangesAsync();
        }
    }

    private sealed class ClaimRelease : IAsyncDisposable
    {
        private readonly CatalogContext _db;
        private readonly string _key;
        public ClaimRelease(CatalogContext db, string key) { _db = db; _key = key; }
        public async ValueTask DisposeAsync() => await ReleaseClaim(_db, _key);
    }

    // ------------------------------------------------------------------ caller / customer

    private async Task<ApplicationUser> ResolveUser(string? jwtName)
    {
        var user = string.IsNullOrWhiteSpace(jwtName) ? null : await _users.FindByNameAsync(jwtName);
        if (user == null) throw new MaxioBillingException(401, "The signed-in user could not be found.");
        return user;
    }

    private static string CustomerReference(ApplicationUser u) => u.UserName!.ToLowerInvariant();

    private async Task<int?> FindCustomerId(string reference, CancellationToken ct)
    {
        try
        {
            var r = await Read(t => _client.Customers.ReadCustomerByReference(new Req.Customers.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: t), ct);
            return r.Customer?.Id;
        }
        catch (MaxioBillingException ex) when (ex.StatusCode == 404) { return null; }
    }

    private async Task<int> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        var reference = CustomerReference(user);
        var id = await FindCustomerId(reference, ct);
        if (id != null) return id.Value;

        await using var claim = await Claim($"customer:{reference}");
        id = await FindCustomerId(reference, ct); // the winner of an earlier claim may have created it
        if (id != null) return id.Value;

        var email = user.Email ?? user.UserName!;
        var first = email.Split('@')[0];
        var created = await Write(
            t => _client.Customers.CreateCustomer(new Req.Customers.CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = first, LastName = "Shopper", Email = email, Reference = reference }
                }
            }, cancellationToken: t),
            async t =>
            {
                var again = await _client.Customers.ReadCustomerByReference(new Req.Customers.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: t);
                return again.Customer == null ? null : again;
            }, ct);
        return created.Customer?.Id ?? throw new MaxioBillingException(502, "Maxio did not return the new customer.");
    }

    private async Task<IReadOnlyList<MSub>> CustomerSubscriptions(int customerId, CancellationToken ct)
    {
        var list = await Read(t => _client.Customers.ListCustomerSubscriptions(new Req.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: t), ct);
        return list.Select(s => s.Subscription).Where(s => s != null).Select(s => s!).ToList();
    }

    private async Task OwnedSubscription(ApplicationUser user, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerId(CustomerReference(user), ct);
        if (customerId != null)
        {
            var subs = await CustomerSubscriptions(customerId.Value, ct);
            if (subs.Any(s => s.Id == subscriptionId)) return;
        }
        throw new MaxioBillingException(404, "Subscription not found.");
    }

    // ------------------------------------------------------------------ plans

    private static BrandDto? ToBrand(ProductFamily? f)
    {
        if (f?.Handle == null) return null;
        int? id = f.Handle.StartsWith(BrandHandlePrefix, StringComparison.Ordinal) && int.TryParse(f.Handle[BrandHandlePrefix.Length..], out var b) ? b : null;
        return new BrandDto(f.Handle, f.Name, id);
    }

    private static PlanDto ToPlan(MProduct p) => new(p.Id, p.Handle, p.Name, p.Description, p.PriceInCents,
        p.PriceInCents == null ? null : p.PriceInCents / 100m, p.Interval, p.IntervalUnit?.Value, ToBrand(p.ProductFamily));

    private static bool IsOffered(MProduct p) => p.ArchivedAt == null && p.RequireCreditCard != true;

    private async Task<(List<MProduct> Products, bool Truncated)> AllProducts(CancellationToken ct)
    {
        var all = new List<MProduct>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var p = page;
            var items = await Read(t => _client.Products.ListProducts(new Req.Products.ListProductsRequest { Page = p, PerPage = PageSize }, cancellationToken: t), ct);
            all.AddRange(items.Select(i => i.Product).Where(x => x != null).Select(x => x!));
            if (items.Count < PageSize) return (all, false);
        }
        return (all, true);
    }

    public async Task<PlanListDto> ListPlans(CancellationToken ct)
    {
        var (products, truncated) = await AllProducts(ct);
        return new PlanListDto(products.Where(IsOffered).Select(ToPlan).ToList(), truncated);
    }

    private async Task<MProduct> OfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new MaxioBillingException(400, "planHandle is required.");
        var (products, _) = await AllProducts(ct);
        var plan = products.FirstOrDefault(p => IsOffered(p) && string.Equals(p.Handle, handle, StringComparison.Ordinal));
        return plan ?? throw new MaxioBillingException(404, $"Plan '{handle}' is not available.");
    }

    // ------------------------------------------------------------------ subscriptions

    private static SubscriptionDto ToDto(MSub s)
    {
        if (s.Id == null) throw new MaxioBillingException(502, "Maxio returned a subscription without an id.");
        if (s.BalanceInCents == null) throw new MaxioBillingException(502, "Maxio did not report the subscription balance.");
        return new SubscriptionDto(s.Id.Value, s.Product?.Handle, s.Product?.Name, s.State?.Value ?? "unknown",
            s.BalanceInCents.Value <= 0, s.BalanceInCents.Value, s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    private async Task<MSub> ReadSub(int id, CancellationToken ct)
    {
        var r = await Read(t => _client.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), ct);
        return r.Subscription ?? throw new MaxioBillingException(502, "Maxio returned no subscription.");
    }

    private async Task<MSub> ReadRaw(int id, CancellationToken t)
    {
        var r = await _client.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t);
        return r.Subscription ?? throw new MaxioBillingException(502, "Maxio returned no subscription.");
    }

    private static bool Is(MSub s, params SubscriptionState[] states) =>
        s.State != null && states.Any(x => s.State == x);

    private static string StateName(MSub s) => s.State?.Value ?? "unknown";

    private static Func<CancellationToken, Task<SubscriptionResponse?>> Settled(Func<int, CancellationToken, Task<MSub>> read, int id, Func<MSub, bool> ok) =>
        async t => { var s = await read(id, t); return ok(s) ? new SubscriptionResponse { Subscription = s } : null; };

    private Func<CancellationToken, Task<SubscriptionResponse?>> Settle(int id, Func<MSub, bool> ok) =>
        Settled((i, t) => ReadRaw(i, t), id, ok);

    public async Task<SubscriptionDto> Subscribe(string? jwtName, string? planHandle, CancellationToken ct)
    {
        var user = await ResolveUser(jwtName);
        var plan = await OfferedPlan(planHandle, ct);
        var customerId = await EnsureCustomer(user, ct);

        var existing = await CustomerSubscriptions(customerId, ct);
        if (existing.Any(s => s.Product?.Handle == plan.Handle && !Is(s, SubscriptionState.Canceled, SubscriptionState.Expired)))
            throw new MaxioBillingException(409, $"You are already subscribed to plan '{plan.Handle}'.");

        var site = await Read(t => _client.Sites.ReadSite(cancellationToken: t), ct);
        var method = site.Site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        await using var claim = await Claim($"subscribe:{CustomerReference(user)}:{plan.Handle}");
        var reference = Guid.NewGuid().ToString("N");
        var created = await Write(
            t => _client.Subscriptions.CreateSubscription(new Req.Subscriptions.CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = method,
                        Reference = reference,
                    }
                }
            }, cancellationToken: t),
            async t =>
            {
                var subs = await _client.Customers.ListCustomerSubscriptions(new Req.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: t);
                var found = subs.FirstOrDefault(s => s.Subscription?.Reference == reference);
                return found == null ? null : new SubscriptionResponse { Subscription = found.Subscription };
            }, ct);

        var id = created.Subscription?.Id ?? throw new MaxioBillingException(502, "Maxio did not return the new subscription.");
        return ToDto(await ReadSub(id, ct));
    }

    public async Task<SubscriptionDto> GetSubscription(string? jwtName, int subscriptionId, CancellationToken ct)
    {
        var user = await ResolveUser(jwtName);
        await OwnedSubscription(user, subscriptionId, ct);
        return ToDto(await ReadSub(subscriptionId, ct));
    }

    public async Task<SubscriptionDto> Pause(string? jwtName, int id, CancellationToken ct)
    {
        var user = await ResolveUser(jwtName);
        await OwnedSubscription(user, id, ct);
        await using var claim = await Claim($"sub:{id}");
        var cur = await ReadSub(id, ct);
        if (Is(cur, SubscriptionState.OnHold, SubscriptionState.Paused)) throw new MaxioBillingException(409, "The subscription is already paused.");
        if (!Is(cur, SubscriptionState.Active, SubscriptionState.Trialing))
            throw new MaxioBillingException(409, $"A subscription in state '{StateName(cur)}' cannot be paused.");

        await Write(t => _client.SubscriptionStatus.PauseSubscription(new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            Settle(id, s => Is(s, SubscriptionState.OnHold, SubscriptionState.Paused)), ct);
        var after = await ReadSub(id, ct);
        if (!Is(after, SubscriptionState.OnHold, SubscriptionState.Paused))
            throw new MaxioBillingException(409, $"Maxio accepted the pause but the subscription is '{StateName(after)}'.");
        return ToDto(after);
    }

    public async Task<SubscriptionDto> Resume(string? jwtName, int id, CancellationToken ct)
    {
        var user = await ResolveUser(jwtName);
        await OwnedSubscription(user, id, ct);
        await using var claim = await Claim($"sub:{id}");
        var cur = await ReadSub(id, ct);
        if (Is(cur, SubscriptionState.Canceled)) throw new MaxioBillingException(409, "The subscription is cancelled; restart it instead.");
        if (!Is(cur, SubscriptionState.OnHold, SubscriptionState.Paused)) throw new MaxioBillingException(409, "The subscription is not paused.");

        await Write(t => _client.SubscriptionStatus.ResumeSubscription(new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            Settle(id, s => Is(s, SubscriptionState.Active, SubscriptionState.Trialing)), ct);
        var after = await ReadSub(id, ct);
        if (!Is(after, SubscriptionState.Active, SubscriptionState.Trialing))
            throw new MaxioBillingException(409, $"Maxio accepted the resume but the subscription is '{StateName(after)}'.");
        return ToDto(after);
    }

    public async Task<SubscriptionDto> Cancel(string? jwtName, int id, CancellationToken ct)
    {
        var user = await ResolveUser(jwtName);
        await OwnedSubscription(user, id, ct);
        await using var claim = await Claim($"sub:{id}");
        var cur = await ReadSub(id, ct);
        if (Is(cur, SubscriptionState.Canceled, SubscriptionState.Expired)) throw new MaxioBillingException(409, $"The subscription is already {StateName(cur)}.");

        await Write(t => _client.SubscriptionStatus.CancelSubscription(new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            Settle(id, s => Is(s, SubscriptionState.Canceled)), ct);
        var after = await ReadSub(id, ct);
        if (!Is(after, SubscriptionState.Canceled))
            throw new MaxioBillingException(409, $"Maxio accepted the cancellation but the subscription is '{StateName(after)}'.");
        return ToDto(after);
    }

    private Task Reactivate(int id, CancellationToken ct) =>
        Write(t => _client.SubscriptionStatus.ReactivateSubscription(new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = true },
            }, cancellationToken: t),
            Settle(id, s => Is(s, SubscriptionState.Active, SubscriptionState.Trialing)), ct);

    public async Task<SubscriptionDto> Restart(string? jwtName, int id, CancellationToken ct)
    {
        var user = await ResolveUser(jwtName);
        await OwnedSubscription(user, id, ct);
        await using var claim = await Claim($"sub:{id}");
        var cur = await ReadSub(id, ct);
        if (!Is(cur, SubscriptionState.Canceled)) throw new MaxioBillingException(409, "Only a cancelled subscription can be restarted.");

        await Reactivate(id, ct);
        var after = await ReadSub(id, ct);
        if (!Is(after, SubscriptionState.Active, SubscriptionState.Trialing))
            throw new MaxioBillingException(409, $"Maxio accepted the restart but the subscription is '{StateName(after)}'.");
        return ToDto(after);
    }

    public async Task<SubscriptionDto> Switch(string? jwtName, int id, string? planHandle, CancellationToken ct)
    {
        var user = await ResolveUser(jwtName);
        await OwnedSubscription(user, id, ct);
        var plan = await OfferedPlan(planHandle, ct);
        await using var claim = await Claim($"sub:{id}");
        var cur = await ReadSub(id, ct);
        if (cur.Product?.Handle == plan.Handle) throw new MaxioBillingException(409, "The subscription is already on that plan.");
        if (Is(cur, SubscriptionState.Expired, SubscriptionState.FailedToCreate, SubscriptionState.Pending, SubscriptionState.Suspended))
            throw new MaxioBillingException(409, $"A subscription in state '{StateName(cur)}' cannot be switched.");

        await Write(t => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest
                {
                    Subscription = new UpdateSubscription { ProductHandle = plan.Handle, ProductChangeDelayed = false }
                }
            }, cancellationToken: t),
            Settle(id, s => s.Product?.Handle == plan.Handle), ct);

        if (Is(cur, SubscriptionState.Canceled))
        {
            // A cancelled subscription is on the new plan but still stopped: bring it back.
            try { await Reactivate(id, ct); }
            catch (MaxioBillingException ex)
            {
                throw new MaxioBillingException(409, $"The subscription was moved to '{plan.Handle}' but could not be restarted: {ex.Message}", ex);
            }
        }

        var after = await ReadSub(id, ct);
        if (after.Product?.Handle != plan.Handle)
            throw new MaxioBillingException(409, $"Maxio accepted the switch but the subscription is on '{after.Product?.Handle}'.");
        if (Is(cur, SubscriptionState.Canceled) && !Is(after, SubscriptionState.Active, SubscriptionState.Trialing))
            throw new MaxioBillingException(409, $"The subscription is on '{plan.Handle}' but is '{StateName(after)}', not active.");
        return ToDto(after);
    }

    // ------------------------------------------------------------------ usage

    private static decimal Qty(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    public async Task<UsageDto> Usage(string? jwtName, int id, DateOnly day, CancellationToken ct)
    {
        var user = await ResolveUser(jwtName);
        await OwnedSubscription(user, id, ct);

        var comps = await Read(t => _client.SubscriptionComponents.ListSubscriptionComponents(new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t), ct);
        var metered = comps.Select(c => c.Component)
            .Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent).ToList();

        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        var result = new List<ComponentUsageDto>();
        foreach (var c in metered)
        {
            var componentId = c!.ComponentId!.Value;
            var entries = new List<UsageEntryDto>();
            var truncated = true;
            for (var page = 1; page <= MaxPages; page++)
            {
                var p = page;
                var items = await Read(t => _client.SubscriptionComponents.ListUsages(new Req.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = componentId,
                    SinceDate = since,
                    UntilDate = until,
                    Page = p,
                    PerPage = PageSize,
                }, cancellationToken: t), ct);
                foreach (var u in items.Select(i => i.Usage).Where(u => u != null))
                {
                    // the calendar day, in the offset Maxio recorded it with
                    if (u!.CreatedAt != null && DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) == day)
                        entries.Add(new UsageEntryDto(u.Id, Qty(u.Quantity), u.Memo, u.CreatedAt));
                }
                if (items.Count < PageSize) { truncated = false; break; }
            }
            result.Add(new ComponentUsageDto(componentId, c.Name, c.UnitName, entries.Sum(e => e.Quantity), entries, truncated));
        }
        return new UsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result);
    }

    // ------------------------------------------------------------------ staff

    private async Task<PlanDto> ReadPlanById(int id, CancellationToken ct)
    {
        var r = await Read(t => _client.Products.ReadProduct(new Req.Products.ReadProductRequest { ProductId = id }, cancellationToken: t), ct);
        return ToPlan(r.Product ?? throw new MaxioBillingException(502, "Maxio returned no product."));
    }

    public async Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, int? brandId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new MaxioBillingException(400, "name is required.");
        if (monthlyPrice == null || monthlyPrice < 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
            throw new MaxioBillingException(400, "monthlyPrice is required, must not be negative and has at most 2 decimals.");
        if (brandId == null) throw new MaxioBillingException(400, "brandId is required.");
        var brand = await _brands.GetByIdAsync(brandId.Value, ct);
        if (brand == null) throw new MaxioBillingException(400, $"Brand {brandId} is not in the catalog.");

        var handle = Slug(name!);
        if (handle.Length == 0) throw new MaxioBillingException(400, "name must contain letters or digits.");
        var familyHandle = BrandHandlePrefix + brand.Id;

        await using var planClaim = await Claim($"plan:{handle}");
        var taken = true;
        try
        {
            await Read(t => _client.Products.ReadProductByHandle(new Req.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t), ct);
        }
        catch (MaxioBillingException ex) when (ex.StatusCode == 404) { taken = false; }
        if (taken) throw new MaxioBillingException(409, $"A plan with handle '{handle}' already exists.");

        await EnsureFamily(familyHandle, brand.Brand, ct);

        var cents = (long)(monthlyPrice.Value * 100m);
        var created = await Write(
            t => _client.Products.CreateProduct(new Req.Products.CreateProductRequest
            {
                ProductFamilyId = "handle:" + familyHandle,
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name!.Trim(),
                        Handle = handle,
                        Description = name.Trim(),
                        PriceInCents = cents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        RequireCreditCard = false,
                    }
                }
            }, cancellationToken: t),
            async t =>
            {
                var r = await _client.Products.ReadProductByHandle(new Req.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t);
                return r.Product == null ? null : r;
            }, ct);
        var id = created.Product?.Id ?? throw new MaxioBillingException(502, "Maxio did not return the new plan.");
        var plan = await ReadPlanById(id, ct);
        if (plan.PriceInCents != cents || plan.Brand?.Handle != familyHandle)
            throw new MaxioBillingException(502, "Maxio created the plan but it does not read back as requested.");
        return plan;
    }

    private async Task EnsureFamily(string handle, string brandName, CancellationToken ct)
    {
        async Task<bool> Exists(CancellationToken t)
        {
            var fams = await _client.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: t);
            return fams.Any(f => f.ProductFamily?.Handle == handle);
        }
        if (await Read(Exists, ct)) return;

        await using var claim = await Claim($"family:{handle}");
        if (await Read(Exists, ct)) return;
        await Write(
            t => _client.ProductFamilies.CreateProductFamily(new Req.ProductFamilies.CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName, Handle = handle } }
            }, cancellationToken: t),
            async t =>
            {
                var fams = await _client.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: t);
                return fams.FirstOrDefault(x => x.ProductFamily?.Handle == handle);
            }, ct);
    }

    private static string Slug(string name)
    {
        var chars = name.Trim().ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray();
        var s = new string(chars);
        while (s.Contains("--")) s = s.Replace("--", "-");
        return s.Trim('-');
    }

    public async Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new MaxioBillingException(400, "currency is required.");
        if (price == null || price < 0) throw new MaxioBillingException(400, "price is required and must not be negative.");
        currency = currency.Trim().ToUpperInvariant();
        var want = (double)price.Value;

        var site = (await Read(t => _client.Sites.ReadSite(cancellationToken: t), ct)).Site;
        var allowed = site?.NonPrimaryCurrencies ?? new List<string>();
        if (!allowed.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new MaxioBillingException(400, $"'{currency}' is not an additional currency enabled on the billing site (enabled: {(allowed.Count == 0 ? "none" : string.Join(", ", allowed))}).");

        var found = await Read(t => _client.Products.ListProducts(new Req.Products.ListProductsRequest { Filter = new ListProductsFilter { Ids = new[] { planId } } }, cancellationToken: t), ct);
        var product = found.Select(f => f.Product).FirstOrDefault(p => p?.Id == planId);
        if (product == null || !IsOffered(product)) throw new MaxioBillingException(404, "Plan not found.");
        var pricePointId = product.DefaultProductPricePointId ?? throw new MaxioBillingException(409, "The plan has no default price point.");

        await using var claim = await Claim($"price:{planId}:{currency}");

        async Task<ProductPricePoint> ReadPoint(CancellationToken t)
        {
            var r = await _client.ProductPricePoints.ReadProductPricePoint(new Req.ProductPricePoints.ReadProductPricePointRequest
            {
                ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true
            }, cancellationToken: t);
            return r.PricePoint ?? throw new MaxioBillingException(502, "Maxio returned no price point.");
        }
        CurrencyPrice? Pick(ProductPricePoint p) =>
            p.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));

        var existing = Pick(await Read(ReadPoint, ct));

        if (existing?.Id == null)
        {
            await Write(t => _client.ProductPricePoints.CreateProductCurrencyPrices(new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = pricePointId,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = new[] { new CreateProductCurrencyPrice { Currency = currency, Price = (int)Math.Round(price.Value, MidpointRounding.AwayFromZero), Role = CurrencyPriceRole.Baseline } }
                }
            }, cancellationToken: t),
            async t => Pick(await ReadPoint(t)) != null ? new CurrencyPricesResponse { CurrencyPrices = new List<CurrencyPrice>() } : null, ct);
            existing = Pick(await Read(ReadPoint, ct));
        }

        if (existing?.Id != null && existing.Price != want)
        {
            var cid = existing.Id.Value;
            await Write(t => _client.ProductPricePoints.UpdateProductCurrencyPrices(new Req.ProductPricePoints.UpdateProductCurrencyPricesRequest
            {
                ProductPricePointId = pricePointId,
                Body = new UpdateCurrencyPricesRequest { CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = cid, Price = want } } }
            }, cancellationToken: t),
            async t => Pick(await ReadPoint(t))?.Price == want ? new CurrencyPricesResponse { CurrencyPrices = new List<CurrencyPrice>() } : null, ct);
        }

        var final = Pick(await Read(ReadPoint, ct));
        if (final?.Price == null || final.Price != want)
            throw new MaxioBillingException(409, $"Maxio accepted the price but it reads back as {final?.Price}.");
        return new CurrencyPriceDto(planId, pricePointId, currency, (decimal)final.Price.Value);
    }

    public async Task<SubscriptionDto> SetNextBillingDate(int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new MaxioBillingException(400, "date must be a real calendar date in YYYY-MM-DD form.");
        if (day <= DateOnly.FromDateTime(DateTime.UtcNow))
            throw new MaxioBillingException(400, "date must be in the future.");

        await using var claim = await Claim($"sub:{id}");
        var cur = await ReadSub(id, ct);
        if (!Is(cur, SubscriptionState.Active, SubscriptionState.Trialing))
            throw new MaxioBillingException(409, $"A subscription in state '{StateName(cur)}' is not billed on a date; resume or restart it first.");
        var anchor = cur.CurrentPeriodEndsAt ?? throw new MaxioBillingException(409, "The subscription has no current period end to take the time of day from.");

        var target = new DateTimeOffset(day.ToDateTime(TimeOnly.FromTimeSpan(anchor.TimeOfDay)), anchor.Offset);
        await Write(t => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
            }, cancellationToken: t),
            Settle(id, s => s.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.DateTime) == day), ct);

        var after = await ReadSub(id, ct);
        if (after.CurrentPeriodEndsAt is not { } ends || DateOnly.FromDateTime(ends.DateTime) != day)
            throw new MaxioBillingException(409, $"Maxio accepted the date but the next billing reads back as {after.CurrentPeriodEndsAt:O}.");
        return ToDto(after);
    }
}
