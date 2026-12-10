using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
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
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using MaxioSubscription = MaxioAdvancedBilling.Models.Subscription;
using MaxioProduct = MaxioAdvancedBilling.Models.Product;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio (the system of record). Every failure the application cannot carry out
/// is a <see cref="BillingException"/> carrying the HTTP status and a reason.
/// </summary>
public class BillingService
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private const string BrandPrefix = "Brand: ";
    private const string FamilyHandle = "eshop-plans";
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, CatalogContext db, IReadRepository<CatalogBrand> brands, ILogger<BillingService> logger)
    {
        _client = client;
        _db = db;
        _brands = brands;
        _logger = logger;
    }

    // ---------------------------------------------------------------- budget & error translation

    /// <summary>One overall budget per request. Reads also stop when the caller goes away; writes never do.</summary>
    private sealed class Tokens : IDisposable
    {
        private readonly CancellationTokenSource _total = new(Budget);
        private readonly CancellationTokenSource _read;
        public Tokens(CancellationToken aborted) { _read = CancellationTokenSource.CreateLinkedTokenSource(_total.Token, aborted); }
        public CancellationToken Read => _read.Token;
        public CancellationToken Write => _total.Token;
        public void Dispose() { _read.Dispose(); _total.Dispose(); }
    }

    private static BillingException Translate(ApiException ex)
    {
        var code = (int)ex.StatusCode;
        return code switch
        {
            404 => new BillingException(404, "Not found at the billing system.", ex),
            409 => new BillingException(409, "The billing system refused the request because of a conflict.", ex),
            401 or 403 => new BillingException(502, "The billing system is unavailable.", ex),
            429 => new BillingException(503, "The billing system is busy, try again shortly.", ex),
            >= 400 and < 500 => new BillingException(422, "The billing system refused the request (HTTP " + code + ").", ex),
            _ => new BillingException(502, "The billing system failed (HTTP " + code + ").", ex),
        };
    }

    private async Task<T> Call<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (ApiException ex)
        {
            _logger.LogWarning("Maxio call failed with HTTP {Status}: {Message}", (int)ex.StatusCode, ex.Message);
            throw Translate(ex);
        }
        catch (SdkConnectionException ex) { _logger.LogError(ex, "Maxio unreachable or timed out"); throw new BillingException(502, "The billing system is unreachable.", ex); }
        catch (AuthSchemeException ex) { _logger.LogError(ex, "Maxio credentials rejected"); throw new BillingException(502, "The billing system is unavailable.", ex); }
    }

    /// <summary>A lookup where 404 means "absent".</summary>
    private async Task<T?> CallOrNull<T>(Func<Task<T>> call) where T : class
    {
        try { return await Call(call); }
        catch (BillingException ex) when (ex.Status == 404) { return null; }
    }

    /// <summary>
    /// A write. When the connection fails after Maxio may have acted, the outcome is settled by re-reading
    /// (<paramref name="settle"/> returns the result when the write demonstrably landed, else null).
    /// </summary>
    private async Task<T> Write<T>(Func<Task<T>> write, Func<Task<T?>> settle) where T : class
    {
        try { return await write(); }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio write outcome unknown, re-reading");
            T? found = null;
            try { found = await settle(); } catch (Exception inner) { _logger.LogWarning(inner, "Re-read after unknown outcome failed"); }
            if (found != null) return found;
            throw new BillingException(502, "The outcome of the request is unknown; check the subscription before retrying.", ex);
        }
        catch (ApiException ex)
        {
            _logger.LogWarning("Maxio write refused with HTTP {Status}: {Message}", (int)ex.StatusCode, ex.Message);
            throw Translate(ex);
        }
        catch (AuthSchemeException ex) { throw new BillingException(502, "The billing system is unavailable.", ex); }
    }

    // ---------------------------------------------------------------- claims (one Maxio write per intent)

    private async Task<bool> TryClaim(string key)
    {
        _db.ChangeTracker.Clear();
        try
        {
            _db.MaxioClaims.Add(new MaxioClaim { ClaimKey = key, State = MaxioClaim.Open, TakenAtUtc = DateTime.UtcNow });
            await _db.SaveChangesAsync(CancellationToken.None);
            _db.ChangeTracker.Clear();
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    private async Task DropClaim(string key)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.ClaimKey == key, CancellationToken.None);
        if (row != null) { _db.MaxioClaims.Remove(row); await _db.SaveChangesAsync(CancellationToken.None); }
        _db.ChangeTracker.Clear();
    }

    private async Task CompleteClaim(string key, object result)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.ClaimKey == key, CancellationToken.None);
        if (row == null) return;
        row.State = MaxioClaim.Done;
        row.ResultJson = JsonSerializer.Serialize(result);
        await _db.SaveChangesAsync(CancellationToken.None);
        _db.ChangeTracker.Clear();
    }

    /// <summary>
    /// claim -> (find existing | write) -> record result. A second request for the same key waits for the first
    /// request's result and returns it; a released claim is retaken; an abandoned claim (older than the budget) is
    /// settled by <paramref name="find"/> (re-reading Maxio) and otherwise retaken.
    /// </summary>
    private async Task<T> Claimed<T>(string key, Func<Task<T?>> find, Func<Task<T>> create) where T : class
    {
        var deadline = DateTime.UtcNow + Budget;
        while (true)
        {
            if (await TryClaim(key))
            {
                try
                {
                    var result = await find() ?? await create();
                    await CompleteClaim(key, result);
                    return result;
                }
                catch
                {
                    await DropClaim(key); // refused or failed: free the key
                    throw;
                }
            }

            _db.ChangeTracker.Clear();
            var row = await _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimKey == key, CancellationToken.None);
            if (row == null) continue; // released
            if (row.State == MaxioClaim.Done)
            {
                // a finished claim is only honoured while Maxio still shows the record
                var existing = await find();
                if (existing != null) return existing;
                await DropClaim(key);
                continue;
            }
            if (DateTime.UtcNow - row.TakenAtUtc > Budget)
            {
                // abandoned: settle from the provider, else take over
                var existing = await find();
                if (existing != null)
                {
                    await CompleteClaim(key, existing);
                    return existing;
                }
                await DropClaim(key);
                continue;
            }
            if (DateTime.UtcNow > deadline)
                throw new BillingException(503, "An identical request is still being processed, try again shortly.");
            await Task.Delay(250, CancellationToken.None);
        }
    }

    // ---------------------------------------------------------------- plans

    private static string? BrandOf(MaxioProduct p)
    {
        var first = p.Description?.Split('\n', 2)[0].Trim();
        return first != null && first.StartsWith(BrandPrefix, StringComparison.Ordinal) ? first[BrandPrefix.Length..].Trim() : null;
    }

    private static PlanDto ToPlan(MaxioProduct p, string? currency) =>
        new(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", (p.PriceInCents ?? 0) / 100m, currency, BrandOf(p));

    /// <summary>The plans this application offers: the site's non-archived products that need no card.</summary>
    private async Task<List<MaxioProduct>> OfferedProducts(CancellationToken ct)
    {
        const int perPage = 200, maxPages = 50;
        var all = new List<MaxioProduct>();
        for (var page = 1; page <= maxPages; page++)
        {
            var batch = await Call(() => _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = perPage }, cancellationToken: ct));
            foreach (var item in batch)
            {
                var p = item.Product;
                if (p?.Id == null || string.IsNullOrEmpty(p.Handle) || p.ArchivedAt != null) continue;
                if (p.RequireCreditCard == true) continue; // cannot be subscribed to without card details
                all.Add(p);
            }
            if (batch.Count < perPage) return all;
        }
        throw new BillingException(502, "The plan catalogue is too large to read completely.");
    }

    private async Task<MaxioProduct> OfferedByHandle(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var plan = (await OfferedProducts(ct)).FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        return plan ?? throw new BillingException(404, "No such plan is on offer.");
    }

    public async Task<PlanListResponse> ListPlans(CancellationToken aborted)
    {
        using var t = new Tokens(aborted);
        var site = await Call(() => _client.Sites.ReadSite(cancellationToken: t.Read));
        var plans = (await OfferedProducts(t.Read)).Select(p => ToPlan(p, site.Site?.Currency)).ToList();
        return new PlanListResponse(plans, true);
    }

    // ---------------------------------------------------------------- subscribing

    private static string Reference(string? userName) =>
        string.IsNullOrWhiteSpace(userName) ? throw new BillingException(401, "A signed-in user is required.") : userName;

    private record IdRef(int Id);

    private async Task<int> EnsureCustomer(string reference, Tokens t)
    {
        async Task<IdRef?> Find()
        {
            var r = await CallOrNull(() => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: t.Read));
            return r?.Customer?.Id is { } id ? new IdRef(id) : null;
        }
        // The Maxio customer of the person behind the JWT; its reference is the JWT user name.
        var customer = await Claimed("cust:" + reference, Find, async () =>
        {
            var at = reference.IndexOf('@');
            if (at <= 0 || at == reference.Length - 1)
                throw new BillingException(400, "The account has no e-mail style user name, so it cannot be billed.");
            var created = await Write(
                () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = reference[..at], LastName = "eShop", Email = reference, Reference = reference }
                    }
                }, NoRetry, t.Write),
                async () => await Find() is { } f ? new CustomerResponse { Customer = new Customer { Id = f.Id } } : null);
            return new IdRef(created.Customer?.Id ?? throw new BillingException(502, "The billing system returned no customer."));
        });
        return customer.Id;
    }

    private async Task<SubscriptionDto?> FindLiveSubscription(int customerId, string handle, CancellationToken ct)
    {
        var subs = await Call(() => _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct));
        var live = subs.Select(s => s.Subscription)
            .Where(s => s != null && s.Product?.Handle == handle && s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired)
            .OrderByDescending(s => s!.Id).FirstOrDefault();
        return live == null ? null : ToDto(live, null, null);
    }

    public async Task<SubscriptionDto> Subscribe(string? userName, string? planHandle, CancellationToken aborted)
    {
        var reference = Reference(userName);
        using var t = new Tokens(aborted);
        var plan = await OfferedByHandle(planHandle, t.Read);
        var site = await Call(() => _client.Sites.ReadSite(cancellationToken: t.Read));
        CollectionMethod method = site.Site?.RelationshipInvoicingEnabled switch
        {
            true => CollectionMethod.Remittance,
            false => CollectionMethod.Invoice,
            _ => throw new BillingException(502, "The billing site's invoicing setup could not be determined."),
        };
        var customerId = await EnsureCustomer(reference, t);
        var handle = plan.Handle!;
        return await Claimed("sub:" + reference + ":" + handle,
            () => FindLiveSubscription(customerId, handle, t.Read),
            async () =>
            {
                return await Write(
                    async () =>
                    {
                        var created = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription { ProductHandle = handle, CustomerId = customerId, PaymentCollectionMethod = method }
                            }
                        }, NoRetry, t.Write);
                        var s = created.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
                        return ToDto(s, null, null);
                    },
                    () => FindLiveSubscription(customerId, handle, t.Write));
            });
    }

    // ---------------------------------------------------------------- reading

    private static SubscriptionDto ToDto(MaxioSubscription s, bool? paid, string? determination) =>
        new(s.Id ?? 0, s.State?.Value ?? "unknown", s.Product?.Handle, s.Product?.Name, paid, determination);

    private async Task<MaxioSubscription> Owned(int id, string reference, CancellationToken ct)
    {
        var r = await CallOrNull(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        var s = r?.Subscription;
        // Someone else's subscription looks exactly like a missing one.
        if (s == null || !string.Equals(s.Customer?.Reference, reference, StringComparison.Ordinal))
            throw new BillingException(404, "No such subscription.");
        return s;
    }

    public async Task<SubscriptionDto> GetSubscription(string? userName, int id, CancellationToken aborted)
    {
        var reference = Reference(userName);
        using var t = new Tokens(aborted);
        var s = await Owned(id, reference, t.Read);
        if (s.BalanceInCents == null)
            throw new BillingException(502, "The amount owed on this subscription could not be determined.");

        // owes nothing: no balance, no open invoice with an amount due, and not in a state that means money is overdue
        var paid = s.BalanceInCents == 0
            && s.State != SubscriptionState.PastDue && s.State != SubscriptionState.Unpaid && s.State != SubscriptionState.SoftFailure;
        string? determination = null;
        if (paid)
        {
            const int perPage = 200, maxPages = 20;
            var complete = false;
            for (var page = 1; page <= maxPages && paid; page++)
            {
                var p = page;
                var r = await Call(() => _client.Invoices.ListInvoices(new ListInvoicesRequest { SubscriptionId = id, Status = InvoiceStatus.Open, Page = p, PerPage = perPage }, cancellationToken: t.Read));
                var invoices = r.Invoices ?? new List<Invoice>();
                if (invoices.Any(i => !decimal.TryParse(i.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) || due > 0))
                    paid = false;
                if (invoices.Count < perPage) { complete = true; break; }
            }
            if (paid && !complete) { paid = false; determination = "incomplete"; }
        }
        return ToDto(s, paid, determination);
    }

    // ---------------------------------------------------------------- state changes

    private static bool Is(MaxioSubscription s, params SubscriptionState[] states) => s.State != null && states.Any(x => s.State == x);

    private async Task<SubscriptionDto> Transition(int id, string reference, Func<MaxioSubscription, string?> precondition,
        Func<Tokens, Task<SubscriptionResponse>> act, Func<MaxioSubscription, bool> landed, CancellationToken aborted)
    {
        using var t = new Tokens(aborted);
        var s = await Owned(id, reference, t.Read);
        var refusal = precondition(s);
        if (refusal != null) throw new BillingException(409, refusal);
        var result = await Write(() => act(t), async () =>
        {
            var again = (await CallOrNull(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t.Write)))?.Subscription;
            return again != null && landed(again) ? new SubscriptionResponse { Subscription = again } : null;
        });
        var updated = result.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
        return ToDto(updated, null, null);
    }

    public Task<SubscriptionDto> Pause(string? userName, int id, CancellationToken aborted) =>
        Transition(id, Reference(userName),
            s => Is(s, SubscriptionState.Active, SubscriptionState.Trialing) ? null : $"A subscription in state '{s.State?.Value}' cannot be paused.",
            t => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, t.Write),
            s => Is(s, SubscriptionState.OnHold), aborted);

    public Task<SubscriptionDto> Resume(string? userName, int id, CancellationToken aborted) =>
        Transition(id, Reference(userName),
            s => Is(s, SubscriptionState.OnHold) ? null : $"A subscription in state '{s.State?.Value}' is not paused.",
            t => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, t.Write),
            s => Is(s, SubscriptionState.Active, SubscriptionState.Trialing), aborted);

    public Task<SubscriptionDto> Cancel(string? userName, int id, CancellationToken aborted) =>
        Transition(id, Reference(userName),
            s => Is(s, SubscriptionState.Canceled, SubscriptionState.Expired) ? $"The subscription is already {s.State?.Value}." : null,
            t => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, NoRetry, t.Write),
            s => Is(s, SubscriptionState.Canceled), aborted);

    public Task<SubscriptionDto> Restart(string? userName, int id, CancellationToken aborted) =>
        Transition(id, Reference(userName),
            s => Is(s, SubscriptionState.Canceled) ? null : "Only a cancelled subscription can be restarted.",
            t => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
            }, NoRetry, t.Write),
            s => Is(s, SubscriptionState.Active, SubscriptionState.Trialing), aborted);

    public async Task<SubscriptionDto> Switch(string? userName, int id, string? planHandle, CancellationToken aborted)
    {
        var reference = Reference(userName);
        using var t = new Tokens(aborted);
        var target = await OfferedByHandle(planHandle, t.Read);
        var handle = target.Handle!;
        var s = await Owned(id, reference, t.Read);
        var onTarget = s.Product?.Handle == handle;

        async Task<MaxioSubscription?> Reread() =>
            (await CallOrNull(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t.Write)))?.Subscription;

        async Task<SubscriptionResponse> ChangeProduct() => await Write(
            () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } }
            }, NoRetry, t.Write),
            async () => await Reread() is { } a && a.Product?.Handle == handle ? new SubscriptionResponse { Subscription = a } : null);

        async Task<SubscriptionResponse> Reactivate() => await Write(
            () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
            }, NoRetry, t.Write),
            async () => await Reread() is { } a && Is(a, SubscriptionState.Active, SubscriptionState.Trialing) ? new SubscriptionResponse { Subscription = a } : null);

        SubscriptionResponse result;
        if (Is(s, SubscriptionState.Active, SubscriptionState.Trialing))
        {
            if (onTarget) throw new BillingException(409, "The subscription is already on this plan.");
            result = await Write(
                () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = handle } }
                }, NoRetry, t.Write),
                async () => await Reread() is { } a && a.Product?.Handle == handle ? new SubscriptionResponse { Subscription = a } : null);
        }
        else if (Is(s, SubscriptionState.Canceled))
        {
            // Put the cancelled subscription on the NEW plan first, then bring it back: it never runs on the old plan again.
            if (!onTarget) await ChangeProduct();
            result = await Reactivate();
        }
        else if (Is(s, SubscriptionState.OnHold))
        {
            if (onTarget) throw new BillingException(409, "The subscription is already on this plan.");
            result = await ChangeProduct();
        }
        else
            throw new BillingException(409, $"A subscription in state '{s.State?.Value}' cannot switch plans.");

        var updated = result.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
        var final = await Reread() ?? updated; // the answer reflects the plan the shopper is now on
        return ToDto(final, null, null);
    }

    // ---------------------------------------------------------------- usage

    public async Task<UsageResponse> UsageForDay(string? userName, int id, string? date, CancellationToken aborted)
    {
        var reference = Reference(userName);
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar date in the form YYYY-MM-DD.");
        using var t = new Tokens(aborted);
        await Owned(id, reference, t.Read);

        var components = await Call(() => _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t.Read));
        var result = new List<UsageComponentDto>();
        var truncated = false;
        const int perPage = 200, maxPages = 25;
        foreach (var c in components.Select(x => x.Component).Where(x => x?.ComponentId != null && x.Kind == ComponentKind.MeteredComponent && x.ArchivedAt == null))
        {
            var componentId = c!.ComponentId!.Value;
            var records = new List<UsageRecordDto>();
            var complete = false;
            for (var page = 1; page <= maxPages; page++)
            {
                var p = page;
                // since/until are inclusive midnights in a zone the request does not name: widen, then filter exactly.
                var batch = await Call(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = componentId,
                    SinceDate = new DateTimeOffset(day.AddDays(-1), TimeSpan.Zero),
                    UntilDate = new DateTimeOffset(day.AddDays(2), TimeSpan.Zero),
                    Page = p,
                    PerPage = perPage
                }, cancellationToken: t.Read));
                foreach (var u in batch.Select(b => b.Usage).Where(u => u?.CreatedAt != null))
                {
                    if (u!.CreatedAt!.Value.Date != day.Date) continue; // recorded on the picked day (site-local)
                    records.Add(new UsageRecordDto(u.Id, QuantityOf(u.Quantity), u.Memo, u.CreatedAt));
                }
                if (batch.Count < perPage) { complete = true; break; }
            }
            if (!complete) truncated = true;
            result.Add(new UsageComponentDto(componentId, c.ComponentHandle, c.Name, c.UnitName, records.Sum(r => r.Quantity), records));
        }
        return new UsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
    }

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---------------------------------------------------------------- staff: plans

    private static string Slug(string name)
    {
        var chars = name.Trim().ToLowerInvariant().Select(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') ? c : '-').ToArray();
        var slug = string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        return slug.Length == 0 ? throw new BillingException(400, "name must contain letters or digits.") : slug;
    }

    private async Task<int> EnsureFamily(Tokens t)
    {
        async Task<IdRef?> Find()
        {
            var families = (await Call(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t.Read)))
                .Select(f => f.ProductFamily).Where(f => f?.Id != null && f.ArchivedAt == null).ToList();
            var chosen = families.FirstOrDefault(f => f!.Handle == FamilyHandle) ?? (families.Count == 1 ? families[0] : null);
            return chosen?.Id is { } id ? new IdRef(id) : null;
        }
        if (await Find() is { } known) return known.Id;
        var made = await Claimed("family:" + FamilyHandle, Find, async () =>
        {
            var created = await Write(
                () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = "eShop plans", Handle = FamilyHandle } }
                }, NoRetry, t.Write),
                async () => await Find() is { } f ? new ProductFamilyResponse { ProductFamily = new ProductFamily { Id = f.Id } } : null);
            return new IdRef(created.ProductFamily?.Id ?? throw new BillingException(502, "The billing system returned no product family."));
        });
        return made.Id;
    }

    public async Task<PlanDto> CreatePlan(CreatePlanRequest request, CancellationToken aborted)
    {
        if (string.IsNullOrWhiteSpace(request.Name)) throw new BillingException(400, "name is required.");
        if (request.MonthlyPrice is not { } price || price <= 0 || decimal.Round(price, 2) != price)
            throw new BillingException(400, "monthlyPrice must be greater than zero with at most two decimals.");
        if (string.IsNullOrWhiteSpace(request.Brand)) throw new BillingException(400, "brand is required.");
        var name = request.Name.Trim();
        var handle = Slug(name);
        var cents = (long)(price * 100m);

        var brands = await _brands.ListAsync(CancellationToken.None);
        var brand = brands.FirstOrDefault(b => string.Equals(b.Brand, request.Brand.Trim(), StringComparison.OrdinalIgnoreCase))?.Brand
            ?? throw new BillingException(400, "brand is not one of the shop's catalog brands.");

        using var t = new Tokens(aborted);
        var site = await Call(() => _client.Sites.ReadSite(cancellationToken: t.Read));

        PlanDto Matches(MaxioProduct p)
        {
            if (p.Name != name || p.PriceInCents != cents || BrandOf(p) != brand)
                throw new BillingException(409, "A different plan with this name already exists.");
            return ToPlan(p, site.Site?.Currency);
        }

        async Task<PlanDto?> Find(CancellationToken ct)
        {
            var r = await CallOrNull(() => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct));
            return r?.Product == null ? null : Matches(r.Product);
        }

        return await Claimed("plan:" + handle, () => Find(t.Read), async () =>
        {
            var familyId = await EnsureFamily(t);
            var created = await Write(
                () => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name,
                            Handle = handle,
                            Description = BrandPrefix + brand,
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false,
                        }
                    }
                }, NoRetry, t.Write),
                async () => await Find(t.Write) is { } ? await CallOrNull(() => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t.Write)) : null);
            return ToPlan(created.Product ?? throw new BillingException(502, "The billing system returned no plan."), site.Site?.Currency);
        });
    }

    public async Task<CurrencyPriceDto> AddCurrencyPrice(int planId, CurrencyPriceRequest request, CancellationToken aborted)
    {
        if (string.IsNullOrWhiteSpace(request.Currency)) throw new BillingException(400, "currency is required.");
        if (request.Price is not { } price || price <= 0) throw new BillingException(400, "price must be greater than zero.");
        if (price != decimal.Truncate(price)) throw new BillingException(400, "price must be a whole number of currency units.");
        var currency = request.Currency.Trim().ToUpperInvariant();
        using var t = new Tokens(aborted);

        var plan = (await OfferedProducts(t.Read)).FirstOrDefault(p => p.Id == planId) ?? throw new BillingException(404, "No such plan is on offer.");
        var pricePointId = plan.DefaultProductPricePointId ?? throw new BillingException(409, "The plan has no price point to price in another currency.");
        var site = (await Call(() => _client.Sites.ReadSite(cancellationToken: t.Read))).Site;
        if (string.Equals(site?.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(400, "That is the plan's own currency; its monthly price is already set.");
        if (site?.NonPrimaryCurrencies?.Any(c => string.Equals(c, currency, StringComparison.OrdinalIgnoreCase)) != true)
            throw new BillingException(400, "currency is not one of the site's supported currencies.");

        async Task<CurrencyPrice?> Existing(CancellationToken ct)
        {
            var pp = await Call(() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = planId,
                PricePointId = pricePointId,
                CurrencyPrices = true
            }, cancellationToken: ct));
            return pp.PricePoint?.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        }

        async Task<CurrencyPriceDto?> Settled(CancellationToken ct)
        {
            var c = await Existing(ct);
            return c?.Price != null && (decimal)c.Price.Value == price ? new CurrencyPriceDto(planId, currency, price) : null;
        }

        return await Claimed($"cur:{planId}:{currency}:{price.ToString(CultureInfo.InvariantCulture)}", () => Settled(t.Read), async () =>
        {
            var current = await Existing(t.Read);
            if (current?.Id != null)
            {
                await Write(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest { CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = current.Id.Value, Price = (double)price } } }
                }, NoRetry, t.Write), async () => await Settled(t.Write) is { } ? new CurrencyPricesResponse { CurrencyPrices = Array.Empty<CurrencyPrice>() } : null);
            }
            else
            {
                await Write(() => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new[] { new CreateProductCurrencyPrice { Currency = currency, Price = (int)price, Role = CurrencyPriceRole.Baseline } }
                    }
                }, NoRetry, t.Write), async () => await Settled(t.Write) is { } ? new CurrencyPricesResponse { CurrencyPrices = Array.Empty<CurrencyPrice>() } : null);
            }
            // trust only what Maxio now holds
            return await Settled(t.Read) ?? throw new BillingException(409, "The billing system did not keep that price (the plan may follow the site's exchange rate).");
        });
    }

    // ---------------------------------------------------------------- staff: next billing date

    public async Task<NextBillingDateDto> SetNextBillingDate(int id, string? date, CancellationToken aborted)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar date in the form YYYY-MM-DD.");
        if (day.Date <= DateTime.UtcNow.Date)
            throw new BillingException(400, "date must be in the future.");
        var instant = new DateTimeOffset(day.Date.AddHours(12), TimeSpan.Zero);
        using var t = new Tokens(aborted);

        var r = await CallOrNull(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t.Read));
        var s = r?.Subscription ?? throw new BillingException(404, "No such subscription.");
        if (!Is(s, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue))
            throw new BillingException(409, $"A subscription in state '{s.State?.Value}' is not billed on any date.");

        async Task<MaxioSubscription?> Reread(CancellationToken ct) =>
            (await CallOrNull(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)))?.Subscription;
        static bool Landed(MaxioSubscription a, DateTimeOffset want) => a.CurrentPeriodEndsAt?.UtcDateTime == want.UtcDateTime;

        await Write(() => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = instant } }
        }, NoRetry, t.Write), async () => await Reread(t.Write) is { } a && Landed(a, instant) ? new SubscriptionResponse { Subscription = a } : null);

        var after = await Reread(t.Read) ?? throw new BillingException(502, "The subscription could not be re-read.");
        if (!Landed(after, instant))
            throw new BillingException(502, "The billing system did not keep the new billing date.");
        return new NextBillingDateDto(id, after.State?.Value ?? "unknown", after.CurrentPeriodEndsAt);
    }
}
