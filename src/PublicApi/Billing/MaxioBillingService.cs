using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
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
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int? Id, string? Handle, string? Name, long? PriceInCents, int? Interval, string? Brand);
public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool IsComplete);
public record SubscriptionDto(int? Id, string? PlanHandle, string? PlanName, string? State, long? BalanceInCents,
    bool Paid, bool PaidIsCertain, DateTimeOffset? NextBillingAt, DateTimeOffset? CanceledAt);
public record UsageItemDto(long? Id, string? Memo, decimal Quantity, DateTimeOffset CreatedAt);
public record ComponentUsageDto(int ComponentId, string? Name, string? Unit, decimal Total, IReadOnlyList<UsageItemDto> Usages);
public record UsageDayDto(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components, bool IsComplete);
public record CreatedPlanDto(int? Id, string Handle, string? Name, long? PriceInCents, string Brand);
public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);
public record BillingDateDto(int SubscriptionId, string NextBillingDate, DateTimeOffset? NextAssessmentAt);

/// <summary>
/// All Maxio calls of the billing endpoints. One catch ladder, one ownership check, one call budget.
/// </summary>
public class MaxioBillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 25;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    // Writes are never resent by the SDK: the app reconciles by re-reading.
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly ILogger<MaxioBillingService> _log;

    public MaxioBillingService(MaxioAdvancedBillingClient client, CatalogContext db, ILogger<MaxioBillingService> log)
    {
        _client = client;
        _db = db;
        _log = log;
    }

    // ---------------------------------------------------------------- error boundary

    private static MaxioBillingException Fail(int status, string message, Exception? inner = null) => new(status, message, inner);

    private static string? ListText(ErrorListResponse1 e) => string.Join("; ", e.Errors);

    private static string? Describe(ApiException ex) => ex switch
    {
        ApiException<RawError> r => Truncate(SafeRead(r.Error)),
        ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? ListText(b) : RawText(e.Error),
        ApiException<UpdateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? ListText(b) : RawText(e.Error),
        ApiException<PauseSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? ListText(b) : RawText(e.Error),
        ApiException<ResumeSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? ListText(b) : RawText(e.Error),
        ApiException<ReactivateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? ListText(b) : RawText(e.Error),
        ApiException<CreateProductError> e => e.Error.TryGetErrorListResponse1(out var b) ? ListText(b) : RawText(e.Error),
        ApiException<CreateCustomerError> e => e.Error.TryGetCustomerErrorResponse1(out var b) ? Truncate(JsonSerializer.Serialize(b.Errors)) : RawText(e.Error),
        ApiException<CreateProductCurrencyPricesError> e => RawText(e.Error),
        ApiException<UpdateProductCurrencyPricesError> e => RawText(e.Error),
        ApiException<CancelSubscriptionError> e => RawText(e.Error),
        _ => null,
    };

    private static string? RawText(ApiError e) => e.TryGetRawError(out var raw) ? Truncate(SafeRead(raw)) : null;

    private static string SafeRead(RawError raw)
    {
        try { return raw.ReadAsString(); } catch { return string.Empty; }
    }

    private static string? Truncate(string? s) => s is { Length: > 500 } ? s[..500] : s;

    /// <summary>Translates a Maxio failure to our status + reason. Never leaks SDK type names or URLs.</summary>
    private MaxioBillingException Translate(Exception ex, string what)
    {
        switch (ex)
        {
            case ResponseDeserializationException rd:
                _log.LogError(rd, "Maxio returned an unreadable body during {What} (HTTP {Status})", what, (int)rd.StatusCode);
                return (int)rd.StatusCode is >= 200 and < 300
                    ? Fail(502, $"Maxio's answer to '{what}' could not be read; the outcome is unknown.")
                    : Fail(MapStatus((int)rd.StatusCode), $"Maxio refused '{what}'.");
            case ApiException api:
            {
                var code = (int)api.StatusCode;
                var detail = Describe(api);
                _log.LogWarning("Maxio refused {What}: HTTP {Status} {Detail}", what, code, detail);
                var msg = string.IsNullOrWhiteSpace(detail) ? $"Maxio refused '{what}' (HTTP {code})." : $"Maxio refused '{what}': {detail}";
                return Fail(MapStatus(code), msg);
            }
            case SdkTimeoutException:
                _log.LogError(ex, "Maxio timed out during {What}", what);
                return Fail(504, $"Maxio did not answer in time for '{what}'.");
            case SdkConnectionException:
                _log.LogError(ex, "Maxio unreachable during {What}", what);
                return Fail(502, $"Maxio could not be reached for '{what}'.");
            default: // AuthSchemeException and any other SdkException
                _log.LogError(ex, "Maxio call failed during {What}", what);
                return Fail(502, "The billing system is unavailable.");
        }
    }

    private static int MapStatus(int maxio) => maxio switch
    {
        401 or 403 => 502,
        429 => 503,
        >= 400 and < 500 => maxio,
        _ => 502,
    };

    private static CancellationTokenSource Linked(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }

    private async Task<T> Guard<T>(string what, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (SdkException ex)
        {
            throw Translate(ex, what);
        }
    }

    private static bool IsNotFound(Exception ex) => ex is ApiException { StatusCode: HttpStatusCode.NotFound };

    // ---------------------------------------------------------------- plan catalog

    private async Task<(List<Product> Products, bool Complete)> OfferedProducts(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: ct);
            foreach (var p in batch.Select(b => b.Product))
                if (p is not null && p.ArchivedAt is null) all.Add(p);
            if (batch.Count < PageSize) return (all, true);
        }
        return (all, false);
    }

    public async Task<PlanListDto> ListPlans(CancellationToken requestAborted)
    {
        using var cts = Linked(requestAborted);
        return await Guard("list plans", async () =>
        {
            var (products, complete) = await OfferedProducts(cts.Token);
            var brands = await _db.CatalogBrands.AsNoTracking().ToDictionaryAsync(b => b.Id, b => b.Brand, cts.Token);
            var links = await _db.PlanBrands.AsNoTracking().Where(p => p.Status == PlanBrand.Complete).ToListAsync(cts.Token);
            var dtos = products.Select(p =>
            {
                var link = links.FirstOrDefault(l => l.Handle == p.Handle);
                string? brand = link is not null && brands.TryGetValue(link.CatalogBrandId, out var bn) ? bn : null;
                return new PlanDto(p.Id, p.Handle, p.Name, p.PriceInCents, p.Interval, brand);
            }).ToList();
            return new PlanListDto(dtos, complete);
        });
    }

    /// <summary>The invariant: a handle is accepted only if it is in the set GET /api/plans returns.</summary>
    private async Task<Product> RequireOffered(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw Fail(400, "A plan handle is required.");
        var (products, complete) = await OfferedProducts(ct);
        var match = products.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (match is not null) return match;
        if (!complete) throw Fail(503, "The plan catalog is temporarily incomplete; try again.");
        throw Fail(422, "Unknown or unavailable plan.");
    }

    // ---------------------------------------------------------------- ownership

    private static string RequireUser(string? user) =>
        string.IsNullOrWhiteSpace(user) ? throw Fail(401, "A signed-in user is required.") : user;

    private async Task<Subscription> LoadOwned(string? user, int subscriptionId, CancellationToken ct)
    {
        user = RequireUser(user);
        Subscription? sub;
        try
        {
            sub = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct)).Subscription;
        }
        catch (Exception ex) when (IsNotFound(ex))
        {
            throw Fail(404, "Subscription not found.");
        }
        if (sub?.Customer?.Reference is null || !string.Equals(sub.Customer.Reference, user, StringComparison.OrdinalIgnoreCase))
        {
            _log.LogWarning("Ownership mismatch: user {User} asked for subscription {Id}", user, subscriptionId);
            throw Fail(404, "Subscription not found.");
        }
        return sub;
    }

    private async Task<Subscription> Reread(int id, CancellationToken ct) =>
        (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription
        ?? throw Fail(502, "Maxio returned no subscription.");

    // ---------------------------------------------------------------- subscription page

    private async Task<SubscriptionDto> ToDto(Subscription s, CancellationToken ct)
    {
        if (s.BalanceInCents is null)
            throw Fail(502, "The amount owed on this subscription is not known.");
        var owes = s.BalanceInCents.Value != 0;
        var certain = true;
        if (!owes && s.Id is { } id)
        {
            for (var page = 1; page <= 10; page++)
            {
                var res = await _client.Invoices.ListInvoices(new ListInvoicesRequest
                {
                    SubscriptionId = id, Status = InvoiceStatus.Open, Page = page, PerPage = PageSize
                }, cancellationToken: ct);
                if (res.Invoices.Any(i => decimal.TryParse(i.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) && d > 0))
                {
                    owes = true;
                    break;
                }
                if (res.Invoices.Count < PageSize) break;
                if (page == 10) certain = false;
            }
        }
        // When the scan was cut short we cannot promise nothing is owed.
        var paid = !owes && certain;
        return new SubscriptionDto(s.Id, s.Product?.Handle, s.Product?.Name, s.State?.ToString(), s.BalanceInCents, paid, certain || owes,
            s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    public async Task<SubscriptionDto> GetSubscription(string? user, int id, CancellationToken requestAborted)
    {
        using var cts = Linked(requestAborted);
        return await Guard("read subscription", async () => await ToDto(await LoadOwned(user, id, cts.Token), cts.Token));
    }

    // ---------------------------------------------------------------- subscribe

    public async Task<SubscriptionDto> Subscribe(string? user, string? planHandle, CancellationToken requestAborted)
    {
        user = RequireUser(user);
        using var cts = Linked(requestAborted);
        var ct = cts.Token;
        return await Guard("subscribe", async () =>
        {
            var plan = await RequireOffered(planHandle, ct);
            var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
            var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

            var claimId = $"{user.ToLowerInvariant()}|{plan.Handle}";
            try
            {
                _db.SubscribeClaims.Add(new SubscribeClaim { Id = claimId, ClaimedAtUtc = DateTime.UtcNow });
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
            {
                _db.ChangeTracker.Clear();
                throw Fail(409, "A subscription request for this plan is already in progress.");
            }

            try
            {
                var customerId = await EnsureCustomer(user, ct);
                var existing = await CustomerSubscriptions(customerId, ct);
                if (existing.Any(s => s.Product?.Handle == plan.Handle && s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired))
                    throw Fail(409, "You are already subscribed to this plan.");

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
                                CustomerReference = user,
                                PaymentCollectionMethod = method,
                            }
                        }
                    }, NoRetry, ct)).Subscription;
                }
                catch (SdkConnectionException)
                {
                    // Unknown outcome: settle it by looking for the subscription before answering.
                    var after = await CustomerSubscriptions(customerId, ct);
                    created = after.FirstOrDefault(s => s.Product?.Handle == plan.Handle && existing.All(e => e.Id != s.Id));
                    if (created is null)
                        throw Fail(502, "The outcome of the subscribe request is unknown; check your subscriptions before retrying.");
                }
                if (created is null) throw Fail(502, "Maxio returned no subscription.");
                return await ToDto(created, ct);
            }
            finally
            {
                _db.ChangeTracker.Clear();
                var claim = await _db.SubscribeClaims.FindAsync(new object[] { claimId }, CancellationToken.None);
                if (claim is not null)
                {
                    _db.SubscribeClaims.Remove(claim);
                    await _db.SaveChangesAsync(CancellationToken.None);
                }
            }
        });
    }

    private async Task<List<Subscription>> CustomerSubscriptions(int customerId, CancellationToken ct) =>
        (await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct))
            .Select(r => r.Subscription).Where(s => s is not null).Select(s => s!).ToList();

    private async Task<int> EnsureCustomer(string user, CancellationToken ct)
    {
        async Task<int?> Find()
        {
            try
            {
                return (await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: ct)).Customer.Id;
            }
            catch (Exception ex) when (IsNotFound(ex))
            {
                return null;
            }
        }

        if (await Find() is { } existing) return existing;

        // Maxio needs a name and e-mail; the JWT only carries the user name (an e-mail in this app).
        var local = user.Contains('@') ? user[..user.IndexOf('@')] : user;
        try
        {
            var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = user, Reference = user }
                }
            }, NoRetry, ct);
            return created.Customer.Id ?? throw Fail(502, "Maxio returned no customer id.");
        }
        catch (Exception ex) when (ex is ApiException or SdkConnectionException)
        {
            // A racing create, or an unknown outcome: re-read before failing.
            if (await Find() is { } settled) return settled;
            throw;
        }
    }

    // ---------------------------------------------------------------- pause / resume / cancel / restart

    public async Task<SubscriptionDto> Pause(string? user, int id, CancellationToken requestAborted)
    {
        using var cts = Linked(requestAborted);
        var ct = cts.Token;
        return await Guard("pause subscription", async () =>
        {
            var sub = await LoadOwned(user, id, ct);
            if (sub.State == SubscriptionState.OnHold) throw Fail(409, "The subscription is already paused.");
            if (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Expired || sub.State == SubscriptionState.FailedToCreate)
                throw Fail(409, "A subscription in this state cannot be paused.");
            if (sub.CurrentPeriodEndsAt is { } end && end - DateTimeOffset.UtcNow < TimeSpan.FromHours(24))
                throw Fail(409, "A subscription cannot be paused within 24 hours of its next billing date.");
            await Write(() => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, ct));
            var after = await Reread(id, ct);
            if (after.State != SubscriptionState.OnHold) throw Fail(502, "The pause was not confirmed by Maxio.");
            return await ToDto(after, ct);
        });
    }

    public async Task<SubscriptionDto> Resume(string? user, int id, CancellationToken requestAborted)
    {
        using var cts = Linked(requestAborted);
        var ct = cts.Token;
        return await Guard("resume subscription", async () =>
        {
            var sub = await LoadOwned(user, id, ct);
            if (sub.State != SubscriptionState.OnHold) throw Fail(409, "Only a paused subscription can be resumed.");
            await Write(() => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, ct));
            var after = await Reread(id, ct);
            if (after.State == SubscriptionState.OnHold) throw Fail(502, "The resume was not confirmed by Maxio.");
            return await ToDto(after, ct);
        });
    }

    public async Task<SubscriptionDto> Cancel(string? user, int id, CancellationToken requestAborted)
    {
        using var cts = Linked(requestAborted);
        var ct = cts.Token;
        return await Guard("cancel subscription", async () =>
        {
            var sub = await LoadOwned(user, id, ct);
            if (sub.State == SubscriptionState.Canceled) throw Fail(409, "The subscription is already cancelled.");
            await Write(() => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, NoRetry, ct));
            var after = await Reread(id, ct);
            if (after.State != SubscriptionState.Canceled) throw Fail(502, "The cancellation was not confirmed by Maxio.");
            return await ToDto(after, ct);
        });
    }

    public async Task<SubscriptionDto> Restart(string? user, int id, CancellationToken requestAborted)
    {
        using var cts = Linked(requestAborted);
        var ct = cts.Token;
        return await Guard("restart subscription", async () =>
        {
            var sub = await LoadOwned(user, id, ct);
            if (sub.State != SubscriptionState.Canceled) throw Fail(409, "Only a cancelled subscription can be restarted.");
            await Write(() => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true), PreserveBalance = true }
            }, NoRetry, ct));
            var after = await Reread(id, ct);
            if (after.State == SubscriptionState.Canceled) throw Fail(502, "The restart was not confirmed by Maxio.");
            return await ToDto(after, ct);
        });
    }

    /// <summary>A write whose connection fails may still have landed: the caller re-reads and verifies state afterwards.</summary>
    private static async Task Write<T>(Func<Task<T>> call)
    {
        try
        {
            await call();
        }
        catch (SdkConnectionException)
        {
            // Unknown outcome: the caller re-reads the state and only reports what it confirms.
        }
    }

    // ---------------------------------------------------------------- switch

    public async Task<SubscriptionDto> Switch(string? user, int id, string? planHandle, CancellationToken requestAborted)
    {
        using var cts = Linked(requestAborted);
        var ct = cts.Token;
        return await Guard("switch plan", async () =>
        {
            var sub = await LoadOwned(user, id, ct);
            var plan = await RequireOffered(planHandle, ct);
            if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.Ordinal))
                throw Fail(409, "The subscription is already on this plan.");

            await Write(() => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
            }, NoRetry, ct));
            var after = await Reread(id, ct);
            if (!string.Equals(after.Product?.Handle, plan.Handle, StringComparison.Ordinal))
                throw Fail(409, "The plan change was not applied by Maxio.");
            return await ToDto(after, ct);
        });
    }

    // ---------------------------------------------------------------- usage for a day

    public async Task<UsageDayDto> UsageForDay(string? user, int id, string? date, CancellationToken requestAborted)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw Fail(400, "The 'date' query parameter must be a real date in YYYY-MM-DD form.");
        using var cts = Linked(requestAborted);
        var ct = cts.Token;
        return await Guard("read usage", async () =>
        {
            await LoadOwned(user, id, ct);
            var comps = (await _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct))
                .Select(c => c.Component)
                .Where(c => c is { ComponentId: not null } && c.Kind == ComponentKind.MeteredComponent && c.ArchivedAt is null)
                .Select(c => c!).ToList();

            var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var complete = true;
            var result = new List<ComponentUsageDto>();
            foreach (var comp in comps)
            {
                var items = new List<UsageItemDto>();
                var done = false;
                for (var page = 1; page <= MaxPages && !done; page++)
                {
                    var batch = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = comp.ComponentId!.Value,
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PageSize,
                    }, cancellationToken: ct);
                    foreach (var u in batch.Select(b => b.Usage))
                    {
                        if (u.CreatedAt is not { } at || DateOnly.FromDateTime(at.DateTime) != day) continue;
                        items.Add(new UsageItemDto(u.Id, u.Memo, ReadQuantity(u.Quantity), at));
                    }
                    if (batch.Count < PageSize) done = true;
                    else if (page == MaxPages) complete = false;
                }
                result.Add(new ComponentUsageDto(comp.ComponentId!.Value, comp.Name, comp.UnitName, items.Sum(i => i.Quantity), items));
            }
            return new UsageDayDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, complete);
        });
    }

    private static decimal ReadQuantity(Quantity1? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        throw Fail(502, "Maxio returned a usage quantity that could not be read.");
    }

    // ---------------------------------------------------------------- staff: new plan

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
            sb.Append(ch is (>= 'a' and <= 'z') or (>= '0' and <= '9') ? ch : '-');
        return string.Join('-', sb.ToString().Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    public async Task<CreatedPlanDto> CreatePlan(string? name, decimal? monthlyPrice, string? brand, int? catalogBrandId, CancellationToken requestAborted)
    {
        if (string.IsNullOrWhiteSpace(name)) throw Fail(400, "A plan name is required.");
        if (monthlyPrice is null || monthlyPrice <= 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
            throw Fail(422, "The monthly price must be positive with at most two decimals.");
        var handle = Slug(name);
        if (handle.Length == 0) throw Fail(422, "The plan name must contain letters or digits.");

        using var cts = Linked(requestAborted);
        var ct = cts.Token;

        // The brand must be one in the shop's catalog.
        var brands = await _db.CatalogBrands.AsNoTracking().ToListAsync(ct);
        var chosen = catalogBrandId is { } bid
            ? brands.FirstOrDefault(b => b.Id == bid)
            : brands.FirstOrDefault(b => string.Equals(b.Brand, brand?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (chosen is null) throw Fail(422, "The brand is not one of the shop's catalog brands.");

        return await Guard("create plan", async () =>
        {
            try
            {
                _db.PlanBrands.Add(new PlanBrand { Handle = handle, CatalogBrandId = chosen.Id, Status = PlanBrand.Pending });
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
            {
                _db.ChangeTracker.Clear();
                throw Fail(409, "A plan with this name already exists.");
            }

            var cents = (long)(monthlyPrice.Value * 100m);
            try
            {
                var families = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct);
                var family = families.Select(f => f.ProductFamily).Where(f => f?.Id is not null).OrderBy(f => f!.Id).FirstOrDefault();
                if (family is null) throw Fail(409, "No product family exists in Maxio to hold the plan.");

                Product? product = null;
                try
                {
                    product = (await _client.Products.CreateProduct(new CreateProductRequest
                    {
                        ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture),
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = name.Trim(), Description = name.Trim(), Handle = handle,
                                PriceInCents = cents, Interval = 1, IntervalUnit = IntervalUnit.Month,
                            }
                        }
                    }, NoRetry, ct)).Product;
                }
                catch (SdkConnectionException)
                {
                    try { product = (await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct)).Product; }
                    catch (Exception ex) when (IsNotFound(ex)) { }
                    if (product is null) throw Fail(502, "The outcome of the plan creation is unknown; check the plan list before retrying.");
                }
                if (product is null) throw Fail(502, "Maxio returned no product.");

                var row = await _db.PlanBrands.FindAsync(new object[] { handle }, ct);
                row!.Status = PlanBrand.Complete;
                row.MaxioProductId = product.Id;
                await _db.SaveChangesAsync(ct);
                return new CreatedPlanDto(product.Id, product.Handle ?? handle, product.Name, product.PriceInCents, chosen.Brand);
            }
            catch (Exception ex) when (ex is MaxioBillingException or SdkException)
            {
                await Release(handle);
                throw;
            }
        });
    }

    private async Task Release(string handle)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.PlanBrands.FindAsync(new object[] { handle }, CancellationToken.None);
        if (row is { Status: PlanBrand.Pending })
        {
            _db.PlanBrands.Remove(row);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
    }

    // ---------------------------------------------------------------- staff: currency price

    public async Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken requestAborted)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw Fail(400, "A currency is required.");
        if (price is null || price <= 0) throw Fail(422, "The price must be positive.");
        var code = currency.Trim().ToUpperInvariant();
        using var cts = Linked(requestAborted);
        var ct = cts.Token;
        return await Guard("price plan in currency", async () =>
        {
            var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
            if (string.Equals(site?.Currency, code, StringComparison.OrdinalIgnoreCase))
                throw Fail(422, "That is the plan's base currency; change the plan price instead.");
            if (site?.NonPrimaryCurrencies is null || !site.NonPrimaryCurrencies.Contains(code, StringComparer.OrdinalIgnoreCase))
                throw Fail(422, "That currency is not enabled on the billing site.");

            Product? product;
            try { product = (await _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: ct)).Product; }
            catch (Exception ex) when (IsNotFound(ex)) { throw Fail(404, "Plan not found."); }
            if (product?.DefaultProductPricePointId is not { } ppId) throw Fail(409, "The plan has no price point.");
            if (product.UseSiteExchangeRate == true) throw Fail(409, "The plan uses the site exchange rate, so currency prices cannot be set.");
            if (product.TrialPriceInCents > 0 || product.InitialChargeInCents > 0)
                throw Fail(422, "Plans with a trial or setup fee are not supported for currency prices.");

            var unit = price.Value * 100m;
            if (decimal.Round(unit) != unit || unit > int.MaxValue) throw Fail(422, "The price must have at most two decimals.");
            var amount = (int)unit;

            var point = (await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = planId, PricePointId = ppId, CurrencyPrices = true
            }, cancellationToken: ct)).PricePoint;
            var existing = point?.CurrencyPrices?.FirstOrDefault(c =>
                string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);

            try
            {
                if (existing?.Id is { } cpId)
                    await _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = ppId,
                        Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = cpId, Price = amount }] }
                    }, NoRetry, ct);
                else
                    await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = ppId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice { Currency = code, Price = amount, Role = CurrencyPriceRole.Baseline }]
                        }
                    }, NoRetry, ct);
            }
            catch (SdkConnectionException)
            {
                // unknown outcome: verified below by re-reading
            }

            var check = (await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = planId, PricePointId = ppId, CurrencyPrices = true
            }, cancellationToken: ct)).PricePoint;
            var set = check?.CurrencyPrices?.FirstOrDefault(c =>
                string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);
            if (set is null) throw Fail(502, "The currency price was not confirmed by Maxio.");
            return new CurrencyPriceDto(planId, code, price.Value);
        });
    }

    // ---------------------------------------------------------------- staff: next billing date

    public async Task<BillingDateDto> SetNextBillingDate(int id, string? date, CancellationToken requestAborted)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw Fail(400, "The date must be a real date in YYYY-MM-DD form.");
        using var cts = Linked(requestAborted);
        var ct = cts.Token;
        return await Guard("set next billing date", async () =>
        {
            Subscription sub;
            try { sub = await Reread(id, ct); }
            catch (Exception ex) when (IsNotFound(ex)) { throw Fail(404, "Subscription not found."); }
            if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
                throw Fail(409, "This subscription's state does not accept a billing date.");
            if (!string.IsNullOrEmpty(sub.SnapDay))
                throw Fail(409, "Calendar-billing subscription: the billing date is set by its snap day.");
            var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
            var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
            if (day <= today) throw Fail(422, "The next billing date must be in the future.");

            var time = sub.CurrentPeriodEndsAt?.TimeOfDay ?? new TimeSpan(12, 0, 0);
            var target = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue) + time, offset);
            await Write(() => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
            }, NoRetry, ct));

            var after = await Reread(id, ct);
            if (after.CurrentPeriodEndsAt is not { } ends || DateOnly.FromDateTime(ends.DateTime) != day)
                throw Fail(502, "The new billing date was not confirmed by Maxio.");
            return new BillingDateDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), after.NextAssessmentAt);
        });
    }
}
