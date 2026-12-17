using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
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
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private const int MaxPlanPages = 10;
    private const int PlanPageSize = 200;
    private const int PendingWaitAttempts = 50;
    private static readonly TimeSpan PendingWaitDelay = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ReconcileBudget = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StalePendingAge = TimeSpan.FromMinutes(2);
    private static readonly RequestOptions WriteRequestOptions = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _context;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        CatalogContext context,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _context = context;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<SubscriptionPlansResult> GetPlansAsync(Guid correlationId, CancellationToken cancellationToken = default)
    {
        using var budgetCts = CreateBudgetToken(cancellationToken);
        var token = budgetCts.Token;

        _logger.LogInformation(
            "Listing Maxio subscription plans for product family {ProductFamilyHandle}. CorrelationId={CorrelationId}",
            _settings.ProductFamilyHandle,
            correlationId);

        try
        {
            var (plans, truncated) = await ListPlansInternalAsync(correlationId, token);
            _logger.LogInformation(
                "Listed {PlanCount} Maxio subscription plans. Truncated={Truncated}. CorrelationId={CorrelationId}",
                plans.Count,
                truncated,
                correlationId);
            return new SubscriptionPlansResult { Plans = plans, IsTruncated = truncated };
        }
        catch (SubscriptionBillingException)
        {
            throw;
        }
        catch (ApiException<ListProductsForProductFamilyError> ex)
        {
            throw MapListProductsFailure(ex, correlationId);
        }
        catch (ApiException<RawError> ex)
        {
            throw MapApiFailure("ListProductsForProductFamily", ex.StatusCode, ex.Error, correlationId);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserializationFailure("ListProductsForProductFamily", ex, correlationId);
        }
        catch (ApiException ex)
        {
            throw MapApiFailure("ListProductsForProductFamily", ex.StatusCode, null, correlationId);
        }
        catch (SdkTimeoutException ex)
        {
            throw MapTimeoutFailure("ListProductsForProductFamily", ex, correlationId);
        }
        catch (SdkConnectionException ex)
        {
            throw MapConnectionFailure("ListProductsForProductFamily", ex, correlationId);
        }
        catch (AuthSchemeException ex)
        {
            throw MapAuthFailure("ListProductsForProductFamily", ex, correlationId);
        }
        catch (SdkException ex)
        {
            throw MapSdkFailure("ListProductsForProductFamily", ex, correlationId);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(
                "Maxio ListProductsForProductFamily exceeded the request budget. CorrelationId={CorrelationId}",
                correlationId);
            throw new SubscriptionBillingException(504, "The billing provider did not respond in time.", correlationId);
        }
    }

    public async Task<SubscribeOutcome> SubscribeAsync(
        string userIdentity,
        string email,
        string? productHandle,
        Guid correlationId,
        CancellationToken cancellationToken = default)
    {
        using var budgetCts = CreateBudgetToken(cancellationToken);
        var token = budgetCts.Token;

        _logger.LogInformation(
            "Subscribing user to Maxio plan {ProductHandle}. CorrelationId={CorrelationId}",
            string.IsNullOrWhiteSpace(productHandle) ? "(default)" : productHandle.Trim(),
            correlationId);

        try
        {
            return await SubscribeCoreAsync(userIdentity, email, productHandle, correlationId, token, cancellationToken, 0);
        }
        catch (SubscriptionBillingException)
        {
            throw;
        }
        catch (ApiException<ListProductsForProductFamilyError> ex)
        {
            throw MapListProductsFailure(ex, correlationId);
        }
        catch (ApiException<RawError> ex)
        {
            throw MapApiFailure("Subscribe", ex.StatusCode, ex.Error, correlationId);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserializationFailure("Subscribe", ex, correlationId);
        }
        catch (ApiException ex)
        {
            throw MapApiFailure("Subscribe", ex.StatusCode, null, correlationId);
        }
        catch (SdkTimeoutException ex)
        {
            throw MapTimeoutFailure("Subscribe", ex, correlationId);
        }
        catch (SdkConnectionException ex)
        {
            throw MapConnectionFailure("Subscribe", ex, correlationId);
        }
        catch (AuthSchemeException ex)
        {
            throw MapAuthFailure("Subscribe", ex, correlationId);
        }
        catch (SdkException ex)
        {
            throw MapSdkFailure("Subscribe", ex, correlationId);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError("Maxio Subscribe exceeded the request budget. CorrelationId={CorrelationId}", correlationId);
            throw new SubscriptionBillingException(504, "The billing provider did not respond in time.", correlationId);
        }
    }

    public async Task<IReadOnlyList<SubscriptionSummaryDto>> GetMySubscriptionsAsync(
        string userIdentity,
        Guid correlationId,
        CancellationToken cancellationToken = default)
    {
        using var budgetCts = CreateBudgetToken(cancellationToken);
        var token = budgetCts.Token;
        var customerReference = DeriveCustomerReference(userIdentity);

        _logger.LogInformation(
            "Listing Maxio subscriptions for customer reference {CustomerReference}. CorrelationId={CorrelationId}",
            customerReference,
            correlationId);

        try
        {
            var customerId = await TryReadCustomerIdByReferenceAsync(customerReference, correlationId, token);
            await SettleUnknownSubscriptionClaimsAsync(customerReference, correlationId, token, cancellationToken);

            if (customerId is null)
            {
                _logger.LogInformation(
                    "No Maxio customer exists for reference {CustomerReference}. Returning no subscriptions. CorrelationId={CorrelationId}",
                    customerReference,
                    correlationId);
                return [];
            }

            var response = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value },
                cancellationToken: token);

            var subscriptions = new List<SubscriptionSummaryDto>();
            if (response is not null)
            {
                foreach (var item in response)
                {
                    if (item?.Subscription is not null)
                    {
                        subscriptions.Add(MapSubscription(item.Subscription));
                    }
                }
            }

            _logger.LogInformation(
                "Listed {SubscriptionCount} Maxio subscriptions for customer {MaxioCustomerId}. CorrelationId={CorrelationId}",
                subscriptions.Count,
                customerId.Value,
                correlationId);
            return subscriptions;
        }
        catch (SubscriptionBillingException)
        {
            throw;
        }
        catch (ApiException<RawError> ex)
        {
            throw MapApiFailure("ListCustomerSubscriptions", ex.StatusCode, ex.Error, correlationId);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserializationFailure("ListCustomerSubscriptions", ex, correlationId);
        }
        catch (ApiException ex)
        {
            throw MapApiFailure("ListCustomerSubscriptions", ex.StatusCode, null, correlationId);
        }
        catch (SdkTimeoutException ex)
        {
            throw MapTimeoutFailure("ListCustomerSubscriptions", ex, correlationId);
        }
        catch (SdkConnectionException ex)
        {
            throw MapConnectionFailure("ListCustomerSubscriptions", ex, correlationId);
        }
        catch (AuthSchemeException ex)
        {
            throw MapAuthFailure("ListCustomerSubscriptions", ex, correlationId);
        }
        catch (SdkException ex)
        {
            throw MapSdkFailure("ListCustomerSubscriptions", ex, correlationId);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(
                "Maxio ListCustomerSubscriptions exceeded the request budget. CorrelationId={CorrelationId}",
                correlationId);
            throw new SubscriptionBillingException(504, "The billing provider did not respond in time.", correlationId);
        }
    }

    private async Task<SubscribeOutcome> SubscribeCoreAsync(
        string userIdentity,
        string email,
        string? productHandle,
        Guid correlationId,
        CancellationToken token,
        CancellationToken callerToken,
        int attempt)
    {
        var (plans, _) = await ListPlansInternalAsync(correlationId, token);

        SubscriptionPlanDto? selected;
        if (string.IsNullOrWhiteSpace(productHandle))
        {
            selected = plans.FirstOrDefault(p => !p.IsArchived);
            if (selected is null)
            {
                throw new SubscriptionBillingException(404, "No subscription plans are available.", correlationId);
            }
        }
        else
        {
            var requestedHandle = productHandle.Trim();
            selected = plans.FirstOrDefault(p => string.Equals(p.Handle, requestedHandle, StringComparison.Ordinal));
            if (selected is null)
            {
                throw new SubscriptionBillingException(400, "Unknown subscription plan.", correlationId);
            }
        }

        var handle = selected.Handle;
        var customerId = await EnsureCustomerAsync(userIdentity, email, correlationId, token, callerToken, 0);
        var customerReference = DeriveCustomerReference(userIdentity);
        var subscriptionReference = DeriveSubscriptionReference(userIdentity, handle);

        var now = DateTimeOffset.UtcNow;
        var claim = new MaxioSubscriptionClaim
        {
            Reference = subscriptionReference,
            CustomerReference = customerReference,
            UserIdentity = userIdentity,
            ProductHandle = handle,
            State = ClaimState.Pending,
            CreatedAt = now,
            UpdatedAt = now
        };

        var existingClaim = await TryInsertSubscriptionClaimAsync(claim, token);
        if (existingClaim is not null)
        {
            return await ResolveExistingSubscriptionClaimAsync(
                existingClaim,
                userIdentity,
                email,
                handle,
                correlationId,
                token,
                callerToken,
                attempt);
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
                            ProductHandle = handle,
                            CustomerId = customerId,
                            Reference = subscriptionReference
                        }
                    }
                },
                WriteRequestOptions,
                token);

            var subscription = response.Subscription;
            if (subscription is null)
            {
                _logger.LogWarning(
                    "Maxio CreateSubscription returned success without a subscription body for reference {SubscriptionReference}. CorrelationId={CorrelationId}",
                    subscriptionReference,
                    correlationId);
                return await SettleSubscriptionUnknownOutcomeAsync(
                    subscriptionReference,
                    userIdentity,
                    customerReference,
                    handle,
                    correlationId,
                    callerToken);
            }

            await CompleteSubscriptionClaimAsync(
                subscriptionReference,
                subscription,
                userIdentity,
                customerReference,
                handle,
                correlationId);

            _logger.LogInformation(
                "Created Maxio subscription {MaxioSubscriptionId} for reference {SubscriptionReference} in state {State}. CorrelationId={CorrelationId}",
                subscription.Id,
                subscriptionReference,
                subscription.State?.ToString(),
                correlationId);

            return new SubscribeOutcome
            {
                Subscription = MapSubscription(subscription),
                Created = true
            };
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity
                && ex.Error.TryGetErrorListResponseModel(out var errorModel))
            {
                var messages = errorModel.Errors ?? [];
                _logger.LogWarning(
                    "Maxio CreateSubscription returned HTTP 422 for reference {SubscriptionReference}. ProviderErrors={ProviderErrors}. CorrelationId={CorrelationId}",
                    subscriptionReference,
                    Truncate(string.Join("; ", messages)),
                    correlationId);

                var found = await TryFindSubscriptionForReconcileAsync(subscriptionReference, correlationId, token);
                if (found is not null)
                {
                    await CompleteSubscriptionClaimAsync(
                        subscriptionReference,
                        found,
                        userIdentity,
                        customerReference,
                        handle,
                        correlationId);
                    return new SubscribeOutcome
                    {
                        Subscription = MapSubscription(found),
                        Created = false
                    };
                }

                await ReleaseSubscriptionClaimAsync(subscriptionReference);
                var message = messages.Count > 0
                    ? "Subscription request was rejected: " + string.Join("; ", messages)
                    : "Subscription request was rejected.";
                throw new SubscriptionBillingException(422, message, correlationId);
            }

            RawError? raw = ex.Error.TryGetRawError(out var rawError) ? rawError : null;
            return await HandleSubscriptionWriteProviderFailureAsync(
                ex.StatusCode,
                raw,
                subscriptionReference,
                userIdentity,
                customerReference,
                handle,
                correlationId,
                callerToken);
        }
        catch (ApiException<RawError> ex)
        {
            return await HandleSubscriptionWriteProviderFailureAsync(
                ex.StatusCode,
                ex.Error,
                subscriptionReference,
                userIdentity,
                customerReference,
                handle,
                correlationId,
                callerToken);
        }
        catch (ResponseDeserializationException ex)
        {
            if (IsSuccessStatus(ex.StatusCode))
            {
                _logger.LogError(
                    "Maxio CreateSubscription returned an unreadable success body for reference {SubscriptionReference}. StatusCode={StatusCode} TargetType={TargetType}. CorrelationId={CorrelationId}",
                    subscriptionReference,
                    (int)ex.StatusCode,
                    ex.TargetType?.Name,
                    correlationId);
                return await SettleSubscriptionUnknownOutcomeAsync(
                    subscriptionReference,
                    userIdentity,
                    customerReference,
                    handle,
                    correlationId,
                    callerToken);
            }

            if (IsDefiniteCallerRejection(ex.StatusCode))
            {
                await ReleaseSubscriptionClaimAsync(subscriptionReference);
                throw MapDeserializationFailure("CreateSubscription", ex, correlationId);
            }

            return await HandleSubscriptionWriteProviderFailureAsync(
                ex.StatusCode,
                null,
                subscriptionReference,
                userIdentity,
                customerReference,
                handle,
                correlationId,
                callerToken);
        }
        catch (SdkTimeoutException ex)
        {
            LogTransportFailure("CreateSubscription", ex, correlationId);
            return await SettleSubscriptionUnknownOutcomeAsync(
                subscriptionReference,
                userIdentity,
                customerReference,
                handle,
                correlationId,
                callerToken);
        }
        catch (SdkConnectionException ex)
        {
            LogTransportFailure("CreateSubscription", ex, correlationId);
            return await SettleSubscriptionUnknownOutcomeAsync(
                subscriptionReference,
                userIdentity,
                customerReference,
                handle,
                correlationId,
                callerToken);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            _logger.LogError(
                "Maxio CreateSubscription exceeded the request budget for reference {SubscriptionReference}. CorrelationId={CorrelationId}",
                subscriptionReference,
                correlationId);
            return await SettleSubscriptionUnknownOutcomeAsync(
                subscriptionReference,
                userIdentity,
                customerReference,
                handle,
                correlationId,
                callerToken);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            await MarkSubscriptionClaimUnknownAsync(subscriptionReference);
            throw;
        }
        catch (AuthSchemeException ex)
        {
            await ReleaseSubscriptionClaimAsync(subscriptionReference);
            throw MapAuthFailure("CreateSubscription", ex, correlationId);
        }
        catch (SdkException ex)
        {
            LogSdkFailure("CreateSubscription", ex, correlationId);
            return await SettleSubscriptionUnknownOutcomeAsync(
                subscriptionReference,
                userIdentity,
                customerReference,
                handle,
                correlationId,
                callerToken);
        }
    }

    private async Task<int> EnsureCustomerAsync(
        string userIdentity,
        string email,
        Guid correlationId,
        CancellationToken token,
        CancellationToken callerToken,
        int attempt)
    {
        var reference = DeriveCustomerReference(userIdentity);

        var existingCustomerId = await TryReadCustomerIdByReferenceAsync(reference, correlationId, token);
        if (existingCustomerId is int providerCustomerId)
        {
            await CompleteCustomerClaimAsync(reference, providerCustomerId, userIdentity);
            _logger.LogInformation(
                "Resolved existing Maxio customer {MaxioCustomerId} for reference {CustomerReference}. CorrelationId={CorrelationId}",
                providerCustomerId,
                reference,
                correlationId);
            return providerCustomerId;
        }

        var now = DateTimeOffset.UtcNow;
        var claim = new MaxioCustomerClaim
        {
            Reference = reference,
            UserIdentity = userIdentity,
            State = ClaimState.Pending,
            CreatedAt = now,
            UpdatedAt = now
        };

        var existingClaim = await TryInsertCustomerClaimAsync(claim, token);
        if (existingClaim is not null)
        {
            return await ResolveExistingCustomerClaimAsync(
                existingClaim,
                userIdentity,
                email,
                correlationId,
                token,
                callerToken,
                attempt);
        }

        var (firstName, lastName) = DeriveCustomerName(email, userIdentity);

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
                            LastName = lastName,
                            Email = email,
                            Reference = reference
                        }
                    }
                },
                WriteRequestOptions,
                token);

            var createdId = response.Customer?.Id;
            if (createdId is null)
            {
                _logger.LogWarning(
                    "Maxio CreateCustomer returned success without a customer id for reference {CustomerReference}. CorrelationId={CorrelationId}",
                    reference,
                    correlationId);
                return await SettleCustomerUnknownOutcomeAsync(reference, userIdentity, correlationId, callerToken);
            }

            await CompleteCustomerClaimAsync(reference, createdId.Value, userIdentity);
            _logger.LogInformation(
                "Created Maxio customer {MaxioCustomerId} for reference {CustomerReference}. CorrelationId={CorrelationId}",
                createdId.Value,
                reference,
                correlationId);
            return createdId.Value;
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity
                && ex.Error.TryGetCustomerErrorResponseModel(out var errorModel))
            {
                var messages = ExtractCustomerErrorMessages(errorModel);
                _logger.LogWarning(
                    "Maxio CreateCustomer returned HTTP 422 for reference {CustomerReference}. ProviderErrors={ProviderErrors}. CorrelationId={CorrelationId}",
                    reference,
                    Truncate(string.Join("; ", messages)),
                    correlationId);

                var found = await TryReadCustomerIdByReferenceAsync(reference, correlationId, token);
                if (found is int existingId)
                {
                    await CompleteCustomerClaimAsync(reference, existingId, userIdentity);
                    return existingId;
                }

                await ReleaseCustomerClaimAsync(reference);
                throw new SubscriptionBillingException(422, "Billing account could not be created.", correlationId);
            }

            RawError? raw = ex.Error.TryGetRawError(out var rawError) ? rawError : null;
            return await HandleCustomerWriteProviderFailureAsync(
                ex.StatusCode,
                raw,
                reference,
                userIdentity,
                correlationId,
                callerToken);
        }
        catch (ApiException<RawError> ex)
        {
            return await HandleCustomerWriteProviderFailureAsync(
                ex.StatusCode,
                ex.Error,
                reference,
                userIdentity,
                correlationId,
                callerToken);
        }
        catch (ResponseDeserializationException ex)
        {
            if (IsSuccessStatus(ex.StatusCode))
            {
                _logger.LogError(
                    "Maxio CreateCustomer returned an unreadable success body for reference {CustomerReference}. StatusCode={StatusCode} TargetType={TargetType}. CorrelationId={CorrelationId}",
                    reference,
                    (int)ex.StatusCode,
                    ex.TargetType?.Name,
                    correlationId);
                return await SettleCustomerUnknownOutcomeAsync(reference, userIdentity, correlationId, callerToken);
            }

            if (IsDefiniteCallerRejection(ex.StatusCode))
            {
                await ReleaseCustomerClaimAsync(reference);
                throw MapDeserializationFailure("CreateCustomer", ex, correlationId);
            }

            return await HandleCustomerWriteProviderFailureAsync(
                ex.StatusCode,
                null,
                reference,
                userIdentity,
                correlationId,
                callerToken);
        }
        catch (SdkTimeoutException ex)
        {
            LogTransportFailure("CreateCustomer", ex, correlationId);
            return await SettleCustomerUnknownOutcomeAsync(reference, userIdentity, correlationId, callerToken);
        }
        catch (SdkConnectionException ex)
        {
            LogTransportFailure("CreateCustomer", ex, correlationId);
            return await SettleCustomerUnknownOutcomeAsync(reference, userIdentity, correlationId, callerToken);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            _logger.LogError(
                "Maxio CreateCustomer exceeded the request budget for reference {CustomerReference}. CorrelationId={CorrelationId}",
                reference,
                correlationId);
            return await SettleCustomerUnknownOutcomeAsync(reference, userIdentity, correlationId, callerToken);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            await MarkCustomerClaimUnknownAsync(reference);
            throw;
        }
        catch (AuthSchemeException ex)
        {
            await ReleaseCustomerClaimAsync(reference);
            throw MapAuthFailure("CreateCustomer", ex, correlationId);
        }
        catch (SdkException ex)
        {
            LogSdkFailure("CreateCustomer", ex, correlationId);
            return await SettleCustomerUnknownOutcomeAsync(reference, userIdentity, correlationId, callerToken);
        }
    }

    private async Task<int> ResolveExistingCustomerClaimAsync(
        MaxioCustomerClaim existingClaim,
        string userIdentity,
        string email,
        Guid correlationId,
        CancellationToken token,
        CancellationToken callerToken,
        int attempt)
    {
        var reference = existingClaim.Reference;
        var isStalePending = existingClaim.State == ClaimState.Pending
            && DateTimeOffset.UtcNow - existingClaim.UpdatedAt > StalePendingAge;

        if (existingClaim.State == ClaimState.Completed && existingClaim.MaxioCustomerId is int completedId)
        {
            _logger.LogInformation(
                "Customer claim {CustomerReference} is already completed with Maxio customer {MaxioCustomerId}. CorrelationId={CorrelationId}",
                reference,
                completedId,
                correlationId);
            return completedId;
        }

        if (existingClaim.State == ClaimState.Pending && !isStalePending)
        {
            for (var i = 0; i < PendingWaitAttempts; i++)
            {
                await Task.Delay(PendingWaitDelay, token);
                var fresh = await _context.MaxioCustomerClaims
                    .AsNoTracking()
                    .FirstOrDefaultAsync(c => c.Reference == reference, token);

                if (fresh is null)
                {
                    throw new SubscriptionBillingException(
                        409,
                        "A billing account request for this user is already in progress.",
                        correlationId);
                }

                if (fresh.State == ClaimState.Completed && fresh.MaxioCustomerId is int freshId)
                {
                    return freshId;
                }

                if (fresh.State == ClaimState.Unknown)
                {
                    existingClaim = fresh;
                    break;
                }
            }

            if (existingClaim.State == ClaimState.Pending)
            {
                throw new SubscriptionBillingException(
                    409,
                    "A billing account request for this user is already in progress.",
                    correlationId);
            }
        }

        var foundId = await TryReadCustomerIdByReferenceAsync(reference, correlationId, token);
        if (foundId is int id)
        {
            await CompleteCustomerClaimAsync(reference, id, userIdentity);
            return id;
        }

        await ReleaseCustomerClaimAsync(reference);
        if (attempt < 1)
        {
            return await EnsureCustomerAsync(userIdentity, email, correlationId, token, callerToken, attempt + 1);
        }

        throw new SubscriptionBillingException(
            503,
            "Billing account outcome could not be confirmed. Please retry.",
            correlationId);
    }

    private async Task<SubscribeOutcome> ResolveExistingSubscriptionClaimAsync(
        MaxioSubscriptionClaim existingClaim,
        string userIdentity,
        string email,
        string productHandle,
        Guid correlationId,
        CancellationToken token,
        CancellationToken callerToken,
        int attempt)
    {
        var reference = existingClaim.Reference;
        var isStalePending = existingClaim.State == ClaimState.Pending
            && DateTimeOffset.UtcNow - existingClaim.UpdatedAt > StalePendingAge;

        if (existingClaim.State == ClaimState.Pending && !isStalePending)
        {
            for (var i = 0; i < PendingWaitAttempts; i++)
            {
                await Task.Delay(PendingWaitDelay, token);
                var fresh = await _context.MaxioSubscriptionClaims
                    .AsNoTracking()
                    .FirstOrDefaultAsync(c => c.Reference == reference, token);

                if (fresh is null)
                {
                    throw new SubscriptionBillingException(
                        409,
                        "A subscription request for this plan is already in progress.",
                        correlationId);
                }

                if (fresh.State == ClaimState.Completed)
                {
                    existingClaim = fresh;
                    break;
                }

                if (fresh.State == ClaimState.Unknown)
                {
                    existingClaim = fresh;
                    break;
                }
            }

            if (existingClaim.State == ClaimState.Pending)
            {
                throw new SubscriptionBillingException(
                    409,
                    "A subscription request for this plan is already in progress.",
                    correlationId);
            }
        }

        if (existingClaim.State == ClaimState.Completed && existingClaim.MaxioSubscriptionId is not null)
        {
            try
            {
                var found = await FindSubscriptionByReferenceAsync(reference, correlationId, token);
                if (found is not null)
                {
                    await CompleteSubscriptionClaimAsync(
                        reference,
                        found,
                        userIdentity,
                        existingClaim.CustomerReference,
                        existingClaim.ProductHandle,
                        correlationId);
                    _logger.LogInformation(
                        "Returning existing Maxio subscription {MaxioSubscriptionId} for reference {SubscriptionReference}. CorrelationId={CorrelationId}",
                        found.Id,
                        reference,
                        correlationId);
                    return new SubscribeOutcome
                    {
                        Subscription = MapSubscription(found),
                        Created = false
                    };
                }
            }
            catch (SubscriptionBillingException ex)
            {
                _logger.LogWarning(
                    ex,
                    "Could not refresh Maxio subscription {SubscriptionReference}; returning recorded snapshot. CorrelationId={CorrelationId}",
                    reference,
                    correlationId);
            }

            return new SubscribeOutcome
            {
                Subscription = MapSubscriptionSnapshot(existingClaim),
                Created = false
            };
        }

        var reconciled = await TryFindSubscriptionForReconcileAsync(reference, correlationId, token);
        if (reconciled is not null)
        {
            await CompleteSubscriptionClaimAsync(
                reference,
                reconciled,
                userIdentity,
                existingClaim.CustomerReference,
                existingClaim.ProductHandle,
                correlationId);
            return new SubscribeOutcome
            {
                Subscription = MapSubscription(reconciled),
                Created = false
            };
        }

        await ReleaseSubscriptionClaimAsync(reference);
        if (attempt < 1)
        {
            return await SubscribeCoreAsync(
                userIdentity,
                email,
                productHandle,
                correlationId,
                token,
                callerToken,
                attempt + 1);
        }

        throw new SubscriptionBillingException(
            503,
            "Subscription outcome could not be confirmed. Please retry.",
            correlationId);
    }

    private async Task<(List<SubscriptionPlanDto> Plans, bool IsTruncated)> ListPlansInternalAsync(
        Guid correlationId,
        CancellationToken token)
    {
        var plans = new List<SubscriptionPlanDto>();
        var truncated = false;
        var familyId = "handle:" + _settings.ProductFamilyHandle;

        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var response = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = familyId,
                    Page = page,
                    PerPage = PlanPageSize,
                    IncludeArchived = false
                },
                cancellationToken: token);

            var pageCount = response?.Count ?? 0;
            if (response is not null)
            {
                foreach (var item in response)
                {
                    var product = item?.Product;
                    if (product is null || string.IsNullOrWhiteSpace(product.Handle))
                    {
                        continue;
                    }

                    plans.Add(MapPlan(product));
                }
            }

            if (pageCount < PlanPageSize)
            {
                break;
            }

            if (page == MaxPlanPages)
            {
                truncated = true;
            }
        }

        if (truncated)
        {
            _logger.LogWarning(
                "Maxio product listing for family {ProductFamilyHandle} reached the page cap of {MaxPageCount} pages; results are partial. CorrelationId={CorrelationId}",
                _settings.ProductFamilyHandle,
                MaxPlanPages,
                correlationId);
        }

        return (plans, truncated);
    }

    private async Task<int?> TryReadCustomerIdByReferenceAsync(
        string reference,
        Guid correlationId,
        CancellationToken token)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: token);

            var id = response.Customer?.Id;
            if (id is null)
            {
                _logger.LogWarning(
                    "Maxio ReadCustomerByReference returned a customer without an id for reference {CustomerReference}. CorrelationId={CorrelationId}",
                    reference,
                    correlationId);
                throw new SubscriptionBillingException(502, "Billing provider is unavailable.", correlationId);
            }

            return id.Value;
        }
        catch (ApiException<RawError> ex)
        {
            if (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            throw MapApiFailure("ReadCustomerByReference", ex.StatusCode, ex.Error, correlationId);
        }
        catch (ApiException ex)
        {
            if (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            throw MapApiFailure("ReadCustomerByReference", ex.StatusCode, null, correlationId);
        }
    }

    private async Task<Subscription?> FindSubscriptionByReferenceAsync(
        string reference,
        Guid correlationId,
        CancellationToken token)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: token);
            return response.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            if (ex.Error.TryGetNoContent(out _) || ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            RawError? raw = ex.Error.TryGetRawError(out var rawError) ? rawError : null;
            throw MapApiFailure("FindSubscription", ex.StatusCode, raw, correlationId);
        }
        catch (ApiException<RawError> ex)
        {
            if (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            throw MapApiFailure("FindSubscription", ex.StatusCode, ex.Error, correlationId);
        }
        catch (ApiException ex)
        {
            if (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            throw MapApiFailure("FindSubscription", ex.StatusCode, null, correlationId);
        }
    }

    private async Task<Subscription?> TryFindSubscriptionForReconcileAsync(
        string reference,
        Guid correlationId,
        CancellationToken token)
    {
        try
        {
            return await FindSubscriptionByReferenceAsync(reference, correlationId, token);
        }
        catch (SubscriptionBillingException ex)
        {
            _logger.LogWarning(
                ex,
                "Re-reading Maxio subscription by reference {SubscriptionReference} failed. CorrelationId={CorrelationId}",
                reference,
                correlationId);
            return null;
        }
    }

    private async Task SettleUnknownSubscriptionClaimsAsync(
        string customerReference,
        Guid correlationId,
        CancellationToken token,
        CancellationToken callerToken)
    {
        var unknownClaims = await _context.MaxioSubscriptionClaims
            .AsNoTracking()
            .Where(c => c.CustomerReference == customerReference && c.State == ClaimState.Unknown)
            .ToListAsync(token);

        foreach (var claim in unknownClaims)
        {
            if (callerToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
                var found = await FindSubscriptionByReferenceAsync(claim.Reference, correlationId, token);
                if (found is not null)
                {
                    await CompleteSubscriptionClaimAsync(
                        claim.Reference,
                        found,
                        claim.UserIdentity,
                        claim.CustomerReference,
                        claim.ProductHandle,
                        correlationId);
                    _logger.LogInformation(
                        "Settled unknown Maxio subscription claim {SubscriptionReference} as {MaxioSubscriptionId}. CorrelationId={CorrelationId}",
                        claim.Reference,
                        found.Id,
                        correlationId);
                }
            }
            catch (Exception ex) when (ex is SubscriptionBillingException or SdkException or OperationCanceledException)
            {
                _logger.LogWarning(
                    ex,
                    "Could not settle unknown Maxio subscription claim {SubscriptionReference}. CorrelationId={CorrelationId}",
                    claim.Reference,
                    correlationId);
            }
        }
    }

    private async Task<MaxioCustomerClaim?> TryInsertCustomerClaimAsync(
        MaxioCustomerClaim claim,
        CancellationToken token)
    {
        _context.MaxioCustomerClaims.Add(claim);
        try
        {
            await _context.SaveChangesAsync(token);
            return null;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _context.Entry(claim).State = EntityState.Detached;
            var existing = await _context.MaxioCustomerClaims
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Reference == claim.Reference, token);
            if (existing is null)
            {
                throw;
            }

            return existing;
        }
    }

    private async Task<MaxioSubscriptionClaim?> TryInsertSubscriptionClaimAsync(
        MaxioSubscriptionClaim claim,
        CancellationToken token)
    {
        _context.MaxioSubscriptionClaims.Add(claim);
        try
        {
            await _context.SaveChangesAsync(token);
            return null;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _context.Entry(claim).State = EntityState.Detached;
            var existing = await _context.MaxioSubscriptionClaims
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Reference == claim.Reference, token);
            if (existing is null)
            {
                throw;
            }

            return existing;
        }
    }

    private async Task CompleteCustomerClaimAsync(string reference, int maxioCustomerId, string userIdentity)
    {
        try
        {
            var claim = await _context.MaxioCustomerClaims
                .FirstOrDefaultAsync(c => c.Reference == reference, CancellationToken.None);

            if (claim is null)
            {
                claim = new MaxioCustomerClaim
                {
                    Reference = reference,
                    UserIdentity = userIdentity,
                    CreatedAt = DateTimeOffset.UtcNow
                };
                _context.MaxioCustomerClaims.Add(claim);
            }

            claim.MaxioCustomerId = maxioCustomerId;
            claim.State = ClaimState.Completed;
            claim.UpdatedAt = DateTimeOffset.UtcNow;
            await _context.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Failed to persist completed customer claim {CustomerReference}. CorrelationId claim={MaxioCustomerId}",
                reference,
                maxioCustomerId);
        }
    }

    private async Task CompleteSubscriptionClaimAsync(
        string reference,
        Subscription subscription,
        string userIdentity,
        string customerReference,
        string productHandle,
        Guid correlationId)
    {
        try
        {
            var claim = await _context.MaxioSubscriptionClaims
                .FirstOrDefaultAsync(c => c.Reference == reference, CancellationToken.None);

            if (claim is null)
            {
                claim = new MaxioSubscriptionClaim
                {
                    Reference = reference,
                    UserIdentity = userIdentity,
                    CustomerReference = customerReference,
                    ProductHandle = productHandle,
                    CreatedAt = DateTimeOffset.UtcNow
                };
                _context.MaxioSubscriptionClaims.Add(claim);
            }

            claim.MaxioSubscriptionId = subscription.Id;
            claim.State = ClaimState.Completed;
            claim.LastKnownState = subscription.State?.ToString();
            claim.PriceInCents = subscription.ProductPriceInCents;
            claim.NextBillingDate = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt;
            claim.UpdatedAt = DateTimeOffset.UtcNow;
            await _context.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Failed to persist completed subscription claim {SubscriptionReference}. CorrelationId={CorrelationId}",
                reference,
                correlationId);
        }
    }

    private async Task MarkCustomerClaimUnknownAsync(string reference)
    {
        try
        {
            var claim = await _context.MaxioCustomerClaims
                .FirstOrDefaultAsync(c => c.Reference == reference, CancellationToken.None);
            if (claim is not null)
            {
                claim.State = ClaimState.Unknown;
                claim.UpdatedAt = DateTimeOffset.UtcNow;
                await _context.SaveChangesAsync(CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to mark customer claim {CustomerReference} as unknown.", reference);
        }
    }

    private async Task MarkSubscriptionClaimUnknownAsync(string reference)
    {
        try
        {
            var claim = await _context.MaxioSubscriptionClaims
                .FirstOrDefaultAsync(c => c.Reference == reference, CancellationToken.None);
            if (claim is not null)
            {
                claim.State = ClaimState.Unknown;
                claim.UpdatedAt = DateTimeOffset.UtcNow;
                await _context.SaveChangesAsync(CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to mark subscription claim {SubscriptionReference} as unknown.", reference);
        }
    }

    private async Task ReleaseCustomerClaimAsync(string reference)
    {
        try
        {
            var claim = await _context.MaxioCustomerClaims
                .FirstOrDefaultAsync(c => c.Reference == reference, CancellationToken.None);
            if (claim is not null)
            {
                _context.MaxioCustomerClaims.Remove(claim);
                await _context.SaveChangesAsync(CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to release customer claim {CustomerReference}.", reference);
        }
    }

    private async Task ReleaseSubscriptionClaimAsync(string reference)
    {
        try
        {
            var claim = await _context.MaxioSubscriptionClaims
                .FirstOrDefaultAsync(c => c.Reference == reference, CancellationToken.None);
            if (claim is not null)
            {
                _context.MaxioSubscriptionClaims.Remove(claim);
                await _context.SaveChangesAsync(CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to release subscription claim {SubscriptionReference}.", reference);
        }
    }

    private async Task<int> HandleCustomerWriteProviderFailureAsync(
        HttpStatusCode statusCode,
        RawError? rawError,
        string reference,
        string userIdentity,
        Guid correlationId,
        CancellationToken callerToken)
    {
        LogProviderFailure("CreateCustomer", statusCode, rawError?.ReadAsString(), correlationId);
        var code = (int)statusCode;

        if (code == 429)
        {
            await ReleaseCustomerClaimAsync(reference);
            throw new SubscriptionBillingException(503, "Billing provider is temporarily unavailable.", correlationId);
        }

        if (code is 401 or 403)
        {
            await ReleaseCustomerClaimAsync(reference);
            throw new SubscriptionBillingException(502, "Billing provider is unavailable.", correlationId);
        }

        if (code is >= 400 and < 500)
        {
            await ReleaseCustomerClaimAsync(reference);
            throw new SubscriptionBillingException(code, "Billing account could not be created.", correlationId);
        }

        return await SettleCustomerUnknownOutcomeAsync(reference, userIdentity, correlationId, callerToken);
    }

    private async Task<SubscribeOutcome> HandleSubscriptionWriteProviderFailureAsync(
        HttpStatusCode statusCode,
        RawError? rawError,
        string reference,
        string userIdentity,
        string customerReference,
        string productHandle,
        Guid correlationId,
        CancellationToken callerToken)
    {
        LogProviderFailure("CreateSubscription", statusCode, rawError?.ReadAsString(), correlationId);
        var code = (int)statusCode;

        if (code == 429)
        {
            await ReleaseSubscriptionClaimAsync(reference);
            throw new SubscriptionBillingException(503, "Billing provider is temporarily unavailable.", correlationId);
        }

        if (code is 401 or 403)
        {
            await ReleaseSubscriptionClaimAsync(reference);
            throw new SubscriptionBillingException(502, "Billing provider is unavailable.", correlationId);
        }

        if (code is >= 400 and < 500)
        {
            await ReleaseSubscriptionClaimAsync(reference);
            var mapped = code == 404 ? 422 : code;
            throw new SubscriptionBillingException(mapped, "Subscription request was rejected.", correlationId);
        }

        return await SettleSubscriptionUnknownOutcomeAsync(
            reference,
            userIdentity,
            customerReference,
            productHandle,
            correlationId,
            callerToken);
    }

    private async Task<int> SettleCustomerUnknownOutcomeAsync(
        string reference,
        string userIdentity,
        Guid correlationId,
        CancellationToken callerToken)
    {
        using var reconcileCts = CreateReconcileToken(callerToken);
        try
        {
            var found = await TryReadCustomerIdByReferenceAsync(reference, correlationId, reconcileCts.Token);
            if (found is int id)
            {
                await CompleteCustomerClaimAsync(reference, id, userIdentity);
                _logger.LogInformation(
                    "Settled unknown Maxio customer claim {CustomerReference} as {MaxioCustomerId}. CorrelationId={CorrelationId}",
                    reference,
                    id,
                    correlationId);
                return id;
            }
        }
        catch (Exception ex) when (ex is SubscriptionBillingException or SdkException or OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Re-reading Maxio customer by reference {CustomerReference} failed while settling an unknown outcome. CorrelationId={CorrelationId}",
                reference,
                correlationId);
        }

        await MarkCustomerClaimUnknownAsync(reference);
        throw new SubscriptionBillingException(
            503,
            "Billing account outcome could not be confirmed. Please retry.",
            correlationId);
    }

    private async Task<SubscribeOutcome> SettleSubscriptionUnknownOutcomeAsync(
        string reference,
        string userIdentity,
        string customerReference,
        string productHandle,
        Guid correlationId,
        CancellationToken callerToken)
    {
        using var reconcileCts = CreateReconcileToken(callerToken);
        try
        {
            var found = await FindSubscriptionByReferenceAsync(reference, correlationId, reconcileCts.Token);
            if (found is not null)
            {
                await CompleteSubscriptionClaimAsync(
                    reference,
                    found,
                    userIdentity,
                    customerReference,
                    productHandle,
                    correlationId);
                _logger.LogInformation(
                    "Settled unknown Maxio subscription claim {SubscriptionReference} as {MaxioSubscriptionId}. CorrelationId={CorrelationId}",
                    reference,
                    found.Id,
                    correlationId);
                return new SubscribeOutcome
                {
                    Subscription = MapSubscription(found),
                    Created = true
                };
            }
        }
        catch (Exception ex) when (ex is SubscriptionBillingException or SdkException or OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Re-reading Maxio subscription by reference {SubscriptionReference} failed while settling an unknown outcome. CorrelationId={CorrelationId}",
                reference,
                correlationId);
        }

        await MarkSubscriptionClaimUnknownAsync(reference);
        throw new SubscriptionBillingException(
            503,
            "Subscription outcome could not be confirmed. Please retry.",
            correlationId);
    }

    private SubscriptionBillingException MapListProductsFailure(
        ApiException<ListProductsForProductFamilyError> ex,
        Guid correlationId)
    {
        if (ex.Error.TryGetString(out var message))
        {
            LogProviderFailure("ListProductsForProductFamily", ex.StatusCode, message, correlationId);
        }
        else if (ex.Error.TryGetRawError(out var raw))
        {
            LogProviderFailure("ListProductsForProductFamily", ex.StatusCode, raw.ReadAsString(), correlationId);
        }
        else
        {
            LogProviderFailure("ListProductsForProductFamily", ex.StatusCode, null, correlationId);
        }

        var mapped = MapProviderStatus(ex.StatusCode);
        return new SubscriptionBillingException(
            mapped,
            mapped == 502 ? "Subscription catalog is unavailable." : "Billing request was rejected.",
            correlationId);
    }

    private SubscriptionBillingException MapApiFailure(
        string operation,
        HttpStatusCode statusCode,
        RawError? rawError,
        Guid correlationId)
    {
        LogProviderFailure(operation, statusCode, rawError?.ReadAsString(), correlationId);
        var mapped = MapProviderStatus(statusCode);
        var message = mapped switch
        {
            503 => "Billing provider is temporarily unavailable.",
            502 => "Billing provider is unavailable.",
            _ => "Billing request was rejected."
        };
        return new SubscriptionBillingException(mapped, message, correlationId);
    }

    private SubscriptionBillingException MapDeserializationFailure(
        string operation,
        ResponseDeserializationException ex,
        Guid correlationId)
    {
        if (IsSuccessStatus(ex.StatusCode))
        {
            _logger.LogError(
                ex,
                "Maxio {Operation} returned an unreadable success response. StatusCode={StatusCode} TargetType={TargetType}. CorrelationId={CorrelationId}",
                operation,
                (int)ex.StatusCode,
                ex.TargetType?.Name,
                correlationId);
            return new SubscriptionBillingException(502, "Billing provider returned an unreadable response.", correlationId);
        }

        LogProviderFailure(operation, ex.StatusCode, null, correlationId);
        var mapped = MapProviderStatus(ex.StatusCode);
        var message = mapped switch
        {
            503 => "Billing provider is temporarily unavailable.",
            502 => "Billing provider is unavailable.",
            _ => "Billing request was rejected."
        };
        return new SubscriptionBillingException(mapped, message, correlationId);
    }

    private SubscriptionBillingException MapTimeoutFailure(
        string operation,
        SdkTimeoutException ex,
        Guid correlationId)
    {
        LogTransportFailure(operation, ex, correlationId);
        return new SubscriptionBillingException(504, "The billing provider did not respond in time.", correlationId);
    }

    private SubscriptionBillingException MapConnectionFailure(
        string operation,
        SdkConnectionException ex,
        Guid correlationId)
    {
        LogTransportFailure(operation, ex, correlationId);
        return new SubscriptionBillingException(502, "Billing provider is unavailable.", correlationId);
    }

    private SubscriptionBillingException MapAuthFailure(
        string operation,
        AuthSchemeException ex,
        Guid correlationId)
    {
        _logger.LogError(
            ex,
            "Maxio {Operation} authentication scheme failed with {ExceptionType}. CorrelationId={CorrelationId}",
            operation,
            ex.GetType().Name,
            correlationId);
        return new SubscriptionBillingException(502, "Billing provider is unavailable.", correlationId);
    }

    private SubscriptionBillingException MapSdkFailure(
        string operation,
        SdkException ex,
        Guid correlationId)
    {
        LogSdkFailure(operation, ex, correlationId);
        return new SubscriptionBillingException(502, "Billing provider is unavailable.", correlationId);
    }

    private void LogProviderFailure(string operation, HttpStatusCode statusCode, string? providerMessage, Guid correlationId)
    {
        _logger.LogWarning(
            "Maxio {Operation} returned HTTP {StatusCode}. ProviderMessage={ProviderMessage}. CorrelationId={CorrelationId}",
            operation,
            (int)statusCode,
            Truncate(providerMessage),
            correlationId);
    }

    private void LogTransportFailure(string operation, SdkConnectionException ex, Guid correlationId)
    {
        _logger.LogError(
            ex,
            "Maxio {Operation} transport failure with {ExceptionType}. CorrelationId={CorrelationId}",
            operation,
            ex.GetType().Name,
            correlationId);
    }

    private void LogSdkFailure(string operation, SdkException ex, Guid correlationId)
    {
        _logger.LogError(
            ex,
            "Maxio {Operation} failed with {ExceptionType}. CorrelationId={CorrelationId}",
            operation,
            ex.GetType().Name,
            correlationId);
    }

    private static SubscriptionPlanDto MapPlan(Product product)
    {
        return new SubscriptionPlanDto
        {
            Handle = product.Handle ?? string.Empty,
            Name = product.Name ?? product.Handle ?? string.Empty,
            Description = product.Description,
            PriceInCents = product.PriceInCents,
            Price = product.PriceInCents.HasValue ? product.PriceInCents.Value / 100m : null,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit?.ToString(),
            DefaultPricePointId = product.DefaultProductPricePointId ?? product.ProductPricePointId,
            PricePointHandle = product.ProductPricePointHandle,
            RequireCreditCard = product.RequireCreditCard,
            IsArchived = product.ArchivedAt.HasValue
        };
    }

    private static SubscriptionSummaryDto MapSubscription(Subscription subscription)
    {
        var priceInCents = subscription.ProductPriceInCents;
        return new SubscriptionSummaryDto
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            PriceInCents = priceInCents,
            Price = priceInCents.HasValue ? priceInCents.Value / 100m : null,
            State = subscription.State?.ToString(),
            NextBillingDate = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
            ActivatedAt = subscription.ActivatedAt,
            ExpiresAt = subscription.ExpiresAt,
            CustomerId = subscription.Customer?.Id,
            ProductPricePointId = subscription.ProductPricePointId,
            PricePointType = subscription.ProductPricePointType?.ToString()
        };
    }

    private static SubscriptionSummaryDto MapSubscriptionSnapshot(MaxioSubscriptionClaim claim)
    {
        return new SubscriptionSummaryDto
        {
            Id = claim.MaxioSubscriptionId,
            Reference = claim.Reference,
            PlanHandle = claim.ProductHandle,
            PriceInCents = claim.PriceInCents,
            Price = claim.PriceInCents.HasValue ? claim.PriceInCents.Value / 100m : null,
            State = claim.LastKnownState,
            NextBillingDate = claim.NextBillingDate,
            CurrentPeriodEndsAt = claim.NextBillingDate
        };
    }

    private static IReadOnlyList<string> ExtractCustomerErrorMessages(CustomerErrorResponseModel model)
    {
        if (model.Errors is null)
        {
            return [];
        }

        return model.Errors.Match(
            onCustomerError: error => string.IsNullOrWhiteSpace(error.Customer) ? [] : [error.Customer],
            onListOfString: messages => messages,
            otherwise: _ => []);
    }

    private static (string FirstName, string LastName) DeriveCustomerName(string email, string userIdentity)
    {
        var source = !string.IsNullOrWhiteSpace(email) ? email : userIdentity;
        var atIndex = source.IndexOf('@');
        var localPart = atIndex > 0 ? source[..atIndex] : source;
        var tokens = localPart
            .Split(['.', '_', '-', '+'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var firstName = tokens.Length > 0 ? SanitizeNamePart(tokens[0]) : "eShop";
        var lastName = tokens.Length > 1 ? SanitizeNamePart(tokens[^1]) : "Customer";

        if (string.IsNullOrWhiteSpace(firstName))
        {
            firstName = "eShop";
        }

        if (string.IsNullOrWhiteSpace(lastName))
        {
            lastName = "Customer";
        }

        return (firstName, lastName);
    }

    private static string SanitizeNamePart(string value)
    {
        var trimmed = value.Trim();
        return trimmed.Length > 50 ? trimmed[..50] : trimmed;
    }

    private static string DeriveCustomerReference(string userIdentity)
    {
        return "eshop-customer-" + Hash(NormalizeIdentity(userIdentity));
    }

    private static string DeriveSubscriptionReference(string userIdentity, string productHandle)
    {
        return "eshop-subscription-" + Hash(NormalizeIdentity(userIdentity) + "\n" + productHandle.Trim().ToLowerInvariant());
    }

    private static string NormalizeIdentity(string identity)
    {
        return identity.Trim().ToLowerInvariant();
    }

    private static string Hash(string value)
    {
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    }

    private static CancellationTokenSource CreateBudgetToken(CancellationToken callerToken)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        cts.CancelAfter(RequestBudget);
        return cts;
    }

    private static CancellationTokenSource CreateReconcileToken(CancellationToken callerToken)
    {
        var cts = callerToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(callerToken)
            : new CancellationTokenSource();
        cts.CancelAfter(ReconcileBudget);
        return cts;
    }

    private static bool IsSuccessStatus(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        return code is >= 200 and < 300;
    }

    private static bool IsDefiniteCallerRejection(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        return code is >= 400 and < 500 and not (401 or 403 or 429);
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

        if (code is >= 400 and < 500)
        {
            return code;
        }

        return 502;
    }

    private static string? Truncate(string? value, int maxLength = 500)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        return value.Length <= maxLength ? value : value[..maxLength];
    }
}
