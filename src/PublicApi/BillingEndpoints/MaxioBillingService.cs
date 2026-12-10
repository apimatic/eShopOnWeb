using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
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
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>A refusal the app answers with a 4xx/5xx status and a reason.</summary>
public sealed class BillingException : Exception
{
    public int Status { get; }
    public BillingException(int status, string message, Exception? inner = null) : base(message, inner) => Status = status;
}

/// <summary>
/// All billing logic. Maxio is the system of record: the only thing kept locally is the short-lived claim row
/// used to stop a duplicate write reaching Maxio. A subscription belongs to the caller when its Maxio customer
/// `reference` equals the caller's JWT name claim.
/// </summary>
public sealed partial class MaxioBillingService
{
    private const int PAGE_SIZE = 200;
    private const string BRAND_PREFIX = "brand-";
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IAppLogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, CatalogContext db,
        UserManager<ApplicationUser> users, IAppLogger<MaxioBillingService> logger)
    {
        _client = client;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // ------------------------------------------------------------------ plumbing

    public static string CallerName(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name ?? string.Empty;

    /// <summary>One boundary: every refusal / provider failure becomes a 4xx/5xx result with a reason.</summary>
    public async Task<IResult> Run(Func<CancellationToken, Task<IResult>> action, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await action(cts.Token);
        }
        catch (BillingException ex)
        {
            return Problem(ex.Status, ex.Message);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            return Problem(504, "Billing system did not answer in time.");
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning($"Maxio timeout: {ex.Message}");
            return Problem(504, "Billing system did not answer in time.");
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning($"Maxio unreachable: {ex.Message}");
            return Problem(503, "Billing system is unreachable.");
        }
        catch (AuthSchemeException)
        {
            return Problem(502, "Billing system credentials are not usable.");
        }
        catch (ApiException ex)
        {
            _logger.LogWarning($"Maxio answered {(int)ex.StatusCode}: {ex.Message}");
            return Problem(MapProviderStatus(ex.StatusCode), $"Billing system refused the request (HTTP {(int)ex.StatusCode}).");
        }
    }

    private static IResult Problem(int status, string message) =>
        Results.Json(new BlazorShared.Models.ErrorDetails { StatusCode = status, Message = message }, statusCode: status);

    private static int MapProviderStatus(HttpStatusCode status) => (int)status switch
    {
        401 or 403 => 502,
        429 => 503,
        >= 400 and < 500 => (int)status,
        _ => 502
    };

    private static BillingException Rejected(HttpStatusCode status, IEnumerable<string>? errors)
    {
        var list = errors?.Where(e => !string.IsNullOrWhiteSpace(e)).Distinct().ToList();
        var message = list is { Count: > 0 } ? string.Join("; ", list) : $"Billing system refused the request (HTTP {(int)status}).";
        return new BillingException(MapProviderStatus(status), message);
    }

    /// <summary>Case-A writes: turn Maxio's error body into a reason.</summary>
    private static async Task<T> Typed<T, TError>(Func<Task<T>> call, Func<TError, IEnumerable<string>?> describe)
        where TError : ApiError
    {
        try { return await call(); }
        catch (ApiException<TError> ex) { throw Rejected(ex.StatusCode, describe(ex.Error)); }
    }

    /// <summary>
    /// Unknown outcome: when the connection fails (or a 2xx body is unreadable) the write may have landed.
    /// Re-read once; if the intended result is there return it, otherwise answer 502 saying the outcome is unknown.
    /// </summary>
    private async Task<T> Settle<T>(Func<Task<T>> write, Func<Task<T?>> reread, string what) where T : class
    {
        try
        {
            return await write();
        }
        catch (Exception ex) when (ex is SdkConnectionException
            || (ex is ResponseDeserializationException rde && (int)rde.StatusCode is >= 200 and < 300))
        {
            _logger.LogWarning($"Maxio write '{what}' has an unknown outcome: {ex.GetType().Name}");
            T? found = null;
            try { found = await reread(); } catch (Exception) { /* still unknown */ }
            if (found != null) return found;
            throw new BillingException(502, $"The outcome of '{what}' is unknown; please check before retrying.", ex);
        }
    }

    // ------------------------------------------------------------------ claims

    private async Task<bool> TryClaim(string key)
    {
        try
        {
            _db.MaxioClaims.Add(new MaxioClaim(key));
            await _db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException || ex is InvalidOperationException || ex is ArgumentException)
        {
            foreach (var e in _db.ChangeTracker.Entries<MaxioClaim>().Where(e => e.State == EntityState.Added).ToList())
                e.State = EntityState.Detached;
            return false;
        }
    }

    private async Task Release(string key)
    {
        var row = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.ClaimKey == key);
        if (row != null)
        {
            _db.MaxioClaims.Remove(row);
            await _db.SaveChangesAsync();
        }
    }

    private async Task<string> Claim(string key)
    {
        if (!await TryClaim(key))
            throw new BillingException(409, "An identical request is already in progress.");
        return key;
    }

    // ------------------------------------------------------------------ reads

    private static async Task<T?> Read<T>(Func<Task<T>> call) where T : class
    {
        try { return await call(); }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<Subscription?> ReadSub(int id, CancellationToken ct) =>
        (await Read(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)))?.Subscription;

    private async Task<Subscription> LoadOwned(int subscriptionId, string caller, CancellationToken ct)
    {
        var s = await ReadSub(subscriptionId, ct);
        if (s?.Customer?.Reference == null || !string.Equals(s.Customer.Reference, caller, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(404, "Subscription not found.");
        return s;
    }

    private static bool Is(SubscriptionState? state, SubscriptionState expected) => state != null && state == expected;
    private static bool Live(SubscriptionState? s) => Is(s, SubscriptionState.Active) || Is(s, SubscriptionState.Trialing);

    private async Task<List<Product>> OfferedPlans(CancellationToken ct, bool failIfTruncated)
    {
        var all = new List<Product>();
        for (var page = 1; ; page++)
        {
            if (page > 50)
            {
                if (failIfTruncated) throw new BillingException(502, "Plan catalog is too large to read completely.");
                break;
            }
            var items = await _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PAGE_SIZE }, cancellationToken: ct);
            all.AddRange(items.Select(i => i.Product));
            if (items.Count < PAGE_SIZE) break;
        }
        return all.Where(p => p.ArchivedAt == null && p.ProductFamily?.ArchivedAt == null && !string.IsNullOrEmpty(p.Handle)).ToList();
    }

    private async Task<Product> OfferedPlanByHandle(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var plans = await OfferedPlans(ct, true);
        return plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal))
            ?? throw new BillingException(422, "Unknown or unavailable plan.");
    }

    private static PlanDto ToDto(Product p) => new(
        p.Id ?? 0, p.Handle ?? "", p.Name ?? "", p.Description, (p.PriceInCents ?? 0) / 100m,
        p.Interval, p.IntervalUnit?.Value,
        p.ProductFamily?.Handle != null && p.ProductFamily.Handle.StartsWith(BRAND_PREFIX, StringComparison.Ordinal) ? p.ProductFamily.Name : null);

    // ------------------------------------------------------------------ 1. plans

    public async Task<IResult> ListPlans(CancellationToken ct)
    {
        var plans = await OfferedPlans(ct, false);
        return Results.Ok(new PlansResponse(plans.Select(ToDto).ToList()));
    }

    // ------------------------------------------------------------------ 2. subscribe

    public async Task<IResult> Subscribe(string caller, string? planHandle, CancellationToken ct)
    {
        var plan = await OfferedPlanByHandle(planHandle, ct);

        var site = await _client.Sites.ReadSite(cancellationToken: ct);
        // no card details are collected: bill by invoice/remittance instead of a stored card
        var method = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var customerId = await EnsureCustomer(caller, ct);

        var key = await Claim($"subscribe:{caller}:{plan.Handle}");
        try
        {
            var existing = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
            if (existing.Any(e => e.Subscription?.Product?.Handle == plan.Handle
                && !Is(e.Subscription.State, SubscriptionState.Canceled) && !Is(e.Subscription.State, SubscriptionState.Expired)))
                throw new BillingException(409, "You already have a live subscription to this plan.");

            var reference = Guid.NewGuid().ToString("N");
            var created = await Settle(
                () => Typed<SubscriptionResponse, CreateSubscriptionError>(
                    () => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = method,
                                Reference = reference
                            }
                        }
                    }, cancellationToken: ct),
                    e => e.TryGetErrorListResponse1(out var b) ? b.Errors : null),
                () => Find(reference, ct),
                "create subscription");
            _logger.LogInformation($"Maxio subscription {created.Subscription?.Id} created for {caller} on {plan.Handle}");
            return Results.Json(await ToSubscriptionDto(created.Subscription!, ct), statusCode: 201);
        }
        finally
        {
            await Release(key);
        }
    }

    private async Task<SubscriptionResponse?> Find(string reference, CancellationToken ct)
    {
        try { return await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct); }
        catch (ApiException<FindSubscriptionError>) { return null; }
    }

    private Task<CustomerResponse?> FindCustomer(string caller, CancellationToken ct) =>
        Read(() => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = caller }, cancellationToken: ct));

    private async Task<int> EnsureCustomer(string caller, CancellationToken ct)
    {
        var found = await FindCustomer(caller, ct);
        if (found?.Customer.Id is int existing) return existing;

        var user = await _users.FindByNameAsync(caller);
        var email = user?.Email ?? (caller.Contains('@') ? caller : null);
        if (string.IsNullOrWhiteSpace(email)) throw new BillingException(422, "Your account has no e-mail address; one is needed to subscribe.");

        var key = await Claim($"customer:{caller}");
        try
        {
            found = await FindCustomer(caller, ct);
            if (found?.Customer.Id is int again) return again;

            var created = await Settle(
                () => Typed<CustomerResponse, CreateCustomerError>(
                    () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = email.Split('@')[0],
                                LastName = "Shopper",
                                Email = email,
                                Reference = caller
                            }
                        }
                    }, cancellationToken: ct),
                    e => e.TryGetCustomerErrorResponse1(out _) ? new[] { "The customer record was rejected by the billing system." } : null),
                () => FindCustomer(caller, ct),
                "create customer");
            return created.Customer.Id ?? throw new BillingException(502, "Billing system did not return a customer id.");
        }
        finally
        {
            await Release(key);
        }
    }

    // ------------------------------------------------------------------ 3. read one

    private async Task<SubscriptionDto> ToSubscriptionDto(Subscription s, CancellationToken ct)
    {
        // paid = nothing owed: balance 0, no dunning state, no open invoice with an amount due.
        var owes = s.BalanceInCents is > 0
            || Is(s.State, SubscriptionState.PastDue) || Is(s.State, SubscriptionState.Unpaid)
            || Is(s.State, SubscriptionState.Suspended) || Is(s.State, SubscriptionState.SoftFailure);
        if (!owes && s.Id is int id)
        {
            for (var page = 1; !owes; page++)
            {
                if (page > 20) throw new BillingException(502, "Could not determine whether the subscription is paid.");
                var invoices = await _client.Invoices.ListInvoices(new ListInvoicesRequest
                {
                    SubscriptionId = id,
                    Status = InvoiceStatus.Open,
                    Page = page,
                    PerPage = PAGE_SIZE
                }, cancellationToken: ct);
                owes = invoices.Invoices.Any(i => decimal.TryParse(i.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0);
                if (invoices.Invoices.Count < PAGE_SIZE) break;
            }
        }
        return new SubscriptionDto(
            s.Id ?? 0, s.State?.Value ?? "", s.Product?.Handle, s.Product?.Name,
            (s.BalanceInCents ?? 0) / 100m, s.NextAssessmentAt, !owes);
    }

    public async Task<IResult> GetSubscription(string caller, int id, CancellationToken ct) =>
        Results.Ok(await ToSubscriptionDto(await LoadOwned(id, caller, ct), ct));

    // ------------------------------------------------------------------ 4/5. status changes

    public async Task<IResult> Pause(string caller, int id, CancellationToken ct)
    {
        var s = await LoadOwned(id, caller, ct);
        if (!Live(s.State)) throw new BillingException(409, $"A subscription in state '{s.State?.Value}' cannot be paused.");
        var r = await Settle(
            () => Typed<SubscriptionResponse, PauseSubscriptionError>(
                () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var b) ? b.Errors : null),
            async () => { var n = await ReadSub(id, ct); return Is(n?.State, SubscriptionState.OnHold) ? new SubscriptionResponse { Subscription = n } : null; },
            "pause subscription");
        return Results.Ok(await ToSubscriptionDto(r.Subscription!, ct));
    }

    public async Task<IResult> Resume(string caller, int id, CancellationToken ct)
    {
        var s = await LoadOwned(id, caller, ct);
        if (!Is(s.State, SubscriptionState.OnHold)) throw new BillingException(409, $"A subscription in state '{s.State?.Value}' is not paused.");
        var r = await Settle(
            () => Typed<SubscriptionResponse, ResumeSubscriptionError>(
                () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var b) ? b.Errors : null),
            async () => { var n = await ReadSub(id, ct); return n != null && !Is(n.State, SubscriptionState.OnHold) ? new SubscriptionResponse { Subscription = n } : null; },
            "resume subscription");
        return Results.Ok(await ToSubscriptionDto(r.Subscription!, ct));
    }

    public async Task<IResult> Cancel(string caller, int id, CancellationToken ct)
    {
        var s = await LoadOwned(id, caller, ct);
        if (Is(s.State, SubscriptionState.Canceled) || Is(s.State, SubscriptionState.Expired))
            throw new BillingException(409, "The subscription is already cancelled.");
        var r = await CancelCore(id, ct);
        return Results.Ok(await ToSubscriptionDto(r.Subscription!, ct));
    }

    private Task<SubscriptionResponse> CancelCore(int id, CancellationToken ct) =>
        Settle(
            () => Typed<SubscriptionResponse, CancelSubscriptionError>(
                () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
                e => e.TryGetCancelSubscriptionErrorResponse(out _) ? new[] { "The subscription could not be cancelled." } : null),
            async () => { var n = await ReadSub(id, ct); return Is(n?.State, SubscriptionState.Canceled) ? new SubscriptionResponse { Subscription = n } : null; },
            "cancel subscription");

    private Task<SubscriptionResponse> ReactivateCore(int id, CancellationToken ct) =>
        Settle(
            () => Typed<SubscriptionResponse, ReactivateSubscriptionError>(
                () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var b) ? b.Errors : null),
            async () => { var n = await ReadSub(id, ct); return n != null && !Is(n.State, SubscriptionState.Canceled) ? new SubscriptionResponse { Subscription = n } : null; },
            "restart subscription");

    public async Task<IResult> Restart(string caller, int id, CancellationToken ct)
    {
        var s = await LoadOwned(id, caller, ct);
        if (!Is(s.State, SubscriptionState.Canceled)) throw new BillingException(409, "Only a cancelled subscription can be restarted.");
        var r = await ReactivateCore(id, ct);
        return Results.Ok(await ToSubscriptionDto(r.Subscription!, ct));
    }

    // ------------------------------------------------------------------ 6. switch

    public async Task<IResult> Switch(string caller, int id, string? planHandle, CancellationToken ct)
    {
        var s = await LoadOwned(id, caller, ct);
        var plan = await OfferedPlanByHandle(planHandle, ct);
        if (s.Product?.Handle == plan.Handle) throw new BillingException(409, "The subscription is already on that plan.");

        var wasCanceled = Is(s.State, SubscriptionState.Canceled);
        if (!wasCanceled && !Live(s.State))
            throw new BillingException(409, $"A subscription in state '{s.State?.Value}' cannot be switched.");

        if (wasCanceled) await ReactivateCore(id, ct);
        try
        {
            var r = await Settle(
                () => Typed<SubscriptionResponse, MigrateSubscriptionProductError>(
                    () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                        }
                    }, cancellationToken: ct),
                    e => e.TryGetErrorListResponse1(out var b) ? b.Errors : null),
                async () => { var n = await ReadSub(id, ct); return n?.Product?.Handle == plan.Handle ? new SubscriptionResponse { Subscription = n } : null; },
                "switch plan");
            return Results.Ok(await ToSubscriptionDto(r.Subscription!, ct));
        }
        catch (Exception) when (wasCanceled)
        {
            // put the subscription back to the cancelled state it was in
            try { await CancelCore(id, CancellationToken.None); }
            catch (Exception ex) { _logger.LogWarning($"Could not restore cancelled state of subscription {id}: {ex.GetType().Name}"); }
            throw;
        }
    }

    // ------------------------------------------------------------------ 7. usage

    public async Task<IResult> Usage(string caller, int id, string? date, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be given as YYYY-MM-DD.");
        await LoadOwned(id, caller, ct);

        var comps = await _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct);
        var result = new List<ComponentUsageDto>();
        foreach (var c in comps.Select(c => c.Component).Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent))
        {
            decimal total = 0;
            var truncated = false;
            for (var page = 1; ; page++)
            {
                if (page > 50) { truncated = true; break; }
                var usages = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(c!.ComponentId!.Value),
                    SinceDate = new DateTimeOffset(day, TimeSpan.Zero),
                    UntilDate = new DateTimeOffset(day.AddDays(1), TimeSpan.Zero),
                    Page = page,
                    PerPage = PAGE_SIZE
                }, cancellationToken: ct);
                foreach (var u in usages.Select(x => x.Usage))
                {
                    // keep only usage recorded on the requested calendar day (the usage's own offset = site offset)
                    if (u.CreatedAt is not { } at || at.Date != day.Date) continue;
                    total += QuantityOf(u.Quantity);
                }
                if (usages.Count < PAGE_SIZE) break;
            }
            result.Add(new ComponentUsageDto(c!.ComponentId!.Value, c.Name, c.UnitName, total, truncated));
        }
        return Results.Ok(new UsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, result.Sum(r => r.Quantity)));
    }

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ------------------------------------------------------------------ 10. next billing date

    public async Task<IResult> SetNextBillingDate(int id, string? date, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be given as YYYY-MM-DD.");
        var s = await ReadSub(id, ct) ?? throw new BillingException(404, "Subscription not found.");
        if (!Live(s.State)) throw new BillingException(409, $"A subscription in state '{s.State?.Value}' is not billed on a date.");

        var offset = s.NextAssessmentAt?.Offset ?? TimeSpan.Zero;
        var today = DateTimeOffset.UtcNow.ToOffset(offset).Date;
        if (day.Date <= today) throw new BillingException(400, "The next billing date must be in the future.");

        var target = new DateTimeOffset(day.Date.AddHours(12), offset);
        var r = await Settle(
            () => Typed<SubscriptionResponse, UpdateSubscriptionError>(
                () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var b) ? b.Errors : null),
            async () => { var n = await ReadSub(id, ct); return n?.NextAssessmentAt?.Date == day.Date ? new SubscriptionResponse { Subscription = n } : null; },
            "set next billing date");

        var verified = await ReadSub(id, ct);
        var effective = verified?.NextAssessmentAt ?? r.Subscription?.NextAssessmentAt;
        if (effective?.Date != day.Date)
            throw new BillingException(502, "Billing system did not apply the requested next billing date.");
        return Results.Ok(new NextBillingDto(id, effective.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), effective.Value));
    }
}

// ---- response / request shapes
public record PlanDto(int PlanId, string Handle, string Name, string? Description, decimal Price, int? Interval, string? IntervalUnit, string? Brand);
public record PlansResponse(List<PlanDto> Plans);
public record SubscriptionDto(int SubscriptionId, string State, string? PlanHandle, string? PlanName, decimal Balance, DateTimeOffset? NextBillingAt, bool Paid);
public record ComponentUsageDto(int ComponentId, string? Name, string? UnitName, decimal Quantity, bool Truncated);
public record UsageResponse(int SubscriptionId, string Date, List<ComponentUsageDto> Components, decimal TotalQuantity);
public record CurrencyPriceDto(int PlanId, string Currency, decimal? Price, string? FormattedPrice);
public record NextBillingDto(int SubscriptionId, string Date, DateTimeOffset NextBillingAt);
public class SubscribeRequest { public string? PlanHandle { get; set; } }
public class CreatePlanRequest { public string? Name { get; set; } public decimal? MonthlyPrice { get; set; } public string? Brand { get; set; } public int? BrandId { get; set; } public string? Description { get; set; } }
public class CurrencyPriceRequest { public string? Currency { get; set; } public decimal? Price { get; set; } }
public class NextBillingDateRequest { public string? Date { get; set; } }
