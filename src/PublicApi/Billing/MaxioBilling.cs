using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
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
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Everything the billing endpoints do against Maxio (the billing system of record).
/// Every public method owns one total time budget shared by all the SDK calls it makes (remedies included).
/// </summary>
public class MaxioBilling
{
    /// <summary>Total budget of one request: 3 attempts x 12 s per attempt plus backoff, with margin.</summary>
    public static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(55);

    private const int PAGE_SIZE = 200;
    private const int MAX_PAGES = 25;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _claims;
    private readonly ILogger<MaxioBilling> _logger;

    public MaxioBilling(MaxioAdvancedBillingClient client, CatalogContext claims, ILogger<MaxioBilling> logger)
    {
        _client = client;
        _claims = claims;
        _logger = logger;
    }

    // ------------------------------------------------------------------ failures

    /// <summary>Maxio answered with a 4xx: it refused this call.</summary>
    private sealed class MaxioRefused : Exception
    {
        public int Status { get; }
        public MaxioRefused(int status, string message, Exception inner) : base(message, inner) { Status = status; }
    }

    /// <summary>No usable answer (transport failure, timeout, 5xx, unreadable body): a write may or may not have landed.</summary>
    private sealed class MaxioUnreachable : Exception
    {
        public int Status { get; }
        public MaxioUnreachable(int status, string message, Exception inner) : base(message, inner) { Status = status; }
    }

    private static CancellationTokenSource Budget(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(RequestBudget);
        return cts;
    }

    private static string Clip(string? text) =>
        string.IsNullOrWhiteSpace(text) ? string.Empty : (text.Length > 300 ? text[..300] : text);

    private static string Join(IEnumerable<string>? errors) => Clip(string.Join(" ", errors ?? Array.Empty<string>()));

    /// <summary>One shared ladder for every SDK call: specific to general, no SDK type reaches a caller.</summary>
    private async Task<T> Send<T, TError>(string operation, Func<Task<T>> call, Func<TError, string?> describe) where TError : class
    {
        try
        {
            return await call();
        }
        catch (ApiException<TError> ex)
        {
            var status = (int)ex.StatusCode;
            var detail = describe(ex.Error);
            _logger.LogWarning("Maxio {Operation} answered HTTP {Status}", operation, status);
            if (status >= 500)
                throw new MaxioUnreachable(status, $"Maxio failed while handling {operation} (HTTP {status}).", ex);
            throw new MaxioRefused(status, string.IsNullOrWhiteSpace(detail) ? $"Maxio refused {operation} (HTTP {status})." : detail, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError("Maxio {Operation} returned an unreadable body (HTTP {Status})", operation, (int)ex.StatusCode);
            if ((int)ex.StatusCode >= 400 && (int)ex.StatusCode < 500)
                throw new MaxioRefused((int)ex.StatusCode, $"Maxio refused {operation} (HTTP {(int)ex.StatusCode}).", ex);
            throw new MaxioUnreachable((int)ex.StatusCode, $"Maxio returned a response for {operation} that could not be processed.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError("Maxio {Operation} timed out", operation);
            throw new MaxioUnreachable(504, $"Maxio did not answer {operation} in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError("Maxio {Operation} was unreachable", operation);
            throw new MaxioUnreachable(502, "Maxio is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or could not be applied");
            throw new MaxioUnreachable(502, "The billing provider is unavailable.", ex);
        }
    }

    // Case B operations (RawError)
    private Task<T> SendRaw<T>(string operation, Func<Task<T>> call) =>
        Send<T, RawError>(operation, call, e => Clip(e.ReadAsString()));

    private static string? Describe(ErrorListResponse1? e) => e is null ? null : Join(e.Errors);

    private static string? Describe(ErrorArrayMapResponse1? e) =>
        e?.Errors is null ? null : Clip(string.Join(" ", e.Errors.Select(kv => $"{kv.Key}: {kv.Value}")));

    /// <summary>Turns what a handler could not settle into the caller's 4xx/5xx with a reason.</summary>
    private async Task<T> Translate<T>(Func<Task<T>> body)
    {
        try
        {
            return await body();
        }
        catch (MaxioRefused r)
        {
            // OUR credentials/quota are not the caller's fault; a 404 or a validation refusal is.
            var status = r.Status is 401 or 403 ? 502 : r.Status == 429 ? 503 : r.Status;
            var message = r.Status is 401 or 403 or 429 ? "The billing provider is unavailable." : r.Message;
            throw new BillingException(status, message, r);
        }
        catch (MaxioUnreachable u)
        {
            throw new BillingException(u.Status == 504 ? 504 : 502, u.Message, u);
        }
    }

    private async Task<T> Run<T>(CancellationToken requestAborted, Func<CancellationToken, Task<T>> body)
    {
        using var budget = Budget(requestAborted);
        try
        {
            return await Translate(() => body(budget.Token));
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing request took too long.");
        }
    }

    // ------------------------------------------------------------------ claims (duplicate prevention)

    /// <summary>Claim, before the SDK call. The store refuses a second claim on the same key.</summary>
    private async Task<bool> TryClaim(string key, CancellationToken ct)
    {
        _claims.BillingClaims.Add(new BillingClaim(key.ToLowerInvariant(), DateTimeOffset.UtcNow));
        try
        {
            await _claims.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException or InvalidOperationException)
        {
            // the store refused the key: another request holds the claim (the in-memory store raises its own exception types)
            foreach (var entry in _claims.ChangeTracker.Entries<BillingClaim>().ToList())
                entry.State = EntityState.Detached;
            return false;
        }
    }

    private async Task Release(string key)
    {
        try
        {
            var id = key.ToLowerInvariant();
            var claim = await _claims.BillingClaims.FirstOrDefaultAsync(c => c.Id == id, CancellationToken.None);
            if (claim is not null)
            {
                _claims.BillingClaims.Remove(claim);
                await _claims.SaveChangesAsync(CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not release billing claim {Claim}", key);
        }
    }

    // ------------------------------------------------------------------ plans

    private static PlanDto ToPlan(Product p) => new()
    {
        Id = p.Id ?? 0,
        Handle = p.Handle ?? string.Empty,
        Name = p.Name ?? string.Empty,
        Brand = p.ProductFamily?.Name,
        MonthlyPrice = (p.PriceInCents ?? 0) / 100m,
    };

    /// <summary>The set of plans the shop offers: not archived, and subscribable without a card.</summary>
    private async Task<(List<Product> Plans, bool Truncated)> OfferedPlans(CancellationToken ct)
    {
        var plans = new List<Product>();
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var batch = await SendRaw("ListProducts", () => _client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PAGE_SIZE }, cancellationToken: ct));
            plans.AddRange(batch.Select(b => b.Product).Where(p => p is not null)!);
            if (batch.Count < PAGE_SIZE)
                return (Filter(plans), false);
        }
        return (Filter(plans), true);

        static List<Product> Filter(List<Product> all) =>
            all.Where(p => p.ArchivedAt is null && p.RequireCreditCard != true && !string.IsNullOrEmpty(p.Handle)).ToList();
    }

    public Task<(List<PlanDto> Plans, bool Truncated)> ListPlansAsync(CancellationToken requestAborted) =>
        Run(requestAborted, async ct =>
        {
            var (plans, truncated) = await OfferedPlans(ct);
            return (plans.Select(ToPlan).ToList(), truncated);
        });

    private async Task<Product> RequireOfferedPlan(string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "planHandle is required.");
        var (plans, truncated) = await OfferedPlans(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (truncated)
            throw new BillingException(503, "The plan list is incomplete; try again later.");
        throw new BillingException(400, $"Plan '{planHandle}' is not offered.");
    }

    // ------------------------------------------------------------------ customers and ownership

    private async Task<int> FindOrCreateCustomer(string shopper, CancellationToken ct)
    {
        var existing = await FindCustomer(shopper, ct);
        if (existing is not null) return existing.Value;

        var claimKey = "cust:" + shopper;
        if (!await TryClaim(claimKey, ct))
        {
            // another request is creating this customer right now: re-read what it made
            existing = await FindCustomer(shopper, ct);
            if (existing is not null) return existing.Value;
            throw new BillingException(409, "Your billing account is being set up; try again.");
        }

        try
        {
            var (first, last) = CustomerNames(shopper);
            try
            {
                var created = await Send<CustomerResponse, CreateCustomerError>("CreateCustomer",
                    () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer { FirstName = first, LastName = last, Email = shopper, Reference = shopper },
                        },
                    }, cancellationToken: ct),
                    e => e.TryGetCustomerErrorResponse1(out var c) ? Clip(c?.Errors?.ToString()) : null);
                return created.Customer?.Id ?? throw new BillingException(502, "Maxio created the customer without an id.");
            }
            catch (Exception ex) when (ex is MaxioUnreachable || (ex is MaxioRefused r && r.Status == 422))
            {
                // refused because it already exists, or the outcome is unknown: re-read by the reference we sent
                existing = await FindCustomer(shopper, ct);
                if (existing is not null) return existing.Value;
                throw;
            }
        }
        finally
        {
            await Release(claimKey);
        }
    }

    private async Task<int?> FindCustomer(string shopper, CancellationToken ct)
    {
        try
        {
            var found = await SendRaw("ReadCustomerByReference", () => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = shopper }, cancellationToken: ct));
            var customer = found.Customer;
            // a customer that is not this shopper's is a miss
            return customer is not null && string.Equals(customer.Reference, shopper, StringComparison.OrdinalIgnoreCase) ? customer.Id : null;
        }
        catch (MaxioRefused r) when (r.Status == 404)
        {
            return null;
        }
    }

    /// <summary>Maxio requires first and last names; the shop only knows the login e-mail, so the e-mail's local part is the first name.</summary>
    private static (string First, string Last) CustomerNames(string shopper)
    {
        var at = shopper.IndexOf('@');
        var first = at > 0 ? shopper[..at] : shopper;
        return (first, "(eShopOnWeb shopper)");
    }

    private static string ShopperName(string? name) =>
        string.IsNullOrWhiteSpace(name) ? throw new BillingException(401, "The token carries no user name.") : name;

    private async Task<Subscription> ReadSubscription(int id, CancellationToken ct)
    {
        var response = await SendRaw("ReadSubscription", () => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return response.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
    }

    /// <summary>Ownership: the Maxio customer's reference is the JWT user name. Anything else is a 404.</summary>
    private async Task<Subscription> RequireOwned(int id, string shopper, CancellationToken ct)
    {
        Subscription sub;
        try
        {
            sub = await ReadSubscription(id, ct);
        }
        catch (MaxioRefused r) when (r.Status == 404)
        {
            throw new BillingException(404, "Subscription not found.");
        }
        if (!string.Equals(sub.Customer?.Reference, shopper, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        Status = s.State?.Value,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        NextBillingAt = s.NextAssessmentAt,
    };

    // ------------------------------------------------------------------ F2 subscribe

    public Task<SubscriptionDto> SubscribeAsync(string? userName, string? planHandle, CancellationToken requestAborted) =>
        Run(requestAborted, async ct =>
        {
            var shopper = ShopperName(userName);
            var plan = await RequireOfferedPlan(planHandle, ct);

            var claimKey = $"sub:{shopper}:{plan.Handle}";
            if (!await TryClaim(claimKey, ct))
                throw new BillingException(409, "A subscription request for this plan is already in progress.");
            var claimedAt = DateTimeOffset.UtcNow.AddSeconds(-5);
            try
            {
                var customerId = await FindOrCreateCustomer(shopper, ct);
                var site = await SendRaw("ReadSite", () => _client.Sites.ReadSite(cancellationToken: ct));
                // no card: remittance on a relationship-invoicing site, invoice on a statement site
                var method = site.Site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
                try
                {
                    var created = await Send<MaxioAdvancedBilling.Models.SubscriptionResponse, CreateSubscriptionError>("CreateSubscription",
                        () => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = plan.Handle,
                                    CustomerId = customerId,
                                    PaymentCollectionMethod = method,
                                },
                            },
                        }, cancellationToken: ct),
                        e => e.TryGetErrorListResponse1(out var l) ? Describe(l) : null);
                    var sub = created.Subscription ?? throw new BillingException(502, "Maxio created the subscription without returning it.");
                    _logger.LogInformation("Subscribed to {Plan}: subscription {Id}", plan.Handle, sub.Id);
                    return ToDto(sub);
                }
                catch (MaxioUnreachable)
                {
                    // the write may have landed: look it up by customer + plan since the claim
                    var list = await SendRaw("ListCustomerSubscriptions", () => _client.Customers.ListCustomerSubscriptions(
                        new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct));
                    var found = list.Select(s => s.Subscription)
                        .FirstOrDefault(s => s?.Product?.Handle == plan.Handle && s.CreatedAt >= claimedAt);
                    if (found is not null) return ToDto(found);
                    throw;
                }
            }
            finally
            {
                await Release(claimKey);
            }
        });

    // ------------------------------------------------------------------ F3 page

    public Task<SubscriptionDto> GetSubscriptionAsync(string? userName, int id, CancellationToken requestAborted) =>
        Run(requestAborted, async ct =>
        {
            var sub = await RequireOwned(id, ShopperName(userName), ct);
            var dto = ToDto(sub);
            if (sub.BalanceInCents is null)
                throw new BillingException(502, "The subscription balance is unavailable.");
            var owes = sub.BalanceInCents > 0;
            for (var page = 1; !owes; page++)
            {
                if (page > MAX_PAGES)
                    throw new BillingException(503, "The invoice list is incomplete; try again later.");
                var batch = await SendRaw("ListInvoices", () => _client.Invoices.ListInvoices(
                    new ListInvoicesRequest { SubscriptionId = id, Status = InvoiceStatus.Open, Page = page, PerPage = PAGE_SIZE }, cancellationToken: ct));
                var invoices = batch.Invoices ?? new List<Invoice>();
                owes = invoices.Any(i => decimal.TryParse(i.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0);
                if (invoices.Count < PAGE_SIZE) break;
            }
            dto.Paid = !owes;
            return dto;
        });

    // ------------------------------------------------------------------ F4/F5 state changes

    private static bool Is(Subscription s, params SubscriptionState[] states) => s.State is not null && states.Any(x => s.State == x);

    /// <summary>
    /// Send a state-changing write. A 4xx refusal or an unknown outcome is settled by re-reading the subscription:
    /// when it is already in the state asked for, answer with it; otherwise the refusal stands.
    /// </summary>
    private async Task<Subscription> Transition(int id, Func<Task> write, Func<Subscription, bool> done, CancellationToken ct)
    {
        try
        {
            await write();
        }
        catch (Exception ex) when (ex is MaxioUnreachable || (ex is MaxioRefused r && r.Status == 422))
        {
            var current = await ReadSubscription(id, ct);
            if (done(current)) return current;
            throw;
        }
        return await ReadSubscription(id, ct);
    }

    public Task<SubscriptionDto> PauseAsync(string? userName, int id, CancellationToken requestAborted) =>
        Run(requestAborted, async ct =>
        {
            var sub = await RequireOwned(id, ShopperName(userName), ct);
            if (Is(sub, SubscriptionState.OnHold)) return ToDto(sub);
            if (!Is(sub, SubscriptionState.Active, SubscriptionState.Trialing))
                throw new BillingException(409, $"A subscription that is {sub.State?.Value} cannot be paused.");
            var updated = await Transition(id,
                () => Send<MaxioAdvancedBilling.Models.SubscriptionResponse, PauseSubscriptionError>("PauseSubscription",
                    () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
                    e => e.TryGetErrorListResponse1(out var l) ? Describe(l) : null),
                s => Is(s, SubscriptionState.OnHold), ct);
            return ToDto(updated);
        });

    public Task<SubscriptionDto> ResumeAsync(string? userName, int id, CancellationToken requestAborted) =>
        Run(requestAborted, async ct =>
        {
            var sub = await RequireOwned(id, ShopperName(userName), ct);
            if (!Is(sub, SubscriptionState.OnHold))
                throw new BillingException(409, $"Only a paused subscription can be resumed; this one is {sub.State?.Value}.");
            var updated = await Transition(id,
                () => Send<MaxioAdvancedBilling.Models.SubscriptionResponse, ResumeSubscriptionError>("ResumeSubscription",
                    () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
                    e => e.TryGetErrorListResponse1(out var l) ? Describe(l) : null),
                s => !Is(s, SubscriptionState.OnHold), ct);
            return ToDto(updated);
        });

    private Task<MaxioAdvancedBilling.Models.SubscriptionResponse> CancelCall(int id, CancellationToken ct) =>
        Send<MaxioAdvancedBilling.Models.SubscriptionResponse, CancelSubscriptionError>("CancelSubscription",
            () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetRawError(out var raw) ? Clip(raw.ReadAsString()) : null);

    private Task<MaxioAdvancedBilling.Models.SubscriptionResponse> ReactivateCall(int id, CancellationToken ct) =>
        Send<MaxioAdvancedBilling.Models.SubscriptionResponse, ReactivateSubscriptionError>("ReactivateSubscription",
            () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? Describe(l) : null);

    private Task<MaxioAdvancedBilling.Models.SubscriptionResponse> ResumeCall(int id, CancellationToken ct) =>
        Send<MaxioAdvancedBilling.Models.SubscriptionResponse, ResumeSubscriptionError>("ResumeSubscription",
            () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? Describe(l) : null);

    public Task<SubscriptionDto> CancelAsync(string? userName, int id, CancellationToken requestAborted) =>
        Run(requestAborted, async ct =>
        {
            var sub = await RequireOwned(id, ShopperName(userName), ct);
            if (Is(sub, SubscriptionState.Canceled)) return ToDto(sub);
            var updated = await Transition(id, () => CancelCall(id, ct), s => Is(s, SubscriptionState.Canceled), ct);
            return ToDto(updated);
        });

    public Task<SubscriptionDto> RestartAsync(string? userName, int id, CancellationToken requestAborted) =>
        Run(requestAborted, async ct =>
        {
            var sub = await RequireOwned(id, ShopperName(userName), ct);
            if (!Is(sub, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded))
                throw new BillingException(409, $"Only a cancelled subscription can be restarted; this one is {sub.State?.Value}.");
            var updated = await Transition(id, () => ReactivateCall(id, ct),
                s => !Is(s, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded), ct);
            return ToDto(updated);
        });

    // ------------------------------------------------------------------ F6 switch

    public Task<SubscriptionDto> SwitchAsync(string? userName, int id, string? planHandle, CancellationToken requestAborted) =>
        Run(requestAborted, async ct =>
        {
            var shopper = ShopperName(userName);
            var plan = await RequireOfferedPlan(planHandle, ct);
            var sub = await RequireOwned(id, shopper, ct);
            if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.Ordinal))
                return ToDto(sub);   // already on that plan

            Task MigrateCall() => Send<MaxioAdvancedBilling.Models.SubscriptionResponse, MigrateSubscriptionProductError>("MigrateSubscriptionProduct",
                () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = true },
                    },
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var l) ? Describe(l) : null);

            // Maxio migrates only active/trialing subscriptions. A cancelled or paused one is refused, so the app
            // brings it into a state the write accepts (reactivate / resume) and sends the write once more.
            var remedy = Is(sub, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded) ? "reactivate"
                : Is(sub, SubscriptionState.OnHold) ? "resume" : null;
            var changedState = false;
            try
            {
                try
                {
                    await MigrateCall();
                }
                catch (MaxioRefused r) when (r.Status == 422 && remedy is not null)
                {
                    _logger.LogWarning("Subscription {Id} is {State}; applying remedy {Remedy} before switching", id, sub.State?.Value, remedy);
                    if (remedy == "reactivate") await ReactivateCall(id, ct); else await ResumeCall(id, ct);
                    changedState = true;
                    await MigrateCall();
                }
            }
            catch (MaxioRefused) when (changedState)
            {
                await BestEffortRestoreState(id, remedy!, ct);
                throw;
            }
            catch (MaxioUnreachable)
            {
                var current = await ReadSubscription(id, ct);
                if (current.Product?.Handle == plan.Handle) return ToDto(current);
                throw;
            }

            var after = await ReadSubscription(id, ct);
            var dto = ToDto(after);
            var oldBrand = sub.Product?.ProductFamily?.Name;
            if (!string.Equals(oldBrand, plan.ProductFamily?.Name, StringComparison.OrdinalIgnoreCase))
                dto.ComponentsNotMigrated = true;
            return dto;
        });

    /// <summary>A failed switch must not leave a subscription reactivated or resumed behind the shopper's back.</summary>
    private async Task BestEffortRestoreState(int id, string remedy, CancellationToken ct)
    {
        try
        {
            if (remedy == "reactivate") await CancelCall(id, ct);
            else await Send<MaxioAdvancedBilling.Models.SubscriptionResponse, PauseSubscriptionError>("PauseSubscription",
                () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
                e => null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not restore the previous state of subscription {Id} after a failed switch", id);
        }
    }

    // ------------------------------------------------------------------ F7 usage

    public Task<(List<UsageEntryDto> Usage, bool Truncated)> GetUsageAsync(string? userName, int id, string? date, CancellationToken requestAborted) =>
        Run(requestAborted, async ct =>
        {
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw new BillingException(400, "date must be a real calendar date in the form YYYY-MM-DD.");
            var sub = await RequireOwned(id, ShopperName(userName), ct);

            var components = await SendRaw("ListSubscriptionComponents", () => _client.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));

            // Maxio's since/until are both "midnight on the date given", until inclusive: ask for D..D+1, then drop what
            // belongs to the next day. The day boundary is midnight in the offset Maxio stamps the subscription with.
            var offset = sub.CurrentPeriodEndsAt?.Offset ?? sub.CreatedAt?.Offset ?? TimeSpan.Zero;
            var start = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), offset);
            var end = start.AddDays(1);

            var usage = new List<UsageEntryDto>();
            var truncated = false;
            foreach (var component in components.Select(c => c.Component).Where(c => c?.Kind == ComponentKind.MeteredComponent && c.ComponentId is not null))
            {
                var done = false;
                for (var page = 1; page <= MAX_PAGES && !done; page++)
                {
                    var batch = await SendRaw("ListUsages", () => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = component!.ComponentId!.Value,
                        SinceDate = start,
                        UntilDate = end,
                        Page = page,
                        PerPage = PAGE_SIZE,
                    }, cancellationToken: ct));
                    foreach (var u in batch.Select(b => b.Usage).Where(u => u is not null))
                    {
                        if (u!.CreatedAt is null || u.CreatedAt < start || u.CreatedAt >= end) continue;
                        usage.Add(new UsageEntryDto
                        {
                            Id = u.Id,
                            ComponentId = u.ComponentId ?? component!.ComponentId,
                            ComponentName = component!.Name,
                            ComponentHandle = u.ComponentHandle ?? component.ComponentHandle,
                            RecordedAt = u.CreatedAt,
                            Quantity = u.Quantity is null ? null : u.Quantity.Match(onString: s => s, onInt: n => n.ToString(CultureInfo.InvariantCulture), otherwise: raw => raw.ToString()),
                            Memo = u.Memo,
                        });
                    }
                    if (batch.Count < PAGE_SIZE) done = true;
                    else if (page == MAX_PAGES) truncated = true;
                }
            }
            return (usage, truncated);
        });

    // ------------------------------------------------------------------ F8 new plan

    public Task<PlanDto> AddPlanAsync(string name, decimal monthlyPrice, string brand, CancellationToken requestAborted) =>
        Run(requestAborted, async ct =>
        {
            if (monthlyPrice < 0 || decimal.Round(monthlyPrice, 2) != monthlyPrice)
                throw new BillingException(400, "monthlyPrice must be zero or more with at most two decimals.");
            var cents = decimal.ToInt64(monthlyPrice * 100m);

            var claimKey = $"plan:{brand}:{name}";
            if (!await TryClaim(claimKey, ct))
                throw new BillingException(409, "This plan is already being created.");
            var claimedAt = DateTimeOffset.UtcNow.AddSeconds(-5);
            try
            {
                var familyId = await EnsureFamily(brand, ct);
                var handle = PlanHandleFor(brand, name);

                var existing = await ListProductsInFamily(familyId, ct);
                if (existing.Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
                    throw new BillingException(409, $"Brand '{brand}' already has a plan named '{name}'.");

                async Task<Product> Create() => (await Send<ProductResponse, CreateProductError>("CreateProduct",
                    () => _client.Products.CreateProduct(new CreateProductRequest
                    {
                        ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = name,
                                Handle = handle,
                                Description = name,
                                PriceInCents = cents,
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                                RequireCreditCard = false,
                            },
                        },
                    }, cancellationToken: ct),
                    e => e.TryGetErrorListResponse1(out var l) ? Describe(l) : null)).Product
                    ?? throw new BillingException(502, "Maxio created the plan without returning it.");

                try
                {
                    try
                    {
                        return ToPlan(await Create());
                    }
                    catch (MaxioRefused r) when (r.Status is 404 or 422)
                    {
                        // a refusal because the brand's product family is gone: make it and send the write once more
                        if (await FamilyExists(familyId, ct)) throw;
                        familyId = await EnsureFamily(brand, ct);
                        return ToPlan(await Create());
                    }
                }
                catch (MaxioUnreachable)
                {
                    var after = await ListProductsInFamily(familyId, ct);
                    var found = after.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) && p.PriceInCents == cents);
                    if (found is not null) return ToPlan(found);
                    throw;
                }
            }
            finally
            {
                await Release(claimKey);
            }
        });

    /// <summary>Maxio leaves a product's handle empty unless one is sent, and an offered plan is found by handle: derive it from brand and name.</summary>
    private static string PlanHandleFor(string brand, string name)
    {
        static string Slug(string text) =>
            System.Text.RegularExpressions.Regex.Replace(text.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return $"{Slug(brand)}-{Slug(name)}";
    }

    private async Task<bool> FamilyExists(int familyId, CancellationToken ct)
    {
        var families = await SendRaw("ListProductFamilies", () => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
        return families.Any(f => f.ProductFamily?.Id == familyId);
    }

    private async Task<List<Product>> ListProductsInFamily(int familyId, CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var batch = await SendRaw("ListProducts", () => _client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PAGE_SIZE, IncludeArchived = false }, cancellationToken: ct));
            all.AddRange(batch.Select(b => b.Product).Where(p => p?.ProductFamily?.Id == familyId)!);
            if (batch.Count < PAGE_SIZE) break;
        }
        return all;
    }

    /// <summary>The Maxio product family that stands for a catalog brand (same name). Created when missing.</summary>
    private async Task<int> EnsureFamily(string brand, CancellationToken ct)
    {
        async Task<int?> Find()
        {
            var families = await SendRaw("ListProductFamilies", () => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
            return families.Select(f => f.ProductFamily)
                .FirstOrDefault(f => f is not null && f.ArchivedAt is null && string.Equals(f.Name, brand, StringComparison.OrdinalIgnoreCase))?.Id;
        }

        var found = await Find();
        if (found is not null) return found.Value;
        try
        {
            var created = await Send<ProductFamilyResponse, CreateProductFamilyError>("CreateProductFamily",
                () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand } },
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var l) ? Describe(l) : null);
            return created.ProductFamily?.Id ?? throw new BillingException(502, "Maxio created the product family without an id.");
        }
        catch (Exception ex) when (ex is MaxioUnreachable || (ex is MaxioRefused r && r.Status == 422))
        {
            // already exists (another request made it) or unknown outcome: re-read by name
            found = await Find();
            if (found is not null) return found.Value;
            throw;
        }
    }

    // ------------------------------------------------------------------ F9 currency price

    public Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string? currency, decimal price, CancellationToken requestAborted) =>
        Run(requestAborted, async ct =>
        {
            if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3 || !currency.Trim().All(char.IsLetter))
                throw new BillingException(400, "currency must be a three-letter ISO currency code.");
            currency = currency.Trim().ToUpperInvariant();
            if (price < 0)
                throw new BillingException(400, "price must be zero or more.");

            Product product;
            try
            {
                product = (await SendRaw("ReadProduct", () => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: ct))).Product
                    ?? throw new BillingException(404, "Plan not found.");
            }
            catch (MaxioRefused r) when (r.Status == 404)
            {
                throw new BillingException(404, "Plan not found.");
            }
            if (product.ArchivedAt is not null)
                throw new BillingException(409, "The plan is archived.");
            if (product.DefaultProductPricePointId is null)
                throw new BillingException(409, "The plan has no default price point.");

            var site = (await SendRaw("ReadSite", () => _client.Sites.ReadSite(cancellationToken: ct))).Site;
            if (!(site?.NonPrimaryCurrencies ?? new List<string>()).Contains(currency, StringComparer.OrdinalIgnoreCase))
                throw new BillingException(400, $"Currency {currency} is not configured on the billing site.");

            var pricePointId = product.DefaultProductPricePointId.Value;
            var pricePoint = await FindDefaultPricePoint(planId, pricePointId, ct);
            if (pricePoint.Type == PricePointType.Custom)
                throw new BillingException(409, "The plan's default price point is custom and cannot take currency prices.");
            if (pricePoint.TrialPriceInCents is > 0 || pricePoint.InitialChargeInCents is > 0)
                throw new BillingException(409, "The plan has a trial price or setup fee, which needs its own currency prices.");

            var claimKey = $"ccy:{planId}:{currency}";
            if (!await TryClaim(claimKey, ct))
                throw new BillingException(409, "A price in this currency is already being set for this plan.");
            try
            {
                CurrencyPrice? Existing(ProductPricePoint p) => p.CurrencyPrices?.FirstOrDefault(c =>
                    string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);

                Task Update(CurrencyPrice existing) => Send<CurrencyPricesResponse, UpdateProductCurrencyPricesError>("UpdateProductCurrencyPrices",
                    () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = new List<UpdateCurrencyPrice> { new() { Id = existing.Id!.Value, Price = (double)price } },
                        },
                    }, cancellationToken: ct),
                    e => e.TryGetErrorArrayMapResponse1(out var m) ? Describe(m) : null);

                Task Create() => Send<CurrencyPricesResponse, CreateProductCurrencyPricesError>("CreateProductCurrencyPrices",
                    () => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = new List<CreateProductCurrencyPrice>
                            {
                                new() { Currency = currency, Price = checked((int)price), Role = CurrencyPriceRole.Baseline },
                            },
                        },
                    }, cancellationToken: ct),
                    e => e.TryGetErrorArrayMapResponse1(out var m) ? Describe(m) : null);

                var existing = Existing(pricePoint);
                try
                {
                    if (existing is not null)
                    {
                        await Update(existing);
                    }
                    else
                    {
                        if (decimal.Truncate(price) != price)
                            throw new BillingException(400, "A first price in a new currency must be a whole number of currency units.");
                        try
                        {
                            await Create();
                        }
                        catch (MaxioRefused r) when (r.Status == 422)
                        {
                            // refused because a price for this currency exists already: re-read, then update it once
                            var again = Existing(await FindDefaultPricePoint(planId, pricePointId, ct));
                            if (again is null) throw;
                            await Update(again);
                        }
                    }
                }
                catch (MaxioRefused r) when (r.Status == 422 && existing is not null)
                {
                    // update refused because there is no price in that currency yet: create it, once
                    if (decimal.Truncate(price) != price) throw;
                    await Create();
                }
                catch (MaxioUnreachable)
                {
                    // unknown outcome: settle from what the price point holds now
                    var now = Existing(await FindDefaultPricePoint(planId, pricePointId, ct));
                    if (now?.Price is not { } p || (decimal)p != price) throw;
                }

                // confirm what Maxio holds
                var final = Existing(await FindDefaultPricePoint(planId, pricePointId, ct));
                if (final?.Price is not { } stored)
                    throw new BillingException(502, "Maxio did not store the currency price.");
                if ((decimal)stored != price)
                    throw new BillingException(502, $"Maxio stored a different price ({stored.ToString(CultureInfo.InvariantCulture)}) than the one requested.");
                return new CurrencyPriceDto { PlanId = planId, Currency = currency, Price = (decimal)stored };
            }
            finally
            {
                await Release(claimKey);
            }
        });

    private async Task<ProductPricePoint> FindDefaultPricePoint(int productId, int pricePointId, CancellationToken ct)
    {
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var batch = await SendRaw("ListProductPricePoints", () => _client.ProductPricePoints.ListProductPricePoints(new ListProductPricePointsRequest
            {
                ProductId = productId,
                CurrencyPrices = true,
                Page = page,
                PerPage = PAGE_SIZE,
            }, cancellationToken: ct));
            var points = batch.PricePoints ?? new List<ProductPricePoint>();
            var found = points.FirstOrDefault(p => p.Id == pricePointId);   // never by position: newest first
            if (found is not null) return found;
            if (points.Count < PAGE_SIZE) break;
            if (page == MAX_PAGES) throw new BillingException(503, "The plan's price points could not be listed completely.");
        }
        throw new BillingException(409, "The plan's default price point was not found.");
    }

    // ------------------------------------------------------------------ F10 next billing date

    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken requestAborted) =>
        Run(requestAborted, async ct =>
        {
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw new BillingException(400, "date must be a real calendar date in the form YYYY-MM-DD.");

            Subscription sub;
            try
            {
                sub = await ReadSubscription(id, ct);
            }
            catch (MaxioRefused r) when (r.Status == 404)
            {
                throw new BillingException(404, "Subscription not found.");
            }
            if (!Is(sub, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue, SubscriptionState.SoftFailure))
                throw new BillingException(409, $"A subscription that is {sub.State?.Value} is not billed; restart or resume it first.");

            // the new date keeps the time of day and the offset of the date Maxio bills at today
            var anchor = sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt ?? new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);
            var target = new DateTimeOffset(day.ToDateTime(TimeOnly.FromTimeSpan(anchor.TimeOfDay)), anchor.Offset);
            if (target <= DateTimeOffset.UtcNow)
                throw new BillingException(400, "The next billing date must be in the future.");

            try
            {
                await Send<MaxioAdvancedBilling.Models.SubscriptionResponse, UpdateSubscriptionError>("UpdateSubscription",
                    () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } },
                    }, cancellationToken: ct),
                    e => e.TryGetErrorListResponse1(out var l) ? Describe(l) : null);
            }
            catch (MaxioUnreachable)
            {
                var current = await ReadSubscription(id, ct);
                if (SameDate(current.NextAssessmentAt, target)) return ToDto(current);
                throw;
            }

            var after = await ReadSubscription(id, ct);
            if (!SameDate(after.NextAssessmentAt, target))
                throw new BillingException(502, "Maxio did not apply the requested next billing date.");
            return ToDto(after);
        });

    private static bool SameDate(DateTimeOffset? actual, DateTimeOffset expected) =>
        actual is not null && DateOnly.FromDateTime(actual.Value.ToOffset(expected.Offset).DateTime) == DateOnly.FromDateTime(expected.DateTime);
}
