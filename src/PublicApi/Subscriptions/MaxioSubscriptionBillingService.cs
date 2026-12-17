using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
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
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging;
using MaxioSubscription = MaxioAdvancedBilling.Models.Subscription;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ReconcileBudget = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PendingClaimLease = TimeSpan.FromMinutes(2);
    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 25;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly ISubscriptionClaimStore _claims;
    private readonly MaxioOptions _options;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        ISubscriptionClaimStore claims,
        MaxioOptions options,
        UserManager<ApplicationUser> userManager,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _claims = claims;
        _options = options;
        _userManager = userManager;
        _logger = logger;
    }

    public async Task<SubscriptionPlansResult> ListPlansAsync(Guid correlationId, CancellationToken cancellationToken)
    {
        return await Bounded(async token =>
        {
            var result = await ListPlansCoreAsync(correlationId, token);
            _logger.LogInformation(
                "Listed Maxio subscription plans (correlation {CorrelationId}, plans {PlanCount}, truncated {Truncated})",
                correlationId,
                result.Plans.Count,
                result.Truncated);
            return result;
        }, cancellationToken);
    }

    public async Task<SubscribeResult> SubscribeAsync(
        string userName,
        string productHandle,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(productHandle))
        {
            throw new SubscriptionBillingException(400, "A productHandle is required.");
        }

        var requestedHandle = productHandle.Trim();

        return await Bounded(async token =>
        {
            var started = DateTimeOffset.UtcNow;
            var user = await ResolveUserAsync(userName);
            var plans = await ListPlansCoreAsync(correlationId, token);
            var plan = plans.Plans.FirstOrDefault(p => string.Equals(p.Handle, requestedHandle, StringComparison.Ordinal));
            if (plan is null)
            {
                _logger.LogWarning(
                    "Rejected subscription to unknown plan {ProductHandle} for user {UserId} (correlation {CorrelationId})",
                    requestedHandle,
                    user.Id,
                    correlationId);
                throw new SubscriptionBillingException(400, "The requested subscription plan is not available.");
            }

            var result = await SubscribeCoreAsync(user, plan, correlationId, token, cancellationToken);
            _logger.LogInformation(
                "Subscription request completed for user {UserId}, plan {ProductHandle}, subscription {SubscriptionId}, replayed {Replayed} in {ElapsedMs} ms (correlation {CorrelationId})",
                user.Id,
                plan.Handle,
                result.Subscription.Id,
                result.Replayed,
                (DateTimeOffset.UtcNow - started).TotalMilliseconds,
                correlationId);
            return result;
        }, cancellationToken);
    }

    public async Task<MySubscriptionsResult> GetMySubscriptionsAsync(
        string userName,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        return await Bounded(async token =>
        {
            var user = await ResolveUserAsync(userName);
            var customerId = await ResolveExistingCustomerIdAsync(user, correlationId, token);
            if (!customerId.HasValue)
            {
                _logger.LogInformation(
                    "No Maxio customer exists for user {UserId}; returning no subscriptions (correlation {CorrelationId})",
                    user.Id,
                    correlationId);
                return new MySubscriptionsResult(Array.Empty<SubscriptionDto>(), null);
            }

            IReadOnlyList<SubscriptionResponse> response;
            try
            {
                response = await _client.Customers.ListCustomerSubscriptions(
                    new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value },
                    cancellationToken: token);
            }
            catch (SdkException ex)
            {
                _logger.LogError(
                    ex,
                    "Maxio ListCustomerSubscriptions failed for user {UserId} (correlation {CorrelationId}, status {Status})",
                    user.Id,
                    correlationId,
                    ex is ApiException api ? (int)api.StatusCode : null);
                throw MapSdkException("ListCustomerSubscriptions", ex);
            }

            var subscriptions = response
                .Select(item => item.Subscription)
                .Where(subscription => subscription is not null)
                .Select(subscription => MapSubscription(subscription!, null, null, customerId))
                .OrderByDescending(subscription => subscription.CreatedAt)
                .ToList();

            _logger.LogInformation(
                "Listed {SubscriptionCount} Maxio subscriptions for user {UserId} (correlation {CorrelationId})",
                subscriptions.Count,
                user.Id,
                correlationId);

            return new MySubscriptionsResult(subscriptions, customerId);
        }, cancellationToken);
    }

    private async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> action, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(TotalBudget);
        try
        {
            return await action(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new SubscriptionBillingException(504, "The billing provider did not respond within the time budget.");
        }
    }

    private static CancellationTokenSource CreateReconcileCts(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(ReconcileBudget);
        return cts;
    }

    private async Task<SubscriptionPlansResult> ListPlansCoreAsync(Guid correlationId, CancellationToken token)
    {
        var plans = new List<SubscriptionPlanDto>();
        var seenHandles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var truncated = false;

        for (var page = 1; page <= MaxPlanPages; page++)
        {
            IReadOnlyList<ProductResponse> response;
            try
            {
                response = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _options.ProductFamilyHandle,
                        Page = page,
                        PerPage = PlansPerPage,
                        IncludeArchived = false
                    },
                    cancellationToken: token);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                _logger.LogError(
                    ex,
                    "Maxio ListProductsForProductFamily failed (correlation {CorrelationId}, status {Status})",
                    correlationId,
                    (int)ex.StatusCode);
                if (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    throw new SubscriptionBillingException(
                        502,
                        "The configured subscription product family was not found.",
                        null,
                        ex);
                }

                throw MapSdkException("ListProductsForProductFamily", ex);
            }
            catch (SdkException ex)
            {
                _logger.LogError(
                    ex,
                    "Maxio ListProductsForProductFamily failed (correlation {CorrelationId}, status {Status})",
                    correlationId,
                    ex is ApiException api ? (int)api.StatusCode : null);
                throw MapSdkException("ListProductsForProductFamily", ex);
            }

            if (response.Count == 0)
            {
                break;
            }

            foreach (var item in response)
            {
                var product = item.Product;
                if (product is null || product.ArchivedAt.HasValue || string.IsNullOrWhiteSpace(product.Handle))
                {
                    continue;
                }

                if (seenHandles.Add(product.Handle!))
                {
                    plans.Add(MapPlan(product));
                }
            }

            if (response.Count < PlansPerPage)
            {
                break;
            }

            if (page == MaxPlanPages)
            {
                truncated = true;
            }
        }

        return new SubscriptionPlansResult(plans, truncated);
    }

    private async Task<SubscribeResult> SubscribeCoreAsync(
        ApplicationUser user,
        SubscriptionPlanDto plan,
        Guid correlationId,
        CancellationToken token,
        CancellationToken requestAborted)
    {
        var customerId = await EnsureCustomerCoreAsync(user, correlationId, token, requestAborted);
        var claimKey = $"subscription:{user.Id}:{plan.Handle}";

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var reference = $"eshop-sub-{Guid.NewGuid():N}";
            var claim = await _claims.TryClaimAsync(
                claimKey,
                user.Id,
                SubscriptionClaimKinds.Subscription,
                reference,
                plan.Handle,
                token);

            if (claim.Acquired)
            {
                return await CreateSubscriptionForClaimAsync(
                    user,
                    plan,
                    customerId,
                    claimKey,
                    reference,
                    correlationId,
                    token,
                    requestAborted);
            }

            var existing = claim.Existing!;
            _logger.LogWarning(
                "Duplicate subscription claim {ClaimKey} hit for user {UserId} (state {State}, correlation {CorrelationId})",
                claimKey,
                user.Id,
                existing.State,
                correlationId);

            if (existing.State == SubscriptionClaimStates.Completed && existing.MaxioSubscriptionId.HasValue)
            {
                var existingSubscription = await ReadSubscriptionCoreAsync(
                    existing.MaxioSubscriptionId.Value,
                    correlationId,
                    token);
                if (existingSubscription is not null)
                {
                    return new SubscribeResult(
                        MapSubscription(existingSubscription, plan.Handle, plan.Name, customerId),
                        true);
                }
            }

            var reconciled = await FindSubscriptionByReferenceCoreAsync(existing.Reference, correlationId, token);
            if (reconciled is not null && reconciled.Id.HasValue)
            {
                await CompleteClaimAsync(claimKey, existing.MaxioCustomerId ?? customerId, reconciled.Id, token);
                return new SubscribeResult(
                    MapSubscription(reconciled, plan.Handle, plan.Name, customerId),
                    true);
            }

            if (existing.State == SubscriptionClaimStates.Unknown ||
                existing.State == SubscriptionClaimStates.Completed ||
                IsStalePending(existing))
            {
                await _claims.ReleaseAsync(claimKey, token);
                continue;
            }

            throw new SubscriptionBillingException(409, "A subscription request for this plan is already in progress.");
        }

        throw new SubscriptionBillingException(409, "A subscription request for this plan is already in progress.");
    }

    private async Task<SubscribeResult> CreateSubscriptionForClaimAsync(
        ApplicationUser user,
        SubscriptionPlanDto plan,
        int customerId,
        string claimKey,
        string reference,
        Guid correlationId,
        CancellationToken token,
        CancellationToken requestAborted)
    {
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
                            Reference = reference,
                            PaymentCollectionMethod = CollectionMethod.Remittance
                        }
                    }
                },
                requestOptions: new RequestOptions { MaxRetries = 0 },
                cancellationToken: token);

            var subscription = response.Subscription;
            if (subscription is null || !subscription.Id.HasValue)
            {
                return await ReconcileSubscriptionAfterUnknownAsync(
                    user,
                    plan,
                    customerId,
                    claimKey,
                    reference,
                    correlationId,
                    new SubscriptionBillingException(502, "The billing provider returned an unexpected subscription response."),
                    requestAborted);
            }

            subscription = await EnsureSubscriptionDetailsAsync(subscription, correlationId, token);
            await CompleteClaimAsync(claimKey, customerId, subscription.Id, token);
            return new SubscribeResult(MapSubscription(subscription, plan.Handle, plan.Name, customerId), false);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var errors = ExtractSubscriptionErrors(ex.Error);
            _logger.LogWarning(
                "Maxio CreateSubscription rejected for user {UserId}, plan {ProductHandle} (correlation {CorrelationId}, status {Status}, errors {Errors})",
                user.Id,
                plan.Handle,
                correlationId,
                (int)ex.StatusCode,
                string.Join("; ", errors));

            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                await _claims.ReleaseAsync(claimKey, token);
                throw new SubscriptionBillingException(
                    422,
                    BuildMessage("The billing provider rejected the subscription request.", errors),
                    errors,
                    ex);
            }

            if (IsUnknownOutcome(ex.StatusCode))
            {
                return await ReconcileSubscriptionAfterUnknownAsync(
                    user,
                    plan,
                    customerId,
                    claimKey,
                    reference,
                    correlationId,
                    ex,
                    requestAborted);
            }

            await _claims.ReleaseAsync(claimKey, token);
            throw MapSdkException("CreateSubscription", ex);
        }
        catch (SdkConnectionException ex)
        {
            return await ReconcileSubscriptionAfterUnknownAsync(
                user,
                plan,
                customerId,
                claimKey,
                reference,
                correlationId,
                ex,
                requestAborted);
        }
        catch (OperationCanceledException ex) when (!requestAborted.IsCancellationRequested)
        {
            return await ReconcileSubscriptionAfterUnknownAsync(
                user,
                plan,
                customerId,
                claimKey,
                reference,
                correlationId,
                ex,
                requestAborted);
        }
        catch (ResponseDeserializationException ex)
        {
            if (IsSuccessStatusCode(ex.StatusCode))
            {
                return await ReconcileSubscriptionAfterUnknownAsync(
                    user,
                    plan,
                    customerId,
                    claimKey,
                    reference,
                    correlationId,
                    ex,
                    requestAborted);
            }

            await _claims.ReleaseAsync(claimKey, token);
            throw MapSdkException("CreateSubscription", ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(
                ex,
                "Maxio CreateSubscription failed for user {UserId}, plan {ProductHandle} (correlation {CorrelationId}, status {Status})",
                user.Id,
                plan.Handle,
                correlationId,
                ex is ApiException api ? (int)api.StatusCode : null);
            await _claims.ReleaseAsync(claimKey, token);
            throw MapSdkException("CreateSubscription", ex);
        }
    }

    private async Task<SubscribeResult> ReconcileSubscriptionAfterUnknownAsync(
        ApplicationUser user,
        SubscriptionPlanDto plan,
        int customerId,
        string claimKey,
        string reference,
        Guid correlationId,
        Exception cause,
        CancellationToken requestAborted)
    {
        _logger.LogWarning(
            cause,
            "Maxio CreateSubscription outcome unknown for user {UserId}, plan {ProductHandle}, reference {Reference}; reconciling (correlation {CorrelationId})",
            user.Id,
            plan.Handle,
            reference,
            correlationId);

        using var cts = CreateReconcileCts(requestAborted);
        MaxioSubscription? found;
        try
        {
            found = await FindSubscriptionByReferenceCoreAsync(reference, correlationId, cts.Token);
        }
        catch (SubscriptionBillingException findException)
        {
            await _claims.MarkUnknownAsync(claimKey, CancellationToken.None);
            throw new SubscriptionBillingException(
                503,
                "The subscription request could not be confirmed yet. Retry to reconcile.",
                null,
                findException);
        }

        if (found is not null && found.Id.HasValue)
        {
            await CompleteClaimAsync(claimKey, customerId, found.Id, cts.Token);
            var subscription = await EnsureSubscriptionDetailsAsync(found, correlationId, cts.Token);
            _logger.LogInformation(
                "Maxio CreateSubscription reconciled for user {UserId}, plan {ProductHandle}, subscription {SubscriptionId} (correlation {CorrelationId})",
                user.Id,
                plan.Handle,
                subscription.Id,
                correlationId);
            return new SubscribeResult(MapSubscription(subscription, plan.Handle, plan.Name, customerId), true);
        }

        if (found is not null)
        {
            await _claims.MarkUnknownAsync(claimKey, CancellationToken.None);
            throw new SubscriptionBillingException(
                503,
                "The subscription request could not be confirmed yet. Retry to reconcile.",
                null,
                cause);
        }

        await _claims.ReleaseAsync(claimKey, cts.Token);
        throw new SubscriptionBillingException(
            502,
            "The subscription could not be created at the billing provider.",
            null,
            cause);
    }

    private async Task<int> EnsureCustomerCoreAsync(
        ApplicationUser user,
        Guid correlationId,
        CancellationToken token,
        CancellationToken requestAborted)
    {
        var claimKey = $"customer:{user.Id}";
        var reference = $"eshop-cust-{user.Id}";

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var claim = await _claims.TryClaimAsync(
                claimKey,
                user.Id,
                SubscriptionClaimKinds.Customer,
                reference,
                null,
                token);

            if (claim.Acquired)
            {
                return await ResolveCustomerForClaimAsync(
                    user,
                    claimKey,
                    reference,
                    correlationId,
                    token,
                    requestAborted);
            }

            var existing = claim.Existing!;
            _logger.LogWarning(
                "Duplicate customer claim {ClaimKey} hit for user {UserId} (state {State}, correlation {CorrelationId})",
                claimKey,
                user.Id,
                existing.State,
                correlationId);

            if (existing.State == SubscriptionClaimStates.Completed && existing.MaxioCustomerId.HasValue)
            {
                return existing.MaxioCustomerId.Value;
            }

            var found = await ReadCustomerByReferenceCoreAsync(existing.Reference, correlationId, token);
            if (found is not null && found.Id.HasValue)
            {
                await CompleteClaimAsync(claimKey, found.Id, null, token);
                return found.Id.Value;
            }

            if (found is not null)
            {
                throw new SubscriptionBillingException(502, "The billing provider returned an unexpected customer response.");
            }

            if (existing.State == SubscriptionClaimStates.Unknown || IsStalePending(existing))
            {
                await _claims.ReleaseAsync(claimKey, token);
                continue;
            }

            throw new SubscriptionBillingException(409, "A customer creation request is already in progress for this account.");
        }

        throw new SubscriptionBillingException(409, "A customer creation request is already in progress for this account.");
    }

    private async Task<int> ResolveCustomerForClaimAsync(
        ApplicationUser user,
        string claimKey,
        string reference,
        Guid correlationId,
        CancellationToken token,
        CancellationToken requestAborted)
    {
        var existing = await ReadCustomerByReferenceCoreAsync(reference, correlationId, token);
        if (existing is not null && existing.Id.HasValue)
        {
            await CompleteClaimAsync(claimKey, existing.Id, null, token);
            return existing.Id.Value;
        }

        if (existing is not null)
        {
            await _claims.MarkUnknownAsync(claimKey, CancellationToken.None);
            throw new SubscriptionBillingException(502, "The billing provider returned an unexpected customer response.");
        }

        try
        {
            var response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = BuildCreateCustomer(user, reference)
                    }
                },
                requestOptions: new RequestOptions { MaxRetries = 0 },
                cancellationToken: token);

            var customer = response.Customer;
            if (customer is null || !customer.Id.HasValue)
            {
                return await ReconcileCustomerAfterUnknownAsync(
                    user,
                    claimKey,
                    reference,
                    correlationId,
                    new SubscriptionBillingException(502, "The billing provider returned an unexpected customer response."),
                    requestAborted);
            }

            await CompleteClaimAsync(claimKey, customer.Id, null, token);
            return customer.Id.Value;
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            var errors = ExtractCustomerErrors(ex);
            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                Customer? existingAfterRefusal = null;
                try
                {
                    existingAfterRefusal = await ReadCustomerByReferenceCoreAsync(reference, correlationId, token);
                }
                catch (SubscriptionBillingException)
                {
                    existingAfterRefusal = null;
                }

                if (existingAfterRefusal?.Id is not null)
                {
                    await CompleteClaimAsync(claimKey, existingAfterRefusal.Id, null, token);
                    return existingAfterRefusal.Id.Value;
                }

                _logger.LogWarning(
                    "Maxio CreateCustomer rejected for user {UserId} (correlation {CorrelationId}, status {Status}, errors {Errors})",
                    user.Id,
                    correlationId,
                    (int)ex.StatusCode,
                    string.Join("; ", errors));
                await _claims.ReleaseAsync(claimKey, token);
                throw new SubscriptionBillingException(
                    422,
                    BuildMessage("The billing provider rejected the customer request.", errors),
                    errors,
                    ex);
            }

            if (IsUnknownOutcome(ex.StatusCode))
            {
                return await ReconcileCustomerAfterUnknownAsync(
                    user,
                    claimKey,
                    reference,
                    correlationId,
                    ex,
                    requestAborted);
            }

            _logger.LogError(
                ex,
                "Maxio CreateCustomer failed for user {UserId} (correlation {CorrelationId}, status {Status})",
                user.Id,
                correlationId,
                (int)ex.StatusCode);
            await _claims.ReleaseAsync(claimKey, token);
            throw MapSdkException("CreateCustomer", ex);
        }
        catch (SdkConnectionException ex)
        {
            return await ReconcileCustomerAfterUnknownAsync(
                user,
                claimKey,
                reference,
                correlationId,
                ex,
                requestAborted);
        }
        catch (OperationCanceledException ex) when (!requestAborted.IsCancellationRequested)
        {
            return await ReconcileCustomerAfterUnknownAsync(
                user,
                claimKey,
                reference,
                correlationId,
                ex,
                requestAborted);
        }
        catch (ResponseDeserializationException ex)
        {
            if (IsSuccessStatusCode(ex.StatusCode))
            {
                return await ReconcileCustomerAfterUnknownAsync(
                    user,
                    claimKey,
                    reference,
                    correlationId,
                    ex,
                    requestAborted);
            }

            await _claims.ReleaseAsync(claimKey, token);
            throw MapSdkException("CreateCustomer", ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(
                ex,
                "Maxio CreateCustomer failed for user {UserId} (correlation {CorrelationId}, status {Status})",
                user.Id,
                correlationId,
                ex is ApiException api ? (int)api.StatusCode : null);
            await _claims.ReleaseAsync(claimKey, token);
            throw MapSdkException("CreateCustomer", ex);
        }
    }

    private async Task<int> ReconcileCustomerAfterUnknownAsync(
        ApplicationUser user,
        string claimKey,
        string reference,
        Guid correlationId,
        Exception cause,
        CancellationToken requestAborted)
    {
        _logger.LogWarning(
            cause,
            "Maxio CreateCustomer outcome unknown for user {UserId}, reference {Reference}; reconciling (correlation {CorrelationId})",
            user.Id,
            reference,
            correlationId);

        using var cts = CreateReconcileCts(requestAborted);
        Customer? found;
        try
        {
            found = await ReadCustomerByReferenceCoreAsync(reference, correlationId, cts.Token);
        }
        catch (SubscriptionBillingException findException)
        {
            await _claims.MarkUnknownAsync(claimKey, CancellationToken.None);
            throw new SubscriptionBillingException(
                503,
                "The customer creation could not be confirmed yet. Retry to reconcile.",
                null,
                findException);
        }

        if (found is not null && found.Id.HasValue)
        {
            await CompleteClaimAsync(claimKey, found.Id, null, cts.Token);
            _logger.LogInformation(
                "Maxio CreateCustomer reconciled for user {UserId}, customer {CustomerId} (correlation {CorrelationId})",
                user.Id,
                found.Id,
                correlationId);
            return found.Id.Value;
        }

        if (found is not null)
        {
            await _claims.MarkUnknownAsync(claimKey, CancellationToken.None);
            throw new SubscriptionBillingException(
                503,
                "The customer creation could not be confirmed yet. Retry to reconcile.",
                null,
                cause);
        }

        await _claims.ReleaseAsync(claimKey, cts.Token);
        throw new SubscriptionBillingException(
            502,
            "The customer could not be created at the billing provider.",
            null,
            cause);
    }

    private async Task<int?> ResolveExistingCustomerIdAsync(
        ApplicationUser user,
        Guid correlationId,
        CancellationToken token)
    {
        var claimKey = $"customer:{user.Id}";
        var claim = await _claims.GetAsync(claimKey, token);
        if (claim is not null && claim.State == SubscriptionClaimStates.Completed && claim.MaxioCustomerId.HasValue)
        {
            return claim.MaxioCustomerId.Value;
        }

        var reference = claim?.Reference ?? $"eshop-cust-{user.Id}";
        var customer = await ReadCustomerByReferenceCoreAsync(reference, correlationId, token);
        if (customer is null)
        {
            return null;
        }

        if (!customer.Id.HasValue)
        {
            throw new SubscriptionBillingException(502, "The billing provider returned an unexpected customer response.");
        }

        if (claim is not null && claim.State != SubscriptionClaimStates.Completed)
        {
            await CompleteClaimAsync(claimKey, customer.Id, null, token);
        }

        return customer.Id.Value;
    }

    private async Task<Customer?> ReadCustomerByReferenceCoreAsync(
        string reference,
        Guid correlationId,
        CancellationToken token)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: token);
            return response.Customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogInformation(
                "Maxio ReadCustomerByReference found no customer for reference {Reference} (correlation {CorrelationId})",
                reference,
                correlationId);
            return null;
        }
        catch (SdkException ex)
        {
            _logger.LogError(
                ex,
                "Maxio ReadCustomerByReference failed (correlation {CorrelationId}, status {Status})",
                correlationId,
                ex is ApiException api ? (int)api.StatusCode : null);
            throw MapSdkException("ReadCustomerByReference", ex);
        }
    }

    private async Task<MaxioSubscription?> FindSubscriptionByReferenceCoreAsync(
        string reference,
        Guid correlationId,
        CancellationToken token)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: token);
            if (response.Subscription is null)
            {
                throw new SubscriptionBillingException(502, "The billing provider returned an unexpected subscription response.");
            }

            return response.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (
            ex.StatusCode == HttpStatusCode.NotFound || ex.Error.TryGetNoContent(out _))
        {
            _logger.LogInformation(
                "Maxio FindSubscription found no subscription for reference {Reference} (correlation {CorrelationId})",
                reference,
                correlationId);
            return null;
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            _logger.LogError(
                ex,
                "Maxio FindSubscription failed (correlation {CorrelationId}, status {Status})",
                correlationId,
                (int)ex.StatusCode);
            throw MapSdkException("FindSubscription", ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(
                ex,
                "Maxio FindSubscription failed (correlation {CorrelationId}, status {Status})",
                correlationId,
                ex is ApiException api ? (int)api.StatusCode : null);
            throw MapSdkException("FindSubscription", ex);
        }
    }

    private async Task<MaxioSubscription?> ReadSubscriptionCoreAsync(
        int subscriptionId,
        Guid correlationId,
        CancellationToken token)
    {
        try
        {
            var response = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: token);
            if (response.Subscription is null)
            {
                throw new SubscriptionBillingException(502, "The billing provider returned an unexpected subscription response.");
            }

            return response.Subscription;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogWarning(
                "Maxio ReadSubscription found no subscription {SubscriptionId} (correlation {CorrelationId})",
                subscriptionId,
                correlationId);
            return null;
        }
        catch (SdkException ex)
        {
            _logger.LogError(
                ex,
                "Maxio ReadSubscription failed for subscription {SubscriptionId} (correlation {CorrelationId}, status {Status})",
                subscriptionId,
                correlationId,
                ex is ApiException api ? (int)api.StatusCode : null);
            throw MapSdkException("ReadSubscription", ex);
        }
    }

    private async Task<MaxioSubscription> EnsureSubscriptionDetailsAsync(
        MaxioSubscription subscription,
        Guid correlationId,
        CancellationToken token)
    {
        var needsRead = string.IsNullOrWhiteSpace(subscription.Product?.Handle)
            || string.IsNullOrWhiteSpace(subscription.Product?.Name)
            || (subscription.ProductPriceInCents is null && subscription.Product?.PriceInCents is null)
            || (subscription.NextAssessmentAt is null && subscription.CurrentPeriodEndsAt is null);

        if (!needsRead || !subscription.Id.HasValue)
        {
            return subscription;
        }

        var reread = await ReadSubscriptionCoreAsync(subscription.Id.Value, correlationId, token);
        return reread ?? subscription;
    }

    private async Task CompleteClaimAsync(
        string claimKey,
        int? customerId,
        int? subscriptionId,
        CancellationToken token)
    {
        await _claims.CompleteAsync(claimKey, customerId, subscriptionId, token);
    }

    private async Task<ApplicationUser> ResolveUserAsync(string userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new SubscriptionBillingException(401, "The authenticated user could not be determined.");
        }

        var user = await _userManager.FindByNameAsync(userName);
        if (user is null)
        {
            throw new SubscriptionBillingException(401, "The authenticated user was not found.");
        }

        return user;
    }

    private static CreateCustomer BuildCreateCustomer(ApplicationUser user, string reference)
    {
        var email = !string.IsNullOrWhiteSpace(user.Email) ? user.Email! : (user.UserName ?? string.Empty);
        if (string.IsNullOrWhiteSpace(email))
        {
            email = $"user-{user.Id}@example.invalid";
        }

        var localPart = email.Split('@')[0];
        var firstName = string.IsNullOrWhiteSpace(localPart) ? "Customer" : localPart;

        return new CreateCustomer
        {
            FirstName = firstName,
            LastName = "Customer",
            Email = email,
            Reference = reference
        };
    }

    private static SubscriptionPlanDto MapPlan(Product product)
    {
        return new SubscriptionPlanDto
        {
            Handle = product.Handle ?? string.Empty,
            Name = product.Name,
            PriceInCents = product.PriceInCents,
            Price = product.PriceInCents.HasValue ? product.PriceInCents.Value / 100m : null,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit?.Value,
            ExpirationInterval = product.ExpirationInterval,
            ExpirationIntervalUnit = product.ExpirationIntervalUnit?.Value,
            RequireCreditCard = product.RequireCreditCard
        };
    }

    private static SubscriptionDto MapSubscription(
        MaxioSubscription subscription,
        string? fallbackHandle,
        string? fallbackName,
        int? fallbackCustomerId)
    {
        var product = subscription.Product;
        var priceInCents = subscription.ProductPriceInCents ?? product?.PriceInCents;

        return new SubscriptionDto
        {
            Id = subscription.Id ?? 0,
            ProductHandle = product?.Handle ?? fallbackHandle ?? string.Empty,
            ProductName = product?.Name ?? fallbackName,
            PriceInCents = priceInCents,
            Price = priceInCents.HasValue ? priceInCents.Value / 100m : null,
            State = subscription.State?.Value,
            NextBillingDate = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            ActivatedAt = subscription.ActivatedAt,
            CreatedAt = subscription.CreatedAt,
            CustomerId = subscription.Customer?.Id ?? fallbackCustomerId,
            Reference = subscription.Reference
        };
    }

    private static IReadOnlyList<string> ExtractSubscriptionErrors(CreateSubscriptionError error)
    {
        if (error.TryGetErrorListResponseModel(out var model) && model.Errors is not null)
        {
            return model.Errors
                .Where(message => !string.IsNullOrWhiteSpace(message))
                .Select(message => Truncate(message, 500))
                .ToArray();
        }

        if (error.TryGetRawError(out var raw))
        {
            return new[] { Truncate(raw.ReadAsString(), 500) };
        }

        return Array.Empty<string>();
    }

    private static IReadOnlyList<string> ExtractCustomerErrors(ApiException<CreateCustomerError> exception)
    {
        if (exception.Error.TryGetCustomerErrorResponseModel(out var model) && model.Errors is not null)
        {
            return model.Errors.Match<IReadOnlyList<string>>(
                onCustomerError: customerError =>
                    string.IsNullOrWhiteSpace(customerError.Customer)
                        ? Array.Empty<string>()
                        : new[] { Truncate(customerError.Customer!, 500) },
                onListOfString: messages => messages
                    .Where(message => !string.IsNullOrWhiteSpace(message))
                    .Select(message => Truncate(message, 500))
                    .ToArray(),
                otherwise: raw => new[] { Truncate(raw.GetRawText(), 500) });
        }

        if (exception.Error.TryGetRawError(out var rawError))
        {
            return new[] { Truncate(rawError.ReadAsString(), 500) };
        }

        return Array.Empty<string>();
    }

    private static string BuildMessage(string prefix, IReadOnlyList<string> errors)
    {
        var details = errors
            .Where(error => !string.IsNullOrWhiteSpace(error))
            .Select(error => Truncate(error, 300))
            .ToArray();
        return details.Length == 0 ? prefix : $"{prefix} {string.Join(" ", details)}";
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Length <= maxLength ? value : value[..maxLength];
    }

    private static bool IsStalePending(SubscriptionClaim claim)
    {
        return claim.State == SubscriptionClaimStates.Pending &&
               DateTimeOffset.UtcNow - claim.CreatedAt > PendingClaimLease;
    }

    private static bool IsSuccessStatusCode(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        return code >= 200 && code < 300;
    }

    private static bool IsUnknownOutcome(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        return code >= 500 || statusCode == HttpStatusCode.RequestTimeout || code == 425;
    }

    private static int MapProviderStatus(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        if (code is 401 or 403)
        {
            return 502;
        }

        if (code == 429)
        {
            return 503;
        }

        if (code >= 400 && code < 500)
        {
            return code;
        }

        if (code == 504)
        {
            return 504;
        }

        return 502;
    }

    private static SubscriptionBillingException MapSdkException(string operation, SdkException exception)
    {
        return exception switch
        {
            ResponseDeserializationException deserialization => new SubscriptionBillingException(
                IsSuccessStatusCode(deserialization.StatusCode) ? 502 : MapProviderStatus(deserialization.StatusCode),
                "The billing provider returned a response that could not be processed.",
                null,
                deserialization),
            ApiException<RawError> raw => new SubscriptionBillingException(
                MapProviderStatus(raw.StatusCode),
                "The billing provider rejected the request.",
                null,
                raw),
            ApiException api => new SubscriptionBillingException(
                MapProviderStatus(api.StatusCode),
                "The billing provider rejected the request.",
                null,
                api),
            SdkTimeoutException timeout => new SubscriptionBillingException(
                504,
                "The billing provider did not respond in time.",
                null,
                timeout),
            SdkConnectionException connection => new SubscriptionBillingException(
                502,
                "The billing provider is unreachable.",
                null,
                connection),
            AuthSchemeException auth => new SubscriptionBillingException(
                502,
                "The billing provider credentials are not configured correctly.",
                null,
                auth),
            _ => new SubscriptionBillingException(
                502,
                "The billing provider request failed.",
                null,
                exception)
        };
    }
}
