using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.Extensions.Logging;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The only place that talks to Maxio. Every SDK failure leaves this class as a <see cref="BillingException"/>.
/// </summary>
public sealed class BillingService
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);
    private const int PerPage = 200;
    private const int MaxPages = 50;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly ILogger<BillingService> _log;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _turns = new();
    private Site? _site;
    private DateTimeOffset _siteAt;

    public BillingService(MaxioAdvancedBillingClient client, ILogger<BillingService> log)
    {
        _client = client;
        _log = log;
    }

    // ───────────────────────── error translation ─────────────────────────

    private static string Errs(ErrorListResponse1? l) => l == null ? "" : string.Join("; ", l.Errors);

    private static string ArrMap(ErrorArrayMapResponse1? m) =>
        m?.Errors == null ? "" : string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}"));

    private static string CancelErr(MaxioAdvancedBilling.Models.AnyOf.CancelSubscriptionErrorResponse v) =>
        v.TryGetErrorListResponse1(out var l) ? Errs(l) : v.TryGetSingleErrorResponse1(out var s) ? (s.Error ?? "") : "";

    private static BillingException FromStatus(int status, string? detail, bool unknown = false, Exception? inner = null)
    {
        detail = string.IsNullOrWhiteSpace(detail) ? null : (detail.Length > 400 ? detail[..400] : detail);
        return status switch
        {
            404 => new BillingException(404, detail ?? "Not found in the billing system.", unknown, inner),
            401 or 403 => new BillingException(502, "The billing system is not available.", unknown, inner),
            429 => new BillingException(503, "The billing system is busy, try again shortly.", unknown, inner),
            >= 400 and < 500 => new BillingException(422, detail ?? "The billing system refused the request.", unknown, inner),
            _ => new BillingException(502, "The billing system failed to process the request.", unknown, inner),
        };
    }

    /// <summary>Runs one SDK call; <paramref name="describe"/> reads the typed error body (Case A).</summary>
    private async Task<T> Call<T, TErr>(Func<Task<T>> call, Func<TErr, string?> describe) where TErr : ApiError
    {
        try { return await call(); }
        catch (ApiException<TErr> ex)
        {
            var detail = describe(ex.Error);
            if (string.IsNullOrWhiteSpace(detail) && ex.Error.TryGetRawError(out var raw)) detail = SafeRaw(raw);
            _log.LogWarning("Maxio {Method} {Status}: {Detail}", ex.Method, (int)ex.StatusCode, detail);
            throw FromStatus((int)ex.StatusCode, detail, inner: ex);
        }
        catch (Exception ex) when (ex is not BillingException) { throw Other(ex); }
    }

    private async Task<T> CallRaw<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (ApiException<RawError> ex)
        {
            var detail = SafeRaw(ex.Error);
            _log.LogWarning("Maxio {Method} {Status}: {Detail}", ex.Method, (int)ex.StatusCode, detail);
            throw FromStatus((int)ex.StatusCode, detail, inner: ex);
        }
        catch (Exception ex) when (ex is not BillingException) { throw Other(ex); }
    }

    private static string? SafeRaw(RawError raw)
    {
        try
        {
            var s = raw.ReadAsString();
            if (string.IsNullOrWhiteSpace(s) || s.TrimStart().StartsWith('<')) return null;
            return s;
        }
        catch { return null; }
    }

    private BillingException Other(Exception ex)
    {
        switch (ex)
        {
            case ResponseDeserializationException rd:
                _log.LogError(rd, "Maxio returned an unreadable body");
                return (int)rd.StatusCode is >= 200 and < 300
                    ? new BillingException(502, "The billing system returned a response that could not be processed.", true, rd)
                    : FromStatus((int)rd.StatusCode, null, inner: rd);
            case ApiException api:
                return FromStatus((int)api.StatusCode, null, inner: api);
            case SdkTimeoutException to:
                _log.LogError(to, "Maxio timed out");
                return new BillingException(504, "The billing system did not answer in time; the outcome is unknown.", true, to);
            case SdkConnectionException cn:
                _log.LogError(cn, "Maxio unreachable");
                return new BillingException(503, "The billing system is unreachable; the outcome is unknown.", true, cn);
            case AuthSchemeException au:
                _log.LogError(au, "Maxio credentials rejected or missing");
                return new BillingException(502, "The billing system is not available.", false, au);
            case OperationCanceledException oc:
                return new BillingException(504, "The request took too long; the outcome is unknown.", true, oc);
            default:
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex).Throw();
                throw ex;
        }
    }

    /// <summary>Callers of one key take turns; find, else write; after a refusal or unknown outcome find again.</summary>
    private async Task<T> Once<T>(string key, Func<Task<T?>> find, Func<Task<T>> write) where T : class
    {
        var turn = _turns.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync();
        try
        {
            if (await find() is { } done) return done;
            try { return await write(); }
            catch (BillingException ex) when (ex.Unknown || ex.Status is >= 400 and < 500)
            {
                if (await find() is { } landed) return landed;
                throw;
            }
        }
        finally { turn.Release(); }
    }

    // The deadline token of the current request; every SDK call below reads it.
    private readonly AsyncLocal<CancellationToken> _ct = new();
    private CancellationToken Ct => _ct.Value;

    /// <summary>
    /// One 45 s budget for the whole request. A read also stops when the caller hangs up;
    /// a write runs on the budget alone so a hang-up never cuts it after Maxio may have acted.
    /// </summary>
    private async Task<T> Bounded<T>(bool write, CancellationToken abort, Func<Task<T>> body)
    {
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(abort);
        cts.CancelAfter(Budget);
        _ct.Value = cts.Token;
        try { return await body(); }
        catch (OperationCanceledException oc) when (cts.IsCancellationRequested && !abort.IsCancellationRequested)
        {
            throw new BillingException(504, "The request took too long; the outcome is unknown.", true, oc);
        }
        finally { _ct.Value = default; }
    }

    // ───────────────────────── shared reads ─────────────────────────

    private async Task<Site> GetSite()
    {
        if (_site != null && DateTimeOffset.UtcNow - _siteAt < TimeSpan.FromMinutes(5)) return _site;
        var r = await CallRaw(() => _client.Sites.ReadSite(cancellationToken: Ct));
        _site = r.Site ?? throw new BillingException(502, "The billing system returned no site.");
        _siteAt = DateTimeOffset.UtcNow;
        if (_site.Test == false) _log.LogWarning("The Maxio site in use is not a test site");
        return _site;
    }

    private async Task<(List<Product> Items, bool Truncated)> ScanProducts()
    {
        var items = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var p = page;
            var list = await CallRaw(() => _client.Products.ListProducts(
                new Req.Products.ListProductsRequest { Page = p, PerPage = PerPage }, cancellationToken: Ct));
            foreach (var r in list)
                if (r.Product != null && r.Product.ArchivedAt == null) items.Add(r.Product);
            if (list.Count < PerPage) return (items, false);
        }
        return (items, true);
    }

    private static PlanDto ToPlan(Product p, IReadOnlyList<CatalogBrand> brands)
    {
        var fam = p.ProductFamily?.Name;
        var brand = fam == null ? null : brands.FirstOrDefault(b => string.Equals(b.Brand, fam, StringComparison.OrdinalIgnoreCase));
        var cents = p.PriceInCents ?? 0;
        return new PlanDto(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", cents / 100m, cents, p.Interval,
            p.IntervalUnit?.Value, brand?.Brand, brand?.Id);
    }

    private async Task<Product> OfferedByHandle(string handle)
    {
        var (items, truncated) = await ScanProducts();
        var p = items.FirstOrDefault(x => string.Equals(x.Handle, handle, StringComparison.Ordinal));
        if (p != null) return p;
        if (truncated) throw new BillingException(503, "The plan catalogue is too large to verify this plan.");
        throw new BillingException(422, $"'{handle}' is not a plan that can be subscribed to.");
    }

    // ───────────────────────── 1. plans ─────────────────────────

    public Task<ListPlansResponse> ListPlans(IReadOnlyList<CatalogBrand> brands, CancellationToken abort) =>
        Bounded(false, abort, async () =>
        {
            var (items, truncated) = await ScanProducts();
            return new ListPlansResponse(items.Select(p => ToPlan(p, brands)).ToList(), truncated);
        });

    // ───────────────────────── customer / ownership ─────────────────────────

    private async Task<Customer?> FindCustomer(string name)
    {
        try
        {
            var r = await CallRaw(() => _client.Customers.ReadCustomerByReference(
                new Req.Customers.ReadCustomerByReferenceRequest { Reference = name }, cancellationToken: Ct));
            return r.Customer != null && string.Equals(r.Customer.Reference, name, StringComparison.Ordinal) ? r.Customer : null;
        }
        catch (BillingException ex) when (ex.Status == 404) { return null; }
    }

    private Task<Customer> EnsureCustomer(string name) =>
        Once("cust:" + name, () => FindCustomer(name), async () =>
        {
            if (!MailAddress.TryCreate(name, out var mail) || mail.Address != name)
                throw new BillingException(422, "A billing customer cannot be created: the signed-in user name is not an email address.");
            var local = mail.User;
            var parts = Regex.Split(local, @"[._\s]+").Where(s => s.Length > 0).ToArray();
            static string Cap(string s) => char.ToUpperInvariant(s[0]) + s[1..];
            var first = parts.Length > 0 ? Cap(parts[0]) : local;
            var last = parts.Length > 1 ? Cap(parts[^1]) : first;
            var r = await Call<CustomerResponse, CreateCustomerError>(() => _client.Customers.CreateCustomer(
                new Req.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = first, LastName = last, Email = name, Reference = name }
                    }
                }, cancellationToken: Ct), e => e.TryGetCustomerErrorResponse1(out var v) ? System.Text.Json.JsonSerializer.Serialize(v.Errors) : null);
            return r.Customer ?? throw new BillingException(502, "The billing system returned no customer.", true);
        });

    private async Task<Subscription> Owned(int id, string name)
    {
        Subscription? s;
        try
        {
            var r = await CallRaw(() => _client.Subscriptions.ReadSubscription(
                new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: Ct));
            s = r.Subscription;
        }
        catch (BillingException ex) when (ex.Status == 404) { s = null; }
        if (s == null || s.Customer?.Reference == null || !string.Equals(s.Customer.Reference, name, StringComparison.Ordinal))
            throw new BillingException(404, "No such subscription.");
        return s;
    }

    private async Task<bool> IsPaid(Subscription s)
    {
        if (s.BalanceInCents == null) throw new BillingException(502, "Could not determine whether the subscription is paid.");
        if (s.BalanceInCents > 0) return false;
        var site = await GetSite();
        if (site.RelationshipInvoicingEnabled == true)
        {
            for (var page = 1; page <= 10; page++)
            {
                var p = page;
                var r = await CallRaw(() => _client.Invoices.ListInvoices(new Req.Invoices.ListInvoicesRequest
                {
                    SubscriptionId = s.Id, Status = InvoiceStatus.Open, Page = p, PerPage = PerPage
                }, cancellationToken: Ct));
                foreach (var inv in r.Invoices)
                    if (decimal.TryParse(inv.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var due) && due > 0)
                        return false;
                if (r.Invoices.Count < PerPage) return true;
            }
            throw new BillingException(502, "Could not determine whether the subscription is paid.");
        }
        return true;
    }

    private async Task<SubscriptionDto> ToDto(Subscription s, params string[] warnings) =>
        new(s.Id ?? 0, s.State?.Value, s.Product?.Handle, s.Product?.Name, await IsPaid(s), s.BalanceInCents,
            s.CurrentPeriodEndsAt, s.NextAssessmentAt, s.CanceledAt, warnings);

    private static string RefFor(string name, string handle) =>
        "eshop-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name + "\n" + handle))).ToLowerInvariant();

    // ───────────────────────── 2. subscribe ─────────────────────────

    public Task<SubscriptionDto> Subscribe(string name, string? planHandle, CancellationToken abort) =>
        Bounded(true, abort, async () =>
        {
            if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
            var plan = await OfferedByHandle(planHandle);
            var site = await GetSite();
            var customer = await EnsureCustomer(name);
            var reference = RefFor(name, plan.Handle!);

            async Task<Subscription?> Find()
            {
                try
                {
                    var r = await Call<SubscriptionResponse, FindSubscriptionError>(() => _client.Subscriptions.FindSubscription(
                        new Req.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: Ct), _ => null);
                    var s = r.Subscription;
                    return s != null && s.Reference == reference && s.Customer?.Reference == name ? s : null;
                }
                catch (BillingException ex) when (ex.Status == 404) { return null; }
            }

            var sub = await Once("sub:" + reference, Find, async () =>
            {
                var r = await Call<SubscriptionResponse, CreateSubscriptionError>(() => _client.Subscriptions.CreateSubscription(
                    new Req.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customer.Id,
                                Reference = reference,
                                PaymentCollectionMethod = site.RelationshipInvoicingEnabled == true
                                    ? CollectionMethod.Remittance : CollectionMethod.Invoice,
                            }
                        }
                    }, cancellationToken: Ct), e => e.TryGetErrorListResponse1(out var v) ? Errs(v) : null);
                return r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.", true);
            });
            return await ToDto(sub);
        });

    // ───────────────────────── 3. read ─────────────────────────

    public Task<SubscriptionDto> Get(string name, int id, CancellationToken abort) =>
        Bounded(false, abort, async () => await ToDto(await Owned(id, name)));

    // ───────────────────────── 4-6. state changes ─────────────────────────

    private static bool IsLive(Subscription s) => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing;

    private Task<SubscriptionDto> Transition(string name, int id, CancellationToken abort,
        Func<Subscription, bool>? preDone, Func<Subscription, bool> postDone, Func<Subscription, string?> gate,
        Func<Subscription, Task<Subscription>> write, Func<Subscription, string[]>? warn = null) =>
        Bounded(true, abort, async () =>
        {
            var turn = _turns.GetOrAdd("state:" + id, _ => new SemaphoreSlim(1, 1));
            await turn.WaitAsync();
            try
            {
                var sub = await Owned(id, name);
                if (preDone != null && preDone(sub)) return await ToDto(sub);
                var why = gate(sub);
                if (why != null) throw new BillingException(409, why);
                try
                {
                    var after = await write(sub);
                    return await ToDto(after, warn?.Invoke(sub) ?? []);
                }
                catch (BillingException ex) when (ex.Unknown || ex.Status is >= 400 and < 500)
                {
                    var again = await Owned(id, name);
                    if (postDone(again)) return await ToDto(again, warn?.Invoke(sub) ?? []);
                    throw;
                }
            }
            finally { turn.Release(); }
        });

    private static string Why(Subscription s, string need) => $"The subscription is {s.State?.Value ?? "in an unknown state"}; {need}.";

    public Task<SubscriptionDto> Pause(string name, int id, CancellationToken abort) =>
        Transition(name, id, abort, s => s.State == SubscriptionState.OnHold, s => s.State == SubscriptionState.OnHold,
            s => IsLive(s) ? null : Why(s, "only an active or trialing subscription can be paused"),
            async s => (await Call<SubscriptionResponse, PauseSubscriptionError>(() => _client.SubscriptionStatus.PauseSubscription(
                new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: Ct),
                e => e.TryGetErrorListResponse1(out var v) ? Errs(v) : null)).Subscription ?? await Owned(id, name));

    public Task<SubscriptionDto> Resume(string name, int id, CancellationToken abort) =>
        Transition(name, id, abort, IsLive, IsLive,
            s => s.State == SubscriptionState.OnHold ? null : Why(s, "only a paused subscription can be resumed"),
            async s => (await Call<SubscriptionResponse, ResumeSubscriptionError>(() => _client.SubscriptionStatus.ResumeSubscription(
                new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: Ct),
                e => e.TryGetErrorListResponse1(out var v) ? Errs(v) : null)).Subscription ?? await Owned(id, name));

    public Task<SubscriptionDto> Cancel(string name, int id, CancellationToken abort) =>
        Transition(name, id, abort, s => s.State == SubscriptionState.Canceled, s => s.State == SubscriptionState.Canceled,
            s => null,
            async s => (await Call<SubscriptionResponse, CancelSubscriptionError>(() => _client.SubscriptionStatus.CancelSubscription(
                new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: Ct),
                e => e.TryGetCancelSubscriptionErrorResponse(out var v) ? CancelErr(v) : null)).Subscription ?? await Owned(id, name));

    private async Task<Subscription> Reactivate(int id, string name)
    {
        var r = await Call<SubscriptionResponse, ReactivateSubscriptionError>(() => _client.SubscriptionStatus.ReactivateSubscription(
            new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
            }, cancellationToken: Ct), e => e.TryGetErrorListResponse1(out var v) ? Errs(v) : null);
        return r.Subscription ?? await Owned(id, name);
    }

    public Task<SubscriptionDto> Restart(string name, int id, CancellationToken abort) =>
        Transition(name, id, abort, null, IsLive,
            s => s.State == SubscriptionState.Canceled ? null : Why(s, "only a canceled subscription can be restarted"),
            s => Reactivate(id, name));

    public Task<SubscriptionDto> Switch(string name, int id, string? planHandle, CancellationToken abort)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        Product? target = null;
        return Transition(name, id, abort,
            s => IsLive(s) && s.Product?.Handle == planHandle, s => IsLive(s) && s.Product?.Handle == planHandle,
            s => IsLive(s) || s.State == SubscriptionState.Canceled || s.State == SubscriptionState.TrialEnded || s.State == SubscriptionState.Unpaid
                ? null : Why(s, "its plan cannot be switched in this state"),
            async s =>
            {
                target = await OfferedByHandle(planHandle);
                if (IsLive(s))
                    return (await Call<SubscriptionResponse, MigrateSubscriptionProductError>(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new Req.SubscriptionProducts.MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = planHandle }
                            }
                        }, cancellationToken: Ct), e => e.TryGetErrorListResponse1(out var v) ? Errs(v) : null)).Subscription ?? await Owned(id, name);
                // canceled / trial ended / unpaid: change the product first, then reactivate onto it
                if (s.Product?.Handle != planHandle)
                    await Call<SubscriptionResponse, UpdateSubscriptionError>(() => _client.Subscriptions.UpdateSubscription(
                        new Req.Subscriptions.UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = planHandle } }
                        }, cancellationToken: Ct), e => e.TryGetErrorListResponse1(out var v) ? Errs(v) : null);
                return await Reactivate(id, name);
            },
            s => s.Product?.ProductFamily?.Id != null && target?.ProductFamily?.Id != null && s.Product.ProductFamily.Id != target.ProductFamily.Id
                ? ["Switching to a plan of another brand drops components and coupons from the subscription."] : []);
    }

    // ───────────────────────── 7. usage ─────────────────────────

    public Task<UsageResponse> Usage(string name, int id, string? dateText, CancellationToken abort)
    {
        if (!DateTime.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, formatted YYYY-MM-DD.");
        return Bounded(false, abort, async () =>
        {
            await Owned(id, name);
            var comps = await CallRaw(() => _client.SubscriptionComponents.ListSubscriptionComponents(
                new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: Ct));
            var since = new DateTimeOffset(day.AddDays(-1), TimeSpan.Zero);
            var until = new DateTimeOffset(day.AddDays(2), TimeSpan.Zero);
            var truncated = false;
            var result = new List<ComponentUsageDto>();
            foreach (var c in comps.Select(x => x.Component).Where(x => x != null && x.Kind == ComponentKind.MeteredComponent && x.ComponentId != null))
            {
                var seen = new Dictionary<long, Usage>();
                var done = false;
                for (var page = 1; page <= MaxPages && !done; page++)
                {
                    var p = page;
                    var list = await CallRaw(() => _client.SubscriptionComponents.ListUsages(new Req.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = c!.ComponentId!.Value,
                        SinceDate = since,
                        UntilDate = until,
                        Page = p,
                        PerPage = PerPage
                    }, cancellationToken: Ct));
                    foreach (var x in list)
                    {
                        var u = x.Usage;
                        if (u?.CreatedAt is { } at && at.Date == day.Date && u.Id is { } uid) seen[uid] = u;
                    }
                    if (list.Count < PerPage) done = true;
                    else if (page == MaxPages) truncated = true;
                }
                var entries = seen.Values.OrderBy(u => u.CreatedAt).ThenBy(u => u.Id).ToList();
                result.Add(new ComponentUsageDto(c!.ComponentId!.Value, c.ComponentHandle, c.Name,
                    entries.Select(u => new UsageEntryDto(u.Id, u.CreatedAt, QText(u), u.Memo)).ToList(),
                    entries.Sum(Qty)));
            }
            return new UsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
        });
    }

    private static decimal Qty(Usage u) =>
        u.Quantity != null && u.Quantity.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ? d
        : u.Quantity != null && u.Quantity.TryGetInt(out var i) ? i : 0m;

    private static string? QText(Usage u) =>
        u.Quantity != null && u.Quantity.TryGetString(out var s) ? s
        : u.Quantity != null && u.Quantity.TryGetInt(out var i) ? i.ToString(CultureInfo.InvariantCulture) : null;

    // ───────────────────────── 8. new plan ─────────────────────────

    private static string Slug(string s)
    {
        var slug = Regex.Replace(s.Trim().ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');
        return slug.Length == 0 ? "plan" : slug;
    }

    public Task<(PlanDto Plan, bool Created)> CreatePlan(CreatePlanRequest req, IReadOnlyList<CatalogBrand> brands, CancellationToken abort) =>
        Bounded(true, abort, async () =>
        {
            if (string.IsNullOrWhiteSpace(req.Name)) throw new BillingException(400, "name is required.");
            if (req.MonthlyPrice is not > 0 || decimal.Round(req.MonthlyPrice.Value, 2) != req.MonthlyPrice.Value)
                throw new BillingException(400, "monthlyPrice must be greater than 0 with at most 2 decimals.");
            if (string.IsNullOrWhiteSpace(req.Brand)) throw new BillingException(400, "brand is required.");
            var brand = brands.FirstOrDefault(b => string.Equals(b.Brand, req.Brand.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new BillingException(422, $"'{req.Brand}' is not a brand in the catalog. Brands: {string.Join(", ", brands.Select(b => b.Brand))}.");
            var cents = (long)decimal.Round(req.MonthlyPrice.Value * 100m);
            var handle = $"plan-{brand.Id}-{Slug(req.Name)}";

            var family = await Once("fam:" + brand.Brand.ToLowerInvariant(), async () =>
            {
                var l = await CallRaw(() => _client.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: Ct));
                return l.Select(f => f.ProductFamily).FirstOrDefault(f => f != null && f.ArchivedAt == null &&
                    string.Equals(f.Name, brand.Brand, StringComparison.OrdinalIgnoreCase));
            }, async () =>
            {
                var r = await Call<ProductFamilyResponse, CreateProductFamilyError>(() => _client.ProductFamilies.CreateProductFamily(
                    new Req.ProductFamilies.CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest
                        {
                            ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = $"eshop-brand-{brand.Id}" }
                        }
                    }, cancellationToken: Ct), e => e.TryGetErrorListResponse1(out var v) ? Errs(v) : null);
                return r.ProductFamily ?? throw new BillingException(502, "The billing system returned no product family.", true);
            });

            var created = false;
            var product = await Once("plan:" + handle, async () =>
            {
                try
                {
                    var r = await CallRaw(() => _client.Products.ReadProductByHandle(
                        new Req.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: Ct));
                    return r.Product != null && r.Product.Handle == handle ? r.Product : null;
                }
                catch (BillingException ex) when (ex.Status == 404) { return null; }
            }, async () =>
            {
                var r = await Call<ProductResponse, CreateProductError>(() => _client.Products.CreateProduct(
                    new Req.Products.CreateProductRequest
                    {
                        ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture),
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = req.Name.Trim(),
                                Description = $"{req.Name.Trim()} ({brand.Brand})",
                                PriceInCents = cents,
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                                Handle = handle,
                                RequireCreditCard = false,
                            }
                        }
                    }, cancellationToken: Ct), e => e.TryGetErrorListResponse1(out var v) ? Errs(v) : null);
                created = true;
                return r.Product ?? throw new BillingException(502, "The billing system returned no product.", true);
            });
            if (product.PriceInCents != cents)
                throw new BillingException(409, "A plan with this name and brand already exists with a different price.");
            return (ToPlan(product, brands), created);
        });

    // ───────────────────────── 9. currency price ─────────────────────────

    public Task<CurrencyPriceDto> SetCurrencyPrice(int planId, CurrencyPriceRequest req, CancellationToken abort) =>
        Bounded(true, abort, async () =>
        {
            if (string.IsNullOrWhiteSpace(req.Currency)) throw new BillingException(400, "currency is required.");
            if (req.Price is not > 0) throw new BillingException(400, "price must be greater than 0.");
            var currency = req.Currency.Trim().ToUpperInvariant();
            var (items, truncated) = await ScanProducts();
            var plan = items.FirstOrDefault(p => p.Id == planId);
            if (plan == null)
                throw truncated ? new BillingException(503, "The plan catalogue is too large to verify this plan.")
                                : new BillingException(404, "No such plan.");
            var site = await GetSite();
            if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
                throw new BillingException(422, $"{currency} is the plan's own currency; its price is the plan's monthly price.");
            if (site.NonPrimaryCurrencies is { Count: > 0 } known && !known.Any(c => string.Equals(c, currency, StringComparison.OrdinalIgnoreCase)))
                throw new BillingException(422, $"{currency} is not a currency of the billing site. Available: {string.Join(", ", site.NonPrimaryCurrencies ?? [])}.");
            var ppId = plan.DefaultProductPricePointId ?? throw new BillingException(422, "The plan has no default price point.");
            var price = decimal.Round(req.Price.Value, 2);

            async Task<CurrencyPrice?> Find()
            {
                var r = await CallRaw(() => _client.ProductPricePoints.ReadProductPricePoint(new Req.ProductPricePoints.ReadProductPricePointRequest
                {
                    ProductId = planId, PricePointId = ppId, CurrencyPrices = true
                }, cancellationToken: Ct));
                return r.PricePoint?.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            }

            var existing = await Once("cur:" + ppId + ":" + currency, Find, async () =>
            {
                var r = await Call<CurrencyPricesResponse, CreateProductCurrencyPricesError>(() => _client.ProductPricePoints.CreateProductCurrencyPrices(
                    new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = ppId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = (int)decimal.Round(price), Role = CurrencyPriceRole.Baseline }]
                        }
                    }, cancellationToken: Ct), e => e.TryGetErrorArrayMapResponse1(out var v) ? ArrMap(v) : null);
                return r.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase))
                    ?? await Find() ?? throw new BillingException(502, "The billing system did not confirm the price.", true);
            });
            if (existing.Price is not { } cur || (decimal)cur != price)
            {
                var r = await Call<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                    new Req.ProductPricePoints.UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = ppId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = [new UpdateCurrencyPrice { Id = existing.Id!.Value, Price = (double)price }]
                        }
                    }, cancellationToken: Ct), e => e.TryGetErrorArrayMapResponse1(out var v) ? ArrMap(v) : null);
                existing = r.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase)) ?? existing;
            }
            return new CurrencyPriceDto(planId, currency, existing.Price is { } p ? (decimal)p : price);
        });

    // ───────────────────────── 10. next billing date ─────────────────────────

    public Task<SubscriptionDto> SetNextBillingDate(int id, string? dateText, CancellationToken abort)
    {
        if (!DateTime.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, formatted YYYY-MM-DD.");
        return Bounded(true, abort, async () =>
        {
            var turn = _turns.GetOrAdd("state:" + id, _ => new SemaphoreSlim(1, 1));
            await turn.WaitAsync();
            try
            {
                async Task<Subscription> Read()
                {
                    try
                    {
                        var r = await CallRaw(() => _client.Subscriptions.ReadSubscription(
                            new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: Ct));
                        return r.Subscription ?? throw new BillingException(404, "No such subscription.");
                    }
                    catch (BillingException ex) when (ex.Status == 404) { throw new BillingException(404, "No such subscription."); }
                }
                var sub = await Read();
                if (!IsLive(sub)) throw new BillingException(409, Why(sub, "the next billing date can only be set on an active or trialing subscription"));
                if (!string.IsNullOrEmpty(sub.SnapDay)) throw new BillingException(409, "The subscription bills on a fixed day of the month (snap day); its next billing date cannot be set.");
                var offset = (sub.CurrentPeriodEndsAt ?? sub.CreatedAt)?.Offset ?? TimeSpan.Zero;
                var today = DateTimeOffset.UtcNow.ToOffset(offset).Date;
                if (sub.CurrentPeriodEndsAt?.Date != day.Date)
                {
                    if (day.Date <= today) throw new BillingException(422, "The next billing date must be in the future.");
                    var at = new DateTimeOffset(day.Date.AddHours(12), offset);
                    try
                    {
                        await Call<SubscriptionResponse, UpdateSubscriptionError>(() => _client.Subscriptions.UpdateSubscription(
                            new Req.Subscriptions.UpdateSubscriptionOperationRequest
                            {
                                SubscriptionId = id,
                                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
                            }, cancellationToken: Ct), e => e.TryGetErrorListResponse1(out var v) ? Errs(v) : null);
                    }
                    catch (BillingException ex) when (ex.Unknown || ex.Status is >= 400 and < 500)
                    {
                        sub = await Read();
                        if (sub.CurrentPeriodEndsAt?.Date != day.Date) throw;
                    }
                    sub = await Read();
                    if (sub.CurrentPeriodEndsAt?.Date != day.Date)
                        throw new BillingException(502, "The billing system did not apply the requested next billing date.");
                }
                return await ToDto(sub);
            }
            finally { turn.Release(); }
        });
    }
}
