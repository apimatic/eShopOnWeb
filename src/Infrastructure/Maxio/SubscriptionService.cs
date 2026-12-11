using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Subscription use-cases backed by Maxio Advanced Billing. Every write follows
/// claim (own store, primary key) -> Maxio call -> record the result.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 5;
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(2);
    // Writes are never resent by the SDK; the app reconciles instead.
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, MaxioSettings settings, CatalogContext db,
        UserManager<ApplicationUser> users, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings;
        _db = db;
        _users = users;
        _logger = logger;
    }

    public Task<PlanList> ListPlansAsync(CancellationToken ct) =>
        Bounded(ct, FetchPlansAsync);

    public Task<SubscriptionInfo> SubscribeAsync(string userName, string planHandle, CancellationToken ct) =>
        Bounded(ct, t => SubscribeCoreAsync(userName, planHandle, t));

    public Task<IReadOnlyList<SubscriptionInfo>> ListMySubscriptionsAsync(string userName, CancellationToken ct) =>
        Bounded(ct, t => ListMineCoreAsync(userName, t));

    // ---------------------------------------------------------------- plans

    private async Task<PlanList> FetchPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanInfo>();
        bool truncated = false;
        for (int page = 1; page <= MaxPages; page++)
        {
            IReadOnlyList<ProductResponse> items;
            try
            {
                items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                        Page = page,
                        PerPage = PerPage,
                    }, cancellationToken: ct);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                _logger.LogWarning("Maxio plan list failed with HTTP {Status}", (int)ex.StatusCode);
                throw new SubscriptionException(502, "Subscription plans are temporarily unavailable.", ex);
            }

            foreach (var p in items.Select(i => i.Product))
            {
                // Offered plans: active, with a handle, and subscribable without card capture.
                if (p is null || string.IsNullOrWhiteSpace(p.Handle) || p.ArchivedAt != null || p.RequireCreditCard == true)
                    continue;
                plans.Add(new PlanInfo(p.Handle!, p.Name ?? p.Handle!, p.PriceInCents, p.Interval, p.IntervalUnit?.Value));
            }

            if (items.Count < PerPage) break;
            if (page == MaxPages) truncated = true;
        }
        return new PlanList(plans, truncated);
    }

    // ------------------------------------------------------------ subscribe

    private async Task<SubscriptionInfo> SubscribeCoreAsync(string userName, string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "A plan handle is required.");

        var user = await _users.FindByNameAsync(userName)
            ?? throw new SubscriptionException(401, "Unknown user.");

        // Invariant: the handle must be a plan this app offers (the plan list), not merely one that exists.
        var offered = await FetchPlansAsync(ct);
        var plan = offered.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            if (offered.Truncated)
                throw new SubscriptionException(503, "Could not verify the requested plan; try again later.");
            throw new SubscriptionException(404, $"Plan '{planHandle}' is not available.");
        }

        var customerId = await EnsureCustomerAsync(user, ct);

        // A subscription from an earlier run (or another path) still counts: the in-memory store forgets.
        var existing = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        if (existing.Any(r => r.Subscription is { } s && IsLive(s) &&
                              string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal)))
        {
            throw new DuplicateException($"You already have a live subscription to plan '{plan.Handle}'.");
        }

        var claim = await ClaimSubscriptionAsync(UserKey(user), plan.Handle, ct);

        Subscription? created;
        try
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            Reference = claim.Reference,
                            // No card capture in this flow: bill by invoice (remittance) instead of charging a card
                            // at signup (business rules createSubscription.19/.40/.43).
                            PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance,
                        },
                    },
                }, NoRetry, ct);
            created = response.Subscription;
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            // The provider answered: it refused, so nothing exists. Release the claim.
            await ReleaseAsync(claim);
            var detail = ex.Error.Match(
                onErrorListResponse1: e => string.Join("; ", e.Errors),
                otherwise: raw => $"HTTP {(int)raw.StatusCode}");
            _logger.LogWarning("Maxio CreateSubscription refused: HTTP {Status}: {Detail}", (int)ex.StatusCode, detail);
            throw (int)ex.StatusCode == 422
                ? new SubscriptionException(422, "The billing system rejected the subscription: " + detail, ex)
                : new SubscriptionException(502, "Subscription could not be created right now.", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            // 2xx with an unreadable body means the write may have landed; otherwise a refusal.
            if ((int)ex.StatusCode is >= 200 and < 300)
                return await SettleAfterUnknownAsync(claim, plan, ex, ct);
            await ReleaseAsync(claim);
            throw new SubscriptionException(502, "Subscription could not be created right now.", ex);
        }
        catch (ApiException ex)
        {
            await ReleaseAsync(claim);
            throw new SubscriptionException((int)ex.StatusCode == 429 ? 503 : 502,
                "Subscription could not be created right now.", ex);
        }
        catch (SdkConnectionException ex)
        {
            // Includes SdkTimeoutException: the write may still have landed.
            return await SettleAfterUnknownAsync(claim, plan, ex, ct);
        }

        if (created is null)
            return await SettleAfterUnknownAsync(claim, plan, null, ct);

        await RecordCompletedAsync(claim, created.Id);
        _logger.LogInformation("Subscribed user {UserKey} to {Plan} (state {State})", UserKey(user), plan.Handle, created.State?.Value);
        return ToInfo(created, plan);
    }

    /// <summary>Re-reads the subscription by the reference we sent; otherwise leaves the claim Unknown.</summary>
    private async Task<SubscriptionInfo> SettleAfterUnknownAsync(MaxioSubscriptionLink claim, PlanInfo plan, Exception? cause, CancellationToken ct)
    {
        try
        {
            var found = await FindSubscriptionAsync(claim.Reference, ct);
            if (found is not null)
            {
                await RecordCompletedAsync(claim, found.Id);
                return ToInfo(found, plan);
            }
        }
        catch (Exception ex) when (ex is SdkException or SubscriptionException)
        {
            _logger.LogWarning(ex, "Could not reconcile subscription claim for {UserKey}/{Plan}", claim.UserKey, claim.PlanHandle);
        }

        claim.Status = LinkStatus.Unknown;
        await SaveQuietlyAsync();
        throw new SubscriptionException(503,
            "The outcome of the subscription request is not yet known; check /api/my-subscriptions shortly before retrying.", cause);
    }

    private async Task<MaxioSubscriptionLink> ClaimSubscriptionAsync(string userKey, string planHandle, CancellationToken ct)
    {
        var claim = new MaxioSubscriptionLink
        {
            UserKey = userKey,
            PlanHandle = planHandle,
            Reference = "eshop-sub-" + Guid.NewGuid().ToString("N"),
            Status = LinkStatus.Pending,
        };
        _db.MaxioSubscriptionLinks.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return claim;
        }
        catch (Exception ex) when (IsClaimRefused(ex))
        {
            _db.Entry(claim).State = EntityState.Detached; // the second claim is refused by the primary key
        }

        var existing = await _db.MaxioSubscriptionLinks.FindAsync(new object[] { userKey, planHandle }, ct);
        if (existing is null)
            throw new SubscriptionException(503, "Could not record the subscription request; try again.");
        if (existing.Status == LinkStatus.Completed)
            throw new DuplicateException($"You already subscribed to plan '{planHandle}'.");
        if (existing.Status == LinkStatus.Pending && DateTimeOffset.UtcNow - existing.CreatedAt < StaleClaim)
            throw new DuplicateException("A subscription request for this plan is already in progress.");

        // Unknown or stale Pending: settle against Maxio before deciding.
        var found = await FindSubscriptionAsync(existing.Reference, ct);
        if (found is not null)
        {
            await RecordCompletedAsync(existing, found.Id);
            throw new DuplicateException($"You already subscribed to plan '{planHandle}'.");
        }
        existing.Status = LinkStatus.Pending;
        existing.CreatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        return existing;
    }

    private async Task<Subscription?> FindSubscriptionAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
            return r.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    // ------------------------------------------------------------- customer

    private async Task<int> EnsureCustomerAsync(ApplicationUser user, CancellationToken ct)
    {
        var existing = await _db.MaxioCustomerLinks.FindAsync(new object[] { UserKey(user) }, ct);
        if (existing is { Status: LinkStatus.Completed, MaxioCustomerId: { } done })
            return done;

        var link = existing;
        if (link is null)
        {
            link = new MaxioCustomerLink
            {
                UserKey = UserKey(user),
                Reference = CustomerReference(user),
                Status = LinkStatus.Pending,
            };
            _db.MaxioCustomerLinks.Add(link);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (IsClaimRefused(ex))
            {
                _db.Entry(link).State = EntityState.Detached; // refused by the primary key
                link = await _db.MaxioCustomerLinks.FindAsync(new object[] { UserKey(user) }, ct)
                       ?? throw new SubscriptionException(503, "Could not record the customer; try again.");
                if (link is { Status: LinkStatus.Completed, MaxioCustomerId: { } other })
                    return other;
                if (link.Status == LinkStatus.Pending && DateTimeOffset.UtcNow - link.CreatedAt < StaleClaim)
                    throw new DuplicateException("A subscription request for your account is already in progress.");
            }
        }
        else if (existing!.Status == LinkStatus.Pending && DateTimeOffset.UtcNow - existing.CreatedAt < StaleClaim)
        {
            throw new DuplicateException("A subscription request for your account is already in progress.");
        }

        // We hold the claim (or are settling an Unknown/stale one): look up by reference, create only on a miss.
        var id = await ReadCustomerIdAsync(link.Reference, ct);
        if (id is null)
        {
            try
            {
                id = await CreateCustomerAsync(user, link.Reference, ct);
            }
            catch (ApiException<CreateCustomerError> ex)
            {
                await ReleaseAsync(link);
                _logger.LogWarning("Maxio CreateCustomer refused: HTTP {Status}", (int)ex.StatusCode);
                throw (int)ex.StatusCode == 422
                    ? new SubscriptionException(422, "The billing system rejected the customer details for this account.", ex)
                    : new SubscriptionException(502, "Customer could not be created right now.", ex);
            }
            catch (ResponseDeserializationException ex)
            {
                if ((int)ex.StatusCode is >= 200 and < 300)
                {
                    id = await ReconcileCustomerAsync(link, ex, ct);
                }
                else
                {
                    await ReleaseAsync(link);
                    throw new SubscriptionException(502, "Customer could not be created right now.", ex);
                }
            }
            catch (ApiException ex)
            {
                await ReleaseAsync(link);
                throw new SubscriptionException((int)ex.StatusCode == 429 ? 503 : 502, "Customer could not be created right now.", ex);
            }
            catch (SdkConnectionException ex)
            {
                // The create may have landed: re-read by reference before reporting anything.
                id = await ReconcileCustomerAsync(link, ex, ct);
            }
        }

        link.MaxioCustomerId = id;
        link.Status = LinkStatus.Completed;
        await _db.SaveChangesAsync(ct);
        return id!.Value;
    }

    private async Task<int?> ReconcileCustomerAsync(MaxioCustomerLink link, Exception cause, CancellationToken ct)
    {
        int? id = null;
        try { id = await ReadCustomerIdAsync(link.Reference, ct); }
        catch (Exception re) when (re is SdkException) { _logger.LogWarning(re, "Customer reconcile failed"); }
        if (id is null)
        {
            link.Status = LinkStatus.Unknown;
            await SaveQuietlyAsync();
            throw new SubscriptionException(503, "Your billing account is being set up; please retry shortly.", cause);
        }
        return id;
    }

    private async Task<int?> ReadCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return r.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // a genuine miss; an unreadable answer is NOT a miss and propagates
        }
    }

    private async Task<int?> CreateCustomerAsync(ApplicationUser user, string reference, CancellationToken ct)
    {
        var email = user.Email ?? user.UserName ?? throw new SubscriptionException(400, "Account has no email address.");
        var local = email.Split('@')[0];
        var r = await _client.Customers.CreateCustomer(
            new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        // Identity holds no names: derived placeholders (see plan, assumption 3).
                        FirstName = string.IsNullOrWhiteSpace(local) ? "eShop" : local,
                        LastName = "Shopper",
                        Email = email,
                        Reference = reference,
                    },
                },
            }, NoRetry, ct);
        return r.Customer.Id;
    }

    // ------------------------------------------------------- my-subscriptions

    private async Task<IReadOnlyList<SubscriptionInfo>> ListMineCoreAsync(string userName, CancellationToken ct)
    {
        var user = await _users.FindByNameAsync(userName)
            ?? throw new SubscriptionException(401, "Unknown user.");

        var link = await _db.MaxioCustomerLinks.FindAsync(new object[] { UserKey(user) }, ct);
        int? customerId = link is { Status: LinkStatus.Completed } ? link.MaxioCustomerId : null;
        // After a restart the in-memory link is gone: re-resolve by the deterministic reference (read-only).
        customerId ??= await ReadCustomerIdAsync(link?.Reference ?? CustomerReference(user), ct);
        if (customerId is null)
            return Array.Empty<SubscriptionInfo>();

        var subs = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value }, cancellationToken: ct);
        return subs.Where(r => r.Subscription is not null).Select(r => ToInfo(r.Subscription!, null)).ToList();
    }

    // -------------------------------------------------------------- helpers

    /// <summary>
    /// The store refusing a second claim: SQL providers raise DbUpdateException on the primary-key violation,
    /// the in-memory provider raises ArgumentException (duplicate key).
    /// </summary>
    private static bool IsClaimRefused(Exception ex) => ex is DbUpdateException or ArgumentException;

    /// <summary>
    /// Stable, opaque key for a user: a hash of the normalized user name. Identity ids are not stable
    /// across re-seeds (in-memory dev database), the user name is; the hash keeps PII out of Maxio URLs and logs.
    /// </summary>
    private static string UserKey(ApplicationUser user)
    {
        var name = (user.NormalizedUserName ?? user.UserName ?? user.Id).ToUpperInvariant();
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(name));
        return Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    private static string CustomerReference(ApplicationUser user) => "eshop-user-" + UserKey(user);

    private static bool IsLive(Subscription s) =>
        s.State is null || !(s.State.Is("canceled") || s.State.Is("expired") || s.State.Is("failed_to_create"));

    private static SubscriptionInfo ToInfo(Subscription s, PlanInfo? plan) => new(
        s.Id,
        s.Product?.Handle ?? plan?.Handle,
        s.Product?.Name ?? plan?.Name,
        s.ProductPriceInCents ?? s.Product?.PriceInCents ?? plan?.PriceInCents,
        s.State?.Value,
        s.NextAssessmentAt ?? s.CurrentPeriodEndsAt);

    private async Task RecordCompletedAsync(MaxioSubscriptionLink link, int? subscriptionId)
    {
        link.MaxioSubscriptionId = subscriptionId;
        link.Status = LinkStatus.Completed;
        await SaveQuietlyAsync();
    }

    private async Task ReleaseAsync(MaxioSubscriptionLink claim)
    {
        _db.MaxioSubscriptionLinks.Remove(claim);
        await SaveQuietlyAsync();
    }

    private async Task ReleaseAsync(MaxioCustomerLink claim)
    {
        _db.MaxioCustomerLinks.Remove(claim);
        await SaveQuietlyAsync();
    }

    /// <summary>The provider already acted; a failed local save must not hide that. Unknown rows are re-settled later.</summary>
    private async Task SaveQuietlyAsync()
    {
        try { await _db.SaveChangesAsync(CancellationToken.None); }
        catch (DbUpdateException ex) { _logger.LogError(ex, "Failed to persist subscription link state"); }
    }

    /// <summary>One total budget for everything a request does, and the single place SDK failures become ours.</summary>
    private async Task<T> Bounded<T>(CancellationToken ct, Func<CancellationToken, Task<T>> call)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_settings.RequestBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new SubscriptionException(504, "The billing system did not answer in time.");
        }
        catch (SdkTimeoutException ex)
        {
            throw new SubscriptionException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new SubscriptionException(503, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or were refused");
            throw new SubscriptionException(502, "The billing system is unavailable.", ex);
        }
        catch (ApiException ex)
        {
            // Includes ResponseDeserializationException and any Case A/B error not handled at the call site.
            _logger.LogWarning(ex, "Maxio call failed with HTTP {Status}", (int)ex.StatusCode);
            throw new SubscriptionException((int)ex.StatusCode == 429 ? 503 : 502, "The billing system returned an error.", ex);
        }
    }
}
