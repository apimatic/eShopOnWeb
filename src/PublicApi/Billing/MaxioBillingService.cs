using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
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
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record BrandDto(int Id, string Name);
public record PlanDto(int Id, string Handle, string Name, decimal MonthlyPrice, BrandDto? Brand);
public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int Id, string State, string PlanHandle, string PlanName, bool Paid, bool PaidCheckIncomplete,
    bool CancelAtEndOfPeriod, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextBillingAt);
public record UsageEntryDto(long? Id, decimal Quantity, string? Memo, DateTimeOffset RecordedAt);
public record ComponentUsageDto(int ComponentId, string? Handle, string? Name, string? UnitName, decimal TotalQuantity,
    IReadOnlyList<UsageEntryDto> Entries, bool Truncated);
public record UsageDto(int SubscriptionId, DateOnly Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated);
public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);
public record NextBillingDto(int SubscriptionId, DateOnly NextBillingDate, DateTimeOffset? CurrentPeriodEndsAt, string State);

/// <summary>All Maxio calls of the shop. Maxio is the system of record; nothing is stored locally.</summary>
public class MaxioBillingService
{
    public const string BrandFamilyPrefix = "eshop-brand-";
    private const int PerPage = 200;
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(60);

    // Writes are never resent by the SDK: the app settles them by finding the record (Converge).
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly ILogger<MaxioBillingService> _log;
    private Site? _site;
    private DateTimeOffset _siteAt;

    public MaxioBillingService(MaxioAdvancedBillingClient client, Converge converge, ILogger<MaxioBillingService> log)
    {
        _client = client;
        _converge = converge;
        _log = log;
    }

    // ------------------------------------------------------------------ plumbing

    /// <summary>Runs one use case on a time budget and turns every SDK failure into a <see cref="BillingException"/>.</summary>
    private async Task<T> Run<T>(Func<CancellationToken, Task<T>> body, CancellationToken ct, bool write)
    {
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(write ? WriteBudget : ReadBudget);
        var capture = new ErrorBodyCapture();
        ErrorBodyCapture.Current.Value = capture;
        try
        {
            return await body(cts.Token);
        }
        catch (BillingException) { throw; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested || write)
        {
            throw new BillingException(504, "The billing system did not answer in time.");
        }
        catch (ApiException ex)
        {
            throw Translate(ex, capture.Body);
        }
        catch (SdkTimeoutException ex)
        {
            _log.LogError(ex, "Maxio timed out");
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _log.LogError(ex, "Maxio unreachable");
            throw new BillingException(502, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials missing or rejected");
            throw new BillingException(502, "The billing system rejected the application's credentials.", ex);
        }
    }

    private BillingException Translate(ApiException ex, string? body)
    {
        var status = (int)ex.StatusCode;
        var reason = Reason(body);
        if (ex is ResponseDeserializationException || status is >= 200 and < 300)
        {
            _log.LogError(ex, "Maxio answered with a body that could not be processed ({Status})", status);
            return new BillingException(502, "The billing system returned a response that could not be processed.", ex);
        }
        if (status is 401 or 403)
        {
            _log.LogError("Maxio rejected the app's credentials ({Status})", status);
            return new BillingException(502, "The billing system rejected the application's credentials.", ex);
        }
        if (status == 429)
        {
            _log.LogWarning("Maxio rate limit: {Reason}", reason);
            return new BillingException(503, "The billing system is temporarily busy; try again shortly.", ex);
        }
        if (status >= 500)
        {
            _log.LogError("Maxio error {Status}: {Reason}", status, reason);
            return new BillingException(502, "The billing system failed to process the request.", ex);
        }
        _log.LogWarning("Maxio refused ({Status}): {Reason}", status, reason);
        return new BillingException(status, reason ?? "The billing system refused the request.", ex);
    }

    private static string? Reason(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("errors", out var errs))
            {
                if (errs.ValueKind == System.Text.Json.JsonValueKind.Array)
                    return string.Join("; ", errs.EnumerateArray().Select(e => e.ToString()));
                return errs.ToString();
            }
        }
        catch (System.Text.Json.JsonException) { }
        return body.Length > 300 ? body[..300] : body;
    }

    private static bool IsNotFound(ApiException ex) => ex.StatusCode == HttpStatusCode.NotFound;

    private static async Task<(List<T> Items, bool Truncated)> Pages<T>(Func<int, Task<IReadOnlyList<T>>> fetch, int maxPages)
    {
        var all = new List<T>();
        for (var page = 1; page <= maxPages; page++)
        {
            var items = await fetch(page);
            all.AddRange(items);
            if (items.Count < PerPage) return (all, false);
        }
        return (all, true);
    }

    private static bool Is(SubscriptionState? s, params SubscriptionState[] states) =>
        s is not null && states.Any(x => s == x);

    private static bool Live(Subscription s) =>
        !Is(s.State, SubscriptionState.Canceled, SubscriptionState.Expired, SubscriptionState.FailedToCreate);

    // ------------------------------------------------------------------ site, plans

    private async Task<Site> SiteAsync(CancellationToken ct)
    {
        if (_site is not null && DateTimeOffset.UtcNow - _siteAt < TimeSpan.FromMinutes(10)) return _site;
        var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site
                   ?? throw new BillingException(502, "The billing system returned no site.");
        _site = site;
        _siteAt = DateTimeOffset.UtcNow;
        return site;
    }

    private static BrandDto? BrandOf(Product p)
    {
        var f = p.ProductFamily;
        if (f?.Handle is { } h && h.StartsWith(BrandFamilyPrefix, StringComparison.Ordinal) &&
            int.TryParse(h[BrandFamilyPrefix.Length..], out var id))
            return new BrandDto(id, f.Name ?? h);
        return null;
    }

    private static PlanDto ToPlan(Product p) =>
        new(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", (p.PriceInCents ?? 0) / 100m, BrandOf(p));

    private async Task<(List<Product> Plans, bool Truncated)> OfferedPlans(CancellationToken ct)
    {
        var (items, truncated) = await Pages<ProductResponse>(
            page => _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PerPage }, cancellationToken: ct), 10);
        return (items.Select(i => i.Product).OfType<Product>().Where(p => p.ArchivedAt is null).ToList(), truncated);
    }

    public Task<PlanListDto> ListPlansAsync(CancellationToken ct) => Run(async t =>
    {
        var (plans, truncated) = await OfferedPlans(t);
        return new PlanListDto(plans.Select(ToPlan).ToList(), truncated);
    }, ct, write: false);

    private async Task<Product> RequireOfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var (plans, truncated) = await OfferedPlans(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (truncated) throw new BillingException(503, "The plan catalog is too large to verify the plan.");
        throw new BillingException(404, $"Unknown plan '{handle}'.");
    }

    // ------------------------------------------------------------------ subscriptions

    private async Task<Subscription?> TryRead(int id, CancellationToken ct)
    {
        try
        {
            return (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException ex) when (IsNotFound(ex)) { return null; }
    }

    private async Task<Subscription> Owned(int id, string reference, CancellationToken ct)
    {
        var sub = await TryRead(id, ct);
        if (sub is null || !string.Equals(sub.Customer?.Reference, reference, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<Subscription> Existing(int id, CancellationToken ct) =>
        await TryRead(id, ct) ?? throw new BillingException(404, "Subscription not found.");

    private async Task<SubscriptionDto> ToDto(Subscription s, CancellationToken ct)
    {
        var paid = (s.BalanceInCents ?? 0) <= 0;
        var incomplete = false;
        if (paid && s.Id is { } id)
        {
            var (invoices, truncated) = await Pages<Invoice>(async page =>
                (await _client.Invoices.ListInvoices(new ListInvoicesRequest
                {
                    SubscriptionId = id, Status = InvoiceStatus.Open, Page = page, PerPage = PerPage,
                }, cancellationToken: ct)).Invoices, 5);
            if (invoices.Any(i => i.Status == InvoiceStatus.Open && ParseMoney(i.DueAmount) > 0)) paid = false;
            else if (truncated) { paid = false; incomplete = true; }
        }
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value ?? "unknown", s.Product?.Handle ?? "", s.Product?.Name ?? "",
            paid, incomplete, s.CancelAtEndOfPeriod ?? false, s.CurrentPeriodEndsAt, s.NextAssessmentAt);
    }

    private static decimal ParseMoney(string? v) =>
        decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : 0m;

    public Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(Shopper shopper, string? planHandle, CancellationToken ct) => Run(async t =>
    {
        var plan = await RequireOfferedPlan(planHandle, t);
        var handle = plan.Handle!;

        var customer = await _converge.Once("customer:" + shopper.Reference,
            async c =>
            {
                try { return (await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = shopper.Reference }, cancellationToken: c)).Customer; }
                catch (ApiException ex) when (IsNotFound(ex)) { return null; }
            },
            async c => (await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = shopper.FirstName, LastName = shopper.LastName, Email = shopper.Email, Reference = shopper.Reference,
                    },
                },
            }, NoRetry, c)).Customer!, t);
        var customerId = customer.Id ?? throw new BillingException(502, "The billing system returned a customer without an id.");

        var site = await SiteAsync(t);
        var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var created = false;
        var sub = await _converge.Once("subscribe:" + shopper.Reference + ":" + handle,
            async c =>
            {
                var (subs, truncated) = await Pages<SubscriptionResponse>(page =>
                    _client.Subscriptions.ListSubscriptions(new ListSubscriptionsRequest { CustomerId = customerId, Page = page, PerPage = PerPage }, cancellationToken: c), 10);
                var found = subs.Select(s => s.Subscription).OfType<Subscription>()
                    .FirstOrDefault(s => Live(s) && string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal)
                                         && s.Customer?.Reference == shopper.Reference);
                if (found is null && truncated) throw new BillingException(503, "Existing subscriptions could not be fully verified.");
                return found;
            },
            async c =>
            {
                var s = (await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                            Reference = "eshop-sub:" + shopper.Reference + ":" + handle,
                        },
                    },
                }, NoRetry, c)).Subscription!;
                created = true;
                return s;
            }, t);
        return (await ToDto(sub, t), created);
    }, ct, write: true);

    public Task<SubscriptionDto> GetAsync(string reference, int id, CancellationToken ct) => Run(async t =>
        await ToDto(await Owned(id, reference, t), t), ct, write: false);

    private async Task<SubscriptionDto> Settled(Subscription s, CancellationToken ct) => await ToDto(s, ct);

    public Task<SubscriptionDto> PauseAsync(string reference, int id, CancellationToken ct) => Run(async t =>
    {
        var sub = await Owned(id, reference, t);
        if (!Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.OnHold))
            throw new BillingException(409, $"A subscription that is {sub.State?.Value} cannot be paused.");
        var done = await _converge.Once("pause:" + id,
            async c => Is((await TryRead(id, c))?.State, SubscriptionState.OnHold) ? await TryRead(id, c) : null,
            async c => (await _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, c)).Subscription!, t);
        return await Settled(done, t);
    }, ct, write: true);

    public Task<SubscriptionDto> ResumeAsync(string reference, int id, CancellationToken ct) => Run(async t =>
    {
        var sub = await Owned(id, reference, t);
        if (!Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.OnHold))
            throw new BillingException(409, $"A subscription that is {sub.State?.Value} cannot be resumed.");
        var done = await _converge.Once("resume:" + id,
            async c => { var s = await TryRead(id, c); return Is(s?.State, SubscriptionState.Active, SubscriptionState.Trialing) ? s : null; },
            async c => (await _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, c)).Subscription!, t);
        return await Settled(done, t);
    }, ct, write: true);

    public Task<SubscriptionDto> CancelAsync(string reference, int id, CancellationToken ct) => Run(async t =>
    {
        var sub = await Owned(id, reference, t);
        if (Is(sub.State, SubscriptionState.Expired, SubscriptionState.FailedToCreate, SubscriptionState.AwaitingSignup))
            throw new BillingException(409, $"A subscription that is {sub.State?.Value} cannot be cancelled.");
        var done = await _converge.Once("cancel:" + id,
            async c => { var s = await TryRead(id, c); return Is(s?.State, SubscriptionState.Canceled) ? s : null; },
            async c => (await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, NoRetry, c)).Subscription!, t);
        return await Settled(done, t);
    }, ct, write: true);

    private static bool ActiveOnPlan(Subscription? s, string? handle = null) =>
        s is not null && Is(s.State, SubscriptionState.Active, SubscriptionState.Trialing) && s.CancelAtEndOfPeriod != true
        && (handle is null || string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal));

    private Task<Subscription> Reactivate(int id, CancellationToken ct) => _client.SubscriptionStatus.ReactivateSubscription(
        new ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new ReactivateSubscriptionRequest
            {
                PreserveBalance = true,
                Resume = Resume.ResumeOptions(new ResumeOptions { RequireResume = false }),
            },
        }, NoRetry, ct).ContinueWith(t => t.Result.Subscription!, ct);

    public Task<SubscriptionDto> RestartAsync(string reference, int id, CancellationToken ct) => Run(async t =>
    {
        var sub = await Owned(id, reference, t);
        var restartable = Is(sub.State, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded)
                          || ActiveOnPlan(sub) || (Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing) && sub.CancelAtEndOfPeriod == true);
        if (!restartable)
            throw new BillingException(409, $"A subscription that is {sub.State?.Value} cannot be restarted.");
        var done = await _converge.Once("restart:" + id,
            async c => { var s = await TryRead(id, c); return ActiveOnPlan(s) ? s : null; },
            async c =>
            {
                var cur = await Existing(id, c);
                if (Is(cur.State, SubscriptionState.Active, SubscriptionState.Trialing))
                {
                    await _client.SubscriptionStatus.CancelDelayedCancellation(new CancelDelayedCancellationRequest { SubscriptionId = id }, NoRetry, c);
                    return await Existing(id, c);
                }
                return await Reactivate(id, c);
            }, t);
        return await Settled(done, t);
    }, ct, write: true);

    public Task<SubscriptionDto> SwitchAsync(string reference, int id, string? planHandle, CancellationToken ct) => Run(async t =>
    {
        var sub = await Owned(id, reference, t);
        var target = (await RequireOfferedPlan(planHandle, t)).Handle!;
        var state = sub.State;
        var switchable = Is(state, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.Canceled,
            SubscriptionState.Unpaid, SubscriptionState.TrialEnded, SubscriptionState.OnHold);
        if (!switchable && !ActiveOnPlan(sub, target))
            throw new BillingException(409, $"A subscription that is {state?.Value} cannot be switched to another plan.");

        var done = await _converge.Once("switch:" + id + ":" + target,
            async c => { var s = await TryRead(id, c); return ActiveOnPlan(s, target) ? s : null; },
            async c =>
            {
                var cur = await Existing(id, c);
                var onTarget = string.Equals(cur.Product?.Handle, target, StringComparison.Ordinal);
                if (Is(cur.State, SubscriptionState.Active, SubscriptionState.Trialing))
                {
                    if (cur.CancelAtEndOfPeriod == true)
                        await _client.SubscriptionStatus.CancelDelayedCancellation(new CancelDelayedCancellationRequest { SubscriptionId = id }, NoRetry, c);
                    if (!onTarget)
                        await Migrate(id, target, c);
                }
                else if (Is(cur.State, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded))
                {
                    if (!onTarget) await ChangeProduct(id, target, c);
                    try { await Reactivate(id, c); }
                    catch (ApiException ex) when ((int)ex.StatusCode is >= 400 and < 500)
                    {
                        var reason = Reason(ErrorBodyCapture.Current.Value?.Body) ?? "the subscription could not be reactivated";
                        throw new BillingException(422, $"The plan was changed to '{target}' but the subscription is still {cur.State?.Value}: {reason}", ex);
                    }
                }
                else if (Is(cur.State, SubscriptionState.OnHold))
                {
                    if (!onTarget) await ChangeProduct(id, target, c);
                    await _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, c);
                }
                else throw new BillingException(409, $"A subscription that is {cur.State?.Value} cannot be switched to another plan.");

                var after = await Existing(id, c);
                if (!ActiveOnPlan(after, target))
                    throw new BillingException(409, $"The subscription is {after.State?.Value} on plan '{after.Product?.Handle}' after the switch.");
                return after;
            }, t);
        return await Settled(done, t);
    }, ct, write: true);

    private async Task Migrate(int id, string target, CancellationToken ct)
    {
        async Task Go(bool preserve) => await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
        {
            SubscriptionId = id,
            Body = new SubscriptionProductMigrationRequest
            {
                Migration = new SubscriptionProductMigration { ProductHandle = target, PreservePeriod = preserve },
            },
        }, NoRetry, ct);
        try { await Go(true); }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // Not eligible for a prorated migration: move to the new plan without preserving the period.
            await Go(false);
        }
    }

    private Task ChangeProduct(int id, string target, CancellationToken ct) => _client.Subscriptions.UpdateSubscription(
        new UpdateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = target } },
        }, NoRetry, ct);

    // ------------------------------------------------------------------ usage

    public Task<UsageDto> UsageAsync(string reference, int id, DateOnly date, CancellationToken ct) => Run(async t =>
    {
        await Owned(id, reference, t);
        var comps = await _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t);
        var metered = comps.Select(c => c.Component).OfType<SubscriptionComponent>()
            .Where(c => c.Kind == ComponentKind.MeteredComponent && c.ArchivedAt is null && c.ComponentId is not null).ToList();

        var day = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var result = new List<ComponentUsageDto>();
        var anyTruncated = false;
        foreach (var comp in metered)
        {
            var (usages, truncated) = await Pages<UsageResponse>(page => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
            {
                SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                ComponentId = ComponentIdModel.Int(comp.ComponentId!.Value),
                SinceDate = day.AddDays(-1),
                UntilDate = day.AddDays(2),
                Page = page,
                PerPage = PerPage,
            }, cancellationToken: t), 25);
            var entries = usages.Select(u => u.Usage).OfType<Usage>()
                .Where(u => u.CreatedAt is { } at && DateOnly.FromDateTime(at.DateTime) == date)
                .Select(u => new UsageEntryDto(u.Id, QuantityOf(u.Quantity), u.Memo, u.CreatedAt!.Value))
                .ToList();
            anyTruncated |= truncated;
            result.Add(new ComponentUsageDto(comp.ComponentId!.Value, comp.ComponentHandle, comp.Name, comp.UnitName,
                entries.Sum(e => e.Quantity), entries, truncated));
        }
        return new UsageDto(id, date, result, anyTruncated);
    }, ct, write: false);

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s)) return ParseMoney(s);
        return 0;
    }

    // ------------------------------------------------------------------ staff: plans

    public static string Slug(string name)
    {
        var chars = name.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) && c < 128 ? c : '-').ToArray();
        var s = string.Join("-", new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        return s;
    }

    public Task<PlanDto> CreatePlanAsync(int brandId, string brandName, string name, decimal monthlyPrice, CancellationToken ct) => Run(async t =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        var slug = Slug(name);
        if (slug.Length == 0) throw new BillingException(400, "name must contain letters or digits.");
        if (monthlyPrice <= 0) throw new BillingException(400, "monthlyPrice must be greater than zero.");
        var cents = monthlyPrice * 100m;
        if (cents != decimal.Truncate(cents)) throw new BillingException(400, "monthlyPrice has more than two decimals.");
        var priceInCents = (long)cents;

        var familyHandle = BrandFamilyPrefix + brandId;
        var family = await _converge.Once("family:" + familyHandle,
            async c =>
            {
                var fams = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: c);
                return fams.Select(f => f.ProductFamily).OfType<ProductFamily>()
                    .FirstOrDefault(f => string.Equals(f.Handle, familyHandle, StringComparison.Ordinal));
            },
            async c => (await _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName, Handle = familyHandle } },
            }, NoRetry, c)).ProductFamily!, t);

        var handle = $"eshop-{brandId}-{slug}";
        var product = await _converge.Once("plan:" + handle,
            async c =>
            {
                try { return (await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: c)).Product; }
                catch (ApiException ex) when (IsNotFound(ex)) { return null; }
            },
            async c => (await _client.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name.Trim(), Description = name.Trim(), Handle = handle, PriceInCents = priceInCents,
                        Interval = 1, IntervalUnit = IntervalUnit.Month,
                    },
                },
            }, NoRetry, c)).Product!, t);
        if (product.PriceInCents != priceInCents || product.ProductFamily?.Handle != familyHandle)
            throw new BillingException(409, $"A plan '{handle}' already exists with different details.");
        return ToPlan(product);
    }, ct, write: true);

    public Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string? currency, decimal price, CancellationToken ct) => Run(async t =>
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3) throw new BillingException(400, "currency must be a 3-letter code.");
        var cur = currency.Trim().ToUpperInvariant();
        if (price <= 0) throw new BillingException(400, "price must be greater than zero.");
        if (price != decimal.Round(price, 2)) throw new BillingException(400, "price has more than two decimals.");

        var site = await SiteAsync(t);
        var allowed = site.NonPrimaryCurrencies ?? [];
        if (!allowed.Contains(cur, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(422, allowed.Count == 0
                ? $"'{cur}' cannot be priced: the billing site has no secondary currencies defined."
                : $"'{cur}' is not a secondary currency of the billing site (available: {string.Join(", ", allowed)}).");

        Product product;
        try { product = (await _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: t)).Product!; }
        catch (ApiException ex) when (IsNotFound(ex)) { throw new BillingException(404, "Plan not found."); }
        if (product.ArchivedAt is not null) throw new BillingException(409, "The plan is archived.");
        var pricePointId = product.DefaultProductPricePointId
                           ?? throw new BillingException(409, "The plan has no default price point.");

        async Task<ProductPricePoint> ReadPoint(CancellationToken c) =>
            (await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = ProductIdModel.Int(planId),
                PricePointId = PricePointIdModel.Int(pricePointId),
                CurrencyPrices = true,
            }, cancellationToken: c)).PricePoint!;

        static CurrencyPrice? Entry(ProductPricePoint p, string cur) =>
            p.CurrencyPrices?.FirstOrDefault(x => string.Equals(x.Currency, cur, StringComparison.OrdinalIgnoreCase));

        var point = await ReadPoint(t);
        if ((point.TrialPriceInCents ?? 0) > 0 || (point.InitialChargeInCents ?? 0) > 0)
            throw new BillingException(422, "Plans with a trial or an initial charge cannot take a currency price here.");

        var done = await _converge.Once("currency:" + planId + ":" + cur,
            async c => { var e = Entry(await ReadPoint(c), cur); return e is not null && (decimal?)e.Price == price ? e : null; },
            async c =>
            {
                var existing = Entry(await ReadPoint(c), cur);
                if (existing is null)
                {
                    await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice { Currency = cur, Price = (int)decimal.Truncate(price), Role = CurrencyPriceRole.Baseline }],
                        },
                    }, NoRetry, c);
                    existing = Entry(await ReadPoint(c), cur);
                }
                if (existing?.Id is { } id && (decimal?)existing.Price != price)
                {
                    await _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = id, Price = (double)price }] },
                    }, NoRetry, c);
                }
                var back = Entry(await ReadPoint(c), cur);
                if (back is null || (decimal?)back.Price != price)
                    throw new BillingException(409, $"The billing system holds {back?.Price?.ToString(CultureInfo.InvariantCulture) ?? "no"} {cur} price after the write (expected {price}).");
                return back;
            }, t);
        return new CurrencyPriceDto(planId, cur, (decimal)(done.Price ?? 0));
    }, ct, write: true);

    // ------------------------------------------------------------------ staff: next billing date

    public Task<NextBillingDto> SetNextBillingDateAsync(int id, DateOnly date, CancellationToken ct) => Run(async t =>
    {
        var sub = await Existing(id, t);
        if (!Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing))
            throw new BillingException(409, $"A subscription that is {sub.State?.Value} is not billed; its next billing date cannot be set.");
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? sub.NextAssessmentAt?.Offset ?? TimeSpan.Zero;
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
        if (date <= today) throw new BillingException(400, "The next billing date must be in the future.");
        var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), offset);

        var done = await _converge.Once("nextbilling:" + id + ":" + date.ToString("yyyy-MM-dd"),
            async c =>
            {
                var s = await TryRead(id, c);
                return s?.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.DateTime) == date ? s : null;
            },
            async c =>
            {
                await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
                }, NoRetry, c);
                var after = await Existing(id, c);
                if (after.CurrentPeriodEndsAt is not { } e || DateOnly.FromDateTime(e.DateTime) != date)
                    throw new BillingException(502, "The billing system did not apply the next billing date.");
                return after;
            }, t);
        return new NextBillingDto(id, date, done.CurrentPeriodEndsAt, done.State?.Value ?? "unknown");
    }, ct, write: true);
}
