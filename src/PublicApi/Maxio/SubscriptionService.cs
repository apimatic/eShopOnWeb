using System;
using System.Collections.Generic;
using System.Linq;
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
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public interface ISubscriptionService
{
    /// <summary>
    /// Ensures a Maxio customer exists for the user, then subscribes them to the plan —
    /// idempotently: a double-click never creates two customers or two subscriptions.
    /// </summary>
    Task<MaxioSubscriptionResult> SubscribeAsync(string userId, string planHandle, Guid correlationId, CancellationToken cancellationToken);

    /// <summary>
    /// Lists the caller's subscriptions from Maxio. Read-only: a user without a Maxio
    /// customer simply has no subscriptions — no customer is created here.
    /// </summary>
    Task<IReadOnlyList<MaxioSubscriptionInfo>> ListMySubscriptionsAsync(string userId, Guid correlationId, CancellationToken cancellationToken);
}

/// <summary>
/// The subscribe capability: ensure-customer (read-by-reference → claim → create),
/// provider-side existing-subscription check, the duplicate claims for both writes
/// (rows in the store this application owns — <see cref="CatalogContext"/> — whose keys
/// the store refuses, including under the EF InMemory provider), and reconciliation of
/// ambiguous writes (a write whose connection failed after the provider may have acted)
/// by re-reading the provider with the reference each write carries.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _catalog;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ISubscriptionPlanService _planService;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        MaxioAdvancedBillingClient client,
        CatalogContext catalog,
        UserManager<ApplicationUser> userManager,
        ISubscriptionPlanService planService,
        ILogger<SubscriptionService> logger)
    {
        _client = client;
        _catalog = catalog;
        _userManager = userManager;
        _planService = planService;
        _logger = logger;
    }

    public async Task<MaxioSubscriptionResult> SubscribeAsync(string userId, string planHandle, Guid correlationId, CancellationToken cancellationToken)
    {
        try
        {
            // One deadline for the whole flow (plans read + ensure-customer + existing check
            // + create); every call inside threads this linked token.
            return await SdkCallBudget.Bounded(
                token => SubscribeCoreAsync(userId, planHandle, correlationId, token),
                cancellationToken);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioBillingException(
                504, "The subscription request did not complete within its time budget.", ex);
        }
    }

    private async Task<MaxioSubscriptionResult> SubscribeCoreAsync(
        string userId, string planHandle, Guid correlationId, CancellationToken cancellationToken)
    {
        // 1. Cross-operation invariant: the plan handle must be one this site offers in the
        //    configured family — re-read through the same plans-list service the catalog
        //    endpoint uses. A handle outside that set is rejected before any Maxio write.
        var plans = await _planService.ListPlansAsync(correlationId, cancellationToken);
        if (!plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal)))
        {
            throw new MaxioBillingException(404, $"Subscription plan '{planHandle}' is not offered by this site.");
        }

        // 2. Ensure a Maxio customer exists for this user (idempotent).
        var customer = await EnsureCustomerAsync(userId, correlationId, cancellationToken);

        // 3. Provider-side idempotency: if the user already holds a live subscription to
        //    this plan, return it instead of writing a second one. This survives process
        //    restarts, where the in-memory claim store starts empty.
        var existing = await FindLiveSubscriptionForPlanAsync(customer.Id, planHandle, correlationId, cancellationToken);
        if (existing is not null)
        {
            return new MaxioSubscriptionResult(existing, AlreadyExisted: true);
        }

        // 4. Claim → SDK call → record the result. The claim is written before the SDK call;
        //    the composite key (user + plan) makes the store refuse a second concurrent claim
        //    before it reaches the provider. The reference is generated here, stored on the
        //    claim, and sent to Maxio as the subscription reference so an ambiguous write can
        //    be settled by FindSubscription(reference).
        var claim = new MaxioSubscriptionClaim
        {
            UserId = userId,
            ProductHandle = planHandle,
            Reference = Guid.NewGuid().ToString(),
            CreatedAt = DateTimeOffset.UtcNow,
        };
        _catalog.MaxioSubscriptionClaims.Add(claim);

        try
        {
            await _catalog.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is DbUpdateException || IsDuplicateKeyException(ex))
        {
            // The store refused this claim: one already exists for user + plan. Detach the
            // failed Added state, or later saves would keep retrying it.
            _catalog.Entry(claim).State = EntityState.Detached;

            var existingClaim = await _catalog.MaxioSubscriptionClaims.AsNoTracking()
                .FirstOrDefaultAsync(
                    c => c.UserId == userId && c.ProductHandle == planHandle,
                    cancellationToken);

            if (existingClaim is null)
            {
                // Cannot happen — the store's duplicate-key rejection proves the row exists.
                // Settle as unknown.
                throw MaxioErrorTranslator.UnknownOutcome(
                    "The subscription request could not be settled; try again shortly.", ex);
            }

            var settled = await TryFindSubscriptionByReferenceAsync(existingClaim.Reference, correlationId, cancellationToken);
            if (settled is not null)
            {
                return new MaxioSubscriptionResult(settled, AlreadyExisted: true);
            }

            throw new MaxioBillingException(409,
                "A subscription request for this plan is already in progress. Try again shortly.");
        }

        // 5. Create the subscription. Payment-profile members are deliberately not sent:
        //    the configured plans do not require a payment method.
        try
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            // Doc-tied members: product_handle ("required, unless a product_id
                            // is given instead"), customer_id ("required, unless a
                            // customer_reference or a set of customer_attributes is given" —
                            // the ensure step runs first), and the claim's reference.
                            ProductHandle = planHandle,
                            CustomerId = customer.Id,
                            Reference = claim.Reference,
                        },
                    },
                },
                cancellationToken: cancellationToken);

            var subscription = response.Subscription;
            if (subscription is null)
            {
                // A 2xx without the subscription member: the create may still have landed.
                var found = await TrySettleUnknownSubscriptionAsync(claim, correlationId, cancellationToken);
                if (found is not null)
                {
                    return new MaxioSubscriptionResult(found, AlreadyExisted: true);
                }

                throw new MaxioBillingException(502,
                    "The billing provider did not return the subscription it was asked to create.");
            }

            var info = MapSubscription(subscription);
            await RecordSubscriptionClaimResultAsync(claim, info, correlationId);

            _logger.LogInformation(
                "Maxio CreateSubscription succeeded: subscription {SubscriptionId}, state {State}, for user {UserId} (correlation {CorrelationId}).",
                info.Id, info.State, userId, correlationId);

            return new MaxioSubscriptionResult(info, AlreadyExisted: false);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            // The server answered with a definitive rejection — the write did not land, so
            // the claim is released and the caller can retry.
            if (ex.Error.TryGetErrorListResponseModel(out var errorModel))
            {
                _logger.LogWarning(
                    "Maxio CreateSubscription rejected (HTTP {StatusCode}): {Errors} (correlation {CorrelationId}).",
                    (int)ex.StatusCode, string.Join("; ", errorModel.Errors), correlationId);

                await ReleaseSubscriptionClaimAsync(claim, correlationId);
                throw new MaxioBillingException((int)ex.StatusCode,
                    "The billing provider rejected the subscription request.", ex);
            }

            _logger.LogError(ex,
                "Maxio CreateSubscription failed: HTTP {StatusCode} (correlation {CorrelationId}).",
                (int)ex.StatusCode, correlationId);

            await ReleaseSubscriptionClaimAsync(claim, correlationId);
            throw MaxioErrorTranslator.FromApiException(ex, "The billing provider rejected the subscription request.");
        }
        catch (ResponseDeserializationException ex)
        {
            if ((int)ex.StatusCode is >= 200 and < 300)
            {
                // A 2xx body that does not match the model: the outcome is unknown — settle it.
                var found = await TrySettleUnknownSubscriptionAsync(claim, correlationId, cancellationToken);
                if (found is not null)
                {
                    return new MaxioSubscriptionResult(found, AlreadyExisted: true);
                }

                throw new MaxioBillingException(502,
                    "The billing provider returned a response that could not be processed.", ex);
            }

            // A non-2xx body that does not match the error model: the provider rejected the
            // request, only the detail was lost — keep the status.
            _logger.LogError(ex,
                "Maxio CreateSubscription returned an unreadable error body: HTTP {StatusCode}, target {TargetType} (correlation {CorrelationId}).",
                (int)ex.StatusCode, ex.TargetType, correlationId);

            await ReleaseSubscriptionClaimAsync(claim, correlationId);
            throw MaxioErrorTranslator.FromApiException(ex, "The billing provider rejected the subscription request.");
        }
        catch (SdkTimeoutException ex)
        {
            // A transport failure on a write leaves the outcome unknown — settle it before
            // reporting anything.
            var found = await TrySettleUnknownSubscriptionAsync(claim, correlationId, cancellationToken);
            if (found is not null)
            {
                return new MaxioSubscriptionResult(found, AlreadyExisted: true);
            }

            throw MaxioErrorTranslator.FromTimeout(ex,
                "The subscription was not created: the billing provider did not answer in time.");
        }
        catch (SdkConnectionException ex)
        {
            var found = await TrySettleUnknownSubscriptionAsync(claim, correlationId, cancellationToken);
            if (found is not null)
            {
                return new MaxioSubscriptionResult(found, AlreadyExisted: true);
            }

            throw MaxioErrorTranslator.FromConnection(ex,
                "The subscription was not created: the billing provider is unreachable.");
        }
        catch (AuthSchemeException ex)
        {
            // Nothing was sent — a definite non-landing.
            await ReleaseSubscriptionClaimAsync(claim, correlationId);
            throw MaxioErrorTranslator.FromCredentials(ex);
        }
    }

    public async Task<IReadOnlyList<MaxioSubscriptionInfo>> ListMySubscriptionsAsync(string userId, Guid correlationId, CancellationToken cancellationToken)
    {
        try
        {
            return await SdkCallBudget.Bounded(
                token => ListMySubscriptionsCoreAsync(userId, correlationId, token),
                cancellationToken);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioBillingException(
                504, "The subscription list request did not complete within its time budget.", ex);
        }
    }

    private async Task<IReadOnlyList<MaxioSubscriptionInfo>> ListMySubscriptionsCoreAsync(
        string userId, Guid correlationId, CancellationToken cancellationToken)
    {
        // Read-only resolution: no customer is created here. A user without a Maxio
        // customer simply has no subscriptions.
        var customer = await TryReadCustomerByReferenceAsync(userId, correlationId, cancellationToken);
        if (customer?.Id is null)
        {
            _logger.LogInformation(
                "Maxio customer not found for user {UserId}; no subscriptions to list (correlation {CorrelationId}).",
                userId, correlationId);
            return Array.Empty<MaxioSubscriptionInfo>();
        }

        var responses = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customer.Id.Value },
            cancellationToken: cancellationToken);

        var subscriptions = responses
            .Select(r => r.Subscription)
            .Where(s => s is not null)
            .Select(MapSubscription)
            .ToList();

        _logger.LogInformation(
            "Maxio ListCustomerSubscriptions returned {Count} subscription(s) for user {UserId} (correlation {CorrelationId}).",
            subscriptions.Count, userId, correlationId);

        return subscriptions;
    }

    // ------------------------------------------------------------------
    // Ensure customer
    // ------------------------------------------------------------------

    private async Task<Customer> EnsureCustomerAsync(string userId, Guid correlationId, CancellationToken cancellationToken)
    {
        // 1. The customer may already exist: the reference is the app user id, so the read
        //    is deterministic across runs and processes.
        var existing = await TryReadCustomerByReferenceAsync(userId, correlationId, cancellationToken);
        if (existing is not null)
        {
            _logger.LogInformation(
                "Maxio customer already exists for user {UserId}: customer {CustomerId} (correlation {CorrelationId}).",
                userId, existing.Id, correlationId);
            return existing;
        }

        // 2. Claim → SDK call → record the result. The claim (primary key = app user id) is
        //    written before the create, so a second concurrent caller is stopped by the store
        //    before it reaches the provider.
        var claim = new MaxioCustomerClaim
        {
            UserId = userId,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        _catalog.MaxioCustomerClaims.Add(claim);

        try
        {
            await _catalog.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is DbUpdateException || IsDuplicateKeyException(ex))
        {
            _catalog.Entry(claim).State = EntityState.Detached;

            // The in-flight request's create may have landed between this read and the claim.
            var settled = await TryReadCustomerByReferenceAsync(userId, correlationId, cancellationToken);
            if (settled is not null)
            {
                return settled;
            }

            throw new MaxioBillingException(409,
                "Customer provisioning is already in progress. Try again shortly.");
        }

        // 3. Create. eShopOnWeb accounts carry no name data; deterministic placeholders
        //    satisfy Maxio's required first/last name fields. The reference is the app user
        //    id — the reconciliation key for an ambiguous write.
        var appUser = await _userManager.FindByNameAsync(userId);
        if (appUser is null)
        {
            throw new UserNotFoundException(userId);
        }

        var email = appUser.Email ?? userId;
        var localPart = userId.Contains('@') ? userId[..userId.IndexOf('@')] : userId;
        var firstName = localPart.Length == 0
            ? "Customer"
            : char.ToUpperInvariant(localPart[0]) + localPart[1..];

        try
        {
            var response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = firstName,
                            LastName = "eShopOnWeb",
                            Email = email,
                            Reference = userId,
                        },
                    },
                },
                cancellationToken: cancellationToken);

            var created = response.Customer;
            if (created is null)
            {
                var found = await TrySettleUnknownCustomerAsync(claim, userId, correlationId, cancellationToken);
                if (found is not null)
                {
                    return found;
                }

                throw new MaxioBillingException(502,
                    "The billing provider did not return the customer it was asked to create.");
            }

            await RecordCustomerClaimResultAsync(claim, created, correlationId);

            _logger.LogInformation(
                "Maxio CreateCustomer succeeded: customer {CustomerId} for user {UserId} (correlation {CorrelationId}).",
                created.Id, userId, correlationId);

            return created;
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            if (ex.Error.TryGetCustomerErrorResponseModel(out var errorModel))
            {
                _logger.LogWarning(
                    "Maxio CreateCustomer rejected (HTTP {StatusCode}, typed error body: {HasBody}) (correlation {CorrelationId}).",
                    (int)ex.StatusCode, errorModel is not null, correlationId);

                await ReleaseCustomerClaimAsync(claim, correlationId);
                throw new MaxioBillingException((int)ex.StatusCode,
                    "The billing provider rejected the customer request.", ex);
            }

            _logger.LogError(ex,
                "Maxio CreateCustomer failed: HTTP {StatusCode} (correlation {CorrelationId}).",
                (int)ex.StatusCode, correlationId);

            await ReleaseCustomerClaimAsync(claim, correlationId);
            throw MaxioErrorTranslator.FromApiException(ex, "The billing provider rejected the customer request.");
        }
        catch (ResponseDeserializationException ex)
        {
            if ((int)ex.StatusCode is >= 200 and < 300)
            {
                var found = await TrySettleUnknownCustomerAsync(claim, userId, correlationId, cancellationToken);
                if (found is not null)
                {
                    return found;
                }

                throw new MaxioBillingException(502,
                    "The billing provider returned a response that could not be processed.", ex);
            }

            _logger.LogError(ex,
                "Maxio CreateCustomer returned an unreadable error body: HTTP {StatusCode}, target {TargetType} (correlation {CorrelationId}).",
                (int)ex.StatusCode, ex.TargetType, correlationId);

            await ReleaseCustomerClaimAsync(claim, correlationId);
            throw MaxioErrorTranslator.FromApiException(ex, "The billing provider rejected the customer request.");
        }
        catch (SdkTimeoutException ex)
        {
            var found = await TrySettleUnknownCustomerAsync(claim, userId, correlationId, cancellationToken);
            if (found is not null)
            {
                return found;
            }

            throw MaxioErrorTranslator.FromTimeout(ex,
                "The customer was not created: the billing provider did not answer in time.");
        }
        catch (SdkConnectionException ex)
        {
            var found = await TrySettleUnknownCustomerAsync(claim, userId, correlationId, cancellationToken);
            if (found is not null)
            {
                return found;
            }

            throw MaxioErrorTranslator.FromConnection(ex,
                "The customer was not created: the billing provider is unreachable.");
        }
        catch (AuthSchemeException ex)
        {
            await ReleaseCustomerClaimAsync(claim, correlationId);
            throw MaxioErrorTranslator.FromCredentials(ex);
        }
    }

    // ------------------------------------------------------------------
    // Reconciliation of unknown outcomes (the failing write's own catch runs these)
    // ------------------------------------------------------------------

    /// <summary>
    /// Settles a CreateSubscription whose outcome is unknown by re-reading the provider with
    /// the claim's reference. Found → record the result on the claim and return it.
    /// Definitive 404 → the create never landed: release the claim and return null so the
    /// caller surfaces the failure. The re-read itself failing → keep the claim (the write
    /// may still land; a retry settles via it) and report an unsettled outcome.
    /// </summary>
    private async Task<MaxioSubscriptionInfo?> TrySettleUnknownSubscriptionAsync(
        MaxioSubscriptionClaim claim, Guid correlationId, CancellationToken cancellationToken)
    {
        MaxioSubscriptionInfo? found;
        try
        {
            found = await TryFindSubscriptionByReferenceAsync(claim.Reference, correlationId, cancellationToken);
        }
        catch (MaxioBillingException ex)
        {
            _logger.LogWarning(ex,
                "Could not settle the CreateSubscription outcome for reference {Reference} (correlation {CorrelationId}). The claim is kept so a retry settles it.",
                claim.Reference, correlationId);
            throw MaxioErrorTranslator.UnknownOutcome(
                "The subscription request could not be settled; try again shortly.", ex);
        }

        if (found is not null)
        {
            await RecordSubscriptionClaimResultAsync(claim, found, correlationId);
            _logger.LogInformation(
                "Maxio CreateSubscription outcome settled by re-read: subscription {SubscriptionId} found for reference {Reference} (correlation {CorrelationId}).",
                found.Id, claim.Reference, correlationId);
            return found;
        }

        await ReleaseSubscriptionClaimAsync(claim, correlationId);
        return null;
    }

    private async Task<Customer?> TrySettleUnknownCustomerAsync(
        MaxioCustomerClaim claim, string userId, Guid correlationId, CancellationToken cancellationToken)
    {
        Customer? found;
        try
        {
            found = await TryReadCustomerByReferenceAsync(userId, correlationId, cancellationToken);
        }
        catch (MaxioBillingException ex)
        {
            _logger.LogWarning(ex,
                "Could not settle the CreateCustomer outcome for user {UserId} (correlation {CorrelationId}). The claim is kept so a retry settles it.",
                userId, correlationId);
            throw MaxioErrorTranslator.UnknownOutcome(
                "The customer request could not be settled; try again shortly.", ex);
        }

        if (found is not null)
        {
            await RecordCustomerClaimResultAsync(claim, found, correlationId);
            _logger.LogInformation(
                "Maxio CreateCustomer outcome settled by re-read: customer {CustomerId} found for user {UserId} (correlation {CorrelationId}).",
                found.Id, userId, correlationId);
            return found;
        }

        await ReleaseCustomerClaimAsync(claim, correlationId);
        return null;
    }

    // ------------------------------------------------------------------
    // SDK reads
    // ------------------------------------------------------------------

    private async Task<Customer?> TryReadCustomerByReferenceAsync(string reference, Guid correlationId, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response.Customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // A definitive absence — not a parse failure: the customer does not exist yet.
            return null;
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogError(ex,
                "Maxio ReadCustomerByReference failed: HTTP {StatusCode} (correlation {CorrelationId}).",
                (int)ex.StatusCode, correlationId);
            throw MaxioErrorTranslator.FromApiException(ex, "The billing customer could not be read.");
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex,
                "Maxio ReadCustomerByReference returned an unreadable body: HTTP {StatusCode}, target {TargetType} (correlation {CorrelationId}).",
                (int)ex.StatusCode, ex.TargetType, correlationId);
            throw new MaxioBillingException(502, "The billing provider returned a response that could not be processed.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw MaxioErrorTranslator.FromTimeout(ex, "The billing provider did not answer in time.");
        }
        catch (SdkConnectionException ex)
        {
            throw MaxioErrorTranslator.FromConnection(ex, "The billing provider is unreachable.");
        }
        catch (AuthSchemeException ex)
        {
            throw MaxioErrorTranslator.FromCredentials(ex);
        }
    }

    private async Task<MaxioSubscriptionInfo?> TryFindSubscriptionByReferenceAsync(string reference, Guid correlationId, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response.Subscription is null ? null : MapSubscription(response.Subscription);
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
        {
            // The typed 404 arm: no subscription with this reference — the write never landed.
            return null;
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            _logger.LogError(ex,
                "Maxio FindSubscription failed: HTTP {StatusCode} (correlation {CorrelationId}).",
                (int)ex.StatusCode, correlationId);
            throw MaxioErrorTranslator.FromApiException(ex, "The subscription could not be read.");
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex,
                "Maxio FindSubscription returned an unreadable body: HTTP {StatusCode}, target {TargetType} (correlation {CorrelationId}).",
                (int)ex.StatusCode, ex.TargetType, correlationId);
            throw new MaxioBillingException(502, "The billing provider returned a response that could not be processed.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw MaxioErrorTranslator.FromTimeout(ex, "The billing provider did not answer in time.");
        }
        catch (SdkConnectionException ex)
        {
            throw MaxioErrorTranslator.FromConnection(ex, "The billing provider is unreachable.");
        }
        catch (AuthSchemeException ex)
        {
            throw MaxioErrorTranslator.FromCredentials(ex);
        }
    }

    private async Task<MaxioSubscriptionInfo?> FindLiveSubscriptionForPlanAsync(
        int? customerId, string planHandle, Guid correlationId, CancellationToken cancellationToken)
    {
        if (customerId is null)
        {
            return null;
        }

        try
        {
            var responses = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value },
                cancellationToken: cancellationToken);

            foreach (var response in responses)
            {
                var subscription = response.Subscription;
                if (subscription is null)
                {
                    continue;
                }

                if (!string.Equals(subscription.Product?.Handle, planHandle, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!CountsAsLive(subscription.State))
                {
                    continue;
                }

                _logger.LogInformation(
                    "Maxio ListCustomerSubscriptions found existing subscription {SubscriptionId} (state {State}) for plan '{PlanHandle}' (correlation {CorrelationId}).",
                    subscription.Id, subscription.State?.Value, planHandle, correlationId);

                return MapSubscription(subscription);
            }

            return null;
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogError(ex,
                "Maxio ListCustomerSubscriptions failed: HTTP {StatusCode} (correlation {CorrelationId}).",
                (int)ex.StatusCode, correlationId);
            throw MaxioErrorTranslator.FromApiException(ex, "The subscriptions could not be read.");
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex,
                "Maxio ListCustomerSubscriptions returned an unreadable body: HTTP {StatusCode}, target {TargetType} (correlation {CorrelationId}).",
                (int)ex.StatusCode, ex.TargetType, correlationId);
            throw new MaxioBillingException(502, "The billing provider returned a response that could not be processed.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw MaxioErrorTranslator.FromTimeout(ex, "The billing provider did not answer in time.");
        }
        catch (SdkConnectionException ex)
        {
            throw MaxioErrorTranslator.FromConnection(ex, "The billing provider is unreachable.");
        }
        catch (AuthSchemeException ex)
        {
            throw MaxioErrorTranslator.FromCredentials(ex);
        }
    }

    /// <summary>
    /// A subscription counts as live unless the provider says it ended (canceled/expired) or
    /// the create never took (failed_to_create). Unknown and unlisted states count as live —
    /// conservative: never write a second subscription when the provider may already hold one.
    /// </summary>
    private static bool CountsAsLive(SubscriptionState? state) =>
        state is null
        || (state != SubscriptionState.Canceled
            && state != SubscriptionState.Expired
            && state != SubscriptionState.FailedToCreate);

    // ------------------------------------------------------------------
    // Claim bookkeeping
    // ------------------------------------------------------------------

    /// <summary>
    /// Recognizes the duplicate-key rejection of the store the claim row lives in. The two
    /// shapes are the two providers: a relational provider (SQL Server in production) wraps
    /// the key violation in <see cref="DbUpdateException"/>; the EF InMemory provider used
    /// in this environment surfaces the raw duplicate-key <see cref="ArgumentException"/> of
    /// its dictionary-backed table. Both mean the same thing: the claim was refused because
    /// one with the same key already exists.
    /// </summary>
    private static bool IsDuplicateKeyException(Exception exception) =>
        exception is ArgumentException
        && exception.Message.Contains("already been added", StringComparison.Ordinal);

    private async Task RecordSubscriptionClaimResultAsync(MaxioSubscriptionClaim claim, MaxioSubscriptionInfo info, Guid correlationId)
    {
        claim.MaxioSubscriptionId = info.Id;
        claim.State = info.State;
        try
        {
            await _catalog.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Best-effort: the claim keeps its reconciliation reference, so a later duplicate
            // request still settles via FindSubscription even if this record was lost.
            _logger.LogWarning(ex,
                "Could not record the subscription result on claim '{Reference}' (correlation {CorrelationId}).",
                claim.Reference, correlationId);
        }
    }

    private async Task ReleaseSubscriptionClaimAsync(MaxioSubscriptionClaim claim, Guid correlationId)
    {
        try
        {
            _catalog.MaxioSubscriptionClaims.Remove(claim);
            await _catalog.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Could not release the subscription claim '{Reference}' (correlation {CorrelationId}).",
                claim.Reference, correlationId);
        }
    }

    private async Task RecordCustomerClaimResultAsync(MaxioCustomerClaim claim, Customer customer, Guid correlationId)
    {
        claim.MaxioCustomerId = customer.Id;
        try
        {
            await _catalog.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Could not record the customer result on claim for user {UserId} (correlation {CorrelationId}).",
                claim.UserId, correlationId);
        }
    }

    private async Task ReleaseCustomerClaimAsync(MaxioCustomerClaim claim, Guid correlationId)
    {
        try
        {
            _catalog.MaxioCustomerClaims.Remove(claim);
            await _catalog.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Could not release the customer claim for user {UserId} (correlation {CorrelationId}).",
                claim.UserId, correlationId);
        }
    }

    private static MaxioSubscriptionInfo MapSubscription(Subscription subscription) => new(
        subscription.Id,
        subscription.Product?.Handle,
        subscription.Product?.Name,
        subscription.State?.Value,
        subscription.ProductPriceInCents,
        subscription.Currency,
        // Next-billing-date decision (plan §6): the Subscription model has no next_billing_at
        // field; the current period end is the next date the subscription bills.
        subscription.CurrentPeriodEndsAt,
        subscription.Reference,
        subscription.CreatedAt);
}