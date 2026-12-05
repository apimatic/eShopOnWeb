using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record BrandDto(int? Id, string? Name);
public record PlanDto(int Id, string Handle, string Name, string? Description, decimal MonthlyPrice, string? Currency, BrandDto? Brand);
public record PlanListDto(List<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int Id, string? PlanHandle, string? PlanName, string State, bool Paid, long BalanceInCents,
    string? NextBillingDate, DateTimeOffset? NextBillingAt, DateTimeOffset? CanceledAt, List<string>? Warnings = null);
public record UsageEntryDto(long? Id, DateTimeOffset? CreatedAt, decimal Quantity, string? Memo);
public record UsageComponentDto(int? ComponentId, string? Handle, string? Name, string? UnitName, decimal TotalQuantity, List<UsageEntryDto> Usages, bool Truncated);
public record UsageDto(string Date, List<UsageComponentDto> Components, bool Truncated);
public record CurrencyPriceDto(int PlanId, string Currency, decimal Price, string Action);

/// <summary>
/// All calls to Maxio (billing system of record). Scoped: one instance per HTTP request, sharing one 30 s budget.
/// </summary>
public class BillingService
{
    public const string FAMILY_PREFIX = "eshop-brand-";
    private const int MAX_PAGES = 25;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    private readonly MaxioAdvancedBillingClient _maxio;
    private readonly ClaimStore _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _log;
    private CancellationToken _ct;

    public BillingService(MaxioAdvancedBillingClient maxio, ClaimStore claims, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<BillingService> log)
    {
        _maxio = maxio;
        _claims = claims;
        _brands = brands;
        _users = users;
        _log = log;
    }

    /// <summary>Runs an operation with a total time budget and translation of every SDK failure.</summary>
    public async Task<T> RunAsync<T>(CancellationToken requestAborted, Func<Task<T>> op)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        _ct = cts.Token;
        try
        {
            return await op();
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new BillingException(503, "The billing system did not answer in time.");
        }
    }

    // ------------------------------------------------------------------ error translation

    private static BillingException FromStatus(HttpStatusCode status, string? detail, Exception inner)
    {
        var code = (int)status;
        var reason = string.IsNullOrWhiteSpace(detail) ? "no detail given" : Trim(detail!);
        return code switch
        {
            401 or 403 => new BillingException(502, "The billing system rejected this application's credentials.", inner),
            429 => new BillingException(503, "The billing system is busy; try again shortly.", inner),
            404 => new BillingException(404, $"Not found in the billing system: {reason}", inner),
            >= 400 and < 500 => new BillingException(code, $"The billing system refused the request: {reason}", inner),
            _ => new BillingException(502, "The billing system failed to process the request.", inner),
        };
    }

    private static string Trim(string s) => s.Length > 400 ? s[..400] : s;

    /// <summary>Wraps a call to an operation whose error is the raw error (Case B) and every transport failure.</summary>
    private async Task<T> Call<T>(Func<Task<T>> f)
    {
        try { return await f(); }
        catch (BillingException) { throw; }
        catch (ApiException<RawError> ex) { throw FromStatus(ex.StatusCode, SafeRaw(ex.Error), ex); }
        catch (ResponseDeserializationException ex)
        {
            _log.LogError(ex, "Maxio response could not be read");
            throw new BillingException(502, "The billing system returned a response that could not be processed.", ex);
        }
        catch (ApiException ex) { throw FromStatus(ex.StatusCode, null, ex); }
        catch (SdkTimeoutException ex) { throw new BillingException(503, "The billing system did not answer in time.", ex); }
        catch (SdkConnectionException ex) { throw new BillingException(503, "The billing system is unreachable.", ex); }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials missing or not applicable");
            throw new BillingException(502, "The billing system credentials are not usable.", ex);
        }
    }

    private static string? SafeRaw(RawError raw)
    {
        try { return raw.ReadAsString(); } catch { return null; }
    }

    /// <summary>Wraps a call to an operation with a typed error (Case A); <paramref name="describe"/> reads the typed body.</summary>
    private Task<T> CallA<T, TError>(Func<Task<T>> f, Func<TError, string?> describe) where TError : ApiError
        => Call(async () =>
        {
            try { return await f(); }
            catch (ApiException<TError> ex) { throw FromStatus(ex.StatusCode, describe(ex.Error) ?? SafeRawFrom(ex.Error), ex); }
        });

    private static string? SafeRawFrom(ApiError e) => e.TryGetRawError(out var raw) ? SafeRaw(raw) : null;

    private static string? Errs(ErrorListResponse1? b) => b == null ? null : string.Join("; ", b.Errors);
    private static string? Json(object? o) => o == null ? null : JsonSerializer.Serialize(o, o.GetType());

    private static bool IsNotFound(BillingException e) => e.StatusCode == 404;

    /// <summary>
    /// Settles a write whose connection failed: the write may have been applied, so re-read before answering.
    /// </summary>
    private async Task<T> Settle<T>(Func<Task<T>> write, Func<Task<T?>> reRead, string what) where T : class
    {
        try { return await write(); }
        catch (BillingException ex) when (ex.InnerException is SdkConnectionException)
        {
            try
            {
                var found = await reRead();
                if (found != null) return found;
            }
            catch (BillingException)
            {
                throw new BillingException(503, $"The outcome of {what} is unknown; check before retrying.", ex);
            }
            throw new BillingException(503, $"{what} was not applied; it is safe to retry.", ex);
        }
    }

    // ------------------------------------------------------------------ identity

    private async Task<Customer?> FindCustomer(string reference)
    {
        try
        {
            var r = await Call(() => _maxio.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: _ct));
            return r.Customer;
        }
        catch (BillingException ex) when (IsNotFound(ex)) { return null; }
    }

    private async Task<Customer> EnsureCustomer(string userName)
    {
        var existing = await FindCustomer(userName);
        if (existing?.Id != null) return existing;

        var user = await _users.FindByNameAsync(userName);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email))
            throw new BillingException(422, "Your account has no e-mail address, so a billing customer cannot be created.");
        var local = email.Split('@')[0];
        var first = string.IsNullOrWhiteSpace(local) ? "Shopper" : local;
        var created = await Settle(
            () => CallA<CustomerResponse, CreateCustomerError>(() => _maxio.Customers.CreateCustomer(
                new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = first, LastName = "Shopper", Email = email, Reference = userName }
                    }
                }, cancellationToken: _ct),
                e => e.TryGetCustomerErrorResponse1(out var b) ? Json(b) : null),
            async () => { var c = await FindCustomer(userName); return c == null ? null : new CustomerResponse { Customer = c }; },
            "creating your billing customer");
        return created.Customer ?? throw new BillingException(502, "The billing system returned no customer.");
    }

    private async Task<Subscription> OwnedSubscription(string userName, int subscriptionId)
    {
        var customer = await FindCustomer(userName);
        if (customer?.Id == null) throw new BillingException(404, "Subscription not found.");
        var list = await Call(() => _maxio.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customer.Id.Value }, cancellationToken: _ct));
        if (!list.Any(s => s.Subscription?.Id == subscriptionId))
            throw new BillingException(404, "Subscription not found.");
        return await ReadSubscription(subscriptionId);
    }

    private async Task<Subscription> ReadSubscription(int id)
    {
        var r = await Call(() => _maxio.Subscriptions.ReadSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: _ct));
        return r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
    }

    // ------------------------------------------------------------------ plans

    private static int? BrandIdOf(Product p)
    {
        var h = p.ProductFamily?.Handle;
        if (h != null && h.StartsWith(FAMILY_PREFIX, StringComparison.Ordinal) && int.TryParse(h[FAMILY_PREFIX.Length..], out var id)) return id;
        return null;
    }

    /// <summary>The plans the shop offers: every non-archived Maxio product (not components).</summary>
    private async Task<(List<Product> Plans, bool Truncated)> LoadPlans()
    {
        var plans = new List<Product>();
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var batch = await Call(() => _maxio.Products.ListProducts(
                new MaxioAdvancedBilling.Requests.Products.ListProductsRequest { Page = page, PerPage = 200 }, cancellationToken: _ct));
            plans.AddRange(batch.Select(b => b.Product).Where(p => p.ArchivedAt == null && !string.IsNullOrWhiteSpace(p.Handle) && p.Id != null));
            if (batch.Count < 200) return (plans, false);
        }
        return (plans, true);
    }

    private async Task<List<Product>> LoadPlansComplete()
    {
        var (plans, truncated) = await LoadPlans();
        if (truncated) throw new BillingException(503, "The plan catalog is too large to verify right now.");
        return plans;
    }

    private async Task<PlanDto> ToPlanDto(Product p, string? currency = null)
    {
        BrandDto? brand = null;
        var bid = BrandIdOf(p);
        if (bid != null)
        {
            var b = await _brands.GetByIdAsync(bid.Value, _ct);
            brand = new BrandDto(bid, b?.Brand ?? p.ProductFamily?.Name);
        }
        else if (p.ProductFamily != null) brand = new BrandDto(null, p.ProductFamily.Name);
        return new PlanDto(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", p.Description, (p.PriceInCents ?? 0) / 100m, currency, brand);
    }

    private async Task<string?> SiteCurrency()
    {
        var site = await Call(() => _maxio.Sites.ReadSite(cancellationToken: _ct));
        return site.Site?.Currency;
    }

    public async Task<PlanListDto> ListPlans()
    {
        var (plans, truncated) = await LoadPlans();
        var currency = await SiteCurrency();
        var dtos = new List<PlanDto>();
        foreach (var p in plans) dtos.Add(await ToPlanDto(p, currency));
        return new PlanListDto(dtos, truncated);
    }

    // ------------------------------------------------------------------ subscriptions

    private static bool Is(SubscriptionState? s, SubscriptionState other) => s != null && s.Equals(other);

    private SubscriptionDto ToDto(Subscription s, List<string>? warnings = null)
    {
        if (s.Id == null) throw new BillingException(502, "The billing system returned a subscription without an id.");
        if (s.BalanceInCents == null) throw new BillingException(502, "The billing system did not report the balance of this subscription.");
        return new SubscriptionDto(s.Id.Value, s.Product?.Handle, s.Product?.Name, s.State?.ToString() ?? "unknown",
            s.BalanceInCents.Value <= 0, s.BalanceInCents.Value,
            s.NextAssessmentAt?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), s.NextAssessmentAt, s.CanceledAt, warnings);
    }

    public async Task<SubscriptionDto> GetSubscription(string userName, int id) =>
        ToDto(await OwnedSubscription(userName, id));

    public async Task<SubscriptionDto> Subscribe(string userName, string? planHandle)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "'planHandle' is required.");
        var plans = await LoadPlansComplete();
        var plan = plans.FirstOrDefault(p => p.Handle == planHandle.Trim());
        if (plan == null) throw new BillingException(404, $"Plan '{planHandle}' is not offered.");

        var customer = await EnsureCustomer(userName);

        var existing = await Call(() => _maxio.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customer.Id!.Value }, cancellationToken: _ct));
        foreach (var e in existing)
        {
            var sub = e.Subscription;
            if (sub?.Product?.Handle == plan.Handle &&
                !Is(sub.State, SubscriptionState.Canceled) && !Is(sub.State, SubscriptionState.Expired) && !Is(sub.State, SubscriptionState.FailedToCreate))
                throw new BillingException(409, $"You already have a subscription to '{plan.Handle}' (id {sub.Id}).");
            if (sub?.Product?.Handle == plan.Handle && Is(sub.State, SubscriptionState.Canceled))
                throw new BillingException(409, $"Your subscription {sub.Id} to '{plan.Handle}' is cancelled; restart it instead.");
        }

        var claimKey = $"sub:{userName}:{plan.Handle}";
        if (!_claims.TryClaim(claimKey))
            throw new BillingException(409, "A subscription to this plan is already being created.");
        try
        {
            var site = await Call(() => _maxio.Sites.ReadSite(cancellationToken: _ct));
            var method = site.Site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            var reference = Guid.NewGuid().ToString("N");
            var created = await Settle(
                () => CallA<SubscriptionResponse, CreateSubscriptionError>(() => _maxio.Subscriptions.CreateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customer.Id,
                                PaymentCollectionMethod = method,
                                Reference = reference,
                            }
                        }
                    }, cancellationToken: _ct),
                    e => e.TryGetErrorListResponse1(out var b) ? Errs(b) : null),
                async () =>
                {
                    try
                    {
                        return await Call(() => _maxio.Subscriptions.FindSubscription(
                            new MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: _ct));
                    }
                    catch (BillingException ex) when (IsNotFound(ex)) { return null; }
                    catch (ApiException<FindSubscriptionError>) { return null; }
                },
                "creating the subscription");
            var id = created.Subscription?.Id ?? throw new BillingException(502, "The billing system returned no subscription.");
            _log.LogInformation("Subscription {Id} created for {User} on {Plan}", id, userName, plan.Handle);
            return ToDto(await ReadSubscription(id));
        }
        finally
        {
            _claims.Release(claimKey);
        }
    }

    private static BillingException WrongState(Subscription s, string action, string allowed) =>
        new(409, $"Cannot {action} a subscription that is '{s.State}'; allowed state: {allowed}.");

    public async Task<SubscriptionDto> Pause(string userName, int id)
    {
        var s = await OwnedSubscription(userName, id);
        if (Is(s.State, SubscriptionState.OnHold)) throw new BillingException(409, "The subscription is already paused.");
        if (!(Is(s.State, SubscriptionState.Active) || Is(s.State, SubscriptionState.Trialing) || Is(s.State, SubscriptionState.PastDue)
              || Is(s.State, SubscriptionState.SoftFailure)))
            throw WrongState(s, "pause", "active or trialing");
        if (s.NextAssessmentAt != null && s.NextAssessmentAt.Value - DateTimeOffset.UtcNow < TimeSpan.FromHours(24))
            throw new BillingException(409, "A subscription cannot be paused within 24 hours of its next billing date.");
        await Settle(
            () => CallA<SubscriptionResponse, PauseSubscriptionError>(() => _maxio.SubscriptionStatus.PauseSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: _ct),
                e => e.TryGetErrorListResponse1(out var b) ? Errs(b) : null),
            async () => Is((await ReadSubscription(id)).State, SubscriptionState.OnHold) ? new SubscriptionResponse() : null,
            "pausing the subscription");
        return ToDto(await ReadSubscription(id));
    }

    public async Task<SubscriptionDto> Resume(string userName, int id)
    {
        var s = await OwnedSubscription(userName, id);
        if (!Is(s.State, SubscriptionState.OnHold)) throw WrongState(s, "resume", "on_hold (paused)");
        await Settle(
            () => CallA<SubscriptionResponse, ResumeSubscriptionError>(() => _maxio.SubscriptionStatus.ResumeSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: _ct),
                e => e.TryGetErrorListResponse1(out var b) ? Errs(b) : null),
            async () => !Is((await ReadSubscription(id)).State, SubscriptionState.OnHold) ? new SubscriptionResponse() : null,
            "resuming the subscription");
        return ToDto(await ReadSubscription(id));
    }

    public async Task<SubscriptionDto> Cancel(string userName, int id)
    {
        var s = await OwnedSubscription(userName, id);
        if (Is(s.State, SubscriptionState.Canceled)) throw new BillingException(409, "The subscription is already cancelled.");
        if (Is(s.State, SubscriptionState.Expired) || Is(s.State, SubscriptionState.FailedToCreate))
            throw WrongState(s, "cancel", "a live state");
        try
        {
            await Settle(
                () => CallA<SubscriptionResponse, CancelSubscriptionError>(() => _maxio.SubscriptionStatus.CancelSubscription(
                    new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: _ct),
                    e => e.TryGetCancelSubscriptionErrorResponse(out var b) ? Json(b) : null),
                async () => Is((await ReadSubscription(id)).State, SubscriptionState.Canceled) ? new SubscriptionResponse() : null,
                "cancelling the subscription");
        }
        catch (BillingException ex) when (ex.StatusCode == 422)
        {
            // A resent DELETE can answer "already cancelled" although the first one worked: settle by reading back.
            if (!Is((await ReadSubscription(id)).State, SubscriptionState.Canceled)) throw;
        }
        return ToDto(await ReadSubscription(id));
    }

    public async Task<SubscriptionDto> Restart(string userName, int id)
    {
        var s = await OwnedSubscription(userName, id);
        if (!Is(s.State, SubscriptionState.Canceled)) throw WrongState(s, "restart", "canceled");
        try
        {
            await Settle(
                () => CallA<SubscriptionResponse, ReactivateSubscriptionError>(() => _maxio.SubscriptionStatus.ReactivateSubscription(
                    new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        // Without this the reactivation wipes an overdue balance and a shopper who owes money would read as paid.
                        Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
                    }, cancellationToken: _ct),
                    e => e.TryGetErrorListResponse1(out var b) ? Errs(b) : null),
                async () => !Is((await ReadSubscription(id)).State, SubscriptionState.Canceled) ? new SubscriptionResponse() : null,
                "restarting the subscription");
        }
        catch (BillingException ex) when (ex.StatusCode == 422)
        {
            if (Is((await ReadSubscription(id)).State, SubscriptionState.Canceled)) throw;
        }
        return ToDto(await ReadSubscription(id));
    }

    public async Task<SubscriptionDto> Switch(string userName, int id, string? planHandle)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "'planHandle' is required.");
        var s = await OwnedSubscription(userName, id);
        var plans = await LoadPlansComplete();
        var plan = plans.FirstOrDefault(p => p.Handle == planHandle.Trim());
        if (plan == null) throw new BillingException(404, $"Plan '{planHandle}' is not offered.");
        if (s.Product?.Handle == plan.Handle && s.NextProductId == null)
            throw new BillingException(409, "The subscription is already on that plan.");

        var warnings = new List<string>();
        if (s.Product?.ProductFamily?.Id != null && plan.ProductFamily?.Id != null && s.Product.ProductFamily.Id != plan.ProductFamily.Id)
            warnings.Add("The new plan belongs to another brand; components (including metered usage) and coupons of the old plan were not carried over.");

        var live = Is(s.State, SubscriptionState.Active) || Is(s.State, SubscriptionState.Trialing);
        Task<SubscriptionResponse> Write() => live
            ? CallA<SubscriptionResponse, MigrateSubscriptionProductError>(() => _maxio.SubscriptionProducts.MigrateSubscriptionProduct(
                new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle } },
                }, cancellationToken: _ct),
                e => e.TryGetErrorListResponse1(out var b) ? Errs(b) : null)
            : CallA<SubscriptionResponse, UpdateSubscriptionError>(() => _maxio.Subscriptions.UpdateSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } },
                }, cancellationToken: _ct),
                e => e.TryGetErrorListResponse1(out var b) ? Errs(b) : null);

        await Settle(Write,
            async () => (await ReadSubscription(id)).Product?.Handle == plan.Handle ? new SubscriptionResponse() : null,
            "switching the plan");

        var after = await ReadSubscription(id);
        if (after.Product?.Handle != plan.Handle)
            throw new BillingException(409, "The billing system did not move the subscription to the new plan right away.");
        return ToDto(after, warnings.Count > 0 ? warnings : null);
    }

    // ------------------------------------------------------------------ usage

    private static bool TryQty(Quantity1? q, out decimal value)
    {
        value = 0;
        if (q == null) return false;
        if (q.TryGetInt(out var i)) { value = i; return true; }
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) { value = d; return true; }
        return false;
    }

    public async Task<UsageDto> Usage(string userName, int id, string? date)
    {
        if (!DateOnly.TryParseExact(date ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "'date' is required and must be a real calendar date formatted YYYY-MM-DD.");
        await OwnedSubscription(userName, id);

        var comps = await Call(() => _maxio.SubscriptionComponents.ListSubscriptionComponents(
            new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: _ct));
        var metered = comps.Select(c => c.Component).Where(c => c != null && c.ComponentId != null &&
            (c.Kind != null && (c.Kind.Equals(ComponentKind.MeteredComponent) || c.Kind.Equals(ComponentKind.PrepaidUsageComponent)))).ToList();

        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var result = new List<UsageComponentDto>();
        var anyTruncated = false;
        foreach (var c in metered)
        {
            var entries = new List<UsageEntryDto>();
            var truncated = true;
            for (var page = 1; page <= MAX_PAGES; page++)
            {
                var batch = await Call(() => _maxio.SubscriptionComponents.ListUsages(
                    new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = c!.ComponentId!.Value,
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = 200,
                    }, cancellationToken: _ct));
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u.CreatedAt == null) continue;
                    // The usage's own offset is the site's offset: its calendar date is the site day.
                    if (DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                    TryQty(u.Quantity, out var q);
                    entries.Add(new UsageEntryDto(u.Id, u.CreatedAt, q, u.Memo));
                }
                if (batch.Count < 200) { truncated = false; break; }
            }
            anyTruncated |= truncated;
            result.Add(new UsageComponentDto(c!.ComponentId, c.ComponentHandle, c.Name, c.UnitName, entries.Sum(e => e.Quantity), entries, truncated));
        }
        return new UsageDto(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, anyTruncated);
    }

    // ------------------------------------------------------------------ staff

    private static string Slug(string name)
    {
        var s = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s.Length > 40 ? s[..40].Trim('-') : s;
    }

    private static long ToCents(decimal price, string field)
    {
        if (price < 0) throw new BillingException(400, $"'{field}' must not be negative.");
        var cents = price * 100m;
        if (cents != decimal.Truncate(cents)) throw new BillingException(400, $"'{field}' must have at most two decimals.");
        return (long)cents;
    }

    public async Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, string? brandName, int? brandId)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "'name' is required.");
        if (monthlyPrice == null) throw new BillingException(400, "'monthlyPrice' is required.");
        var cents = ToCents(monthlyPrice.Value, "monthlyPrice");
        if (brandId == null && string.IsNullOrWhiteSpace(brandName)) throw new BillingException(400, "'brand' (name) or 'brandId' is required.");

        var all = await _brands.ListAsync(_ct);
        CatalogBrand? brand = brandId != null
            ? all.FirstOrDefault(b => b.Id == brandId)
            : all.FirstOrDefault(b => string.Equals(b.Brand, brandName!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand == null)
            throw new BillingException(400, $"The brand is not in the shop's catalog. Known brands: {string.Join(", ", all.Select(b => b.Brand))}.");

        var familyHandle = $"{FAMILY_PREFIX}{brand.Id}";
        var productHandle = $"eshop-{brand.Id}-{Slug(name)}";
        if (productHandle.EndsWith('-') || Slug(name).Length == 0) throw new BillingException(400, "'name' must contain letters or digits.");

        var claimKey = $"plan:{productHandle}";
        if (!_claims.TryClaim(claimKey)) throw new BillingException(409, "This plan is already being created.");
        try
        {
            var existing = await FindProduct(productHandle);
            if (existing != null) throw new BillingException(409, $"A plan with handle '{productHandle}' already exists.");

            var families = await Call(() => _maxio.ProductFamilies.ListProductFamilies(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: _ct));
            var family = families.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == familyHandle);
            if (family?.Id == null)
            {
                var created = await Settle(
                    () => CallA<ProductFamilyResponse, CreateProductFamilyError>(() => _maxio.ProductFamilies.CreateProductFamily(
                        new MaxioAdvancedBilling.Requests.ProductFamilies.CreateProductFamilyOperationRequest
                        {
                            Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = familyHandle } }
                        }, cancellationToken: _ct),
                        e => e.TryGetErrorListResponse1(out var b) ? Errs(b) : null),
                    async () =>
                    {
                        var l = await Call(() => _maxio.ProductFamilies.ListProductFamilies(
                            new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: _ct));
                        var f = l.FirstOrDefault(x => x.ProductFamily?.Handle == familyHandle);
                        return f;
                    },
                    "creating the brand's product family");
                family = created.ProductFamily;
            }
            if (family?.Id == null) throw new BillingException(502, "The billing system returned no product family.");

            var product = await Settle(
                () => CallA<ProductResponse, CreateProductError>(() => _maxio.Products.CreateProduct(
                    new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
                    {
                        ProductFamilyId = family.Id.Value.ToString(CultureInfo.InvariantCulture),
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = name.Trim(),
                                Description = name.Trim(),
                                PriceInCents = cents,
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                                Handle = productHandle,
                                RequireCreditCard = false,
                            }
                        }
                    }, cancellationToken: _ct),
                    e => e.TryGetErrorListResponse1(out var b) ? Errs(b) : null),
                async () => { var p = await FindProduct(productHandle); return p == null ? null : new ProductResponse { Product = p }; },
                "creating the plan");
            var p = product.Product ?? throw new BillingException(502, "The billing system returned no product.");
            _log.LogInformation("Plan {Handle} created in brand {Brand}", p.Handle, brand.Brand);
            return await ToPlanDto(p, await SiteCurrency());
        }
        finally
        {
            _claims.Release(claimKey);
        }
    }

    private async Task<Product?> FindProduct(string handle)
    {
        try
        {
            var r = await Call(() => _maxio.Products.ReadProductByHandle(
                new MaxioAdvancedBilling.Requests.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: _ct));
            return r.Product;
        }
        catch (BillingException ex) when (IsNotFound(ex)) { return null; }
    }

    public async Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currency, decimal? price)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "'currency' is required.");
        if (price == null) throw new BillingException(400, "'price' is required.");
        if (price < 0) throw new BillingException(400, "'price' must not be negative.");
        var code = currency.Trim().ToUpperInvariant();

        var plans = await LoadPlansComplete();
        var plan = plans.FirstOrDefault(p => p.Id == planId);
        if (plan?.DefaultProductPricePointId == null) throw new BillingException(404, $"Plan {planId} not found.");

        var site = (await Call(() => _maxio.Sites.ReadSite(cancellationToken: _ct))).Site;
        var allowed = site?.NonPrimaryCurrencies ?? new List<string>();
        if (string.Equals(site?.Currency, code, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(400, $"{code} is the site's primary currency; the plan's own price is already in it.");
        if (!allowed.Any(c => string.Equals(c, code, StringComparison.OrdinalIgnoreCase)))
            throw new BillingException(400, $"{code} is not a currency enabled on the billing site. Enabled: {string.Join(", ", allowed)}.");

        var claimKey = $"cur:{planId}:{code}";
        if (!_claims.TryClaim(claimKey)) throw new BillingException(409, "A price for this plan and currency is already being set.");
        try
        {
            async Task<ProductPricePoint> LoadPricePoint()
            {
                for (var page = 1; page <= 10; page++)
                {
                    var r = await Call(() => _maxio.ProductPricePoints.ListProductPricePoints(
                        new MaxioAdvancedBilling.Requests.ProductPricePoints.ListProductPricePointsRequest
                        {
                            ProductId = planId,
                            CurrencyPrices = true,
                            Page = page,
                            PerPage = 200,
                        }, cancellationToken: _ct));
                    var list = r.PricePoints;
                    var pp = list.FirstOrDefault(x => x.Id == plan.DefaultProductPricePointId);
                    if (pp != null) return pp;
                    if (list.Count < 200) break;
                }
                throw new BillingException(502, "The plan's default price point could not be found.");
            }

            var pricePoint = await LoadPricePoint();
            if ((pricePoint.TrialPriceInCents ?? 0) > 0 || (pricePoint.InitialChargeInCents ?? 0) > 0)
                throw new BillingException(422, "The plan's price point has trial or setup prices, which this endpoint cannot price in another currency.");
            if (pricePoint.UseSiteExchangeRate == true)
                throw new BillingException(422, "The plan's price point uses the site exchange rate; explicit currency prices are not allowed on it.");

            var ppId = pricePoint.Id ?? plan.DefaultProductPricePointId.Value;
            var existing = pricePoint.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase)
                                                                          && (c.Role == null || c.Role.Equals(CurrencyPriceRole.Baseline)));
            async Task<CurrencyPrice?> Verify()
            {
                var pp = await LoadPricePoint();
                var c = pp.CurrencyPrices?.FirstOrDefault(x => string.Equals(x.Currency, code, StringComparison.OrdinalIgnoreCase)
                                                               && (x.Role == null || x.Role.Equals(CurrencyPriceRole.Baseline)));
                return c != null && c.Price != null && (decimal)c.Price.Value == price.Value ? c : null;
            }

            string action;
            if (existing?.Id == null)
            {
                var rounded = (int)Math.Round(price.Value, MidpointRounding.AwayFromZero);
                var created = await CallA<CurrencyPricesResponse, CreateProductCurrencyPricesError>(() => _maxio.ProductPricePoints.CreateProductCurrencyPrices(
                    new MaxioAdvancedBilling.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = ppId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = new List<CreateProductCurrencyPrice>
                            {
                                new() { Currency = code, Price = rounded, Role = CurrencyPriceRole.Baseline }
                            }
                        }
                    }, cancellationToken: _ct),
                    e => e.TryGetErrorArrayMapResponse1(out var b) ? Json(b) : null);
                action = "created";
                if ((decimal)rounded != price.Value)
                {
                    var newId = created.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase))?.Id;
                    if (newId == null) throw new BillingException(502, "The billing system returned no currency price id.");
                    await UpdatePrice(ppId, newId.Value, price.Value);
                }
            }
            else
            {
                await UpdatePrice(ppId, existing.Id.Value, price.Value);
                action = "updated";
            }
            if (await Verify() == null)
                throw new BillingException(502, "The billing system did not report the requested currency price after the change.");
            return new CurrencyPriceDto(planId, code, price.Value, action);
        }
        finally
        {
            _claims.Release(claimKey);
        }
    }

    private Task UpdatePrice(int pricePointId, int currencyPriceId, decimal price) =>
        CallA<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(() => _maxio.ProductPricePoints.UpdateProductCurrencyPrices(
            new MaxioAdvancedBilling.Requests.ProductPricePoints.UpdateProductCurrencyPricesRequest
            {
                ProductPricePointId = pricePointId,
                Body = new UpdateCurrencyPricesRequest
                {
                    CurrencyPrices = new List<UpdateCurrencyPrice> { new() { Id = currencyPriceId, Price = (double)price } }
                }
            }, cancellationToken: _ct),
            e => e.TryGetErrorArrayMapResponse1(out var b) ? Json(b) : null);

    public async Task<SubscriptionDto> SetNextBillingDate(int id, string? date)
    {
        if (!DateOnly.TryParseExact(date ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "'date' is required and must be a real calendar date formatted YYYY-MM-DD.");
        var s = await ReadSubscription(id);
        if (!(Is(s.State, SubscriptionState.Active) || Is(s.State, SubscriptionState.Trialing)))
            throw WrongState(s, "change the next billing date of", "active or trialing");
        var offset = s.NextAssessmentAt?.Offset ?? TimeSpan.Zero;
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
        if (day <= today) throw new BillingException(400, "The next billing date must be in the future.");
        var target = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);

        await Call(() => CallA<SubscriptionResponse, UpdateSubscriptionError>(() => _maxio.Subscriptions.UpdateSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } },
            }, cancellationToken: _ct),
            e => e.TryGetErrorListResponse1(out var b) ? Errs(b) : null));
        var after = await ReadSubscription(id);
        if (after.NextAssessmentAt == null || DateOnly.FromDateTime(after.NextAssessmentAt.Value.DateTime) != day)
            throw new BillingException(502, "The billing system did not apply the requested next billing date.");
        _log.LogInformation("Next billing date of subscription {Id} set to {Date}", id, day);
        return ToDto(after);
    }
}
