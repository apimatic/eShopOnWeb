using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscription billing against Maxio Advanced Billing (system of record).
/// Every write goes out exactly once (MaxRetries = 0) on the call budget (never the caller's abort token);
/// an ambiguous outcome is settled by reading provider state, never reported as a failure unread.
/// </summary>
public class SubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 25;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan LeaseExpiry = TimeSpan.FromSeconds(90);
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioOptions _options;
    private readonly UserManager<ApplicationUser> _users;
    private readonly CatalogContext _db;
    private readonly ILogger<SubscriptionService> _log;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioOptions> options,
        UserManager<ApplicationUser> users, CatalogContext db, ILogger<SubscriptionService> log)
    {
        _client = client;
        _options = options.Value;
        _users = users;
        _db = db;
        _log = log;
    }

    public string? DefaultPlanHandle => string.IsNullOrWhiteSpace(_options.DefaultPlanHandle) ? null : _options.DefaultPlanHandle.Trim();

    // ---------------------------------------------------------------- identity

    public async Task<ApplicationUser> ResolveUserAsync(ClaimsPrincipal principal)
    {
        var name = principal.FindFirstValue(ClaimTypes.Name) ?? principal.Identity?.Name;
        var user = string.IsNullOrWhiteSpace(name) ? null : await _users.FindByNameAsync(name);
        return user ?? throw new SubscriptionException(401, "Unknown user.");
    }

    // ---------------------------------------------------------------- plans

    public async Task<(List<SubscriptionPlanDto> Plans, bool Complete)> ListPlansAsync(CancellationToken ct)
    {
        using var cts = Linked(ct);
        var plans = new List<SubscriptionPlanDto>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await Run(() => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _options.ProductFamilyHandle!.Trim(),
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: cts.Token));
            foreach (var p in items.Select(i => i.Product).Where(p => p is { Handle: not null, ArchivedAt: null }))
            {
                plans.Add(new SubscriptionPlanDto
                {
                    Handle = p!.Handle!,
                    Name = p.Name ?? p.Handle!,
                    Description = p.Description,
                    Price = (p.PriceInCents ?? 0) / 100m,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                    RequiresPaymentMethod = p.RequireCreditCard ?? false,
                });
            }
            if (items.Count < PerPage) return (plans, true);
        }
        return (plans, false);
    }

    private async Task<SubscriptionPlanDto> RequirePlanAsync(string handle, CancellationToken ct)
    {
        var (plans, complete) = await ListPlansAsync(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan != null) return plan;
        if (!complete) throw new SubscriptionException(503, "The plan catalog could not be read completely; try again.");
        throw new SubscriptionException(400, $"'{handle}' is not an available subscription plan.");
    }

    // ---------------------------------------------------------------- customer

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return r.Customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not SubscriptionException)
        {
            throw Translate(ex);
        }
    }

    /// <summary>find -> create -> on refusal/unknown outcome find again.</summary>
    private async Task<Customer> EnsureCustomerAsync(ApplicationUser user, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(user.Id, ct);
        if (existing != null) return existing;

        var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName! : user.Email!;
        var first = email.Contains('@') ? email[..email.IndexOf('@')] : email;
        try
        {
            var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = first,
                        LastName = "Shopper",
                        Email = email,
                        Reference = user.Id,
                    }
                }
            }, SendOnce, ct);
            if (created.Customer is { Id: not null } c) return c;
        }
        catch (Exception ex) when (ex is ApiException || ex is SdkConnectionException)
        {
            _log.LogWarning("CreateCustomer did not confirm ({Kind}); looking the customer up by reference.", ex.GetType().Name);
            var found = await FindCustomerAsync(user.Id, ct);
            if (found != null) return found;
            throw Translate(ex);
        }
        return await FindCustomerAsync(user.Id, ct)
            ?? throw new SubscriptionException(502, "The billing system did not return a customer.");
    }

    // ---------------------------------------------------------------- reads

    public async Task<(List<SubscriptionDto> Subs, bool Complete)> ListMineAsync(ApplicationUser user, CancellationToken ct)
    {
        using var cts = Linked(ct);
        var customer = await FindCustomerAsync(user.Id, cts.Token);
        if (customer?.Id == null) return (new List<SubscriptionDto>(), true);
        return await ListForCustomerAsync(customer.Id.Value, cts.Token);
    }

    private async Task<(List<SubscriptionDto> Subs, bool Complete)> ListForCustomerAsync(int customerId, CancellationToken ct)
    {
        var all = new List<SubscriptionDto>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await Run(() => _client.Subscriptions.ListSubscriptions(
                new ListSubscriptionsRequest { CustomerId = customerId, Page = page, PerPage = PerPage }, cancellationToken: ct));
            all.AddRange(items.Where(i => i.Subscription?.Id != null).Select(i => ToDto(i.Subscription!)));
            if (items.Count < PerPage) return (all, true);
        }
        return (all, false);
    }

    // ---------------------------------------------------------------- subscribe

    public async Task<SubscriptionDto> SubscribeAsync(ApplicationUser user, string planHandle, string? callerKey)
    {
        using var cts = new CancellationTokenSource(Budget); // writes run on the budget, not the abort token
        var ct = cts.Token;

        await RequirePlanAsync(planHandle, ct);
        var customer = await EnsureCustomerAsync(user, ct);
        var customerId = customer.Id ?? throw new SubscriptionException(502, "The billing system returned a customer without an id.");

        var lease = await AcquireLeaseAsync(user.Id, ct);
        try
        {
            if (callerKey != null)
            {
                var prior = await FindByReferenceAsync(callerKey, ct);
                if (prior != null)
                {
                    if (prior.Customer?.Reference != user.Id || prior.Product?.Handle != planHandle)
                        throw new SubscriptionException(409, "This Idempotency-Key was already used for a different request.");
                    return ToDto(prior); // the first success, for every caller under the key
                }
            }
            else
            {
                var (mine, complete) = await ListForCustomerAsync(customerId, ct);
                var live = mine.FirstOrDefault(s => s.PlanHandle == planHandle && IsLive(s.State));
                if (live != null) return live; // exactly what they asked for, live
                if (!complete) throw new SubscriptionException(503, "Your subscriptions could not be read completely; try again.");
            }

            var reference = callerKey ?? Guid.NewGuid().ToString("N");
            Subscription created;
            try
            {
                var r = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = planHandle,
                            CustomerId = customerId,
                            Reference = reference,
                            // The plans need no card on file: collect by invoice instead of automatic card charge.
                            PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance,
                        }
                    }
                }, SendOnce, ct);
                created = r.Subscription ?? throw new SubscriptionException(502, "The billing system returned no subscription.");
            }
            catch (Exception ex) when (ex is SdkConnectionException || ex is ApiException { StatusCode: >= (HttpStatusCode)400 and < (HttpStatusCode)500 })
            {
                var found = await FindByReferenceAsync(reference, ct);
                if (found != null) created = found; else throw Translate(ex);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not SubscriptionException)
            {
                throw Translate(ex);
            }

            _log.LogInformation("Subscribed user {UserId} to {Plan}: subscription {Id} state {State}",
                user.Id, planHandle, created.Id, created.State?.Value);
            return ToDto(created);
        }
        finally
        {
            await ReleaseLeaseAsync(lease);
        }
    }

    private async Task<Subscription?> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
            return r.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not SubscriptionException)
        {
            throw Translate(ex);
        }
    }

    // ---------------------------------------------------------------- switch / cancel

    public async Task<SubscriptionDto> SwitchAsync(ApplicationUser user, int subscriptionId, string newHandle)
    {
        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;

        var current = await RequireOwnedAsync(user, subscriptionId, ct);
        await RequirePlanAsync(newHandle, ct);
        // Converges on the live state: already on the plan => that is the answer for any repeat.
        if (current.PlanHandle == newHandle) return current;

        try
        {
            var r = await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
            {
                SubscriptionId = subscriptionId,
                Body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = newHandle }
                }
            }, SendOnce, ct);
            return ToDto(r.Subscription ?? throw new SubscriptionException(502, "The billing system returned no subscription."));
        }
        catch (Exception ex) when (ex is SdkConnectionException || ex is ApiException { StatusCode: >= (HttpStatusCode)400 and < (HttpStatusCode)500 })
        {
            var settled = await SettleAsync(subscriptionId, s => s.Product?.Handle == newHandle, ct);
            if (settled?.Product?.Handle == newHandle) return ToDto(settled);
            throw Translate(ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not SubscriptionException)
        {
            throw Translate(ex);
        }
    }

    public async Task<SubscriptionDto> CancelAsync(ApplicationUser user, int subscriptionId)
    {
        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;

        var current = await RequireOwnedAsync(user, subscriptionId, ct);
        if (current.State == SubscriptionState.Canceled.Value) return current;

        try
        {
            var r = await _client.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, SendOnce, ct);
            return ToDto(r.Subscription ?? throw new SubscriptionException(502, "The billing system returned no subscription."));
        }
        catch (Exception ex) when (ex is SdkConnectionException || ex is ApiException { StatusCode: >= (HttpStatusCode)400 and < (HttpStatusCode)500 })
        {
            var settled = await SettleAsync(subscriptionId, s => s.State == SubscriptionState.Canceled, ct);
            if (settled?.State == SubscriptionState.Canceled) return ToDto(settled);
            throw Translate(ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not SubscriptionException)
        {
            throw Translate(ex);
        }
    }

    /// <summary>
    /// Settles an ambiguous or refused write by reading the record: a concurrent twin may still be landing,
    /// so read a few times before concluding the outcome did not happen.
    /// </summary>
    private async Task<Subscription?> SettleAsync(int id, Func<Subscription, bool> achieved, CancellationToken ct)
    {
        Subscription? last = null;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (attempt > 0) await Task.Delay(1000, ct);
            last = await TryReadAsync(id, ct);
            if (last != null && achieved(last)) return last;
        }
        return last;
    }

    private async Task<Subscription?> TryReadAsync(int id, CancellationToken ct)
    {
        try
        {
            return (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
        }
        catch (Exception ex) when (ex is ApiException || ex is SdkConnectionException)
        {
            _log.LogWarning("Could not settle subscription {Id} by reading it: {Kind}", id, ex.GetType().Name);
            return null;
        }
    }

    /// <summary>The id must be one of the caller's own subscriptions; anything else is a 404.</summary>
    private async Task<SubscriptionDto> RequireOwnedAsync(ApplicationUser user, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(user.Id, ct);
        if (customer?.Id == null) throw new SubscriptionException(404, "Subscription not found.");
        var (mine, complete) = await ListForCustomerAsync(customer.Id.Value, ct);
        var match = mine.FirstOrDefault(s => s.Id == subscriptionId);
        if (match != null) return match;
        if (!complete) throw new SubscriptionException(503, "Your subscriptions could not be read completely; try again.");
        throw new SubscriptionException(404, "Subscription not found.");
    }

    // ---------------------------------------------------------------- lease

    private async Task<SubscribeLease> AcquireLeaseAsync(string userId, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var lease = new SubscribeLease { UserId = userId, CreatedUtc = DateTime.UtcNow };
            _db.SubscribeLeases.Add(lease);
            try
            {
                await _db.SaveChangesAsync(ct);
                return lease;
            }
            catch (Exception ex) when (ex is DbUpdateException || ex is InvalidOperationException || ex is ArgumentException)
            {
                _db.Entry(lease).State = EntityState.Detached;
                var cutoff = DateTime.UtcNow - LeaseExpiry;
                var stale = await _db.SubscribeLeases.AsNoTracking()
                    .AnyAsync(l => l.UserId == userId && l.CreatedUtc < cutoff, ct);
                if (stale)
                {
                    try
                    {
                        var old = new SubscribeLease { UserId = userId };
                        _db.SubscribeLeases.Attach(old);
                        _db.SubscribeLeases.Remove(old);
                        await _db.SaveChangesAsync(ct);
                    }
                    catch (Exception) { _db.ChangeTracker.Clear(); }
                    continue;
                }
                await Task.Delay(300, ct); // a twin is in flight: wait for it, then re-read the live state
            }
        }
    }

    private async Task ReleaseLeaseAsync(SubscribeLease lease)
    {
        try
        {
            _db.Entry(lease).State = EntityState.Deleted;
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not release subscribe lease for {UserId}; it expires on its own.", lease.UserId);
        }
    }

    // ---------------------------------------------------------------- helpers

    private static CancellationTokenSource Linked(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }

    private static bool IsLive(string? state) => state == SubscriptionState.Active.Value || state == SubscriptionState.Trialing.Value;

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        Price = (s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0) / 100m,
        State = s.State?.Value,
        NextBillingDate = s.NextAssessmentAt,
        CanceledAt = s.CanceledAt,
    };

    private async Task<T> Run<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not SubscriptionException)
        {
            throw Translate(ex);
        }
    }

    /// <summary>The one place SDK failures become caller-facing failures.</summary>
    private SubscriptionException Translate(Exception ex)
    {
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e:
                return Rejected(e, e.Error.TryGetErrorListResponseModel(out var m1) ? string.Join("; ", m1.Errors) : null);
            case ApiException<MigrateSubscriptionProductError> e:
                return Rejected(e, e.Error.TryGetErrorListResponseModel(out var m2) ? string.Join("; ", m2.Errors) : null);
            case ResponseDeserializationException e:
                _log.LogError(e, "Unreadable Maxio response (HTTP {Status}).", (int)e.StatusCode);
                return new SubscriptionException(502, "The billing system returned a response that could not be processed.", e);
            case ApiException e:
                return Rejected(e, null);
            case SdkTimeoutException e:
                _log.LogError(e, "Maxio call timed out.");
                return new SubscriptionException(504, "The billing system did not answer in time.", e);
            case SdkConnectionException e:
                _log.LogError(e, "Maxio unreachable.");
                return new SubscriptionException(502, "The billing system is unreachable.", e);
            case AuthSchemeException e:
                _log.LogError(e, "Maxio credentials missing or rejected.");
                return new SubscriptionException(502, "The billing system is unavailable.", e);
            default:
                _log.LogError(ex, "Unexpected billing failure.");
                return new SubscriptionException(502, "The billing system is unavailable.", ex);
        }
    }

    private SubscriptionException Rejected(ApiException e, string? detail)
    {
        var status = (int)e.StatusCode;
        _log.LogError("Maxio {Method} answered HTTP {Status}: {Detail}", e.Method, status, detail ?? "(no detail)");
        return status switch
        {
            404 => new SubscriptionException(404, "Not found in the billing system.", e),
            422 => new SubscriptionException(422, detail ?? "The billing system rejected the request.", e),
            401 or 403 => new SubscriptionException(502, "The billing system is unavailable.", e), // our credentials, not the caller's
            429 => new SubscriptionException(503, "Temporarily unavailable.", e),
            >= 400 and < 500 => new SubscriptionException(status, detail ?? "The billing system rejected the request.", e),
            _ => new SubscriptionException(502, "The billing system is unavailable.", e),
        };
    }
}
