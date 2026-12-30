using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using M = MaxioAdvancedBilling.Models;
using R = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record PlanDto(int Id, string Handle, string Name, string Brand, decimal Price, string? Currency, int? Interval, string? IntervalUnit);
public record PlanListDto(List<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int Id, string? PlanHandle, string? PlanName, string? State, bool Paid, bool PaidVerified,
    decimal BalanceDue, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextAssessmentAt);
public record UsageEntryDto(long? Id, DateTimeOffset? CreatedAt, decimal Quantity, string? Memo);
public record ComponentUsageDto(int? ComponentId, string? Handle, string? Name, string? UnitName, decimal TotalQuantity, List<UsageEntryDto> Usages, bool Truncated);
public record UsageDto(int SubscriptionId, string Date, List<ComponentUsageDto> Components, bool Truncated);
public record CurrencyPriceDto(int PlanId, string Currency, decimal Price, string? FormattedPrice);
public record NextBillingDto(int SubscriptionId, string Date, DateTimeOffset? CurrentPeriodEndsAt);

/// <summary>All Maxio calls of the subscription features. Throws <see cref="BillingException"/> for anything that is not a success.</summary>
public class MaxioBillingService
{
    private const int PAGE = 200;
    private static readonly SemaphoreSlim Gate = new(4, 4);   // Maxio allows 4 concurrent calls per site
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(90);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IRepository<CatalogBrand> _brands;
    private readonly Converge _converge;
    private readonly ILogger<MaxioBillingService> _log;

    public MaxioBillingService(MaxioAdvancedBillingClient client, IRepository<CatalogBrand> brands, Converge converge,
        ILogger<MaxioBillingService> log)
    {
        _client = client; _brands = brands; _converge = converge; _log = log;
    }

    // ---------------------------------------------------------------- plumbing

    /// <summary>Runs one endpoint's work on a 90 s budget; a write is not cut by the caller hanging up.</summary>
    private async Task<T> Run<T>(bool write, CancellationToken abort, Func<CancellationToken, Task<T>> work)
    {
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(abort);
        cts.CancelAfter(Budget);
        try { return await work(cts.Token); }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !abort.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time; the outcome is unknown, repeat the request.");
        }
    }

    private static string? Join(IEnumerable<string>? errors) => errors is null ? null : string.Join("; ", errors);

    private static string? Join(M.ErrorArrayMapResponseModel? m) =>
        m?.Errors is null ? null : string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}"));

    private static string? ListDetail(M.ErrorListResponseModel? m) => Join(m?.Errors);

    private async Task<T> Call<T, TE>(Func<Task<T>> call, Func<TE, string?>? detail = null) where TE : class
    {
        await Gate.WaitAsync();
        try { return await call(); }
        catch (ApiException ex)
        {
            string? d = null;
            if (detail is not null && ex is ApiException<TE> typed) d = detail(typed.Error);
            var status = (int)ex.StatusCode;
            _log.LogWarning("Maxio answered {Status} for {Method} {Uri}: {Detail}", status, ex.Method, ex.RequestUri?.AbsolutePath, d);
            if (ex is ResponseDeserializationException) throw new BillingException(502, "The billing system returned a response that could not be processed.", ex);
            throw status switch
            {
                404 => new BillingException(404, d ?? "Not found in the billing system.", ex),
                401 or 403 => new BillingException(502, "The billing system is unavailable.", ex),
                429 => new BillingException(503, "The billing system is busy, try again shortly.", ex),
                >= 400 and < 500 => new BillingException(422, d ?? "The billing system refused the request.", ex),
                _ => new BillingException(502, "The billing system failed to process the request.", ex),
            };
        }
        catch (SdkTimeoutException ex)
        {
            throw new BillingException(504, "The billing system did not answer in time; the outcome is unknown, repeat the request.", ex);
        }
        catch (SdkException ex)
        {
            _log.LogError(ex, "Maxio call failed");
            throw new BillingException(502, "The billing system could not be reached.", ex);
        }
        finally { Gate.Release(); }
    }

    private Task<T> Call<T>(Func<Task<T>> call) => Call<T, RawError>(call);

    private static async Task<T?> NullOn404<T>(Func<Task<T?>> f) where T : class
    {
        try { return await f(); }
        catch (BillingException ex) when (ex.Status == 404) { return null; }
    }

    private static string Hex(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
    public static string CustomerRef(string userName) => "eshop-" + Hex(userName.Trim().ToLowerInvariant());
    private static string SubscriptionRef(string customerRef, string plan) => "eshop-sub-" + Hex(customerRef + "|" + plan);
    private static string Slug(string s) => Regex.Replace(s.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    private static bool Is(M.Subscription s, params SubscriptionState[] states) => states.Any(x => s.State == x);

    // ---------------------------------------------------------------- offered plans

    private sealed record Offered(List<(M.Product Product, string Brand)> Plans, bool Truncated);

    private async Task<Offered> OfferedPlans(CancellationToken ct)
    {
        var brands = (await _brands.ListAsync(ct)).Select(b => b.Brand).Where(b => !string.IsNullOrWhiteSpace(b)).ToList();
        var families = await Call(() => _client.ProductFamilies.ListProductFamilies(new R.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct));
        var result = new List<(M.Product, string)>();
        var truncated = false;
        foreach (var f in families.Select(x => x.ProductFamily).Where(x => x?.Id is not null && x.ArchivedAt is null))
        {
            var brand = brands.FirstOrDefault(b => string.Equals(b.Trim(), f!.Name?.Trim(), StringComparison.OrdinalIgnoreCase));
            if (brand is null) continue;
            var (products, cut) = await FamilyProducts(f!.Id!.Value.ToString(CultureInfo.InvariantCulture), false, ct);
            truncated |= cut;
            result.AddRange(products.Select(p => (p, brand)));
        }
        return new Offered(result, truncated);
    }

    private async Task<(List<M.Product>, bool)> FamilyProducts(string familyId, bool includeArchived, CancellationToken ct)
    {
        var all = new List<M.Product>();
        for (var page = 1; page <= 20; page++)
        {
            var items = await Call<IReadOnlyList<M.ProductResponse>, ListProductsForProductFamilyError>(
                () => _client.ProductFamilies.ListProductsForProductFamily(new R.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = familyId, Page = page, PerPage = PAGE, IncludeArchived = includeArchived ? true : null,
                }, cancellationToken: ct),
                e => e.TryGetString(out var s) ? s : null);
            all.AddRange(items.Select(i => i.Product!).Where(p => p is not null && (includeArchived || p.ArchivedAt is null)));
            if (items.Count < PAGE) return (all, false);
        }
        return (all, true);
    }

    private async Task<(M.Product Product, string Brand)> RequireOffered(string handle, CancellationToken ct)
    {
        var offered = await OfferedPlans(ct);
        var hit = offered.Plans.FirstOrDefault(p => string.Equals(p.Product.Handle, handle?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (hit.Product is not null) return hit;
        if (offered.Truncated) throw new BillingException(503, "The plan catalog is too large to verify the plan.");
        throw new BillingException(404, $"Plan '{handle}' is not available.");
    }

    private static PlanDto ToDto(M.Product p, string brand, string? currency) =>
        new(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", brand, (p.PriceInCents ?? 0) / 100m, currency, p.Interval, p.IntervalUnit?.Value);

    public Task<PlanListDto> ListPlans(CancellationToken abort) => Run(false, abort, async ct =>
    {
        var offered = await OfferedPlans(ct);
        var site = await Call(() => _client.Sites.ReadSite(cancellationToken: ct));
        return new PlanListDto(offered.Plans.Select(p => ToDto(p.Product, p.Brand, site.Site?.Currency)).ToList(), offered.Truncated);
    });

    // ---------------------------------------------------------------- subscriptions

    private async Task<M.Subscription> Read(int id, CancellationToken ct)
    {
        var r = await Call(() => _client.Subscriptions.ReadSubscription(new R.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
    }

    private async Task<M.Subscription> Owned(string user, int id, CancellationToken ct)
    {
        M.Subscription sub;
        try { sub = await Read(id, ct); }
        catch (BillingException ex) when (ex.Status == 404) { throw new BillingException(404, "Subscription not found."); }
        if (sub.Customer?.Reference != CustomerRef(user)) throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<SubscriptionDto> ToDto(M.Subscription s, CancellationToken ct)
    {
        var (paid, verified) = await Paid(s, ct);
        var balance = (s.BalanceInCents ?? 0) / 100m;
        return new SubscriptionDto(s.Id ?? 0, s.Product?.Handle, s.Product?.Name, s.State?.Value, paid, verified,
            balance > 0 ? balance : 0, s.CurrentPeriodEndsAt, s.NextAssessmentAt);
    }

    private async Task<(bool Paid, bool Verified)> Paid(M.Subscription s, CancellationToken ct)
    {
        if ((s.BalanceInCents ?? 0) > 0) return (false, true);
        if (Is(s, SubscriptionState.PastDue, SubscriptionState.Unpaid, SubscriptionState.SoftFailure)) return (false, true);
        for (var page = 1; page <= 10; page++)
        {
            var r = await Call(() => _client.Invoices.ListInvoices(new R.Invoices.ListInvoicesRequest
            {
                SubscriptionId = s.Id, Page = page, PerPage = PAGE,
            }, cancellationToken: ct));
            var invoices = r.Invoices ?? [];
            foreach (var inv in invoices)
            {
                var owing = inv.Status == InvoiceStatus.Open || inv.Status == InvoiceStatus.Pending
                    || inv.Status == InvoiceStatus.Processing || inv.Status == InvoiceStatus.Canceled;
                if (owing && decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return (false, true);
            }
            if (invoices.Count < PAGE) return (true, true);
        }
        return (false, false);   // cap hit with nothing owed seen: never claim paid on an incomplete read
    }

    public Task<SubscriptionDto> Get(string user, int id, CancellationToken abort) =>
        Run(false, abort, async ct => await ToDto(await Owned(user, id, ct), ct));

    private Task<M.Customer?> FindCustomer(string custRef, CancellationToken c) => NullOn404<M.Customer>(async () =>
    {
        var r = await Call(() => _client.Customers.ReadCustomerByReference(new R.Customers.ReadCustomerByReferenceRequest { Reference = custRef }, cancellationToken: c));
        return r.Customer is { } cu && cu.Reference == custRef ? cu : null;
    });

    public Task<(SubscriptionDto Subscription, bool Created)> Subscribe(string user, string planHandle, CancellationToken abort) =>
        Run(true, abort, async ct =>
        {
            if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
            var (plan, _) = await RequireOffered(planHandle, ct);
            var site = await Call(() => _client.Sites.ReadSite(cancellationToken: ct));
            var custRef = CustomerRef(user);
            var email = user.Trim();
            var first = email.Contains('@') ? email[..email.IndexOf('@')] : email;
            await _converge.Once<M.Customer>(custRef,
                c => FindCustomer(custRef, c),
                async c => (await Call<M.CustomerResponse, CreateCustomerError>(
                    () => _client.Customers.CreateCustomer(new R.Customers.CreateCustomerOperationRequest
                    {
                        Body = new M.CreateCustomerRequest
                        {
                            Customer = new M.CreateCustomer { FirstName = string.IsNullOrWhiteSpace(first) ? "Shopper" : first, LastName = "Shopper", Email = email, Reference = custRef },
                        },
                    }, cancellationToken: c),
                    e => e.TryGetCustomerErrorResponseModel(out var m) ? m.ToString() : null)).Customer!, ct);

            var subRef = SubscriptionRef(custRef, plan.Handle!);
            var created = false;
            var sub = await _converge.Once<M.Subscription>(subRef,
                c => FindSub(subRef, c),
                async c =>
                {
                    var r = await Call<M.SubscriptionResponse, CreateSubscriptionError>(
                        () => _client.Subscriptions.CreateSubscription(new R.Subscriptions.CreateSubscriptionOperationRequest
                        {
                            Body = new M.CreateSubscriptionRequest
                            {
                                Subscription = new M.CreateSubscription
                                {
                                    ProductHandle = plan.Handle,
                                    CustomerReference = custRef,
                                    Reference = subRef,
                                    PaymentCollectionMethod = site.Site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice,
                                },
                            },
                        }, cancellationToken: c),
                        e => e.TryGetErrorListResponseModel(out var m) ? ListDetail(m) : null);
                    created = true;
                    return r.Subscription!;
                }, ct);
            if (Is(sub, SubscriptionState.Canceled, SubscriptionState.Expired))
                throw new BillingException(409, "You already have a cancelled subscription to this plan; restart it instead.");
            return (await ToDto(sub, ct), created);
        });

    private async Task<M.Subscription?> FindSub(string subRef, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.FindSubscription(new R.Subscriptions.FindSubscriptionRequest { Reference = subRef }, cancellationToken: ct);
            return r.Subscription is { } s && s.Reference == subRef ? s : null;
        }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode >= 400) { throw new BillingException(502, "The billing system returned a response that could not be processed.", ex); }
        catch (ApiException ex) when ((int)ex.StatusCode == 404) { return null; }
        catch (ApiException ex) { throw new BillingException((int)ex.StatusCode >= 500 ? 502 : 422, "The billing system refused the lookup.", ex); }
        catch (SdkTimeoutException ex) { throw new BillingException(504, "The billing system did not answer in time.", ex); }
        catch (SdkException ex) { throw new BillingException(502, "The billing system could not be reached.", ex); }
    }

    /// <summary>One state change: done already => the success; else write; after any failure re-read and answer with what is held.</summary>
    private Task<SubscriptionDto> Transition(string user, int id, CancellationToken abort,
        Func<M.Subscription, bool> done, Action<M.Subscription> guard, Func<M.Subscription, CancellationToken, Task> write) =>
        Run(true, abort, async ct =>
        {
            return await _converge.Once<SubscriptionDto>($"sub:{id}",
                async c => { var s = await Owned(user, id, c); guard(s); return done(s) ? await ToDto(s, c) : null; },
                async c =>
                {
                    var s = await Owned(user, id, c);
                    try { await write(s, c); }
                    catch (BillingException)
                    {
                        var again = await Read(id, c);
                        if (done(again)) return await ToDto(again, c);
                        throw;
                    }
                    var after = await Read(id, c);
                    if (!done(after)) throw new BillingException(502, "The billing system did not apply the change.");
                    return await ToDto(after, c);
                }, ct);
        });

    public Task<SubscriptionDto> Pause(string user, int id, CancellationToken abort) =>
        Transition(user, id, abort, s => Is(s, SubscriptionState.OnHold),
            s => { if (Is(s, SubscriptionState.Canceled, SubscriptionState.Expired)) throw new BillingException(409, "A cancelled subscription cannot be paused."); },
            async (s, c) => await Call<M.SubscriptionResponse, PauseSubscriptionError>(
                () => _client.SubscriptionStatus.PauseSubscription(new R.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
                e => e.TryGetErrorListResponseModel(out var m) ? ListDetail(m) : null));

    public Task<SubscriptionDto> Resume(string user, int id, CancellationToken abort) =>
        Transition(user, id, abort, s => Is(s, SubscriptionState.Active, SubscriptionState.Trialing),
            s => { if (Is(s, SubscriptionState.Canceled, SubscriptionState.Expired)) throw new BillingException(409, "The subscription is cancelled; restart it instead."); },
            async (s, c) => await Call<M.SubscriptionResponse, ResumeSubscriptionError>(
                () => _client.SubscriptionStatus.ResumeSubscription(new R.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
                e => e.TryGetErrorListResponseModel(out var m) ? ListDetail(m) : null));

    public Task<SubscriptionDto> Cancel(string user, int id, CancellationToken abort) =>
        Transition(user, id, abort, s => Is(s, SubscriptionState.Canceled), _ => { },
            async (s, c) => await Call<M.SubscriptionResponse, CancelSubscriptionError>(
                () => _client.SubscriptionStatus.CancelSubscription(new R.SubscriptionStatus.CancelSubscriptionRequest
                {
                    SubscriptionId = id,
                    Body = new M.CancellationRequest { Subscription = new M.CancellationOptions() },
                }, cancellationToken: c),
                e => e.TryGetCancelSubscriptionErrorResponse(out var m) ? m.ToString() : null));

    public Task<SubscriptionDto> Restart(string user, int id, CancellationToken abort) =>
        Transition(user, id, abort, s => Is(s, SubscriptionState.Active, SubscriptionState.Trialing),
            s =>
            {
                if (Is(s, SubscriptionState.OnHold)) throw new BillingException(409, "The subscription is paused; resume it instead.");
                if (!Is(s, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded))
                    throw new BillingException(409, $"A subscription in state '{s.State?.Value}' cannot be restarted.");
            },
            async (s, c) => await Call<M.SubscriptionResponse, ReactivateSubscriptionError>(
                () => _client.SubscriptionStatus.ReactivateSubscription(new R.SubscriptionStatus.ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new M.ReactivateSubscriptionRequest { Resume = true },
                }, cancellationToken: c),
                e => e.TryGetErrorListResponseModel(out var m) ? ListDetail(m) : null));

    public Task<SubscriptionDto> Switch(string user, int id, string planHandle, CancellationToken abort) =>
        Run(true, abort, async ct =>
        {
            if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
            await Owned(user, id, ct);
            var (plan, _) = await RequireOffered(planHandle, ct);
            Func<M.Subscription, bool> done = s => s.Product?.Handle == plan.Handle;
            return await _converge.Once<SubscriptionDto>($"sub:{id}",
                async c => { var s = await Owned(user, id, c); return done(s) ? await ToDto(s, c) : null; },
                async c =>
                {
                    var s = await Owned(user, id, c);
                    try
                    {
                        if (Is(s, SubscriptionState.Active, SubscriptionState.Trialing))
                            await Call<M.SubscriptionResponse, MigrateSubscriptionProductError>(
                                () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new R.SubscriptionProducts.MigrateSubscriptionProductRequest
                                {
                                    SubscriptionId = id,
                                    Body = new M.SubscriptionProductMigrationRequest { Migration = new M.SubscriptionProductMigration { ProductHandle = plan.Handle } },
                                }, cancellationToken: c),
                                e => e.TryGetErrorListResponseModel(out var m) ? ListDetail(m) : null);
                        else
                            await Call<M.SubscriptionResponse, UpdateSubscriptionError>(
                                () => _client.Subscriptions.UpdateSubscription(new R.Subscriptions.UpdateSubscriptionOperationRequest
                                {
                                    SubscriptionId = id,
                                    Body = new M.UpdateSubscriptionRequest { Subscription = new M.UpdateSubscription { ProductHandle = plan.Handle } },
                                }, cancellationToken: c),
                                e => e.TryGetErrorListResponseModel(out var m) ? ListDetail(m) : null);
                    }
                    catch (BillingException)
                    {
                        var again = await Read(id, c);
                        if (done(again)) return await ToDto(again, c);
                        throw;
                    }
                    var after = await Read(id, c);
                    if (!done(after)) throw new BillingException(502, "The billing system did not switch the plan.");
                    return await ToDto(after, c);
                }, ct);
        });

    // ---------------------------------------------------------------- usage

    public Task<UsageDto> Usage(string user, int id, string? date, CancellationToken abort) => Run(false, abort, async ct =>
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required in the form YYYY-MM-DD.");
        await Owned(user, id, ct);
        var comps = await Call(() => _client.SubscriptionComponents.ListSubscriptionComponents(new R.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        var since = new DateTimeOffset(day.AddDays(-2), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(3), TimeSpan.Zero);
        var outList = new List<ComponentUsageDto>();
        var anyCut = false;
        foreach (var comp in comps.Select(c => c.Component).Where(c => c?.ComponentId is not null && c.Kind == ComponentKind.MeteredComponent))
        {
            var entries = new List<UsageEntryDto>();
            var cut = true;
            for (var page = 1; page <= 25; page++)
            {
                var items = await Call(() => _client.SubscriptionComponents.ListUsages(new R.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = id, ComponentId = comp!.ComponentId!.Value,
                    SinceDate = since, UntilDate = until, Page = page, PerPage = PAGE,
                }, cancellationToken: ct));
                foreach (var u in items.Select(i => i.Usage).Where(u => u?.CreatedAt is not null && u.CreatedAt.Value.Date == day.Date))
                    entries.Add(new UsageEntryDto(u!.Id, u.CreatedAt, Qty(u.Quantity), u.Memo));
                if (items.Count < PAGE) { cut = false; break; }
            }
            anyCut |= cut;
            outList.Add(new ComponentUsageDto(comp!.ComponentId, comp.ComponentHandle, comp.Name, comp.UnitName, entries.Sum(e => e.Quantity), entries, cut));
        }
        return new UsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), outList, anyCut);
    });

    private static decimal Qty(M.AnyOf.QuantityAllocationPreviewItem? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---------------------------------------------------------------- staff

    public Task<(PlanDto Plan, bool Created)> CreatePlan(string? name, decimal? price, string? brand, CancellationToken abort) =>
        Run(true, abort, async ct =>
        {
            if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
            if (price is null || price <= 0 || decimal.Round(price.Value, 2) != price.Value) throw new BillingException(400, "price must be a positive amount with at most 2 decimals.");
            if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "brand is required.");
            var catalog = (await _brands.ListAsync(ct)).Select(b => b.Brand).FirstOrDefault(b => string.Equals(b?.Trim(), brand.Trim(), StringComparison.OrdinalIgnoreCase));
            if (catalog is null) throw new BillingException(422, $"Brand '{brand}' is not in the catalog.");
            var cents = (long)(price.Value * 100m);
            if (Slug(name).Length == 0) throw new BillingException(400, "name must contain letters or digits.");
            var handle = $"{Slug(catalog)}-{Slug(name)}";

            var family = await _converge.Once<M.ProductFamily>("family:" + Slug(catalog),
                async c => (await Call(() => _client.ProductFamilies.ListProductFamilies(new R.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: c)))
                    .Select(f => f.ProductFamily).FirstOrDefault(f => f is not null && f.ArchivedAt is null && string.Equals(f.Name?.Trim(), catalog.Trim(), StringComparison.OrdinalIgnoreCase)),
                async c => (await Call<M.ProductFamilyResponse, CreateProductFamilyError>(
                    () => _client.ProductFamilies.CreateProductFamily(new R.ProductFamilies.CreateProductFamilyOperationRequest
                    {
                        Body = new M.CreateProductFamilyRequest { ProductFamily = new M.CreateProductFamily { Name = catalog, Handle = Slug(catalog) } },
                    }, cancellationToken: c),
                    e => e.TryGetErrorListResponseModel(out var m) ? ListDetail(m) : null)).ProductFamily!, ct);

            var familyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture);
            var created = false;
            async Task<M.Product?> FindProduct(CancellationToken c)
            {
                var (items, _) = await FamilyProducts(familyId, true, c);
                return items.FirstOrDefault(p => p.Handle == handle);
            }
            var product = await _converge.Once<M.Product>("plan:" + handle, FindProduct,
                async c =>
                {
                    var r = await Call<M.ProductResponse, CreateProductError>(
                        () => _client.Products.CreateProduct(new R.Products.CreateProductRequest
                        {
                            ProductFamilyId = familyId,
                            Body = new M.CreateOrUpdateProductRequest
                            {
                                Product = new M.CreateOrUpdateProduct
                                {
                                    Name = name.Trim(), Description = name.Trim(), PriceInCents = cents, Interval = 1,
                                    IntervalUnit = IntervalUnit.Month, Handle = handle, RequireCreditCard = false,
                                },
                            },
                        }, cancellationToken: c),
                        e => e.TryGetErrorListResponseModel(out var m) ? ListDetail(m) : null);
                    created = true;
                    return r.Product!;
                }, ct);
            if (!created && (product.PriceInCents != cents || product.ArchivedAt is not null))
                throw new BillingException(409, $"A plan with handle '{handle}' already exists with a different price or is archived.");
            var site = await Call(() => _client.Sites.ReadSite(cancellationToken: ct));
            return (ToDto(product, catalog, site.Site?.Currency), created);
        });

    public Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken abort) =>
        Run(true, abort, async ct =>
        {
            if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3) throw new BillingException(400, "currency must be a 3-letter code.");
            if (price is null || price <= 0 || decimal.Round(price.Value, 2) != price.Value) throw new BillingException(400, "price must be a positive amount with at most 2 decimals.");
            currency = currency.Trim().ToUpperInvariant();
            var offered = await OfferedPlans(ct);
            var hit = offered.Plans.FirstOrDefault(p => p.Product.Id == planId);
            if (hit.Product is null)
                throw new BillingException(offered.Truncated ? 503 : 404, offered.Truncated ? "The plan catalog is too large to verify the plan." : $"Plan {planId} is not available.");
            var site = (await Call(() => _client.Sites.ReadSite(cancellationToken: ct))).Site;
            if (string.Equals(site?.Currency, currency, StringComparison.OrdinalIgnoreCase))
                throw new BillingException(422, $"{currency} is the site's primary currency; the plan price is already in it.");
            // Whether the currency is defined on the site is Maxio's call: it answers 422 "Currency must be defined on the site level."

            var pricePointId = hit.Product.ProductPricePointId ?? hit.Product.DefaultProductPricePointId
                ?? throw new BillingException(502, "The plan has no default price point.");
            return await _converge.Once<CurrencyPriceDto>($"cur:{planId}:{currency}",
                async c =>
                {
                    var cp = await ExistingCurrencyPrice(planId, pricePointId, currency, c);
                    return cp is not null && cp.Price is { } p && (decimal)p == price ? new CurrencyPriceDto(planId, currency, price.Value, cp.FormattedPrice) : null;
                },
                async c =>
                {
                    var cp = await ExistingCurrencyPrice(planId, pricePointId, currency, c);
                    M.CurrencyPricesResponse r;
                    if (cp?.Id is { } existingId)
                        r = await Call<M.CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                            () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new R.ProductPricePoints.UpdateProductCurrencyPricesRequest
                            {
                                ProductPricePointId = pricePointId,
                                Body = new M.UpdateCurrencyPricesRequest { CurrencyPrices = [new M.UpdateCurrencyPrice { Id = existingId, Price = (double)price.Value }] },
                            }, cancellationToken: c),
                            e => e.TryGetErrorArrayMapResponseModel(out var m) ? Join(m) : null);
                    else
                        r = await Call<M.CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                            () => _client.ProductPricePoints.CreateProductCurrencyPrices(new R.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                            {
                                ProductPricePointId = pricePointId,
                                Body = new M.CreateProductCurrencyPricesRequest
                                {
                                    CurrencyPrices = [new M.CreateProductCurrencyPrice { Currency = currency, Price = CreatePriceUnits(price.Value), Role = CurrencyPriceRole.Baseline }],
                                },
                            }, cancellationToken: c),
                            e => e.TryGetErrorArrayMapResponseModel(out var m) ? Join(m) : null);
                    var row = r.CurrencyPrices?.FirstOrDefault(x => string.Equals(x.Currency, currency, StringComparison.OrdinalIgnoreCase));
                    return new CurrencyPriceDto(planId, currency, price.Value, row?.FormattedPrice);
                }, ct);
        });

    // The create operation declares Price as an integer; the SDK does not say whether that is major or minor units.
    // The sandbox check (see maxio-advanced-billing-plan.md A10) decides: this converts the major-unit input once.
    private static int CreatePriceUnits(decimal major) =>
        decimal.Truncate(major) == major ? (int)major : throw new BillingException(422, "The billing system accepts only whole-unit prices when a currency price is first created.");

    private async Task<M.CurrencyPrice?> ExistingCurrencyPrice(int planId, int pricePointId, string currency, CancellationToken c)
    {
        var pp = await Call(() => _client.ProductPricePoints.ReadProductPricePoint(new R.ProductPricePoints.ReadProductPricePointRequest
        {
            ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true,
        }, cancellationToken: c));
        return pp.PricePoint.CurrencyPrices?.FirstOrDefault(x => string.Equals(x.Currency, currency, StringComparison.OrdinalIgnoreCase) && x.Role == CurrencyPriceRole.Baseline);
    }

    public Task<NextBillingDto> SetNextBillingDate(int id, string? date, CancellationToken abort) =>
        Run(true, abort, async ct =>
        {
            if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw new BillingException(400, "date is required in the form YYYY-MM-DD.");
            M.Subscription sub;
            try { sub = await Read(id, ct); }
            catch (BillingException ex) when (ex.Status == 404) { throw new BillingException(404, "Subscription not found."); }
            if (sub.Customer?.Reference is not { } r || !r.StartsWith("eshop-", StringComparison.Ordinal)) throw new BillingException(404, "Subscription not found.");
            if (!Is(sub, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue))
                throw new BillingException(409, $"A subscription in state '{sub.State?.Value}' has no next billing date to set.");
            var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
            var today = DateTimeOffset.UtcNow.ToOffset(offset).Date;
            if (day.Date <= today) throw new BillingException(400, "The next billing date must be a future date.");
            Func<M.Subscription, bool> done = s => s.CurrentPeriodEndsAt?.Date == day.Date;
            var text = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (done(sub)) return new NextBillingDto(id, text, sub.CurrentPeriodEndsAt);
            return await _converge.Once<NextBillingDto>($"nbd:{id}:{text}",
                async c => { var s = await Read(id, c); return done(s) ? new NextBillingDto(id, text, s.CurrentPeriodEndsAt) : null; },
                async c =>
                {
                    await Call<M.SubscriptionResponse, UpdateSubscriptionError>(
                        () => _client.Subscriptions.UpdateSubscription(new R.Subscriptions.UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new M.UpdateSubscriptionRequest
                            {
                                Subscription = new M.UpdateSubscription { NextBillingAt = new DateTimeOffset(day.Date.AddHours(12), offset) },
                            },
                        }, cancellationToken: c),
                        e => e.TryGetErrorListResponseModel(out var m) ? ListDetail(m) : null);
                    var s = await Read(id, c);
                    if (!done(s)) throw new BillingException(502, "The billing system did not apply the next billing date.");
                    return new NextBillingDto(id, text, s.CurrentPeriodEndsAt);
                }, ct);
        });
}
