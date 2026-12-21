using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Subscribe / list flows over Maxio Advanced Billing. Order for every write: claim -> SDK call -> record result.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int PageSize = 200;
    private const int MaxPages = 10;
    private const string PlaceholderLastName = "Customer";
    private static readonly TimeSpan StaleClaimAfter = TimeSpan.FromMinutes(5);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, CatalogContext db,
        UserManager<ApplicationUser> users, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<PlanList> ListPlansAsync(CancellationToken ct) =>
        Bounded(c => FetchPlansAsync(c), ct);

    private async Task<PlanList> FetchPlansAsync(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlanDto>();
        var truncated = false;
        try
        {
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) { truncated = true; break; }
                var items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                        Page = page,
                        PerPage = PageSize,
                    }, cancellationToken: ct);
                foreach (var item in items)
                {
                    var p = item.Product;
                    if (string.IsNullOrEmpty(p.Handle)) continue;
                    plans.Add(new SubscriptionPlanDto
                    {
                        Handle = p.Handle,
                        Name = p.Name,
                        Description = p.Description,
                        PriceInCents = p.PriceInCents,
                        Price = p.PriceInCents is long c ? c / 100m : null,
                        Interval = p.Interval,
                        IntervalUnit = p.IntervalUnit?.Value,
                        RequiresPaymentMethod = p.RequireCreditCard,
                    });
                }
                if (items.Count < PageSize) break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not SubscriptionException)
        {
            throw Translate(ex, "list plans");
        }
        return new PlanList(plans, truncated);
    }

    // ------------------------------------------------------------ subscribe

    public Task<SubscribeResult> SubscribeAsync(string? userName, string? planHandle, CancellationToken ct) =>
        Bounded(c => SubscribeCoreAsync(userName, planHandle, c), ct);

    private async Task<SubscribeResult> SubscribeCoreAsync(string? userName, string? planHandle, CancellationToken ct)
    {
        var user = await ResolveUserAsync(userName);
        var handle = string.IsNullOrWhiteSpace(planHandle) ? _settings.DefaultPlanHandle : planHandle.Trim();
        if (string.IsNullOrWhiteSpace(handle))
            throw new SubscriptionException(400, "planHandle is required.");

        // Invariant: the handle must be one of the plans Maxio currently offers for the configured family.
        var plans = await FetchPlansAsync(ct);
        if (!plans.Plans.Any(p => string.Equals(p.Handle, handle, StringComparison.Ordinal)))
        {
            if (plans.IsTruncated)
                throw new SubscriptionException(503, "Plans could not be fully loaded; try again later.");
            throw new SubscriptionException(400, $"Unknown plan '{handle}'.");
        }
        handle = plans.Plans.First(p => string.Equals(p.Handle, handle, StringComparison.Ordinal)).Handle;

        var subscriptionRef = $"eshop:{user.Id}:{handle}";
        var claimKey = $"{user.Id}|{handle}";

        // CLAIM (insert-or-refuse on the primary key) before any Maxio write.
        var claimed = await TryClaimSubscriptionAsync(claimKey, ct);
        var claim = await _db.MaxioSubscriptionClaims.FirstAsync(c => c.ClaimKey == claimKey, ct);
        if (!claimed)
        {
            // Second caller (double-click / retry): settle from Maxio instead of creating.
            var existing = await FindSubscriptionAsync(subscriptionRef, user, handle, ct);
            if (existing is not null)
            {
                await CompleteSubscriptionClaimAsync(claim, existing, ct);
                return new SubscribeResult(ToDto(existing), true);
            }
            if (DateTime.UtcNow - claim.CreatedUtc < StaleClaimAfter)
                throw new SubscriptionException(409, "A subscription request for this plan is already in progress.");
            // Stale claim and Maxio has nothing: take it over.
            claim.CreatedUtc = DateTime.UtcNow;
            claim.State = ClaimState.Pending;
            await _db.SaveChangesAsync(ct);
        }

        int customerId;
        try
        {
            customerId = await EnsureCustomerAsync(user, ct);
        }
        catch
        {
            // No subscription write happened: release the claim.
            await ReleaseSubscriptionClaimAsync(claim);
            throw;
        }

        MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(_settings.PaymentCollectionMethod, out var collectionMethod);
        Subscription? sub;
        try
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = handle,
                            CustomerId = customerId,
                            Reference = subscriptionRef,
                            PaymentCollectionMethod = collectionMethod,
                        },
                    },
                }, cancellationToken: ct);
            sub = response.Subscription;
            if (sub is null) throw new SubscriptionException(502, "Maxio returned no subscription."); // -> unknown-outcome path below
        }
        catch (ApiException ex) when (IsDefiniteRefusal(ex))
        {
            await ReleaseSubscriptionClaimAsync(claim);
            throw TranslateRefusal(ex, "create subscription");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Outcome unknown: the write may have landed. Re-read by our reference before returning.
            _logger.LogError(ex, "CreateSubscription outcome unknown for claim {ClaimKey}; reconciling", claimKey);
            sub = await TryFindSubscriptionAsync(subscriptionRef, user, handle, customerId, ct);
            if (sub is null)
            {
                throw new SubscriptionException(202,
                    "The subscription request was sent but its outcome is not yet known; it will be settled on the next request.", ex);
            }
        }

        await CompleteSubscriptionClaimAsync(claim, sub, ct);
        return new SubscribeResult(ToDto(sub), false);
    }

    // -------------------------------------------------------- my subscriptions

    public Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string? userName, CancellationToken ct) =>
        Bounded(c => ListMineCoreAsync(userName, c), ct);

    private async Task<IReadOnlyList<SubscriptionDto>> ListMineCoreAsync(string? userName, CancellationToken ct)
    {
        var user = await ResolveUserAsync(userName);
        try
        {
            var customerId = await ReadCustomerIdByReferenceAsync(user.Id, ct);
            if (customerId is null) return Array.Empty<SubscriptionDto>();
            var subs = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value }, cancellationToken: ct);
            return subs.Where(s => s.Subscription is not null).Select(s => ToDto(s.Subscription!)).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not SubscriptionException)
        {
            throw Translate(ex, "list subscriptions");
        }
    }

    // ------------------------------------------------------------- customer

    private async Task<int> EnsureCustomerAsync(ApplicationUser user, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
            throw new SubscriptionException(422, "The account has no email address, which Maxio requires.");

        var claimed = await TryClaimCustomerAsync(user.Id, ct);
        var claim = await _db.MaxioCustomerClaims.FirstAsync(c => c.UserId == user.Id, ct);
        if (claim.MaxioCustomerId is int known) return known;

        try
        {
            var existing = await ReadCustomerIdByReferenceAsync(user.Id, ct);
            if (existing is int id) return await CompleteCustomerClaimAsync(claim, id, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not SubscriptionException)
        {
            throw Translate(ex, "read customer");
        }

        if (!claimed && DateTime.UtcNow - claim.CreatedUtc < StaleClaimAfter)
            throw new SubscriptionException(409, "Your customer record is being created; try again shortly.");

        var email = user.Email!;
        var local = email.Split('@')[0];
        try
        {
            var response = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                        LastName = PlaceholderLastName,
                        Email = email,
                        Reference = user.Id,
                    },
                },
            }, cancellationToken: ct);
            if (response.Customer.Id is not int id) throw new SubscriptionException(502, "Maxio returned no customer id.");
            return await CompleteCustomerClaimAsync(claim, id, ct);
        }
        catch (ApiException ex) when (IsDefiniteRefusal(ex))
        {
            _db.MaxioCustomerClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw TranslateRefusal(ex, "create customer");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Outcome unknown: re-read by the reference we sent.
            _logger.LogError(ex, "CreateCustomer outcome unknown for user {UserId}; reconciling", user.Id);
            int? found = null;
            try { found = await ReadCustomerIdByReferenceAsync(user.Id, ct); }
            catch (Exception reread) when (reread is not OperationCanceledException)
            {
                _logger.LogError(reread, "Customer reconciliation read failed for user {UserId}", user.Id);
            }
            if (found is int id) return await CompleteCustomerClaimAsync(claim, id, ct);
            throw new SubscriptionException(202, "Customer creation outcome is not yet known; try again shortly.", ex);
        }
    }

    /// <returns>Maxio customer id, or null when Maxio has no customer with this reference (404).</returns>
    private async Task<int?> ReadCustomerIdByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return r.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    // --------------------------------------------------------- subscriptions

    private async Task<Subscription?> FindSubscriptionAsync(string reference, ApplicationUser user, string handle, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
            return r.Subscription;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not SubscriptionException)
        {
            throw Translate(ex, "find subscription");
        }
    }

    private async Task<Subscription?> TryFindSubscriptionAsync(string reference, ApplicationUser user, string handle, int customerId, CancellationToken ct)
    {
        try
        {
            var byRef = await FindSubscriptionAsync(reference, user, handle, ct);
            if (byRef is not null) return byRef;
            var list = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
            return list.Select(s => s.Subscription)
                .FirstOrDefault(s => s is not null && string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal)
                                     && s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Subscription reconciliation read failed for {Reference}", reference);
            return null;
        }
    }

    // ---------------------------------------------------------------- claims

    private async Task<bool> TryClaimCustomerAsync(string userId, CancellationToken ct)
    {
        _db.MaxioCustomerClaims.Add(new MaxioCustomerClaim { UserId = userId });
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) // EF providers raise different types for a duplicate key; existence decides
        {
            _db.ChangeTracker.Clear();
            if (await _db.MaxioCustomerClaims.AnyAsync(c => c.UserId == userId, ct)) return false;
            throw;
        }
    }

    private async Task<bool> TryClaimSubscriptionAsync(string key, CancellationToken ct)
    {
        _db.MaxioSubscriptionClaims.Add(new MaxioSubscriptionClaim { ClaimKey = key });
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) // EF providers raise different types for a duplicate key; existence decides
        {
            _db.ChangeTracker.Clear();
            if (await _db.MaxioSubscriptionClaims.AnyAsync(c => c.ClaimKey == key, ct)) return false;
            throw;
        }
    }

    private async Task<int> CompleteCustomerClaimAsync(MaxioCustomerClaim claim, int id, CancellationToken ct)
    {
        claim.MaxioCustomerId = id;
        claim.State = ClaimState.Completed;
        await _db.SaveChangesAsync(ct);
        return id;
    }

    private async Task CompleteSubscriptionClaimAsync(MaxioSubscriptionClaim claim, Subscription sub, CancellationToken ct)
    {
        claim.MaxioSubscriptionId = sub.Id;
        claim.State = ClaimState.Completed;
        await _db.SaveChangesAsync(ct);
    }

    private async Task ReleaseSubscriptionClaimAsync(MaxioSubscriptionClaim claim)
    {
        try
        {
            _db.MaxioSubscriptionClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not release subscription claim {ClaimKey}", claim.ClaimKey);
        }
    }

    // ----------------------------------------------------------------- helpers

    private async Task<ApplicationUser> ResolveUserAsync(string? userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
            throw new SubscriptionException(401, "Unauthenticated.");
        var user = await _users.FindByNameAsync(userName);
        return user ?? throw new SubscriptionException(401, "Unknown user.");
    }

    private async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(_settings.RequestBudgetSeconds));
        try
        {
            return await call(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new SubscriptionException(504, "The billing system did not answer in time.");
        }
    }

    /// <summary>A 4xx from Maxio on a write: Maxio definitively did not act.</summary>
    private static bool IsDefiniteRefusal(ApiException ex) => (int)ex.StatusCode is >= 400 and < 500;

    private SubscriptionException TranslateRefusal(ApiException ex, string op)
    {
        _logger.LogWarning("Maxio refused {Operation} with HTTP {Status}", op, (int)ex.StatusCode);
        if ((int)ex.StatusCode is 401 or 403) return new SubscriptionException(502, "Billing system unavailable.", ex);
        if ((int)ex.StatusCode == 429) return new SubscriptionException(503, "Billing system is busy; try again later.", ex);
        string? detail = null;
        if (ex is ApiException<CreateSubscriptionError> cs && cs.Error.TryGetErrorListResponse1(out var list) && list is not null)
            detail = string.Join("; ", list.Errors);
        else if (ex is ApiException<CreateCustomerError> cc && cc.Error.TryGetCustomerErrorResponse1(out var cerr) && cerr is not null)
            detail = "customer details were rejected";
        return new SubscriptionException(422, detail is null ? "Maxio rejected the request." : $"Maxio rejected the request: {detail}", ex);
    }

    private SubscriptionException Translate(Exception ex, string op)
    {
        switch (ex)
        {
            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio {Operation} timed out", op);
                return new SubscriptionException(504, "The billing system did not answer in time.", ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Maxio {Operation} connection failure", op);
                return new SubscriptionException(502, "The billing system is unreachable.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio {Operation} credentials problem", op);
                return new SubscriptionException(502, "Billing system unavailable.", ex);
            case ApiException api when (int)api.StatusCode is 401 or 403:
                _logger.LogError("Maxio {Operation} rejected our credentials (HTTP {Status})", op, (int)api.StatusCode);
                return new SubscriptionException(502, "Billing system unavailable.", ex);
            case ApiException api when (int)api.StatusCode == 429:
                _logger.LogWarning("Maxio {Operation} rate limited", op);
                return new SubscriptionException(503, "Billing system is busy; try again later.", ex);
            case ApiException api:
                _logger.LogError(ex, "Maxio {Operation} failed with HTTP {Status}", op, (int)api.StatusCode);
                return new SubscriptionException(502, "The billing system returned an unexpected response.", ex);
            default:
                _logger.LogError(ex, "Unexpected error in {Operation}", op);
                return new SubscriptionException(500, "Unexpected error.", ex);
        }
    }

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents,
        Price = s.ProductPriceInCents is long c ? c / 100m : null,
        State = s.State?.Value,
        NextBillingDate = s.NextAssessmentAt,
        ActivatedAt = s.ActivatedAt,
    };
}
