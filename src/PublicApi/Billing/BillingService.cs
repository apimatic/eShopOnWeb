using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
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

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, decimal Price, int Interval, string IntervalUnit, string? Brand);
public record PlanRef(int? Id, string? Handle, string? Name);
public record SubscriptionDto(int Id, string? State, bool Paid, long BalanceInCents, PlanRef? Plan,
    DateTimeOffset? NextBillingAt, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? CanceledAt);
public record UsageRow(long? Id, string? Memo, DateTimeOffset? CreatedAt, decimal Quantity);
public record ComponentUsage(int ComponentId, string? Name, string? UnitName, decimal Total, List<UsageRow> Usages);
public record DailyUsageDto(int SubscriptionId, string Date, List<ComponentUsage> Components, bool Truncated);
public record CurrencyPriceDto(int PlanId, string Currency, double? Price, string? Formatted);

/// <summary>
/// All Maxio access. Maxio is the system of record; the only app-side state is the plan brand and the write claims.
/// </summary>
public class BillingService
{
    private const int PerPage = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly BillingContext _db;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<BillingService> _log;

    public BillingService(MaxioAdvancedBillingClient client, BillingContext db, IReadRepository<CatalogBrand> brands, ILogger<BillingService> log)
    {
        _client = client;
        _db = db;
        _brands = brands;
        _log = log;
    }

    // ---------------------------------------------------------------- error boundary

    private static string Join(IEnumerable<string>? e) => string.Join("; ", e ?? []);

    private static string Describe(ApiException ex)
    {
        string? detail = ex switch
        {
            ApiException<RawError> r => SafeRaw(r.Error),
            ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null,
            ApiException<UpdateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null,
            ApiException<PauseSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null,
            ApiException<ResumeSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null,
            ApiException<ReactivateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null,
            ApiException<MigrateSubscriptionProductError> e => e.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null,
            ApiException<CreateProductError> e => e.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null,
            ApiException<CreateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var m) && m.Errors != null
                ? string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}")) : null,
            _ => null,
        };
        return string.IsNullOrWhiteSpace(detail) ? "no detail given" : detail!;
    }

    private static string? SafeRaw(RawError raw)
    {
        try { var s = raw.ReadAsString(); return s.Length > 500 ? s[..500] : s; } catch { return null; }
    }

    /// <summary>Maps any SDK failure to a BillingException with a caller-safe status and reason.</summary>
    private static BillingException Map(Exception ex, string what) => ex switch
    {
        BillingException b => b,
        ApiException a when (int)a.StatusCode == 404 => new BillingException(404, $"{what}: not found in billing", ex),
        ApiException a when (int)a.StatusCode is 401 or 403 => new BillingException(502, "Billing system unavailable (credentials rejected)", ex),
        ApiException a when (int)a.StatusCode == 429 => new BillingException(503, "Billing system is busy, try again later", ex),
        ApiException a when (int)a.StatusCode is 400 or 409 or 422 => new BillingException(422, $"{what} was refused by billing: {Describe(a)}", ex),
        ApiException a when (int)a.StatusCode is >= 400 and < 500 => new BillingException(502, $"{what} was refused by billing (HTTP {(int)a.StatusCode})", ex),
        ApiException => new BillingException(502, $"{what}: billing returned an unusable answer", ex),
        SdkTimeoutException => new BillingException(504, $"{what}: billing did not answer in time", ex),
        SdkConnectionException => new BillingException(502, $"{what}: billing is unreachable", ex),
        AuthSchemeException => new BillingException(502, "Billing system unavailable (credentials missing)", ex),
        _ => new BillingException(500, $"{what} failed unexpectedly", ex),
    };

    private async Task<T> Run<T>(string what, Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await call(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, $"{what}: billing did not answer in time");
        }
        catch (Exception ex) when (ex is SdkException or BillingException)
        {
            if (ex is not BillingException) _log.LogWarning(ex, "Maxio call failed: {What}", what);
            throw Map(ex, what);
        }
    }

    private static bool Unknown(Exception ex) => ex is SdkConnectionException;

    // ---------------------------------------------------------------- claims (duplicate prevention)

    /// <summary>Claim, then SDK call, then release: the primary key refuses a second concurrent claim.</summary>
    private async Task<IDisposable> Claim(string key, CancellationToken ct)
    {
        var cutoff = DateTime.UtcNow.AddSeconds(-2 * Budget.TotalSeconds);
        var stale = await _db.WriteClaims.Where(c => c.ClaimedAtUtc < cutoff).ToListAsync(ct);
        if (stale.Count > 0) { _db.WriteClaims.RemoveRange(stale); await _db.SaveChangesAsync(ct); }

        var claim = new MaxioWriteClaim { ClaimKey = key, ClaimedAtUtc = DateTime.UtcNow };
        _db.WriteClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException) // in-memory reports a duplicate key as InvalidOperation
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(409, "The same request is already being processed");
        }
        return new ClaimHandle(this, claim);
    }

    private sealed class ClaimHandle : IDisposable
    {
        private readonly BillingService _s;
        private readonly MaxioWriteClaim _c;
        public ClaimHandle(BillingService s, MaxioWriteClaim c) { _s = s; _c = c; }
        public void Dispose()
        {
            try
            {
                _s._db.Entry(_c).State = EntityState.Deleted;
                _s._db.SaveChanges();
            }
            catch (Exception e) { _s._log.LogWarning(e, "Could not release claim {Key}", _c.ClaimKey); }
        }
    }

    // ---------------------------------------------------------------- customers & ownership

    private static string Username(string? username) =>
        string.IsNullOrWhiteSpace(username) ? throw new BillingException(401, "The caller's identity is missing") : username.Trim();

    private async Task<Customer?> FindCustomer(string username, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = username }, cancellationToken: ct);
            return r.Customer;
        }
        catch (ApiException ex) when ((int)ex.StatusCode == 404) { return null; }
    }

    private async Task<Customer> GetOrCreateCustomer(string username, CancellationToken ct)
    {
        var existing = await FindCustomer(username, ct);
        if (existing != null) return existing;

        if (!System.Net.Mail.MailAddress.TryCreate(username, out var mail))
            throw new BillingException(400, "The account has no email address, so a billing customer cannot be created");

        var parts = mail.User.Split(['.', '_', '-', '+'], StringSplitOptions.RemoveEmptyEntries);
        var first = parts.Length > 0 ? Cap(parts[0]) : mail.User;
        var last = parts.Length > 1 ? Cap(parts[^1]) : first;

        using var claim = await Claim($"cust:{username}", ct);
        existing = await FindCustomer(username, ct);
        if (existing != null) return existing;
        try
        {
            var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = first, LastName = last, Email = mail.Address, Reference = username },
                },
            }, cancellationToken: ct);
            return created.Customer ?? throw new BillingException(502, "Billing returned no customer");
        }
        catch (Exception ex) when (Unknown(ex))
        {
            var found = await FindCustomer(username, ct); // settle the unknown outcome
            if (found != null) return found;
            throw;
        }
    }

    private static string Cap(string s) => char.ToUpperInvariant(s[0]) + s[1..];

    /// <summary>Reads the subscription and proves it belongs to the caller; another shopper's id looks like a missing one.</summary>
    private async Task<Subscription> OwnedSubscription(string username, int subscriptionId, CancellationToken ct)
    {
        Subscription? s;
        try
        {
            s = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException ex) when ((int)ex.StatusCode == 404) { s = null; }
        if (s == null || !string.Equals(s.Customer?.Reference, username, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found");
        return s;
    }

    private async Task<Subscription> ReadSub(int id, CancellationToken ct) =>
        (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription
        ?? throw new BillingException(502, "Billing returned no subscription");

    // ---------------------------------------------------------------- plans

    private async Task<List<Product>> OfferedProducts(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PerPage }, cancellationToken: ct);
            all.AddRange(batch.Select(p => p.Product).Where(p => p.ArchivedAt == null));
            if (batch.Count < PerPage) return all;
        }
        throw new BillingException(502, "The plan catalog is too large to read completely");
    }

    private async Task<Product> OfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required");
        var plan = (await OfferedProducts(ct)).FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        return plan ?? throw new BillingException(400, $"'{handle}' is not a plan that can be subscribed to");
    }

    private static PlanDto ToDto(Product p, Dictionary<int, string> brandByProduct) => new(
        p.Id ?? 0, p.Handle ?? "", p.Name ?? "", (p.PriceInCents ?? 0) / 100m, p.Interval ?? 1,
        p.IntervalUnit?.ToString() ?? "month", p.Id is int id && brandByProduct.TryGetValue(id, out var b) ? b : null);

    private async Task<Dictionary<int, string>> BrandMap(CancellationToken ct)
    {
        var brands = (await _brands.ListAsync(ct)).ToDictionary(b => b.Id, b => b.Brand);
        var links = await _db.PlanBrands.ToListAsync(ct);
        return links.Where(l => brands.ContainsKey(l.CatalogBrandId)).ToDictionary(l => l.MaxioProductId, l => brands[l.CatalogBrandId]);
    }

    public Task<List<PlanDto>> ListPlans(CancellationToken ct) => Run("Listing plans", async t =>
    {
        var map = await BrandMap(t);
        return (await OfferedProducts(t)).Select(p => ToDto(p, map)).ToList();
    }, ct);

    // ---------------------------------------------------------------- subscriptions

    public Task<SubscriptionDto> Subscribe(string? username, string? planHandle, CancellationToken ct) => Run("Subscribing", async t =>
    {
        var user = Username(username);
        var plan = await OfferedPlan(planHandle, t);
        var customer = await GetOrCreateCustomer(user, t);

        using var claim = await Claim($"sub:{user}:{plan.Handle}", t);

        // several plans at once are fine; the same plan twice is not
        var current = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customer.Id!.Value }, cancellationToken: t);
        if (current.Select(c => c.Subscription).Any(s => s != null && s.Product?.Handle == plan.Handle && !IsEnded(s.State)))
            throw new BillingException(409, "You already have a subscription to this plan");

        var site = (await _client.Sites.ReadSite(cancellationToken: t)).Site;
        var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var reference = Guid.NewGuid().ToString("N");
        Subscription? created;
        try
        {
            created = (await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customer.Id,
                        PaymentCollectionMethod = method,
                        Reference = reference,
                    },
                },
            }, cancellationToken: t)).Subscription;
        }
        catch (Exception ex) when (Unknown(ex))
        {
            created = await FindByReference(reference, t);
            if (created == null) throw new BillingException(502, "Billing did not confirm the subscription; nothing was created, please retry");
        }
        if (created?.Id == null) throw new BillingException(502, "Billing returned no subscription");
        return await Present(await ReadSub(created.Id.Value, t), t);
    }, ct);

    private async Task<Subscription?> FindByReference(string reference, CancellationToken ct)
    {
        try { return (await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct)).Subscription; }
        catch (ApiException ex) when ((int)ex.StatusCode == 404) { return null; }
    }

    private static bool IsEnded(SubscriptionState? s) =>
        s == SubscriptionState.Canceled || s == SubscriptionState.Expired || s == SubscriptionState.FailedToCreate;

    /// <summary>paid = nothing owed: zero balance and no open invoice with an amount due.</summary>
    private async Task<bool> OwesNothing(Subscription s, CancellationToken ct)
    {
        if (s.BalanceInCents is null) throw new BillingException(502, "Billing did not report a balance for this subscription");
        if (s.BalanceInCents != 0) return false;
        for (var page = 1; page <= 10; page++)
        {
            var inv = await _client.Invoices.ListInvoices(new ListInvoicesRequest
            { SubscriptionId = s.Id, Status = InvoiceStatus.Open, Page = page, PerPage = PerPage }, cancellationToken: ct);
            foreach (var i in inv.Invoices)
                if (decimal.TryParse(i.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0) return false;
            if (inv.Invoices.Count < PerPage) return true;
        }
        throw new BillingException(502, "Could not read all invoices to decide whether the subscription is paid");
    }

    private async Task<SubscriptionDto> Present(Subscription s, CancellationToken ct) => new(
        s.Id ?? 0, s.State?.ToString(), await OwesNothing(s, ct), s.BalanceInCents ?? 0,
        s.Product == null ? null : new PlanRef(s.Product.Id, s.Product.Handle, s.Product.Name),
        s.NextAssessmentAt, s.CurrentPeriodEndsAt, s.CanceledAt);

    public Task<SubscriptionDto> GetSubscription(string? username, int id, CancellationToken ct) => Run("Reading the subscription", async t =>
        await Present(await OwnedSubscription(Username(username), id, t), t), ct);

    /// <summary>Runs one status write on an owned subscription; if the connection fails, re-reads to see whether it landed.</summary>
    private async Task<SubscriptionDto> StatusWrite(string? username, int id, string key, string what,
        Func<Subscription, string?> precondition, Func<CancellationToken, Task> write, Func<Subscription, bool> landed, CancellationToken t)
    {
        var user = Username(username);
        var before = await OwnedSubscription(user, id, t);
        var refusal = precondition(before);
        if (refusal != null) throw new BillingException(409, refusal);
        using var claim = await Claim($"{key}:{id}", t);
        try
        {
            await write(t);
        }
        catch (Exception ex) when (Unknown(ex))
        {
            var after = await ReadSub(id, t);
            if (!landed(after)) throw new BillingException(502, $"{what}: the outcome is unknown, check the subscription before retrying");
        }
        return await Present(await ReadSub(id, t), t);
    }

    public Task<SubscriptionDto> Pause(string? u, int id, CancellationToken ct) => Run("Pausing", t => StatusWrite(u, id, "pause", "Pausing",
        s => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing ? null : $"A subscription in state '{s.State}' cannot be paused",
        c => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
        s => s.State == SubscriptionState.OnHold, t), ct);

    public Task<SubscriptionDto> Resume(string? u, int id, CancellationToken ct) => Run("Resuming", t => StatusWrite(u, id, "resume", "Resuming",
        s => s.State == SubscriptionState.OnHold ? null : "Only a paused subscription can be resumed",
        c => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
        s => s.State != SubscriptionState.OnHold, t), ct);

    public Task<SubscriptionDto> Cancel(string? u, int id, CancellationToken ct) => Run("Cancelling", t => StatusWrite(u, id, "cancel", "Cancelling",
        s => s.State == SubscriptionState.Canceled ? "The subscription is already cancelled" : IsEnded(s.State) ? $"A subscription in state '{s.State}' cannot be cancelled" : null,
        c => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
        s => s.State == SubscriptionState.Canceled, t), ct);

    private static ReactivateSubscriptionRequest ReactivateBody() => new()
    {
        Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true),
        PreserveBalance = true, // keep what the shopper owes, so `paid` stays truthful
        IncludeTrial = false,
    };

    public Task<SubscriptionDto> Restart(string? u, int id, CancellationToken ct) => Run("Restarting", t => StatusWrite(u, id, "restart", "Restarting",
        s => s.State == SubscriptionState.Canceled ? null : "Only a cancelled subscription can be restarted",
        c => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest { SubscriptionId = id, Body = ReactivateBody() }, cancellationToken: c),
        s => s.State != SubscriptionState.Canceled, t), ct);

    public Task<SubscriptionDto> Switch(string? username, int id, string? planHandle, CancellationToken ct) => Run("Switching plan", async t =>
    {
        var user = Username(username);
        var target = await OfferedPlan(planHandle, t);
        var sub = await OwnedSubscription(user, id, t);
        if (sub.Product?.Handle == target.Handle) throw new BillingException(409, "The subscription is already on this plan");

        var st = sub.State;
        var live = st == SubscriptionState.Active || st == SubscriptionState.Trialing;
        var dead = st == SubscriptionState.Canceled || st == SubscriptionState.Unpaid;
        if (!live && !dead) throw new BillingException(409, $"A subscription in state '{st}' cannot be switched");

        using var claim = await Claim($"switch:{id}", t);
        try
        {
            if (live)
            {
                await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = target.Handle } },
                }, cancellationToken: t);
            }
            else
            {
                // cancelled: put it on the new product, then bring it back so the shopper ends up active on the new plan
                await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = target.Handle } },
                }, cancellationToken: t);
                var mid = await ReadSub(id, t);
                if (mid.State == SubscriptionState.Canceled || mid.State == SubscriptionState.Unpaid)
                    await _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest { SubscriptionId = id, Body = ReactivateBody() }, cancellationToken: t);
            }
        }
        catch (Exception ex) when (Unknown(ex)) { /* settled by the read below */ }

        var after = await ReadSub(id, t);
        if (after.Product?.Handle != target.Handle)
            throw new BillingException(502, $"The switch did not complete: the subscription is on '{after.Product?.Handle}' in state '{after.State}'");
        if (after.State != SubscriptionState.Active && after.State != SubscriptionState.Trialing)
            throw new BillingException(502, $"The subscription moved to the new plan but is '{after.State}', not active");
        return await Present(after, t);
    }, ct);

    // ---------------------------------------------------------------- usage

    public Task<DailyUsageDto> UsageForDay(string? username, int id, string? date, CancellationToken ct) => Run("Reading usage", async t =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar date in the form YYYY-MM-DD");
        await OwnedSubscription(Username(username), id, t);

        var comps = (await _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t))
            .Select(c => c.Component).Where(c => c != null && c.Kind == ComponentKind.MeteredComponent && c.ComponentId != null).ToList();

        var dayStart = day.ToDateTime(TimeOnly.MinValue);
        var since = new DateTimeOffset(dayStart, TimeSpan.Zero);
        var until = since.AddDays(1); // until_date is midnight of its date, so ask through the next day and filter
        var result = new List<ComponentUsage>();
        var truncated = false;
        foreach (var c in comps)
        {
            var rows = new List<UsageRow>();
            var done = false;
            for (var page = 1; page <= MaxPages && !done; page++)
            {
                var batch = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(c!.ComponentId!.Value),
                    SinceDate = since, UntilDate = until, Page = page, PerPage = PerPage,
                }, cancellationToken: t);
                foreach (var u in batch.Select(b => b.Usage))
                {
                    // timestamps carry the site's offset, so .Date is the site-local day
                    if (u.CreatedAt?.Date == dayStart)
                        rows.Add(new UsageRow(u.Id, u.Memo, u.CreatedAt, QuantityOf(u.Quantity)));
                }
                if (batch.Count < PerPage) done = true;
            }
            if (!done) truncated = true;
            result.Add(new ComponentUsage(c!.ComponentId!.Value, c.Name, c.UnitName, rows.Sum(r => r.Quantity), rows));
        }
        return new DailyUsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
    }, ct);

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---------------------------------------------------------------- staff: plans

    public Task<PlanDto> CreatePlan(string? name, decimal? price, string? brand, int? brandId, CancellationToken ct) => Run("Creating the plan", async t =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required");
        if (price is null || price <= 0 || decimal.Round(price.Value, 2) != price) throw new BillingException(400, "price must be a positive monthly amount with at most two decimals");

        var brands = await _brands.ListAsync(t);
        var match = brandId != null
            ? brands.FirstOrDefault(b => b.Id == brandId)
            : brands.FirstOrDefault(b => string.Equals(b.Brand, brand?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match == null)
            throw new BillingException(400, $"brand must be one of the catalog brands: {string.Join(", ", brands.Select(b => b.Brand))}");

        var handle = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits");

        var families = (await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t))
            .Select(f => f.ProductFamily).Where(f => f.ArchivedAt == null && f.Id != null).OrderBy(f => f.Id).ToList();
        if (families.Count == 0) throw new BillingException(409, "No product family is configured in billing");
        if (families.Count > 1) _log.LogInformation("Several product families; using the first (id {Id})", families[0].Id);

        using var claim = await Claim($"plan:{handle}", t);
        if (await TryReadProduct(handle, t) != null) throw new BillingException(409, $"A plan with handle '{handle}' already exists");

        Product? created;
        try
        {
            created = (await _client.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = families[0].Id!.Value.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name.Trim(), Handle = handle, Description = name.Trim(),
                        PriceInCents = (long)(price.Value * 100m), Interval = 1, IntervalUnit = IntervalUnit.Month,
                    },
                },
            }, cancellationToken: t)).Product;
        }
        catch (Exception ex) when (Unknown(ex))
        {
            created = await TryReadProduct(handle, t);
            if (created == null) throw;
        }
        if (created?.Id == null) throw new BillingException(502, "Billing returned no product");

        if (!await _db.PlanBrands.AnyAsync(p => p.MaxioProductId == created.Id, t))
        {
            _db.PlanBrands.Add(new PlanBrand { MaxioProductId = created.Id.Value, CatalogBrandId = match.Id });
            await _db.SaveChangesAsync(t);
        }
        return ToDto(created, new Dictionary<int, string> { [created.Id.Value] = match.Brand });
    }, ct);

    private async Task<Product?> TryReadProduct(string handle, CancellationToken ct)
    {
        try { return (await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct)).Product; }
        catch (ApiException ex) when ((int)ex.StatusCode == 404) { return null; }
    }

    public Task<CurrencyPriceDto> AddCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct) => Run("Adding the currency price", async t =>
    {
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$")) throw new BillingException(400, "currency must be a 3-letter ISO code");
        if (price is null || price <= 0 || price != decimal.Truncate(price.Value) || price > int.MaxValue)
            throw new BillingException(400, "price must be a positive whole number in the currency's units");
        var code = currency.Trim().ToUpperInvariant();

        var plan = (await OfferedProducts(t)).FirstOrDefault(p => p.Id == planId) ?? throw new BillingException(404, "Plan not found");
        var site = (await _client.Sites.ReadSite(cancellationToken: t)).Site;
        if (string.Equals(site?.Currency, code, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(400, $"{code} is already the plan's own currency");
        if (site?.NonPrimaryCurrencies?.Any(c => string.Equals(c, code, StringComparison.OrdinalIgnoreCase)) != true)
            throw new BillingException(400, $"{code} is not a currency configured on the billing site");

        var pricePointId = plan.DefaultProductPricePointId ?? throw new BillingException(409, "The plan has no default price point");

        using var claim = await Claim($"cur:{planId}:{code}", t);
        if (await ExistingCurrencyPrice(planId, pricePointId, code, t) != null)
            throw new BillingException(409, $"The plan already has a {code} price");
        try
        {
            await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = pricePointId,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = [new CreateProductCurrencyPrice { Currency = code, Price = (int)price.Value, Role = CurrencyPriceRole.Baseline }],
                },
            }, cancellationToken: t);
        }
        catch (Exception ex) when (Unknown(ex))
        {
            if (await ExistingCurrencyPrice(planId, pricePointId, code, t) == null) throw;
        }
        var saved = await ExistingCurrencyPrice(planId, pricePointId, code, t)
            ?? throw new BillingException(502, "Billing did not store the currency price");
        return new CurrencyPriceDto(planId, code, saved.Price, saved.FormattedPrice);
    }, ct);

    private async Task<CurrencyPrice?> ExistingCurrencyPrice(int planId, int pricePointId, string code, CancellationToken ct)
    {
        for (var page = 1; page <= 10; page++)
        {
            var r = await _client.ProductPricePoints.ListProductPricePoints(new ListProductPricePointsRequest
            { ProductId = ProductIdModel.Int(planId), CurrencyPrices = true, Page = page, PerPage = PerPage }, cancellationToken: ct);
            var pp = r.PricePoints.FirstOrDefault(p => p.Id == pricePointId);
            if (pp != null) return pp.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
            if (r.PricePoints.Count < PerPage) break;
        }
        return null;
    }

    // ---------------------------------------------------------------- staff: next billing date

    public Task<SubscriptionDto> SetNextBillingDate(int id, string? date, CancellationToken ct) => Run("Setting the next billing date", async t =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar date in the form YYYY-MM-DD");
        Subscription sub;
        try { sub = await ReadSub(id, t); }
        catch (ApiException ex) when ((int)ex.StatusCode == 404) { throw new BillingException(404, "Subscription not found"); }

        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw new BillingException(409, $"A subscription in state '{sub.State}' is not billed, so it has no next billing date");
        var anchor = sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt
            ?? throw new BillingException(409, "The subscription has no billing schedule to move");
        var target = new DateTimeOffset(day.ToDateTime(TimeOnly.FromTimeSpan(anchor.TimeOfDay)), anchor.Offset);
        if (target <= DateTimeOffset.UtcNow) throw new BillingException(400, "The next billing date must be in the future");

        using var claim = await Claim($"nbd:{id}", t);
        try
        {
            await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } },
            }, cancellationToken: t);
        }
        catch (Exception ex) when (Unknown(ex)) { /* settled by the read below */ }

        var after = await ReadSub(id, t);
        var held = after.NextAssessmentAt ?? after.CurrentPeriodEndsAt;
        if (held == null || DateOnly.FromDateTime(held.Value.DateTime) != day)
            throw new BillingException(502, $"Billing did not move the next billing date (it holds {held:O})");
        return await Present(after, t);
    }, ct);
}
