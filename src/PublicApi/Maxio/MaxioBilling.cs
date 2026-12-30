using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A refusal the endpoint answers with a 4xx (or 5xx for failures that are not the caller's) and a reason.</summary>
public class BillingException : Exception
{
    public int Status { get; }

    public BillingException(int status, string reason, Exception? inner = null) : base(reason, inner)
    {
        Status = status;
    }
}

public record PlanView(int PlanId, string Handle, string Name, string? Brand, long? PriceCents, int? Interval, string? IntervalUnit);

public record PlanList(List<PlanView> Plans, bool Complete);

public record SubscriptionView(int SubscriptionId, string? State, string? PlanHandle, string? PlanName, bool Paid,
    long? BalanceCents, DateTimeOffset? NextBillingAt, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? CanceledAt);

public record UsageEntry(long? Id, decimal Quantity, string? Memo, DateTimeOffset? CreatedAt);

public record UsageComponent(int? ComponentId, string? Name, string? Unit, decimal TotalQuantity, List<UsageEntry> Usages);

public record UsageView(string Date, List<UsageComponent> Components, bool Complete);

public record CurrencyPriceView(int PlanId, string Currency, decimal Price, bool Created);

/// <summary>
/// The only class that talks to Maxio. Maxio is the system of record: nothing about subscriptions or plans is stored locally.
/// Every write passes the retries-off <see cref="SendOnce"/> options, so the SDK never resends it.
/// </summary>
public class MaxioBilling
{
    /// <summary>Shared retries-off options passed to every write (non-GET) call.</summary>
    public static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private const int PageSize = 200;
    private const string BrandFamilyPrefix = "eshop-brand-";

    private readonly MaxioAdvancedBillingClient _client;
    private readonly ILogger<MaxioBilling> _logger;
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public MaxioBilling(MaxioAdvancedBillingClient client, ILogger<MaxioBilling> logger)
    {
        _client = client;
        _logger = logger;
    }

    // ------------------------------------------------------------------ plumbing

    private async Task<T> Turn<T>(string key, Func<Task<T>> work, CancellationToken ct)
    {
        var gate = _locks[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_locks.Length];
        await gate.WaitAsync(ct);
        try { return await work(); }
        finally { gate.Release(); }
    }

    /// <summary>A read: bounded by the call budget and by the caller's abort token.</summary>
    private async Task<T> Read<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await call(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time.");
        }
        catch (Exception ex) when (ex is not BillingException && ex is not OperationCanceledException)
        {
            throw Translate(ex);
        }
    }

    private async Task<T?> ReadOrNull<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct) where T : class
    {
        try { return await Read(call, ct); }
        catch (BillingException ex) when (ex.Status == 404) { return null; }
    }

    /// <summary>
    /// A write: sent once, on the call budget (not the caller's abort token, so a hang-up never cuts it after
    /// Maxio may have acted). After a dropped connection or timeout - and, when <paramref name="confirmOnRefusal"/>,
    /// after a refusal - the confirming read runs once: a match is the success, no match keeps the error.
    /// </summary>
    private async Task<T> Write<T>(Func<CancellationToken, Task<T>> send, Func<CancellationToken, Task<T?>>? confirm,
        string what, bool confirmOnRefusal = false) where T : class
    {
        using var cts = new CancellationTokenSource(Budget);
        BillingException failure;
        bool unknown = false;
        try
        {
            return await send(cts.Token);
        }
        catch (OperationCanceledException)
        {
            unknown = true;
            failure = new BillingException(504, $"{what}: outcome unknown, the billing system did not answer in time. Check before retrying.");
        }
        catch (Exception ex) when (ex is not BillingException)
        {
            failure = Translate(ex);
            unknown = ex is SdkConnectionException || (ex is ApiException api && (int)api.StatusCode is >= 200 and < 300);
            if (unknown)
            {
                failure = new BillingException(failure.Status == 504 ? 504 : 502,
                    $"{what}: outcome unknown. Check before retrying.", ex);
            }
        }

        if (confirm != null && (unknown || (confirmOnRefusal && failure.Status is >= 400 and < 500)))
        {
            try
            {
                var found = await Read(c => confirm(c), CancellationToken.None);
                if (found != null)
                {
                    _logger.LogWarning("{What}: answered from a read after {Status}", what, failure.Status);
                    return found;
                }
            }
            catch (BillingException) { /* keep the original error */ }
        }

        _logger.LogWarning("{What} failed: {Status} {Reason}", what, failure.Status, failure.Message);
        throw failure;
    }

    private BillingException Translate(Exception ex)
    {
        switch (ex)
        {
            case BillingException b:
                return b;
            case SdkTimeoutException:
                return new BillingException(504, "The billing system did not answer in time.", ex);
            case SdkConnectionException:
                return new BillingException(502, "The billing system could not be reached.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials are missing or were refused");
                return new BillingException(502, "The billing system is unavailable.", ex);
            case ResponseDeserializationException rde:
                _logger.LogError(ex, "Maxio answered {Status} with a body that could not be read", (int)rde.StatusCode);
                return new BillingException(502, "The billing system returned a response that could not be processed.", ex);
            case ApiException api:
            {
                var status = (int)api.StatusCode;
                var detail = Detail(api);
                _logger.LogWarning("Maxio answered {Status} for {Method} {Uri}: {Detail}", status, api.Method, api.RequestUri?.AbsolutePath, detail);
                if (status == 404)
                {
                    return new BillingException(404, "Not found in the billing system.", ex);
                }
                if (status is 400 or 409 or 422)
                {
                    return new BillingException(422, detail ?? "The billing system refused the request.", ex);
                }
                if (status == 429)
                {
                    return new BillingException(503, "The billing system is busy, try again later.", ex);
                }
                return new BillingException(502, "The billing system is unavailable.", ex);
            }
            default:
                _logger.LogError(ex, "Unexpected failure calling Maxio");
                return new BillingException(502, "The billing system is unavailable.", ex);
        }
    }

    private static string? Detail(ApiException api)
    {
        static string? List(ErrorListResponseModel? m) => m == null ? null : string.Join("; ", m.Errors);
        ErrorListResponseModel? model = null;
        switch (api)
        {
            case ApiException<CreateSubscriptionError> e: e.Error.TryGetErrorListResponseModel(out model); break;
            case ApiException<UpdateSubscriptionError> e: e.Error.TryGetErrorListResponseModel(out model); break;
            case ApiException<PauseSubscriptionError> e: e.Error.TryGetErrorListResponseModel(out model); break;
            case ApiException<ResumeSubscriptionError> e: e.Error.TryGetErrorListResponseModel(out model); break;
            case ApiException<ReactivateSubscriptionError> e: e.Error.TryGetErrorListResponseModel(out model); break;
            case ApiException<CreateProductError> e: e.Error.TryGetErrorListResponseModel(out model); break;
            case ApiException<CreateProductFamilyError> e: e.Error.TryGetErrorListResponseModel(out model); break;
            case ApiException<CreateProductCurrencyPricesError> e:
                if (e.Error.TryGetErrorArrayMapResponseModel(out var map1) && map1.Errors != null)
                {
                    return string.Join("; ", map1.Errors.Select(kv => $"{kv.Key}: {kv.Value}"));
                }
                break;
            case ApiException<UpdateProductCurrencyPricesError> e:
                if (e.Error.TryGetErrorArrayMapResponseModel(out var map2) && map2.Errors != null)
                {
                    return string.Join("; ", map2.Errors.Select(kv => $"{kv.Key}: {kv.Value}"));
                }
                break;
        }
        return List(model);
    }

    private static bool Is(SubscriptionState? s, SubscriptionState t) => s != null && s == t;

    private static bool IsLive(SubscriptionState? s) =>
        s != null && !(s == SubscriptionState.Canceled || s == SubscriptionState.Expired || s == SubscriptionState.FailedToCreate);

    private static bool IsOffered(Product p) =>
        p.Id != null && !string.IsNullOrEmpty(p.Handle) && p.ArchivedAt == null
        && p.ProductFamily?.ArchivedAt == null && p.RequireCreditCard != true;

    private static PlanView ToPlan(Product p) =>
        new(p.Id!.Value, p.Handle!, p.Name ?? p.Handle!, p.ProductFamily?.Name, p.PriceInCents, p.Interval, p.IntervalUnit?.Value);

    // ------------------------------------------------------------------ plans (F1)

    /// <summary>The plans a shopper can subscribe to: non-archived products that need no card.</summary>
    public async Task<PlanList> ListPlansAsync(CancellationToken ct)
    {
        const int maxPages = 25;
        var plans = new List<PlanView>();
        var complete = false;
        for (var page = 1; page <= maxPages; page++)
        {
            var items = await Read(c => _client.Products.ListProducts(
                new MaxioAdvancedBilling.Requests.Products.ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: c), ct);
            plans.AddRange(items.Where(i => IsOffered(i.Product)).Select(i => ToPlan(i.Product)));
            if (items.Count < PageSize)
            {
                complete = true;
                break;
            }
        }
        return new PlanList(plans, complete);
    }

    private async Task<Product> FindOfferedAsync(string handle, CancellationToken ct)
    {
        Product? product;
        try
        {
            product = (await Read(c => _client.Products.ReadProductByHandle(
                new MaxioAdvancedBilling.Requests.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: c), ct)).Product;
        }
        catch (BillingException ex) when (ex.Status == 404)
        {
            throw new BillingException(404, $"Plan '{handle}' does not exist.");
        }
        if (!IsOffered(product))
        {
            throw new BillingException(404, $"Plan '{handle}' is not available for subscription.");
        }
        return product;
    }

    // ------------------------------------------------------------------ customers

    private async Task<Customer?> FindCustomerAsync(string userName, CancellationToken ct) =>
        (await ReadOrNull(c => _client.Customers.ReadCustomerByReference(
            new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = userName }, cancellationToken: c), ct))?.Customer;

    /// <summary>Finds or creates the caller's Maxio customer. Callers hold the per-user turn (no nested locks).</summary>
    private async Task<Customer> EnsureCustomerAsync(string userName, string email, CancellationToken ct)
    {
        {
            var existing = await FindCustomerAsync(userName, ct);
            if (existing?.Id != null)
            {
                return existing;
            }
            var local = userName.Contains('@') ? userName[..userName.IndexOf('@')] : userName;
            var created = await Write(c => _client.Customers.CreateCustomer(
                new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                            LastName = "Shopper",
                            Email = email,
                            Reference = userName
                        }
                    }
                }, SendOnce, c),
                async c => await FindCustomerAsync(userName, c) is { } found ? new CustomerResponse { Customer = found } : null,
                "Create billing customer", confirmOnRefusal: true);
            return created.Customer;
        }
    }

    // ------------------------------------------------------------------ subscriptions

    private async Task<Subscription> GetOwnedAsync(string userName, int id, CancellationToken ct)
    {
        Subscription? sub;
        try
        {
            sub = (await Read(c => _client.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: c), ct)).Subscription;
        }
        catch (BillingException ex) when (ex.Status == 404)
        {
            throw new BillingException(404, "Subscription not found.");
        }
        if (sub == null || !string.Equals(sub.Customer?.Reference, userName, StringComparison.Ordinal))
        {
            throw new BillingException(404, "Subscription not found.");
        }
        return sub;
    }

    private async Task<Subscription?> ReadSubscriptionOrNullAsync(int id, CancellationToken ct) =>
        (await ReadOrNull(c => _client.Subscriptions.ReadSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: c), ct))?.Subscription;

    /// <summary>paid = the shopper owes nothing: no balance and no open invoice with an amount due.</summary>
    private async Task<bool> IsPaidAsync(Subscription sub, CancellationToken ct)
    {
        if ((sub.BalanceInCents ?? 0) > 0)
        {
            return false;
        }
        const int maxPages = 10;
        for (var page = 1; page <= maxPages; page++)
        {
            var response = await Read(c => _client.Invoices.ListInvoices(
                new MaxioAdvancedBilling.Requests.Invoices.ListInvoicesRequest
                {
                    SubscriptionId = sub.Id,
                    Status = InvoiceStatus.Open,
                    Page = page,
                    PerPage = PageSize
                }, cancellationToken: c), ct);
            foreach (var invoice in response.Invoices)
            {
                if (decimal.TryParse(invoice.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                {
                    return false;
                }
            }
            if (response.Invoices.Count < PageSize)
            {
                return true;
            }
        }
        throw new BillingException(502, "Billing status could not be determined completely; try again later.");
    }

    private async Task<SubscriptionView> ViewAsync(Subscription sub, CancellationToken ct)
    {
        var paid = await IsPaidAsync(sub, ct);
        return new SubscriptionView(sub.Id!.Value, sub.State?.Value, sub.Product?.Handle, sub.Product?.Name, paid,
            sub.BalanceInCents, sub.NextAssessmentAt, sub.CurrentPeriodEndsAt, sub.CanceledAt);
    }

    private async Task<Subscription?> FindLiveSubscriptionAsync(int customerId, string userName, string planHandle, CancellationToken ct)
    {
        var all = await Read(c => _client.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: c), ct);
        return all.Select(r => r.Subscription)
            .FirstOrDefault(s => s != null && s.Id != null && IsLive(s.State)
                                 && string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal)
                                 && string.Equals(s.Customer?.Reference, userName, StringComparison.Ordinal));
    }

    /// <summary>F2: subscribe to a plan without card details. Returns (view, created).</summary>
    public Task<(SubscriptionView View, bool Created)> SubscribeAsync(string userName, string email, string planHandle, CancellationToken ct) =>
        Turn("user:" + userName, async () =>
        {
            var plan = await FindOfferedAsync(planHandle, ct);
            var customer = await EnsureCustomerAsync(userName, email, ct);
            var existing = await FindLiveSubscriptionAsync(customer.Id!.Value, userName, plan.Handle!, ct);
            if (existing != null)
            {
                return (await ViewAsync(existing, ct), false);
            }

            var site = (await Read(c => _client.Sites.ReadSite(cancellationToken: c), ct)).Site;
            var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            var created = await Write(c => _client.Subscriptions.CreateSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customer.Id,
                            PaymentCollectionMethod = method
                        }
                    }
                }, SendOnce, c),
                async c => await FindLiveSubscriptionAsync(customer.Id!.Value, userName, plan.Handle!, c) is { } s
                    ? new SubscriptionResponse { Subscription = s } : null,
                "Subscribe");
            return (await ViewAsync(created.Subscription!, ct), true);
        }, ct);

    public async Task<SubscriptionView> GetSubscriptionAsync(string userName, int id, CancellationToken ct) =>
        await ViewAsync(await GetOwnedAsync(userName, id, ct), ct);

    private static BillingException WrongState(string action, Subscription sub) =>
        new(409, $"Cannot {action} a subscription that is {sub.State?.Value ?? "in an unknown state"}.");

    /// <summary>F4a: pause (put on hold). Already on hold is the answer.</summary>
    public Task<SubscriptionView> PauseAsync(string userName, int id, CancellationToken ct) =>
        Turn("sub:" + id, async () =>
        {
            var sub = await GetOwnedAsync(userName, id, ct);
            if (!(sub.State == SubscriptionState.OnHold))
            {
                if (!IsLive(sub.State))
                {
                    throw WrongState("pause", sub);
                }
                var r = await Write(c => _client.SubscriptionStatus.PauseSubscription(
                    new MaxioAdvancedBilling.Requests.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, SendOnce, c),
                    async c => await ReadSubscriptionOrNullAsync(id, c) is { } s && Is(s.State, SubscriptionState.OnHold)
                        ? new SubscriptionResponse { Subscription = s } : null,
                    "Pause subscription");
                sub = r.Subscription ?? sub;
            }
            return await ViewAsync(sub, ct);
        }, ct);

    /// <summary>F4b: resume. A subscription already active/trialing is the answer.</summary>
    public Task<SubscriptionView> ResumeAsync(string userName, int id, CancellationToken ct) =>
        Turn("sub:" + id, async () =>
        {
            var sub = await GetOwnedAsync(userName, id, ct);
            if (Is(sub.State, SubscriptionState.OnHold) || Is(sub.State, SubscriptionState.Paused))
            {
                var r = await Write(c => _client.SubscriptionStatus.ResumeSubscription(
                    new MaxioAdvancedBilling.Requests.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, SendOnce, c),
                    async c => await ReadSubscriptionOrNullAsync(id, c) is { } s && IsActiveLike(s.State)
                        ? new SubscriptionResponse { Subscription = s } : null,
                    "Resume subscription");
                sub = r.Subscription ?? sub;
            }
            else if (!IsActiveLike(sub.State))
            {
                throw WrongState("resume", sub);
            }
            return await ViewAsync(sub, ct);
        }, ct);

    private static bool IsActiveLike(SubscriptionState? s) =>
        Is(s, SubscriptionState.Active) || Is(s, SubscriptionState.Trialing) || Is(s, SubscriptionState.PastDue);

    /// <summary>F5a: cancel. Already cancelled is the answer.</summary>
    public Task<SubscriptionView> CancelAsync(string userName, int id, CancellationToken ct) =>
        Turn("sub:" + id, async () =>
        {
            var sub = await GetOwnedAsync(userName, id, ct);
            if (!Is(sub.State, SubscriptionState.Canceled))
            {
                if (!IsLive(sub.State))
                {
                    throw WrongState("cancel", sub);
                }
                var r = await Write(c => _client.SubscriptionStatus.CancelSubscription(
                    new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, SendOnce, c),
                    async c => await ReadSubscriptionOrNullAsync(id, c) is { } s && Is(s.State, SubscriptionState.Canceled)
                        ? new SubscriptionResponse { Subscription = s } : null,
                    "Cancel subscription");
                sub = r.Subscription ?? sub;
            }
            return await ViewAsync(sub, ct);
        }, ct);

    private static bool CanReactivate(SubscriptionState? s) =>
        Is(s, SubscriptionState.Canceled) || Is(s, SubscriptionState.Unpaid) || Is(s, SubscriptionState.TrialEnded);

    private Task<Subscription> ReactivateAsync(int id, Subscription fallback, CancellationToken ct) =>
        Write(c => _client.SubscriptionStatus.ReactivateSubscription(
            new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest { SubscriptionId = id }, SendOnce, c),
            async c => await ReadSubscriptionOrNullAsync(id, c) is { } s && IsLive(s.State)
                ? new SubscriptionResponse { Subscription = s } : null,
            "Restart subscription").ContinueWith(t => t.Result.Subscription ?? fallback, TaskScheduler.Default);

    /// <summary>F5b: restart a cancelled subscription. A subscription already active is the answer.</summary>
    public Task<SubscriptionView> RestartAsync(string userName, int id, CancellationToken ct) =>
        Turn("sub:" + id, async () =>
        {
            var sub = await GetOwnedAsync(userName, id, ct);
            if (CanReactivate(sub.State))
            {
                sub = await ReactivateAsync(id, sub, ct);
            }
            else if (!(IsActiveLike(sub.State) && sub.CanceledAt == null))
            {
                throw WrongState("restart", sub);
            }
            return await ViewAsync(sub, ct);
        }, ct);

    /// <summary>F6: switch plan at any time, including a cancelled subscription, which ends up active on the new plan.</summary>
    public Task<SubscriptionView> SwitchAsync(string userName, int id, string planHandle, CancellationToken ct) =>
        Turn("sub:" + id, async () =>
        {
            var sub = await GetOwnedAsync(userName, id, ct);
            if (Is(sub.State, SubscriptionState.Expired) || Is(sub.State, SubscriptionState.FailedToCreate))
            {
                throw WrongState("switch the plan of", sub);
            }
            var plan = await FindOfferedAsync(planHandle, ct);
            var wasCanceled = CanReactivate(sub.State);

            if (!string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.Ordinal))
            {
                var r = await Write(c => _client.Subscriptions.UpdateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
                    }, SendOnce, c),
                    async c => await ReadSubscriptionOrNullAsync(id, c) is { } s
                               && string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal)
                        ? new SubscriptionResponse { Subscription = s } : null,
                    "Switch plan");
                sub = r.Subscription ?? sub;
            }
            if (wasCanceled || CanReactivate(sub.State))
            {
                sub = await ReactivateAsync(id, sub, ct);
            }
            return await ViewAsync(sub, ct);
        }, ct);

    // ------------------------------------------------------------------ usage (F7)

    public async Task<UsageView> GetUsageAsync(string userName, int id, DateOnly date, CancellationToken ct)
    {
        await GetOwnedAsync(userName, id, ct);

        var components = await Read(c => _client.SubscriptionComponents.ListSubscriptionComponents(
            new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: c), ct);
        var metered = components.Select(x => x.Component)
            .Where(x => x?.ComponentId != null && x.Kind != null && x.Kind == ComponentKind.MeteredComponent)
            .ToList();

        // The Maxio window is widened a day each side (its bounds are midnights); the exact day is cut here,
        // reading each usage's timestamp in its own offset (Maxio stamps site time).
        var since = new DateTimeOffset(date.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(date.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        const int maxPages = 50;
        var complete = true;
        var result = new List<UsageComponent>();
        foreach (var comp in metered)
        {
            var entries = new List<UsageEntry>();
            var finished = false;
            for (var page = 1; page <= maxPages && !finished; page++)
            {
                var usages = await Read(c => _client.SubscriptionComponents.ListUsages(
                    new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = comp!.ComponentId!.Value,
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PageSize
                    }, cancellationToken: c), ct);
                foreach (var u in usages.Select(x => x.Usage))
                {
                    if (u.CreatedAt is { } created && DateOnly.FromDateTime(created.DateTime) == date)
                    {
                        entries.Add(new UsageEntry(u.Id, ReadQuantity(u), u.Memo, created));
                    }
                }
                finished = usages.Count < PageSize;
            }
            if (!finished)
            {
                complete = false;
            }
            result.Add(new UsageComponent(comp!.ComponentId, comp.Name, comp.UnitName, entries.Sum(e => e.Quantity), entries));
        }
        return new UsageView(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, complete);
    }

    private static decimal ReadQuantity(Usage u)
    {
        if (u.Quantity == null) return 0;
        if (u.Quantity.TryGetInt(out var i)) return i;
        if (u.Quantity.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ------------------------------------------------------------------ admin: plans (F8, F9)

    private static string Slug(string name)
    {
        var slug = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return slug;
    }

    private async Task<ProductFamily?> FindFamilyAsync(string handle, CancellationToken ct)
    {
        var families = await Read(c => _client.ProductFamilies.ListProductFamilies(
            new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: c), ct);
        return families.Select(f => f.ProductFamily)
            .FirstOrDefault(f => f != null && string.Equals(f.Handle, handle, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>F8: add a plan. The brand is the shop's catalog brand; in Maxio it is a product family.</summary>
    public async Task<PlanView> CreatePlanAsync(string name, long priceCents, int brandId, string brandName, CancellationToken ct)
    {
        var handle = Slug(name);
        if (handle.Length == 0)
        {
            throw new BillingException(400, "The plan name must contain letters or digits.");
        }

        // The brand family first, on its own turn: turns never nest (two keys can share a lock).
        var family = await EnsureBrandFamilyAsync(brandId, brandName, ct);

        return await Turn("plan:" + handle, async () =>
        {
            if (await ReadOrNull(c => _client.Products.ReadProductByHandle(
                    new MaxioAdvancedBilling.Requests.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: c), ct) != null)
            {
                throw new BillingException(409, $"A plan with handle '{handle}' already exists.");
            }

            var created = await Write(c => _client.Products.CreateProduct(
                new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
                {
                    ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Handle = handle,
                            Description = name.Trim(),
                            PriceInCents = priceCents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false
                        }
                    }
                }, SendOnce, c),
                async c => await ReadOrNull(x => _client.Products.ReadProductByHandle(
                        new MaxioAdvancedBilling.Requests.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: x), c) is { } p
                           && p.Product.PriceInCents == priceCents && p.Product.ArchivedAt == null
                    ? p : null,
                "Create plan");
            return ToPlan(created.Product);
        }, ct);
    }

    private Task<ProductFamily> EnsureBrandFamilyAsync(int brandId, string brandName, CancellationToken ct)
    {
        var familyHandle = BrandFamilyPrefix + brandId.ToString(CultureInfo.InvariantCulture);
        return Turn("family:" + familyHandle, async () =>
            await FindFamilyAsync(familyHandle, ct) ?? (await Write(c => _client.ProductFamilies.CreateProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brandName, Handle = familyHandle }
                    }
                }, SendOnce, c),
                async c => await FindFamilyAsync(familyHandle, c) is { } f ? new ProductFamilyResponse { ProductFamily = f } : null,
                "Create brand family", confirmOnRefusal: true)).ProductFamily!, ct);
    }

    /// <summary>F9: price a plan in another currency.</summary>
    public Task<CurrencyPriceView> SetCurrencyPriceAsync(int planId, string currency, decimal price, CancellationToken ct) =>
        Turn("currency:" + planId + "|" + currency, async () =>
        {
            Product product;
            try
            {
                product = (await Read(c => _client.Products.ReadProduct(
                    new MaxioAdvancedBilling.Requests.Products.ReadProductRequest { ProductId = planId }, cancellationToken: c), ct)).Product;
            }
            catch (BillingException ex) when (ex.Status == 404)
            {
                throw new BillingException(404, $"Plan {planId} does not exist.");
            }
            if (!IsOffered(product))
            {
                throw new BillingException(404, $"Plan {planId} is not an available plan.");
            }
            if ((product.TrialPriceInCents ?? 0) > 0 || (product.InitialChargeInCents ?? 0) > 0)
            {
                throw new BillingException(409, "Plans with a trial or setup price cannot be priced in another currency here.");
            }

            var site = (await Read(c => _client.Sites.ReadSite(cancellationToken: c), ct)).Site;
            var code = currency.Trim().ToUpperInvariant();
            if (site.NonPrimaryCurrencies == null || !site.NonPrimaryCurrencies.Contains(code, StringComparer.OrdinalIgnoreCase))
            {
                var allowed = site.NonPrimaryCurrencies == null || site.NonPrimaryCurrencies.Count == 0
                    ? "the billing site has no other currencies defined"
                    : "available: " + string.Join(", ", site.NonPrimaryCurrencies);
                throw new BillingException(422, $"Currency '{code}' is not defined on the billing site as a currency other than {site.Currency} ({allowed}).");
            }
            if (product.DefaultProductPricePointId is not { } pricePointId)
            {
                throw new BillingException(409, "The plan has no default price point.");
            }

            async Task<(ProductPricePoint Point, CurrencyPrice? Existing)> ReadPoint(CancellationToken c)
            {
                var point = (await _client.ProductPricePoints.ReadProductPricePoint(
                    new MaxioAdvancedBilling.Requests.ProductPricePoints.ReadProductPricePointRequest
                    {
                        ProductId = planId,
                        PricePointId = pricePointId,
                        CurrencyPrices = true
                    }, cancellationToken: c)).PricePoint;
                var existing = point.CurrencyPrices?.FirstOrDefault(p => string.Equals(p.Currency, code, StringComparison.OrdinalIgnoreCase));
                return (point, existing);
            }

            var (_, current) = await Read(c => ReadPoint(c), ct);
            if (current?.Price is { } now && (decimal)now == price)
            {
                return new CurrencyPriceView(planId, code, price, false);
            }

            async Task<CurrencyPricesResponse?> Confirm(CancellationToken c)
            {
                var (_, e) = await ReadPoint(c);
                return e?.Price is { } p && (decimal)p == price ? new CurrencyPricesResponse { CurrencyPrices = [e] } : null;
            }

            if (current?.Id is { } priceRowId)
            {
                await Write(c => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                    new MaxioAdvancedBilling.Requests.ProductPricePoints.UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = [new UpdateCurrencyPrice { Id = priceRowId, Price = (double)price }]
                        }
                    }, SendOnce, c), Confirm, "Update currency price");
                return new CurrencyPriceView(planId, code, price, false);
            }

            await Write(c => _client.ProductPricePoints.CreateProductCurrencyPrices(
                new MaxioAdvancedBilling.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = [new CreateProductCurrencyPrice { Currency = code, Price = (int)price, Role = CurrencyPriceRole.Baseline }]
                    }
                }, SendOnce, c), Confirm, "Create currency price");
            // Create takes a whole number: set the exact amount with an update when it has a fraction.
            if (price != decimal.Truncate(price))
            {
                var (_, created) = await Read(c => ReadPoint(c), ct);
                if (created?.Id is { } createdId)
                {
                    await Write(c => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                        new MaxioAdvancedBilling.Requests.ProductPricePoints.UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = [new UpdateCurrencyPrice { Id = createdId, Price = (double)price }]
                            }
                        }, SendOnce, c), Confirm, "Update currency price");
                }
            }
            return new CurrencyPriceView(planId, code, price, true);
        }, ct);

    // ------------------------------------------------------------------ admin: next billing date (F10)

    public Task<DateOnly> SetNextBillingDateAsync(int id, DateOnly date, CancellationToken ct) =>
        Turn("sub:" + id, async () =>
        {
            var sub = await ReadSubscriptionOrNullAsync(id, ct) ?? throw new BillingException(404, "Subscription not found.");
            if (!(IsActiveLike(sub.State)))
            {
                throw WrongState("set the billing date of", sub);
            }
            if (sub.NextAssessmentAt is not { } next)
            {
                throw new BillingException(409, "The subscription has no next billing date to move.");
            }
            if (DateOnly.FromDateTime(next.DateTime) == date)
            {
                return date;
            }
            var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(next.Offset).DateTime);
            if (date <= today)
            {
                throw new BillingException(422, "The next billing date must be after today.");
            }

            // Keep the time of day and offset of the current billing moment, so billing happens on that date in site time.
            var target = new DateTimeOffset(date.ToDateTime(TimeOnly.FromTimeSpan(next.TimeOfDay)), next.Offset);
            async Task<SubscriptionResponse?> Confirm(CancellationToken c) =>
                await ReadSubscriptionOrNullAsync(id, c) is { NextAssessmentAt: { } n } s && DateOnly.FromDateTime(n.DateTime) == date
                    ? new SubscriptionResponse { Subscription = s } : null;

            await Write(c => _client.Subscriptions.UpdateSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
                }, SendOnce, c), Confirm, "Set next billing date");

            // The write's reply carries no next billing date: the re-read is the confirmation.
            var after = await ReadSubscriptionOrNullAsync(id, ct);
            if (after?.NextAssessmentAt is not { } moved || DateOnly.FromDateTime(moved.DateTime) != date)
            {
                throw new BillingException(502, "The billing system accepted the change but did not move the billing date.");
            }
            _logger.LogInformation("Subscription {Id} next billing date set to {Date}", id, date);
            return date;
        }, ct);
}
