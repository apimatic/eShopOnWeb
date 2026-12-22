using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>
/// The hero flow: enroll the authenticated shopper in a plan, idempotently, and list what they
/// hold. Every call follows claim → SDK call → record the result: the claim row
/// (<see cref="MaxioSubscriptionClaim"/>, primary key "{userId}:{productHandle}") is written
/// BEFORE any Maxio enrollment call, so the store's duplicate-key refusal — enforced by every
/// provider this app runs against, the in-memory one included — stops the second click of a
/// double-click before it reaches the provider. The claim's deterministic reference is the same
/// value sent on enrollment (CreateSubscription) and searched by the reconciliation re-read
/// (FindSubscription), so an ambiguous write outcome is settled inside the failing call's own
/// path, and the claim is released when the provider definitively refuses.
/// </summary>
public class MaxioSubscriptionService
{
    /// <summary>
    /// A Pending claim older than this is treated as an abandoned (crashed) attempt and taken over
    /// by the next caller, after a reference re-read tries to settle it first.
    /// </summary>
    private static readonly TimeSpan StaleClaimAge = TimeSpan.FromMinutes(5);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioPlanService _planService;
    private readonly MaxioCustomerService _customerService;
    private readonly ISubscriptionUserContext _userContext;
    private readonly AppIdentityDbContext _dbContext;
    private readonly MaxioCallRunner _callRunner;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        MaxioAdvancedBillingClient client,
        MaxioPlanService planService,
        MaxioCustomerService customerService,
        ISubscriptionUserContext userContext,
        AppIdentityDbContext dbContext,
        MaxioCallRunner callRunner,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _planService = planService;
        _customerService = customerService;
        _userContext = userContext;
        _dbContext = dbContext;
        _callRunner = callRunner;
        _logger = logger;
    }

    /// <summary>
    /// Subscribes the authenticated user to a plan. The plan handle must be one the configured
    /// product family offers (cross-operation invariant, checked before any claim or write).
    /// Returns the confirmed subscription: plan, price, state and next billing date.
    /// </summary>
    public async Task<SubscriptionDto> SubscribeAsync(string productHandle, Guid correlationId, CancellationToken cancellationToken = default)
    {
        var user = await _userContext.GetAsync(cancellationToken);

        // Cross-operation invariant: the caller-supplied plan handle must be one the plan listing
        // returned for the configured family — checked before any claim or write.
        await _planService.EnsurePlanOfferedAsync(productHandle, correlationId, cancellationToken);

        var claimKey = $"{user.UserId}:{productHandle}";
        var acquisition = await AcquireOrTakeOverClaimAsync(claimKey, productHandle, correlationId, cancellationToken);
        if (acquisition.Replayed is { } replayed)
        {
            return replayed;
        }

        var claim = acquisition.Claim;

        // Ensure the Maxio customer exists before enrolling. If this fails, no subscription write
        // was attempted — release the claim so a retry is not blocked.
        int customerId;
        try
        {
            customerId = await _customerService.EnsureCustomerAsync(user, correlationId, cancellationToken);
        }
        catch
        {
            await ReleaseClaimAsync(claim);
            throw;
        }

        // Enroll.
        try
        {
            var response = await _callRunner.RunAsync(
                ct => _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                // The validated plan handle; nothing required is left out. No
                                // payment-profile fields are sent (no card capture, no 3-DS in
                                // scope). The collection-type enum is the one documented field
                                // that changes collection away from charging a card at signup —
                                // the sandbox rejected the default posture with 422 "No payment
                                // method was on file for the $299.00 balance" despite
                                // Product.RequireCreditCard=false (plan Assumption 5, revised by
                                // re-plan: carry Remittance once; hard stop if the 422 recurs).
                                ProductHandle = productHandle,
                                CustomerId = customerId,
                                Reference = claim.Reference,
                                PaymentCollectionMethod = CollectionMethod.Remittance
                            }
                        }
                    },
                    cancellationToken: ct),
                cancellationToken);

            if (response.Subscription is { } subscription && subscription.Id is int subscriptionId)
            {
                await SettleClaimAsync(claim, subscriptionId);
                _logger.LogInformation(
                    "Created Maxio subscription '{SubscriptionId}' (state {State}) for user '{UserId}' plan '{ProductHandle}' (correlation {CorrelationId}).",
                    subscriptionId, subscription.State?.ToString(), user.UserId, productHandle, correlationId);
                return MapSubscription(subscription);
            }

            throw new MaxioProviderException("The billing provider returned a subscription response without an id.", 502);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            if (ex.Error.TryGetErrorListResponseModel(out var errorList))
            {
                // Definitive rejection (422 typed body) — release the claim and surface the provider's message.
                await ReleaseClaimAsync(claim);
                var detail = errorList.Errors is { Count: > 0 }
                    ? string.Join("; ", errorList.Errors)
                    : "the request was rejected";
                _logger.LogError(ex, "Maxio subscription creation rejected for user '{UserId}' plan '{ProductHandle}': {Detail} (correlation {CorrelationId}).",
                    user.UserId, productHandle, detail, correlationId);
                throw new MaxioProviderException($"The billing provider rejected the subscription: {detail}", (int)ex.StatusCode, ex);
            }

            // Other typed statuses on a write are ambiguous — settle by reference re-read.
            return await ReconcileAsync(claim, correlationId, cancellationToken, ex);
        }
        catch (SdkTimeoutException ex)
        {
            return await ReconcileAsync(claim, correlationId, cancellationToken, ex);
        }
        catch (SdkConnectionException ex)
        {
            return await ReconcileAsync(claim, correlationId, cancellationToken, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            return await ReconcileAsync(claim, correlationId, cancellationToken, ex);
        }
        catch (AuthSchemeException ex)
        {
            // Our credential is missing or could not be applied — nothing was sent; definitive.
            await ReleaseClaimAsync(claim);
            _logger.LogError(ex, "Maxio credentials missing or rejected (correlation {CorrelationId}).", correlationId);
            throw new MaxioProviderException("The billing provider could not be reached with the configured credentials.", 502, ex);
        }
        catch (SdkException ex)
        {
            // Safety net for any other SDK-raised failure on a write: outcome unknown → reconcile.
            return await ReconcileAsync(claim, correlationId, cancellationToken, ex);
        }
    }

    /// <summary>
    /// Lists the authenticated user's subscriptions. Resolves the caller's Maxio customer; when no
    /// customer exists yet (the user never subscribed), the list is empty — no customer is created here.
    /// </summary>
    public async Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(Guid correlationId, CancellationToken cancellationToken = default)
    {
        var user = await _userContext.GetAsync(cancellationToken);

        int customerId;
        try
        {
            var response = await _callRunner.RunAsync(
                ct => _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = user.UserId },
                    cancellationToken: ct),
                cancellationToken);

            if (response.Customer is not { } customer || customer.Id is not int id)
            {
                throw new MaxioProviderException("The billing provider returned a customer response without an id.", 502);
            }

            customerId = id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogInformation("No Maxio customer yet for user '{UserId}' — no subscriptions to list (correlation {CorrelationId}).",
                user.UserId, correlationId);
            return Array.Empty<SubscriptionDto>();
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Maxio customer lookup by reference '{Reference}' failed while listing subscriptions (correlation {CorrelationId}).",
                user.UserId, correlationId);
            throw new MaxioProviderException("The billing provider could not be reached to list the subscriptions.", 502, ex);
        }

        try
        {
            var subscriptionResponses = await _callRunner.RunAsync(
                ct => _client.Customers.ListCustomerSubscriptions(
                    new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                    cancellationToken: ct),
                cancellationToken);

            var subscriptions = new List<SubscriptionDto>();
            foreach (var subscriptionResponse in subscriptionResponses)
            {
                if (subscriptionResponse.Subscription is { } subscription && subscription.Id is int subscriptionId)
                {
                    subscriptions.Add(MapSubscription(subscription));
                }
            }

            _logger.LogInformation("Listed {Count} Maxio subscription(s) for customer {CustomerId} (correlation {CorrelationId}).",
                subscriptions.Count, customerId, correlationId);
            return subscriptions;
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Maxio subscription listing failed for customer {CustomerId} (correlation {CorrelationId}).",
                customerId, correlationId);
            throw new MaxioProviderException("The billing provider could not be reached to list the subscriptions.", 502, ex);
        }
    }

    /// <summary>
    /// Outcome of the claim step: the claim row this caller owns, plus the subscription DTO when an
    /// existing claim was replayed instead (the caller then returns it without enrolling).
    /// </summary>
    private sealed record ClaimAcquisition(MaxioSubscriptionClaim Claim, SubscriptionDto? Replayed);

    /// <summary>
    /// Claim → record-result flow for enrollment: insert the claim row; on the store's
    /// duplicate-key refusal, replay a Done claim (reference re-read), settle-or-refuse a fresh
    /// Pending one, take over a stale Pending one, or reuse a Failed row.
    /// </summary>
    private async Task<ClaimAcquisition> AcquireOrTakeOverClaimAsync(string claimKey, string productHandle, Guid correlationId, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var claim = new MaxioSubscriptionClaim
        {
            ClaimKey = claimKey,
            // The deterministic reconciliation key: sent on enrollment, searched by the re-read.
            Reference = claimKey,
            State = MaxioClaimState.Pending,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };

        try
        {
            _dbContext.MaxioSubscriptionClaims.Add(claim);
            await _dbContext.SaveChangesAsync(cancellationToken);
            return new ClaimAcquisition(claim, null);
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            // Primary-key refusal: another caller already holds the claim for this user+plan.
            // SQL Server surfaces the duplicate key as a DbUpdateException; the in-memory
            // provider surfaces the store's raw duplicate-key ArgumentException — the reload
            // below is the real check that this was a duplicate refusal.
            _dbContext.Entry(claim).State = EntityState.Detached;

            var existingClaim = await _dbContext.MaxioSubscriptionClaims
                .FirstOrDefaultAsync(c => c.ClaimKey == claimKey, cancellationToken);

            if (existingClaim is null)
            {
                // Not a duplicate refusal (or the row is gone) — surface the original fault.
                throw new MaxioProviderException("The subscription billing claim store rejected the request unexpectedly.", 500, ex);
            }

            if (existingClaim.State == MaxioClaimState.Done)
            {
                // Idempotent replay: one subscription per user+plan — re-read and return the existing one.
                var replayed = await TryReplayAsync(existingClaim, correlationId, cancellationToken);
                if (replayed is not null)
                {
                    _logger.LogInformation("Replayed existing Maxio subscription for claim '{ClaimKey}' (correlation {CorrelationId}).",
                        claimKey, correlationId);
                    return new ClaimAcquisition(existingClaim, replayed);
                }

                // The claim said Done but the provider holds no subscription for the reference —
                // divergent state. TryReplayAsync reset the claim to Pending; re-enroll below.
                _logger.LogWarning("Claim '{ClaimKey}' was Done but no subscription exists for reference '{Reference}' — re-enrolling (correlation {CorrelationId}).",
                    claimKey, existingClaim.Reference, correlationId);
                return new ClaimAcquisition(existingClaim, null);
            }

            if (existingClaim.State == MaxioClaimState.Pending)
            {
                if (DateTime.UtcNow - existingClaim.UpdatedAtUtc < StaleClaimAge)
                {
                    // The first attempt may still be in flight — settle by reference re-read if the
                    // subscription landed; otherwise refuse (409 via the repo's DuplicateException).
                    var replayed = await TryReplayAsync(existingClaim, correlationId, cancellationToken);
                    if (replayed is not null)
                    {
                        return new ClaimAcquisition(existingClaim, replayed);
                    }

                    throw new DuplicateException($"A subscription request for plan '{productHandle}' is already in progress.");
                }

                // Stale Pending (crashed attempt): take the claim over.
                _logger.LogWarning("Taking over stale Maxio subscription claim '{ClaimKey}' (age {Age}, correlation {CorrelationId}).",
                    claimKey, DateTime.UtcNow - existingClaim.UpdatedAtUtc, correlationId);
                existingClaim.UpdatedAtUtc = DateTime.UtcNow;
                await _dbContext.SaveChangesAsync(cancellationToken);
                return new ClaimAcquisition(existingClaim, null);
            }

            // Failed: the previous attempt was definitively refused — reuse the row as a fresh claim.
            existingClaim.State = MaxioClaimState.Pending;
            existingClaim.SubscriptionId = null;
            existingClaim.UpdatedAtUtc = DateTime.UtcNow;
            await _dbContext.SaveChangesAsync(cancellationToken);
            return new ClaimAcquisition(existingClaim, null);
        }
    }

    /// <summary>
    /// Settles an ambiguous CreateSubscription outcome inside the failing call's own path, before
    /// returning: re-read with <see cref="MaxioAdvancedBillingClient.Subscriptions"/>.FindSubscription
    /// by the reference that was sent. Found → record the claim result and return success.
    /// Definitive miss (TryGetNoContent, 404) → not created: release the claim and surface the
    /// failure. Re-read itself failing → the outcome remains unknown: the claim stays Pending and
    /// a later attempt's stale-claim takeover plus this same re-read settles it.
    /// </summary>
    private async Task<SubscriptionDto> ReconcileAsync(MaxioSubscriptionClaim claim, Guid correlationId, CancellationToken cancellationToken, Exception? cause = null)
    {
        _logger.LogWarning(cause,
            "Maxio subscription write outcome unknown — re-reading by reference '{Reference}' (correlation {CorrelationId}).",
            claim.Reference, correlationId);

        try
        {
            var response = await _callRunner.RunAsync(
                ct => _client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = claim.Reference },
                    cancellationToken: ct),
                cancellationToken);

            if (response.Subscription is { } subscription && subscription.Id is int subscriptionId)
            {
                await SettleClaimAsync(claim, subscriptionId);
                _logger.LogWarning(
                    "Reconciled ambiguous Maxio subscription write: subscription '{SubscriptionId}' found by reference '{Reference}' (correlation {CorrelationId}).",
                    subscriptionId, claim.Reference, correlationId);
                return MapSubscription(subscription);
            }

            throw new MaxioProviderException("The billing provider's outcome for the subscription is temporarily unknown. Please try again shortly.", 503);
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
        {
            // The write definitively did not land — release the claim and surface the failure.
            await ReleaseClaimAsync(claim);
            _logger.LogWarning(
                "Reconciliation found no subscription by reference '{Reference}' — the write did not land (correlation {CorrelationId}).",
                claim.Reference, correlationId);
            throw new MaxioProviderException("The billing provider did not record the subscription. Please try again.", 502);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex,
                "Reconciliation read for reference '{Reference}' also failed — outcome remains unknown; claim left Pending (correlation {CorrelationId}).",
                claim.Reference, correlationId);
            throw new MaxioProviderException("The billing provider's outcome is temporarily unknown. Please try again shortly.", 503, ex);
        }
    }

    /// <summary>
    /// Reference re-read used when a second caller meets an existing claim. Returns the mapped
    /// subscription when the provider holds one (settling the claim Done); returns null on a
    /// definitive miss — resetting a Done claim to Pending when the provider does not know the
    /// subscription (divergent state, re-enroll follows). Failures other than 404 propagate; the
    /// claim stays Pending and is settled by a later attempt.
    /// </summary>
    private async Task<SubscriptionDto?> TryReplayAsync(MaxioSubscriptionClaim claim, Guid correlationId, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _callRunner.RunAsync(
                ct => _client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = claim.Reference },
                    cancellationToken: ct),
                cancellationToken);

            if (response.Subscription is { } subscription && subscription.Id is int subscriptionId)
            {
                if (claim.State != MaxioClaimState.Done)
                {
                    await SettleClaimAsync(claim, subscriptionId);
                    _logger.LogWarning(
                        "Settled in-flight Maxio subscription claim '{ClaimKey}' by reference re-read (subscription {SubscriptionId}, correlation {CorrelationId}).",
                        claim.ClaimKey, subscriptionId, correlationId);
                }

                return MapSubscription(subscription);
            }

            throw new MaxioProviderException("The billing provider returned a subscription response without an id.", 502);
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
        {
            if (claim.State == MaxioClaimState.Done)
            {
                // Divergence: claim Done but the provider holds no subscription for the reference —
                // reset to Pending so the current caller re-enrolls.
                claim.State = MaxioClaimState.Pending;
                claim.SubscriptionId = null;
                claim.UpdatedAtUtc = DateTime.UtcNow;
                await _dbContext.SaveChangesAsync(cancellationToken);
            }

            return null;
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Subscription re-read by reference '{Reference}' failed (correlation {CorrelationId}).",
                claim.Reference, correlationId);
            throw new MaxioProviderException("The billing provider could not be reached to look up the subscription.", 502, ex);
        }
    }

    private async Task SettleClaimAsync(MaxioSubscriptionClaim claim, int subscriptionId)
    {
        claim.State = MaxioClaimState.Done;
        claim.SubscriptionId = subscriptionId;
        claim.UpdatedAtUtc = DateTime.UtcNow;
        await _dbContext.SaveChangesAsync();
    }

    private async Task ReleaseClaimAsync(MaxioSubscriptionClaim claim)
    {
        _dbContext.MaxioSubscriptionClaims.Remove(claim);
        await _dbContext.SaveChangesAsync();
    }

    private static SubscriptionDto MapSubscription(Subscription subscription) => new()
    {
        Id = subscription.Id ?? 0,
        Reference = subscription.Reference,
        // OpenStringEnum's ToString yields the raw wire value (e.g. "active").
        State = subscription.State?.ToString(),
        ProductName = subscription.Product?.Name,
        ProductHandle = subscription.Product?.Handle,
        PriceInCents = subscription.ProductPriceInCents,
        Interval = subscription.Product?.Interval,
        IntervalUnit = subscription.Product?.IntervalUnit?.ToString(),
        // The Subscription model declares no next_billing_at field; per the integration plan the
        // next billing date is CurrentPeriodEndsAt ("when the next regularly scheduled attempted
        // charge will occur"), falling back to NextAssessmentAt.
        NextBillingAt = subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
        CustomerId = subscription.Customer?.Id
    };
}