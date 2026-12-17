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
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private const int MaxPlanPages = 10;
    private const int PlansPerPage = 200;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        CatalogContext db,
        MaxioOptions options,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _db = db;
        _options = options;
        _logger = logger;
    }

    public async Task<PlanCatalogResult> GetPlansAsync(CancellationToken cancellationToken)
    {
        using var callCts = CreateCallCts(cancellationToken);
        try
        {
            return await GetPlansCoreAsync(callCts.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingProviderException(
                "Subscription billing did not respond within the time limit.",
                innerException: ex);
        }
    }

    public async Task<SubscribeResult> SubscribeAsync(
        string userIdentity,
        string planHandle,
        CancellationToken cancellationToken)
    {
        var normalizedUser = NormalizeUser(userIdentity);
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingValidationException("planHandle is required.");
        }

        using var callCts = CreateCallCts(cancellationToken);
        try
        {
            return await SubscribeCoreAsync(normalizedUser, planHandle.Trim(), callCts.Token, cancellationToken);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingProviderException(
                "Subscription billing did not respond within the time limit.",
                isOutcomeUnknown: true,
                innerException: ex);
        }
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> GetMySubscriptionsAsync(
        string userIdentity,
        CancellationToken cancellationToken)
    {
        var normalizedUser = NormalizeUser(userIdentity);
        using var callCts = CreateCallCts(cancellationToken);
        try
        {
            var token = callCts.Token;
            var customerReference = CustomerReferenceFor(normalizedUser);
            var customer = await LookupCustomerByReferenceAsync(customerReference, token);
            if (customer is null)
            {
                return Array.Empty<SubscriptionDetails>();
            }

            var customerId = customer.Customer.Id
                ?? throw new BillingProviderException("Subscription billing customer response did not include an id.");

            var subscriptions = await ListCustomerSubscriptionsAsync(customerId, token);
            var results = new List<SubscriptionDetails>();
            foreach (var item in subscriptions)
            {
                if (item.Subscription is null)
                {
                    continue;
                }

                results.Add(MapSubscription(item.Subscription, fallbackCustomerId: customerId));
            }

            return results;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingProviderException(
                "Subscription billing did not respond within the time limit.",
                innerException: ex);
        }
    }

    private async Task<PlanCatalogResult> GetPlansCoreAsync(CancellationToken token)
    {
        var plans = new List<SubscriptionPlan>();
        var truncated = false;
        var familyId = $"handle:{_options.ProductFamilyHandle.Trim()}";

        for (var page = 1; page <= MaxPlanPages; page++)
        {
            IReadOnlyList<ProductResponse> items;
            try
            {
                items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = familyId,
                        Page = page,
                        PerPage = PlansPerPage
                    },
                    cancellationToken: token);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                throw MapListProductsError(ex);
            }
            catch (Exception ex) when (ex is SdkException)
            {
                throw MapReadFailure(ex, "ListProductsForProductFamily");
            }

            foreach (var item in items)
            {
                var product = item.Product;
                if (product is null || product.ArchivedAt is not null || string.IsNullOrWhiteSpace(product.Handle))
                {
                    continue;
                }

                plans.Add(MapPlan(product));
            }

            if (items.Count < PlansPerPage)
            {
                break;
            }

            if (page == MaxPlanPages)
            {
                truncated = true;
                _logger.LogWarning(
                    "Maxio product family {ProductFamilyHandle} plan listing hit the page cap of {MaxPlanPages}; result is truncated.",
                    _options.ProductFamilyHandle,
                    MaxPlanPages);
            }
        }

        return new PlanCatalogResult(plans, truncated);
    }

    private async Task<SubscribeResult> SubscribeCoreAsync(
        string normalizedUser,
        string requestedPlanHandle,
        CancellationToken token,
        CancellationToken requestAborted)
    {
        var catalog = await GetPlansCoreAsync(token);
        var matchedPlan = catalog.Plans.FirstOrDefault(
            p => string.Equals(p.Handle, requestedPlanHandle, StringComparison.OrdinalIgnoreCase));

        if (matchedPlan is null)
        {
            throw new BillingValidationException($"Unknown subscription plan '{requestedPlanHandle}'.");
        }

        var claimKey = normalizedUser;
        var subscriptionReference = SubscriptionReferenceFor(normalizedUser);
        var claim = new MaxioSubscriptionClaim
        {
            Reference = claimKey,
            SubscriptionReference = subscriptionReference,
            ProductHandle = matchedPlan.Handle,
            Status = MaxioClaimStatuses.Pending,
            CreatedAt = DateTimeOffset.UtcNow
        };
        var claimAcquired = false;

        try
        {
            _db.MaxioSubscriptionClaims.Add(claim);
            await _db.SaveChangesAsync(token);
            claimAcquired = true;
        }
        catch (Exception ex) when (IsDuplicateKeyFailure(ex))
        {
            _db.Entry(claim).State = EntityState.Detached;
            var existingClaim = await _db.MaxioSubscriptionClaims.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Reference == claimKey, token);
            if (existingClaim is null)
            {
                throw MapReadFailure(ex, "CreateSubscriptionClaim");
            }

            return await ResolveExistingSubscriptionClaimAsync(
                existingClaim,
                matchedPlan,
                normalizedUser,
                token,
                requestAborted);
        }

        _logger.LogInformation(
            "Claimed Maxio subscription creation for {Reference} plan {PlanHandle}.",
            claimKey,
            matchedPlan.Handle);

        try
        {
            var existing = await FindSubscriptionOrNullAsync(
                subscriptionReference,
                fallbackPlan: matchedPlan,
                fallbackCustomerId: null,
                token);
            if (existing is not null)
            {
                await CompleteSubscriptionClaimAsync(claimKey, existing.Id, token);
                return new SubscribeResult(existing, Created: false);
            }

            int customerId;
            try
            {
                customerId = await EnsureCustomerAsync(normalizedUser, token, requestAborted);
            }
            catch
            {
                await ReleaseSubscriptionClaimAsync(claimKey);
                throw;
            }

            try
            {
                var response = await _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = matchedPlan.Handle,
                                CustomerId = customerId,
                                Reference = subscriptionReference
                            }
                        }
                    },
                    requestOptions: new RequestOptions { MaxRetries = 0 },
                    cancellationToken: token);

                var subscription = response.Subscription;
                if (subscription is null)
                {
                    return await ReconcileSubscriptionAfterUnknownAsync(
                        claimKey,
                        subscriptionReference,
                        matchedPlan,
                        customerId,
                        original: null,
                        token);
                }

                await CompleteSubscriptionClaimAsync(claimKey, subscription.Id, token);
                _logger.LogInformation(
                    "Created Maxio subscription {SubscriptionId} for {Reference} plan {PlanHandle}.",
                    subscription.Id,
                    claimKey,
                    matchedPlan.Handle);
                return new SubscribeResult(MapSubscription(subscription, matchedPlan, customerId), Created: true);
            }
            catch (ApiException<CreateSubscriptionError> ex)
            {
                var providerMessage = DescribeCreateSubscriptionError(ex);
                if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
                {
                    SubscriptionDetails? reconciled;
                    try
                    {
                        reconciled = await FindSubscriptionOrNullAsync(
                            subscriptionReference,
                            matchedPlan,
                            customerId,
                            token);
                    }
                    catch (Exception reconcileEx) when (IsReconciliationFailure(reconcileEx))
                    {
                        await MarkSubscriptionClaimUnknownAsync(claimKey);
                        _logger.LogError(
                            reconcileEx,
                            "Maxio CreateSubscription 422 reconciliation failed for {Reference}.",
                            subscriptionReference);
                        throw new BillingProviderException(
                            "Subscription billing could not confirm whether the subscription was created. Please retry.",
                            isOutcomeUnknown: true,
                            innerException: ex);
                    }

                    if (reconciled is not null)
                    {
                        await CompleteSubscriptionClaimAsync(claimKey, reconciled.Id, token);
                        return new SubscribeResult(reconciled, Created: false);
                    }
                }

                await ReleaseSubscriptionClaimAsync(claimKey);
                _logger.LogWarning(
                    "Maxio CreateSubscription rejected for {Reference} with {StatusCode}: {Message}",
                    subscriptionReference,
                    (int)ex.StatusCode,
                    Truncate(providerMessage));
                throw new BillingProviderException(
                    string.IsNullOrWhiteSpace(providerMessage)
                        ? "The billing provider rejected the subscription request."
                        : $"The billing provider rejected the subscription request: {Truncate(providerMessage)}",
                    (int)ex.StatusCode,
                    isCallerFault: IsCallerFaultStatus(ex.StatusCode),
                    innerException: ex);
            }
            catch (SdkConnectionException ex)
            {
                return await ReconcileSubscriptionAfterUnknownAsync(
                    claimKey,
                    subscriptionReference,
                    matchedPlan,
                    customerId,
                    ex,
                    token);
            }
            catch (ResponseDeserializationException ex)
            {
                if ((int)ex.StatusCode is >= 200 and < 300)
                {
                    return await ReconcileSubscriptionAfterUnknownAsync(
                        claimKey,
                        subscriptionReference,
                        matchedPlan,
                        customerId,
                        ex,
                        token);
                }

                await ReleaseSubscriptionClaimAsync(claimKey);
                _logger.LogError(
                    ex,
                    "Maxio CreateSubscription error body could not be deserialized for {Reference} (status {StatusCode}).",
                    subscriptionReference,
                    (int)ex.StatusCode);
                throw new BillingProviderException(
                    "The billing provider rejected the subscription request.",
                    (int)ex.StatusCode,
                    isCallerFault: IsCallerFaultStatus(ex.StatusCode),
                    innerException: ex);
            }
            catch (AuthSchemeException ex)
            {
                await ReleaseSubscriptionClaimAsync(claimKey);
                _logger.LogError(ex, "Maxio CreateSubscription authentication failed for {Reference}.", subscriptionReference);
                throw new BillingProviderException("Subscription billing is not configured correctly.", innerException: ex);
            }
            catch (OperationCanceledException ex)
            {
                await MarkSubscriptionClaimUnknownAsync(claimKey);
                if (requestAborted.IsCancellationRequested)
                {
                    throw;
                }

                _logger.LogError(ex, "Maxio CreateSubscription timed out for {Reference}; outcome unknown.", subscriptionReference);
                throw new BillingProviderException(
                    "Subscription billing could not confirm whether the subscription was created. Please retry.",
                    isOutcomeUnknown: true,
                    innerException: ex);
            }
            catch (SdkException ex)
            {
                await ReleaseSubscriptionClaimAsync(claimKey);
                _logger.LogError(ex, "Maxio CreateSubscription failed for {Reference}.", subscriptionReference);
                throw new BillingProviderException("Subscription billing is temporarily unavailable.", innerException: ex);
            }
        }
        catch
        {
            // If anything escaped before the write catch ladders above, make sure our claim is not left pending.
            if (claimAcquired)
            {
                var current = await _db.MaxioSubscriptionClaims.AsNoTracking()
                    .FirstOrDefaultAsync(c => c.Reference == claimKey, CancellationToken.None);
                if (current is not null && current.Status == MaxioClaimStatuses.Pending)
                {
                    await ReleaseSubscriptionClaimAsync(claimKey);
                }
            }

            throw;
        }
    }

    private async Task<SubscribeResult> ResolveExistingSubscriptionClaimAsync(
        MaxioSubscriptionClaim existingClaim,
        SubscriptionPlan requestedPlan,
        string normalizedUser,
        CancellationToken token,
        CancellationToken requestAborted)
    {
        if (existingClaim.Status == MaxioClaimStatuses.Completed)
        {
            if (!string.Equals(existingClaim.ProductHandle, requestedPlan.Handle, StringComparison.OrdinalIgnoreCase))
            {
                throw new BillingConflictException("An active subscription already exists for this account.");
            }

            var existing = await FindSubscriptionOrNullAsync(
                existingClaim.SubscriptionReference,
                requestedPlan,
                fallbackCustomerId: null,
                token);
            if (existing is not null)
            {
                return new SubscribeResult(existing, Created: false);
            }

            await DeleteSubscriptionClaimAsync(existingClaim.Reference);
            return await SubscribeCoreAsync(normalizedUser, requestedPlan.Handle, token, requestAborted);
        }

        if (existingClaim.Status == MaxioClaimStatuses.Unknown)
        {
            SubscriptionDetails? found;
            try
            {
                found = await FindSubscriptionOrNullAsync(
                    existingClaim.SubscriptionReference,
                    fallbackPlan: null,
                    fallbackCustomerId: null,
                    token);
            }
            catch (Exception ex) when (IsReconciliationFailure(ex))
            {
                throw new BillingProviderException(
                    "Subscription billing could not confirm whether the subscription was created. Please retry.",
                    isOutcomeUnknown: true,
                    innerException: ex);
            }

            if (found is not null)
            {
                await CompleteSubscriptionClaimAsync(existingClaim.Reference, found.Id, token);
                return new SubscribeResult(found, Created: false);
            }

            await DeleteSubscriptionClaimAsync(existingClaim.Reference);
            return await SubscribeCoreAsync(normalizedUser, requestedPlan.Handle, token, requestAborted);
        }

        throw new BillingConflictException(
            "A subscription request is already in progress for this account. Please retry shortly.");
    }

    private async Task<SubscribeResult> ReconcileSubscriptionAfterUnknownAsync(
        string claimKey,
        string subscriptionReference,
        SubscriptionPlan plan,
        int customerId,
        Exception? original,
        CancellationToken token)
    {
        SubscriptionDetails? found;
        try
        {
            found = await FindSubscriptionOrNullAsync(subscriptionReference, plan, customerId, token);
        }
        catch (Exception reconcileEx) when (IsReconciliationFailure(reconcileEx))
        {
            await MarkSubscriptionClaimUnknownAsync(claimKey);
            _logger.LogError(
                reconcileEx,
                "Maxio CreateSubscription reconciliation failed for {Reference}; outcome unknown.",
                subscriptionReference);
            throw new BillingProviderException(
                "Subscription billing could not confirm whether the subscription was created. Please retry.",
                isOutcomeUnknown: true,
                innerException: original ?? reconcileEx);
        }

        if (found is not null)
        {
            await CompleteSubscriptionClaimAsync(claimKey, found.Id, token);
            _logger.LogInformation(
                "Reconciled Maxio subscription {SubscriptionId} for {Reference} after an unknown outcome.",
                found.Id,
                claimKey);
            return new SubscribeResult(found, Created: false);
        }

        await ReleaseSubscriptionClaimAsync(claimKey);
        throw new BillingProviderException(
            "Subscription billing is temporarily unavailable.",
            innerException: original);
    }

    private async Task<int> EnsureCustomerAsync(
        string normalizedUser,
        CancellationToken token,
        CancellationToken requestAborted)
    {
        var customerReference = CustomerReferenceFor(normalizedUser);
        var existing = await LookupCustomerByReferenceAsync(customerReference, token);
        if (existing is not null)
        {
            return existing.Customer.Id
                ?? throw new BillingProviderException("Subscription billing customer response did not include an id.");
        }

        var claim = new MaxioCustomerClaim
        {
            Reference = normalizedUser,
            Status = MaxioClaimStatuses.Pending,
            CreatedAt = DateTimeOffset.UtcNow
        };

        try
        {
            _db.MaxioCustomerClaims.Add(claim);
            await _db.SaveChangesAsync(token);
        }
        catch (Exception ex) when (IsDuplicateKeyFailure(ex))
        {
            _db.Entry(claim).State = EntityState.Detached;
            var existingClaim = await _db.MaxioCustomerClaims.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Reference == normalizedUser, token);
            if (existingClaim is null)
            {
                throw MapReadFailure(ex, "CreateCustomerClaim");
            }

            return await ResolveExistingCustomerClaimAsync(existingClaim, normalizedUser, token, requestAborted);
        }

        _logger.LogInformation("Claimed Maxio customer creation for {Reference}.", normalizedUser);

        try
        {
            var created = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = BuildCreateCustomer(customerReference, normalizedUser)
                    }
                },
                requestOptions: new RequestOptions { MaxRetries = 0 },
                cancellationToken: token);

            var customerId = created.Customer.Id;
            if (customerId is null)
            {
                claim.Status = MaxioClaimStatuses.Unknown;
                await SaveCustomerClaimAsync(claim);
                throw new BillingProviderException(
                    "Subscription billing customer response did not include an id.",
                    isOutcomeUnknown: true);
            }

            await CompleteCustomerClaimAsync(claim, customerId.Value, token);
            _logger.LogInformation(
                "Created Maxio customer {CustomerId} for {Reference}.",
                customerId.Value,
                normalizedUser);
            return customerId.Value;
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            var providerMessage = DescribeCreateCustomerError(ex);
            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                try
                {
                    var reconciled = await LookupCustomerByReferenceAsync(customerReference, token);
                    if (reconciled?.Customer.Id is int reconciledId)
                    {
                        await CompleteCustomerClaimAsync(claim, reconciledId, token);
                        return reconciledId;
                    }
                }
                catch (Exception reconcileEx) when (IsReconciliationFailure(reconcileEx))
                {
                    _logger.LogWarning(
                        reconcileEx,
                        "Maxio CreateCustomer 422 reconciliation failed for {Reference}.",
                        normalizedUser);
                }
            }

            await ReleaseCustomerClaimAsync(claim);
            _logger.LogWarning(
                "Maxio CreateCustomer rejected for {Reference} with {StatusCode}: {Message}",
                normalizedUser,
                (int)ex.StatusCode,
                Truncate(providerMessage));
            throw new BillingProviderException(
                string.IsNullOrWhiteSpace(providerMessage)
                    ? "The billing provider rejected the customer request."
                    : $"The billing provider rejected the customer request: {Truncate(providerMessage)}",
                (int)ex.StatusCode,
                isCallerFault: false,
                innerException: ex);
        }
        catch (SdkConnectionException ex)
        {
            return await ReconcileCustomerAfterUnknownAsync(claim, customerReference, normalizedUser, ex, token);
        }
        catch (ResponseDeserializationException ex)
        {
            if ((int)ex.StatusCode is >= 200 and < 300)
            {
                return await ReconcileCustomerAfterUnknownAsync(claim, customerReference, normalizedUser, ex, token);
            }

            await ReleaseCustomerClaimAsync(claim);
            _logger.LogError(
                ex,
                "Maxio CreateCustomer error body could not be deserialized for {Reference} (status {StatusCode}).",
                normalizedUser,
                (int)ex.StatusCode);
            throw new BillingProviderException(
                "The billing provider rejected the customer request.",
                (int)ex.StatusCode,
                isCallerFault: false,
                innerException: ex);
        }
        catch (AuthSchemeException ex)
        {
            await ReleaseCustomerClaimAsync(claim);
            _logger.LogError(ex, "Maxio CreateCustomer authentication failed for {Reference}.", normalizedUser);
            throw new BillingProviderException("Subscription billing is not configured correctly.", innerException: ex);
        }
        catch (OperationCanceledException ex)
        {
            claim.Status = MaxioClaimStatuses.Unknown;
            await SaveCustomerClaimAsync(claim);
            if (requestAborted.IsCancellationRequested)
            {
                throw;
            }

            _logger.LogError(ex, "Maxio CreateCustomer timed out for {Reference}; outcome unknown.", normalizedUser);
            throw new BillingProviderException(
                "Subscription billing could not confirm whether the customer was created. Please retry.",
                isOutcomeUnknown: true,
                innerException: ex);
        }
        catch (SdkException ex)
        {
            await ReleaseCustomerClaimAsync(claim);
            _logger.LogError(ex, "Maxio CreateCustomer failed for {Reference}.", normalizedUser);
            throw new BillingProviderException("Subscription billing is temporarily unavailable.", innerException: ex);
        }
    }

    private async Task<int> ResolveExistingCustomerClaimAsync(
        MaxioCustomerClaim existingClaim,
        string normalizedUser,
        CancellationToken token,
        CancellationToken requestAborted)
    {
        if (existingClaim.Status == MaxioClaimStatuses.Completed && existingClaim.MaxioCustomerId is int customerId)
        {
            return customerId;
        }

        if (existingClaim.Status == MaxioClaimStatuses.Unknown)
        {
            var found = await LookupCustomerByReferenceAsync(CustomerReferenceFor(normalizedUser), token);
            if (found?.Customer.Id is int foundId)
            {
                await CompleteCustomerClaimByReferenceAsync(existingClaim.Reference, foundId, token);
                return foundId;
            }

            await DeleteCustomerClaimIfUnknownAsync(existingClaim.Reference);
            return await EnsureCustomerAsync(normalizedUser, token, requestAborted);
        }

        throw new BillingConflictException(
            "Customer provisioning is already in progress for this account. Please retry shortly.");
    }

    private async Task<int> ReconcileCustomerAfterUnknownAsync(
        MaxioCustomerClaim claim,
        string customerReference,
        string normalizedUser,
        Exception original,
        CancellationToken token)
    {
        CustomerResponse? found;
        try
        {
            found = await LookupCustomerByReferenceAsync(customerReference, token);
        }
        catch (Exception reconcileEx) when (IsReconciliationFailure(reconcileEx))
        {
            claim.Status = MaxioClaimStatuses.Unknown;
            await SaveCustomerClaimAsync(claim);
            _logger.LogError(
                reconcileEx,
                "Maxio CreateCustomer reconciliation failed for {Reference}; outcome unknown.",
                normalizedUser);
            throw new BillingProviderException(
                "Subscription billing could not confirm whether the customer was created. Please retry.",
                isOutcomeUnknown: true,
                innerException: original);
        }

        if (found?.Customer.Id is int reconciledId)
        {
            await CompleteCustomerClaimAsync(claim, reconciledId, token);
            _logger.LogInformation(
                "Reconciled Maxio customer {CustomerId} for {Reference} after an unknown outcome.",
                reconciledId,
                normalizedUser);
            return reconciledId;
        }

        await ReleaseCustomerClaimAsync(claim);
        throw new BillingProviderException(
            "Subscription billing is temporarily unavailable.",
            innerException: original);
    }

    private async Task<CustomerResponse?> LookupCustomerByReferenceAsync(
        string customerReference,
        CancellationToken token)
    {
        try
        {
            return await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = customerReference },
                cancellationToken: token);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning(
                "Maxio ReadCustomerByReference returned {StatusCode} for {Reference}.",
                (int)ex.StatusCode,
                customerReference);
            throw new BillingProviderException(
                "Subscription billing customer lookup failed.",
                (int)ex.StatusCode,
                innerException: ex);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw MapReadFailure(ex, "ReadCustomerByReference");
        }
    }

    private async Task<IReadOnlyList<SubscriptionResponse>> ListCustomerSubscriptionsAsync(
        int customerId,
        CancellationToken token)
    {
        try
        {
            return await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: token);
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning(
                "Maxio ListCustomerSubscriptions returned {StatusCode} for customer {CustomerId}.",
                (int)ex.StatusCode,
                customerId);
            throw new BillingProviderException(
                "Subscription billing subscription lookup failed.",
                (int)ex.StatusCode,
                innerException: ex);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw MapReadFailure(ex, "ListCustomerSubscriptions");
        }
    }

    private async Task<SubscriptionDetails?> FindSubscriptionOrNullAsync(
        string subscriptionReference,
        SubscriptionPlan? fallbackPlan,
        int? fallbackCustomerId,
        CancellationToken token)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = subscriptionReference },
                cancellationToken: token);
            var subscription = response.Subscription;
            return subscription is null
                ? null
                : MapSubscription(subscription, fallbackPlan, fallbackCustomerId);
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            if (ex.StatusCode == HttpStatusCode.NotFound || ex.Error.TryGetNoContent(out _))
            {
                return null;
            }

            var providerMessage = ex.Error.TryGetRawError(out var raw)
                ? Truncate(raw?.ReadAsString())
                : string.Empty;
            _logger.LogWarning(
                "Maxio FindSubscription returned {StatusCode} for {Reference}: {Message}",
                (int)ex.StatusCode,
                subscriptionReference,
                providerMessage);
            throw new BillingProviderException(
                "Subscription lookup failed.",
                (int)ex.StatusCode,
                innerException: ex);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw MapReadFailure(ex, "FindSubscription");
        }
    }

    private async Task CompleteCustomerClaimAsync(MaxioCustomerClaim claim, int customerId, CancellationToken token)
    {
        claim.Status = MaxioClaimStatuses.Completed;
        claim.MaxioCustomerId = customerId;
        claim.CompletedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(token);
    }

    private async Task CompleteCustomerClaimByReferenceAsync(string claimKey, int customerId, CancellationToken token)
    {
        var claim = await _db.MaxioCustomerClaims.FirstOrDefaultAsync(c => c.Reference == claimKey, token);
        if (claim is null)
        {
            claim = new MaxioCustomerClaim
            {
                Reference = claimKey,
                CreatedAt = DateTimeOffset.UtcNow
            };
            _db.MaxioCustomerClaims.Add(claim);
        }

        claim.Status = MaxioClaimStatuses.Completed;
        claim.MaxioCustomerId = customerId;
        claim.CompletedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(token);
    }

    private async Task SaveCustomerClaimAsync(MaxioCustomerClaim claim)
    {
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to update customer claim {Reference}.", claim.Reference);
        }
    }

    private async Task ReleaseCustomerClaimAsync(MaxioCustomerClaim claim)
    {
        try
        {
            if (_db.Entry(claim).State == EntityState.Detached)
            {
                var tracked = await _db.MaxioCustomerClaims.FirstOrDefaultAsync(
                    c => c.Reference == claim.Reference,
                    CancellationToken.None);
                if (tracked is null)
                {
                    return;
                }

                claim = tracked;
            }

            _db.MaxioCustomerClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to release customer claim {Reference}.", claim.Reference);
        }
    }

    private async Task DeleteCustomerClaimIfUnknownAsync(string claimKey)
    {
        try
        {
            var claim = await _db.MaxioCustomerClaims.FirstOrDefaultAsync(
                c => c.Reference == claimKey,
                CancellationToken.None);
            if (claim is null || claim.Status != MaxioClaimStatuses.Unknown)
            {
                return;
            }

            _db.MaxioCustomerClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete unknown customer claim {Reference}.", claimKey);
        }
    }

    private async Task CompleteSubscriptionClaimAsync(string claimKey, int? subscriptionId, CancellationToken token)
    {
        var claim = await _db.MaxioSubscriptionClaims.FirstOrDefaultAsync(c => c.Reference == claimKey, token);
        if (claim is null)
        {
            return;
        }

        claim.Status = MaxioClaimStatuses.Completed;
        claim.MaxioSubscriptionId = subscriptionId;
        claim.CompletedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(token);
    }

    private async Task MarkSubscriptionClaimUnknownAsync(string claimKey)
    {
        try
        {
            var claim = await _db.MaxioSubscriptionClaims.FirstOrDefaultAsync(
                c => c.Reference == claimKey,
                CancellationToken.None);
            if (claim is null)
            {
                return;
            }

            claim.Status = MaxioClaimStatuses.Unknown;
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to mark subscription claim {Reference} unknown.", claimKey);
        }
    }

    private async Task ReleaseSubscriptionClaimAsync(string claimKey)
    {
        try
        {
            var claim = await _db.MaxioSubscriptionClaims.FirstOrDefaultAsync(
                c => c.Reference == claimKey,
                CancellationToken.None);
            if (claim is null || claim.Status == MaxioClaimStatuses.Completed)
            {
                return;
            }

            _db.MaxioSubscriptionClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to release subscription claim {Reference}.", claimKey);
        }
    }

    private async Task DeleteSubscriptionClaimAsync(string claimKey)
    {
        try
        {
            var claim = await _db.MaxioSubscriptionClaims.FirstOrDefaultAsync(
                c => c.Reference == claimKey,
                CancellationToken.None);
            if (claim is null || claim.Status == MaxioClaimStatuses.Pending)
            {
                return;
            }

            _db.MaxioSubscriptionClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete stale subscription claim {Reference}.", claimKey);
        }
    }

    private BillingProviderException MapListProductsError(ApiException<ListProductsForProductFamilyError> ex)
    {
        string? providerMessage = null;
        ex.Error.Match(
            onString: message => providerMessage = message,
            otherwise: raw => providerMessage = raw.ReadAsString());
        _logger.LogWarning(
            "Maxio ListProductsForProductFamily returned {StatusCode}: {Message}",
            (int)ex.StatusCode,
            Truncate(providerMessage));
        return new BillingProviderException(
            "Subscription plan catalog is unavailable.",
            (int)ex.StatusCode,
            isCallerFault: false,
            innerException: ex);
    }

    private BillingProviderException MapReadFailure(Exception ex, string operation)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
                _logger.LogError(
                    ex,
                    "{Operation} failed: response body could not be deserialized (status {StatusCode}, target {TargetType}).",
                    operation,
                    (int)rde.StatusCode,
                    rde.TargetType.Name);
                return new BillingProviderException(
                    "Subscription billing returned an unreadable response.",
                    (int)rde.StatusCode,
                    innerException: ex);
            case SdkTimeoutException:
            case SdkConnectionException:
                _logger.LogError(ex, "{Operation} failed: billing provider could not be reached.", operation);
                return new BillingProviderException("Subscription billing is temporarily unavailable.", innerException: ex);
            case AuthSchemeException:
                _logger.LogError(ex, "{Operation} failed: billing provider credentials are not configured correctly.", operation);
                return new BillingProviderException("Subscription billing is not configured correctly.", innerException: ex);
            default:
                _logger.LogError(ex, "{Operation} failed with an unexpected SDK error.", operation);
                return new BillingProviderException("Subscription billing is temporarily unavailable.", innerException: ex);
        }
    }

    private static string DescribeCreateCustomerError(ApiException<CreateCustomerError> ex)
    {
        if (ex.Error.TryGetCustomerErrorResponseModel(out var model) && model?.Errors is not null)
        {
            return model.Errors.Match(
                onCustomerError: error => error.Customer ?? string.Empty,
                onListOfString: errors => string.Join("; ", errors),
                otherwise: raw => raw.GetRawText());
        }

        if (ex.Error.TryGetRawError(out var raw))
        {
            return Truncate(raw?.ReadAsString());
        }

        return string.Empty;
    }

    private static string DescribeCreateSubscriptionError(ApiException<CreateSubscriptionError> ex)
    {
        if (ex.Error.TryGetErrorListResponseModel(out var model) && model is not null)
        {
            return string.Join("; ", model.Errors);
        }

        if (ex.Error.TryGetRawError(out var raw))
        {
            return Truncate(raw?.ReadAsString());
        }

        return string.Empty;
    }

    private static SubscriptionPlan MapPlan(Product product) => new(
        product.Id,
        product.Handle ?? string.Empty,
        product.Name ?? string.Empty,
        product.Description,
        product.PriceInCents,
        product.Interval,
        product.IntervalUnit?.Value,
        product.RequireCreditCard,
        product.Taxable,
        product.ProductPricePointId,
        product.ProductPricePointHandle);

    private static SubscriptionDetails MapSubscription(
        Subscription subscription,
        SubscriptionPlan? fallbackPlan = null,
        int? fallbackCustomerId = null)
    {
        var product = subscription.Product;
        return new SubscriptionDetails(
            subscription.Id,
            subscription.Reference,
            product?.Handle ?? fallbackPlan?.Handle,
            product?.Name ?? fallbackPlan?.Name,
            subscription.ProductPriceInCents ?? product?.PriceInCents ?? fallbackPlan?.PriceInCents,
            subscription.State?.Value,
            subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
            subscription.CurrentPeriodEndsAt,
            subscription.NextAssessmentAt,
            subscription.Customer?.Id ?? fallbackCustomerId);
    }

    private static CreateCustomer BuildCreateCustomer(string customerReference, string normalizedUser)
    {
        var email = normalizedUser.Contains('@') ? normalizedUser : $"{normalizedUser}@eshop.local";
        var localPart = email.Split('@')[0];
        var firstName = string.IsNullOrWhiteSpace(localPart) ? "eShop" : localPart;
        return new CreateCustomer
        {
            FirstName = firstName,
            LastName = "Customer",
            Email = email,
            Reference = customerReference
        };
    }

    private static string NormalizeUser(string userIdentity)
    {
        if (string.IsNullOrWhiteSpace(userIdentity))
        {
            throw new BillingValidationException("The authenticated user identity is missing.");
        }

        return userIdentity.Trim().ToLowerInvariant();
    }

    private static string CustomerReferenceFor(string normalizedUser) => $"eshop:{normalizedUser}";

    private static string SubscriptionReferenceFor(string normalizedUser) => $"eshop:{normalizedUser}:subscription";

    private static CancellationTokenSource CreateCallCts(CancellationToken cancellationToken)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(CallBudget);
        return cts;
    }

    private static bool IsDuplicateKeyFailure(Exception ex) =>
        ex is DbUpdateException or InvalidOperationException || ex.InnerException is DbUpdateException;

    private static bool IsReconciliationFailure(Exception ex) =>
        ex is SdkException or BillingProviderException or OperationCanceledException;

    private static bool IsCallerFaultStatus(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        return code is >= 400 and < 500 and not (401 or 403 or 429);
    }

    private static string Truncate(string? value, int maxLength = 512)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Length <= maxLength ? value : value[..maxLength];
    }
}
