using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// All Maxio calls of the billing endpoints. Every public method is bounded by one total budget,
/// translates every SDK failure into a <see cref="BillingException"/> in one place, and takes a
/// claim in the app's own database before any write is sent to Maxio.
/// </summary>
public class BillingService
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ClaimExpiry = TimeSpan.FromMinutes(2);
    private const int MaxPlanPages = 50;
    private const int MaxUsagePages = 100;
    private const int MaxInvoicePages = 10;
    private const int PageSize = 200;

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

    // ------------------------------------------------------------------ plumbing

    /// <summary>Runs one operation under the total budget and the single error ladder.</summary>
    public async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> operation, string name, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        var started = DateTime.UtcNow;
        try
        {
            var result = await operation(cts.Token);
            _logger.LogInformation("Billing {Operation} ok in {Ms} ms", name, (DateTime.UtcNow - started).TotalMilliseconds);
            return result;
        }
        catch (BillingException ex)
        {
            _logger.LogWarning("Billing {Operation} refused: {Status} {Reason}", name, ex.StatusCode, ex.Message);
            throw;
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time.");
        }
        catch (Exception ex) when (ex is ApiException or SdkException)
        {
            var translated = Translate(ex);
            if (translated.StatusCode >= 500)
                _logger.LogError(ex, "Billing {Operation} failed at Maxio", name);
            else
                _logger.LogWarning("Billing {Operation} refused by Maxio: {Status} {Reason}", name, translated.StatusCode, translated.Message);
            throw translated;
        }
    }

    private static BillingException Translate(Exception ex)
    {
        switch (ex)
        {
            case ResponseDeserializationException rd:
                // 2xx: outcome unknown; error status: keep the provider's status class.
                return (int)rd.StatusCode is >= 400 and < 500 && (int)rd.StatusCode is not (401 or 403 or 429)
                    ? new BillingException((int)rd.StatusCode, "Maxio rejected the request.")
                    : new BillingException(502, "Maxio returned a response that could not be processed.");
            case ApiException api:
                var status = (int)api.StatusCode;
                var reason = Describe(api);
                if (status is 401 or 403) return new BillingException(502, "The billing system is unavailable.");
                if (status == 429) return new BillingException(503, "The billing system is busy, try again later.");
                if (status is >= 400 and < 500) return new BillingException(status, reason);
                return new BillingException(502, "The billing system failed to process the request.");
            case SdkTimeoutException:
                return new BillingException(504, "The billing system did not answer in time.");
            case SdkConnectionException:
                return new BillingException(502, "The billing system is unreachable.");
            default: // AuthSchemeException and any other SDK failure
                return new BillingException(502, "The billing system is unavailable.");
        }
    }

    private static string Describe(ApiException ex)
    {
        string? text = ex switch
        {
            ApiException<RawError> r => SafeRaw(r.Error),
            ApiException<CreateProductError> e => e.Error.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null,
            ApiException<CreateProductFamilyError> e => e.Error.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null,
            ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null,
            ApiException<UpdateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null,
            ApiException<PauseSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null,
            ApiException<ResumeSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null,
            ApiException<ReactivateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null,
            ApiException<MigrateSubscriptionProductError> e => e.Error.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null,
            ApiException<CreateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var m) && m.Errors != null
                ? string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}")) : null,
            _ => null,
        };
        return string.IsNullOrWhiteSpace(text) ? $"Maxio rejected the request (HTTP {(int)ex.StatusCode})." : $"Maxio: {text}";
    }

    private static string? SafeRaw(RawError raw)
    {
        try
        {
            var s = raw.ReadAsString();
            return s?.Length > 400 ? s[..400] : s;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool IsNotFound(ApiException<RawError> ex) => ex.StatusCode == HttpStatusCode.NotFound;

    private static RequestOptions NoRetry => new() { MaxRetries = 0 };

    // ------------------------------------------------------------------ claims

    private async Task<bool> TryClaimAsync(string scope, string key, CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow - ClaimExpiry;
        var stale = await _db.MaxioClaims.Where(c => c.Scope == scope && c.Key == key).ToListAsync(ct);
        stale = stale.Where(c => c.ClaimedAt < cutoff).ToList();
        if (stale.Count > 0)
        {
            _db.MaxioClaims.RemoveRange(stale);
            try { await _db.SaveChangesAsync(ct); } catch (DbUpdateException) { /* another caller took it over */ }
            _db.ChangeTracker.Clear();
        }
        try
        {
            _db.MaxioClaims.Add(new MaxioClaim { Scope = scope, Key = key, ClaimedAt = DateTimeOffset.UtcNow });
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    private async Task ReleaseClaimAsync(string scope, string key)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var claim = await _db.MaxioClaims.FindAsync(scope, key);
            if (claim != null)
            {
                _db.MaxioClaims.Remove(claim);
                await _db.SaveChangesAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release claim {Scope}", scope); // it expires on its own
        }
    }

    /// <summary>
    /// claim -> SDK call -> result. A second concurrent caller is refused by the store (409).
    /// When the connection fails after Maxio may have acted, the write's own reconcile re-reads Maxio:
    /// it returns the result if the write landed, null if it did not, and throws if Maxio cannot be read
    /// (then the claim is kept until it expires and the outcome is reported as unknown).
    /// </summary>
    private async Task<T> WriteAsync<T>(string scope, string key, Func<Task<T>> call, Func<Task<T?>> reconcile) where T : class
    {
        if (!await TryClaimAsync(scope, key, CancellationToken.None))
            throw BillingException.Conflict("The same request is already being processed.");
        var keepClaim = false;
        try
        {
            return await call();
        }
        catch (SdkConnectionException ex) // includes SdkTimeoutException: the write may have landed
        {
            T? found;
            try
            {
                found = await reconcile();
            }
            catch (Exception rex) when (rex is ApiException or SdkException or BillingException)
            {
                keepClaim = true;
                _logger.LogError(ex, "Write {Scope} outcome unknown; claim kept until it expires", scope);
                throw new BillingException(502, "The outcome of the request is unknown; check again shortly.", ex);
            }
            if (found != null) return found;
            throw new BillingException(502, "The billing system did not process the request; it is safe to retry.", ex);
        }
        finally
        {
            if (!keepClaim) await ReleaseClaimAsync(scope, key);
        }
    }

    // ------------------------------------------------------------------ identity & ownership

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(new Req.Customers.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return r.Customer;
        }
        catch (ApiException<RawError> ex) when (IsNotFound(ex))
        {
            return null;
        }
    }

    /// <summary>The shared ownership gate: the id must be one of the caller's own subscriptions, else 404.</summary>
    private async Task<Subscription> OwnedSubscriptionAsync(string user, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(user, ct);
        if (customer?.Id != null)
        {
            var subs = await _client.Customers.ListCustomerSubscriptions(new Req.Customers.ListCustomerSubscriptionsRequest { CustomerId = customer.Id.Value }, cancellationToken: ct);
            if (subs.Any(s => s.Subscription?.Id == subscriptionId))
                return await ReadSubscriptionAsync(subscriptionId, ct);
        }
        throw BillingException.NotFound("Subscription not found.");
    }

    private async Task<Subscription> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        var r = await _client.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
        return r.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
    }

    // ------------------------------------------------------------------ plans

    private static PlanDto ToPlan(Product p) => new(
        p.Id ?? 0, p.Handle, p.Name, p.PriceInCents.HasValue ? p.PriceInCents.Value / 100m : null,
        p.Interval, p.IntervalUnit?.Value, string.IsNullOrWhiteSpace(p.AccountingCode) ? null : p.AccountingCode);

    private async Task<(List<Product> Plans, bool Truncated)> OfferedPlansAsync(CancellationToken ct)
    {
        var plans = new List<Product>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var items = await _client.Products.ListProducts(new Req.Products.ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: ct);
            if (items.Count == 0) return (plans, false);
            plans.AddRange(items.Select(i => i.Product).Where(p => p != null && p.ArchivedAt == null && !string.IsNullOrWhiteSpace(p.Handle))!);
        }
        return (plans, true);
    }

    private async Task<Product> OfferedPlanByHandleAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw BillingException.BadRequest("planHandle is required.");
        var (plans, _) = await OfferedPlansAsync(ct);
        return plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw BillingException.NotFound($"There is no plan '{handle}' on offer.");
    }

    public Task<ListPlansResponse> ListPlansAsync(CancellationToken ct) => RunAsync(async t =>
    {
        var (plans, truncated) = await OfferedPlansAsync(t);
        return new ListPlansResponse(plans.Select(ToPlan).ToList(), truncated);
    }, "list-plans", ct);

    // ------------------------------------------------------------------ subscriptions

    private async Task<SubscriptionDto> ToSubscriptionDtoAsync(Subscription s, CancellationToken ct)
    {
        var balanceOk = s.BalanceInCents is <= 0;
        var invoicesOk = true;
        var checkComplete = true;
        if (balanceOk && s.Id != null)
        {
            foreach (var status in new[] { InvoiceStatus.Open, InvoiceStatus.Processing })
            {
                var done = false;
                for (var page = 1; page <= MaxInvoicePages; page++)
                {
                    var r = await _client.Invoices.ListInvoices(new Req.Invoices.ListInvoicesRequest { SubscriptionId = s.Id, Status = status, Page = page, PerPage = PageSize }, cancellationToken: ct);
                    if (r.Invoices.Count == 0) { done = true; break; }
                    if (r.Invoices.Any(i => decimal.TryParse(i.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var due) ? due > 0 : true))
                        invoicesOk = false;
                }
                if (!done) checkComplete = false;
            }
        }
        var paid = balanceOk && invoicesOk && checkComplete;
        return new SubscriptionDto(
            s.Id ?? 0, s.State?.Value, s.Product?.Handle, s.Product?.Name,
            s.BalanceInCents.HasValue ? s.BalanceInCents.Value / 100m : null,
            paid, checkComplete, s.CurrentPeriodEndsAt, s.NextAssessmentAt, s.CanceledAt);
    }

    public Task<SubscriptionDto> SubscribeAsync(string user, string? planHandle, CancellationToken ct) => RunAsync(async t =>
    {
        if (!user.Contains('@')) throw BillingException.BadRequest("Your account has no email address to bill.");
        var plan = await OfferedPlanByHandleAsync(planHandle, t);
        var customer = await FindCustomerAsync(user, t);
        if (customer?.Id != null)
        {
            var existing = await _client.Customers.ListCustomerSubscriptions(new Req.Customers.ListCustomerSubscriptionsRequest { CustomerId = customer.Id.Value }, cancellationToken: t);
            if (existing.Any(e => e.Subscription?.Product?.Handle == plan.Handle
                && e.Subscription.State != SubscriptionState.Canceled && e.Subscription.State != SubscriptionState.Expired))
                throw BillingException.Conflict("You already have a subscription to this plan.");
        }

        var site = (await _client.Sites.ReadSite(cancellationToken: t)).Site;
        var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var reference = Guid.NewGuid().ToString("N");
        var body = new CreateSubscription
        {
            ProductHandle = plan.Handle,
            PaymentCollectionMethod = method,
            Reference = reference,
        };
        if (customer != null)
            body = body with { CustomerReference = user };
        else
        {
            var local = user[..user.IndexOf('@')];
            body = body with { CustomerAttributes = new CustomerAttributes { Reference = user, Email = user, FirstName = local, LastName = "Shopper" } };
        }

        var created = await WriteAsync("subscribe", $"{user}|{plan.Handle}",
            async () => (await _client.Subscriptions.CreateSubscription(new Req.Subscriptions.CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest { Subscription = body },
            }, cancellationToken: t)).Subscription ?? throw new BillingException(502, "Maxio returned no subscription."),
            async () =>
            {
                try
                {
                    return (await _client.Subscriptions.FindSubscription(new Req.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: t)).Subscription;
                }
                catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
                {
                    return null;
                }
            });
        return await ToSubscriptionDtoAsync(created, t);
    }, "subscribe", ct);

    public Task<SubscriptionDto> GetSubscriptionAsync(string user, int id, CancellationToken ct) => RunAsync(async t =>
        await ToSubscriptionDtoAsync(await OwnedSubscriptionAsync(user, id, t), t), "get-subscription", ct);

    public Task<SubscriptionDto> PauseAsync(string user, int id, CancellationToken ct) => RunAsync(async t =>
    {
        var sub = await OwnedSubscriptionAsync(user, id, t);
        if (sub.State == SubscriptionState.OnHold) throw BillingException.Conflict("The subscription is already paused.");
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing && sub.State != SubscriptionState.PastDue)
            throw BillingException.Conflict($"A subscription that is {sub.State?.Value ?? "in an unknown state"} cannot be paused.");
        var next = sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt;
        if (next != null && next.Value - DateTimeOffset.UtcNow < TimeSpan.FromHours(24))
            throw BillingException.Conflict("A subscription cannot be paused within 24 hours of its next billing.");

        var after = await WriteAsync("pause", id.ToString(CultureInfo.InvariantCulture),
            async () => (await _client.SubscriptionStatus.PauseSubscription(new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription
                ?? throw new BillingException(502, "Maxio returned no subscription."),
            async () => (await ReadSubscriptionAsync(id, t)) is { State: var st } s && st == SubscriptionState.OnHold ? s : null);
        return await ToSubscriptionDtoAsync(after, t);
    }, "pause", ct);

    public Task<SubscriptionDto> ResumeAsync(string user, int id, CancellationToken ct) => RunAsync(async t =>
    {
        var sub = await OwnedSubscriptionAsync(user, id, t);
        if (sub.State != SubscriptionState.OnHold)
            throw BillingException.Conflict("Only a paused subscription can be resumed.");
        var after = await WriteAsync("resume", id.ToString(CultureInfo.InvariantCulture),
            async () => (await _client.SubscriptionStatus.ResumeSubscription(new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription
                ?? throw new BillingException(502, "Maxio returned no subscription."),
            async () => (await ReadSubscriptionAsync(id, t)) is { State: var st } s && st != SubscriptionState.OnHold ? s : null);
        return await ToSubscriptionDtoAsync(after, t);
    }, "resume", ct);

    public Task<SubscriptionDto> CancelAsync(string user, int id, CancellationToken ct) => RunAsync(async t =>
    {
        var sub = await OwnedSubscriptionAsync(user, id, t);
        if (sub.State == SubscriptionState.Canceled) throw BillingException.Conflict("The subscription is already cancelled.");
        if (sub.State == SubscriptionState.Expired) throw BillingException.Conflict("The subscription has expired.");
        var after = await WriteAsync("cancel", id.ToString(CultureInfo.InvariantCulture),
            async () => (await _client.SubscriptionStatus.CancelSubscription(new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id },
                NoRetry, t)).Subscription ?? throw new BillingException(502, "Maxio returned no subscription."),
            async () => (await ReadSubscriptionAsync(id, t)) is { State: var st } s && st == SubscriptionState.Canceled ? s : null);
        return await ToSubscriptionDtoAsync(after, t);
    }, "cancel", ct);

    public Task<SubscriptionDto> RestartAsync(string user, int id, CancellationToken ct) => RunAsync(async t =>
    {
        var sub = await OwnedSubscriptionAsync(user, id, t);
        if (sub.State != SubscriptionState.Canceled)
            throw BillingException.Conflict("Only a cancelled subscription can be restarted.");
        var after = await WriteAsync("restart", id.ToString(CultureInfo.InvariantCulture),
            async () => (await _client.SubscriptionStatus.ReactivateSubscription(new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                // A debt must survive cancel + restart; the period continues when it still can.
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true, Resume = true },
            }, NoRetry, t)).Subscription ?? throw new BillingException(502, "Maxio returned no subscription."),
            async () => (await ReadSubscriptionAsync(id, t)) is { State: var st } s && st != SubscriptionState.Canceled ? s : null);
        return await ToSubscriptionDtoAsync(after, t);
    }, "restart", ct);

    public Task<SubscriptionDto> SwitchPlanAsync(string user, int id, string? planHandle, CancellationToken ct) => RunAsync(async t =>
    {
        var sub = await OwnedSubscriptionAsync(user, id, t);
        var plan = await OfferedPlanByHandleAsync(planHandle, t);
        if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
            throw BillingException.Conflict("The subscription is already on this plan.");

        var target = plan.Handle;
        Func<Task<Subscription>> call;
        if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing)
        {
            call = async () => (await _client.SubscriptionProducts.MigrateSubscriptionProduct(new Req.SubscriptionProducts.MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = target, PreservePeriod = true } },
            }, cancellationToken: t)).Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
        }
        else if (sub.State == SubscriptionState.Canceled)
        {
            // Maxio migrates only active/trialing subscriptions: change the product on the cancelled
            // subscription, then reactivate it (balance preserved) so the shopper is really on the new plan.
            call = async () =>
            {
                await _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = target } },
                }, NoRetry, t);
                return (await _client.SubscriptionStatus.ReactivateSubscription(new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new ReactivateSubscriptionRequest { PreserveBalance = true, Resume = true },
                }, NoRetry, t)).Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
            };
        }
        else
        {
            call = async () => (await _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = target } },
            }, NoRetry, t)).Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
        }

        await WriteAsync("switch", id.ToString(CultureInfo.InvariantCulture), call,
            async () => (await ReadSubscriptionAsync(id, t)) is { } s && s.Product?.Handle == target && s.State != SubscriptionState.Canceled == (sub.State == SubscriptionState.Canceled ? true : s.State != SubscriptionState.Canceled) && (sub.State != SubscriptionState.Canceled || s.State != SubscriptionState.Canceled) ? s : null);

        var after = await ReadSubscriptionAsync(id, t);
        if (!string.Equals(after.Product?.Handle, target, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(502, "Maxio did not move the subscription to the new plan.");
        return await ToSubscriptionDtoAsync(after, t);
    }, "switch-plan", ct);

    // ------------------------------------------------------------------ usage

    public Task<UsageResponseDto> UsageForDayAsync(string user, int id, string? date, CancellationToken ct) => RunAsync(async t =>
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw BillingException.BadRequest("date is required as YYYY-MM-DD.");
        await OwnedSubscriptionAsync(user, id, t);

        var since = new DateTimeOffset(DateTime.SpecifyKind(day.Date, DateTimeKind.Utc));
        var until = since.AddDays(1); // until_date is taken as midnight, so use the next day
        var components = await _client.SubscriptionComponents.ListSubscriptionComponents(new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t);

        var result = new List<UsageComponentDto>();
        var anyTruncated = false;
        foreach (var c in components.Select(x => x.Component).Where(c => c?.ComponentId != null
                     && (c.Kind == ComponentKind.MeteredComponent || c.Kind == ComponentKind.PrepaidUsageComponent)))
        {
            decimal total = 0;
            var records = 0;
            var truncated = true;
            for (var page = 1; page <= MaxUsagePages; page++)
            {
                var usages = await _client.SubscriptionComponents.ListUsages(new Req.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = c!.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PageSize,
                }, cancellationToken: t);
                if (usages.Count == 0) { truncated = false; break; }
                foreach (var u in usages)
                {
                    records++;
                    total += ParseQuantity(u.Usage?.Quantity);
                }
            }
            anyTruncated |= truncated;
            result.Add(new UsageComponentDto(c!.ComponentId!.Value, c.Name, c.UnitName, total, records, truncated));
        }
        return new UsageResponseDto(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result.Sum(r => r.Quantity), result, anyTruncated);
    }, "usage", ct);

    private static decimal ParseQuantity(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        throw new BillingException(502, "Maxio returned a usage quantity that could not be read.");
    }

    // ------------------------------------------------------------------ staff: plans

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch)) sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }

    public Task<PlanDto> CreatePlanAsync(CreatePlanRequest request, CancellationToken ct) => RunAsync(async t =>
    {
        if (string.IsNullOrWhiteSpace(request.Name)) throw BillingException.BadRequest("name is required.");
        if (request.Price is null or <= 0) throw BillingException.BadRequest("price must be greater than zero.");
        if (decimal.Round(request.Price.Value, 2) != request.Price.Value) throw BillingException.BadRequest("price cannot have fractions of a cent.");
        if (string.IsNullOrWhiteSpace(request.Brand)) throw BillingException.BadRequest("brand is required.");
        var handle = Slug(request.Name);
        if (handle.Length == 0) throw BillingException.BadRequest("name must contain letters or digits.");

        // The brand must be one of the shop's catalog brands: checked before any Maxio call.
        var brand = (await _brands.ListAsync(t)).FirstOrDefault(b => string.Equals(b.Brand, request.Brand.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw BillingException.BadRequest($"'{request.Brand}' is not a brand in the catalog.");

        var families = await _client.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: t);
        var family = families.Select(f => f.ProductFamily).Where(f => f?.Id != null && f.ArchivedAt == null).OrderBy(f => f!.Id).FirstOrDefault();
        string familyId;
        if (family != null) familyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture);
        else familyId = await WriteAsync("create-family", "eshoponweb",
            async () => (await _client.ProductFamilies.CreateProductFamily(new Req.ProductFamilies.CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = "eShopOnWeb", Handle = "eshoponweb" } },
            }, cancellationToken: t)).ProductFamily?.Id?.ToString(CultureInfo.InvariantCulture) ?? throw new BillingException(502, "Maxio returned no product family."),
            async () => families is null ? null : (await _client.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: t))
                .Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == "eshoponweb")?.Id?.ToString(CultureInfo.InvariantCulture));

        var created = await WriteAsync("create-plan", handle,
            async () => (await _client.Products.CreateProduct(new Req.Products.CreateProductRequest
            {
                ProductFamilyId = familyId,
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = request.Name.Trim(),
                        Handle = handle,
                        Description = $"{request.Name.Trim()} by {brand.Brand}",
                        AccountingCode = brand.Brand,
                        PriceInCents = (long)(request.Price.Value * 100m),
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                    },
                },
            }, cancellationToken: t)).Product ?? throw new BillingException(502, "Maxio returned no product."),
            async () =>
            {
                try { return (await _client.Products.ReadProductByHandle(new Req.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t)).Product; }
                catch (ApiException<RawError> ex) when (IsNotFound(ex)) { return null; }
            });
        return ToPlan(created);
    }, "create-plan", ct);

    public Task<IReadOnlyList<CurrencyPriceDto>> AddCurrencyPriceAsync(int planId, CurrencyPriceRequest request, CancellationToken ct) => RunAsync<IReadOnlyList<CurrencyPriceDto>>(async t =>
    {
        if (string.IsNullOrWhiteSpace(request.Currency)) throw BillingException.BadRequest("currency is required.");
        if (request.Price is null or <= 0) throw BillingException.BadRequest("price must be greater than zero.");
        var currency = request.Currency.Trim().ToUpperInvariant();

        var site = (await _client.Sites.ReadSite(cancellationToken: t)).Site;
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw BillingException.Conflict($"{currency} is the site's own currency; its price is the plan price.");

        Product plan;
        try
        {
            plan = (await _client.Products.ReadProduct(new Req.Products.ReadProductRequest { ProductId = planId }, cancellationToken: t)).Product;
        }
        catch (ApiException<RawError> ex) when (IsNotFound(ex))
        {
            throw BillingException.NotFound("Plan not found.");
        }
        if (plan.ArchivedAt != null) throw BillingException.NotFound("Plan not found.");
        var pricePointId = plan.DefaultProductPricePointId ?? throw BillingException.Conflict("The plan has no default price point.");

        var point = (await _client.ProductPricePoints.ReadProductPricePoint(new Req.ProductPricePoints.ReadProductPricePointRequest
        {
            ProductId = planId,
            PricePointId = pricePointId,
        }, cancellationToken: t)).PricePoint;

        var items = new List<CreateProductCurrencyPrice>
        {
            new() { Currency = currency, Price = ToMinorUnits(request.Price.Value, "price"), Role = CurrencyPriceRole.Baseline },
        };
        if (point.TrialPriceInCents is > 0)
        {
            if (request.TrialPrice is null) throw BillingException.Unprocessable("The plan has a trial price: trialPrice is required too.");
            items.Add(new() { Currency = currency, Price = ToMinorUnits(request.TrialPrice.Value, "trialPrice"), Role = CurrencyPriceRole.Trial });
        }
        if (point.InitialChargeInCents is > 0)
        {
            if (request.InitialPrice is null) throw BillingException.Unprocessable("The plan has a setup fee: initialPrice is required too.");
            items.Add(new() { Currency = currency, Price = ToMinorUnits(request.InitialPrice.Value, "initialPrice"), Role = CurrencyPriceRole.Initial });
        }

        var created = await WriteAsync<IReadOnlyList<CurrencyPrice>>("currency-price", $"{pricePointId}|{currency}",
            async () => (await _client.ProductPricePoints.CreateProductCurrencyPrices(new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = pricePointId,
                Body = new CreateProductCurrencyPricesRequest { CurrencyPrices = items },
            }, cancellationToken: t)).CurrencyPrices,
            async () =>
            {
                var re = (await _client.ProductPricePoints.ReadProductPricePoint(new Req.ProductPricePoints.ReadProductPricePointRequest
                {
                    ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true,
                }, cancellationToken: t)).PricePoint;
                var landed = re.CurrencyPrices?.Where(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase)).ToList();
                return landed is { Count: > 0 } ? landed : (IReadOnlyList<CurrencyPrice>?)null;
            });
        return created.Select(c => new CurrencyPriceDto(c.Currency, c.Price, c.FormattedPrice, c.Role?.Value)).ToList();
    }, "currency-price", ct);

    private static int ToMinorUnits(decimal amount, string field)
    {
        var minor = amount * 100m;
        if (minor != decimal.Truncate(minor)) throw BillingException.BadRequest($"{field} cannot have fractions of a minor unit.");
        if (minor > int.MaxValue) throw BillingException.BadRequest($"{field} is too large.");
        return (int)minor;
    }

    // ------------------------------------------------------------------ staff: next billing date

    public Task<NextBillingDateResponse> SetNextBillingDateAsync(int id, string? date, CancellationToken ct) => RunAsync(async t =>
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw BillingException.BadRequest("date is required as YYYY-MM-DD.");
        if (day.Date <= DateTime.UtcNow.Date) throw BillingException.BadRequest("date must be in the future.");

        Subscription sub;
        try
        {
            sub = await ReadSubscriptionAsync(id, t);
        }
        catch (ApiException<RawError> ex) when (IsNotFound(ex))
        {
            throw BillingException.NotFound("Subscription not found.");
        }
        if (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Expired
            || sub.State == SubscriptionState.OnHold || sub.State == SubscriptionState.AwaitingSignup)
            throw BillingException.Conflict($"A subscription that is {sub.State?.Value} is not billed, so it has no next billing date.");

        // Noon avoids the date drifting across a day boundary.
        var when = new DateTimeOffset(DateTime.SpecifyKind(day.Date.AddHours(12), DateTimeKind.Utc));
        bool Landed(Subscription s) => s.CurrentPeriodEndsAt?.UtcDateTime.Date == day.Date || s.NextAssessmentAt?.UtcDateTime.Date == day.Date;

        var after = await WriteAsync("next-billing-date", $"{id}|{day:yyyy-MM-dd}",
            async () =>
            {
                await _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = when } },
                }, NoRetry, t);
                // The update does not echo the date: read it back.
                var re = await ReadSubscriptionAsync(id, t);
                return Landed(re) ? re : throw new BillingException(502, "Maxio did not apply the next billing date.");
            },
            async () => (await ReadSubscriptionAsync(id, t)) is { } s && Landed(s) ? s : null);
        return new NextBillingDateResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), after.CurrentPeriodEndsAt, after.NextAssessmentAt);
    }, "next-billing-date", ct);
}
