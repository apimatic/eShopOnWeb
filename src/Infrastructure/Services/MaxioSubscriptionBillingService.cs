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
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services;

public class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 10;
    private const string DefaultPlanHandlePreference = "eshop-pro";
    private const string DefaultCustomerLastName = "Shopper";
    private static readonly TimeSpan TotalCallBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SettlementBudget = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan InProgressWait = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan PendingStaleAfter = TimeSpan.FromMinutes(2);

    private readonly CatalogContext _db;
    private readonly MaxioAdvancedBillingClient _client;
    private readonly IOptions<MaxioSettings> _settings;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        CatalogContext db,
        MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _db = db;
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public async Task<SubscriptionPlanCatalog> GetPlansAsync(Guid correlationId, CancellationToken cancellationToken)
    {
        var plans = new List<SubscriptionPlan>();
        var seenHandles = new HashSet<string>(StringComparer.Ordinal);
        var truncated = false;
        using var budget = CreateBudget(cancellationToken);

        for (var page = 1; page <= MaxPages; page++)
        {
            IReadOnlyList<ProductResponse> pageItems;
            try
            {
                pageItems = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + (_settings.Value.ProductFamilyHandle ?? string.Empty),
                        Page = page,
                        PerPage = PageSize
                    },
                    cancellationToken: budget.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && budget.IsCancellationRequested)
            {
                truncated = true;
                _logger.LogWarning("Plan catalog read was truncated by the total time budget. CorrelationId={CorrelationId}", correlationId);
                break;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                throw MapListProductsError(ex, correlationId);
            }
            catch (SdkException ex)
            {
                throw MapReadException(ex, "reading subscription plans", correlationId);
            }

            if (pageItems is null)
            {
                break;
            }

            foreach (var item in pageItems)
            {
                var product = item?.Product;
                if (product is null || product.ArchivedAt is not null)
                {
                    continue;
                }

                var handle = product.Handle;
                if (string.IsNullOrWhiteSpace(handle) || !seenHandles.Add(handle))
                {
                    continue;
                }

                plans.Add(new SubscriptionPlan
                {
                    Handle = handle,
                    Name = product.Name ?? handle,
                    PriceInCents = product.PriceInCents ?? 0,
                    Interval = product.Interval,
                    IntervalUnit = product.IntervalUnit?.Value,
                    RequireCreditCard = product.RequireCreditCard
                });
            }

            if (pageItems.Count < PageSize)
            {
                break;
            }

            if (page == MaxPages)
            {
                truncated = true;
                _logger.LogWarning("Plan catalog read reached the page cap of {MaxPages} and was truncated. CorrelationId={CorrelationId}", MaxPages, correlationId);
            }
        }

        _logger.LogInformation("Loaded {PlanCount} subscription plans (truncated={Truncated}). CorrelationId={CorrelationId}", plans.Count, truncated, correlationId);
        return new SubscriptionPlanCatalog { Plans = plans, Truncated = truncated };
    }

    public async Task<SubscribeResult> SubscribeAsync(
        string userId,
        string userName,
        string? email,
        string? requestedPlanHandle,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        var targetPlan = await ResolveTargetPlanAsync(requestedPlanHandle, correlationId, cancellationToken);

        var existingClaim = await _db.MaxioSubscriptionSignups
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.UserId == userId, cancellationToken);
        if (existingClaim is not null)
        {
            var resolved = await HandleExistingSubscriptionAsync(existingClaim, targetPlan, requestedPlanHandle, correlationId, cancellationToken);
            if (resolved is not null)
            {
                return resolved;
            }
        }

        var customerId = await EnsureCustomerAsync(userId, userName, email, correlationId, cancellationToken);

        MaxioSubscriptionSignup? claimed = null;
        for (var attempt = 0; attempt < 2 && claimed is null; attempt++)
        {
            var now = DateTimeOffset.UtcNow;
            var newClaim = new MaxioSubscriptionSignup
            {
                UserId = userId,
                SubscriptionReference = BuildSubscriptionReference(userId),
                PlanHandle = targetPlan.Handle,
                PlanName = targetPlan.Name,
                PriceInCents = targetPlan.PriceInCents,
                Status = MaxioClaimStatus.Pending,
                CreatedAt = now,
                UpdatedAt = now
            };

            var conflict = await TryInsertSubscriptionClaimAsync(newClaim, cancellationToken);
            if (conflict is null)
            {
                claimed = newClaim;
                break;
            }

            var resolved = await HandleExistingSubscriptionAsync(conflict, targetPlan, requestedPlanHandle, correlationId, cancellationToken);
            if (resolved is not null)
            {
                return resolved;
            }
        }

        if (claimed is null)
        {
            throw new SubscriptionBillingException("A subscription request is already in progress. Please retry.", 409, SubscriptionBillingFailureKind.InProgress);
        }

        var reference = claimed.SubscriptionReference;
        using var budget = CreateBudget(cancellationToken);
        try
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = targetPlan.Handle,
                            CustomerId = customerId,
                            Reference = reference,
                            PaymentCollectionMethod = CollectionMethod.Remittance
                        }
                    }
                },
                requestOptions: new RequestOptions { MaxRetries = 0 },
                cancellationToken: budget.Token);

            var subscription = response?.Subscription;
            if (subscription is null)
            {
                var settled = await SettleOrThrowSubscriptionAsync(claimed, targetPlan, correlationId, cancellationToken);
                return settled;
            }

            var details = MapSubscription(subscription, targetPlan.Handle, targetPlan.Name, targetPlan.PriceInCents);
            await CompleteSubscriptionClaimAsync(userId, details);
            _logger.LogInformation(
                "Subscription created. SubscriptionId={SubscriptionId}, PlanHandle={PlanHandle}, State={State}. CorrelationId={CorrelationId}",
                details.Id,
                details.PlanHandle,
                details.State,
                correlationId);
            return new SubscribeResult { Subscription = details, AlreadySubscribed = false };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await MarkSubscriptionUnknownAsync(userId);
            throw;
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            return await SettleOrThrowSubscriptionAsync(claimed, targetPlan, correlationId, cancellationToken);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            return await HandleCreateSubscriptionApiErrorAsync(ex, claimed, targetPlan, correlationId, cancellationToken);
        }
        catch (ApiException<RawError> ex)
        {
            return await HandleWriteStatusAsync((int)ex.StatusCode, claimed, targetPlan, "creating a subscription", correlationId, cancellationToken, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            return await HandleCreateSubscriptionDeserializationAsync(ex, claimed, targetPlan, correlationId, cancellationToken);
        }
        catch (SdkTimeoutException ex)
        {
            LogTransportFailure(ex, "creating a subscription", correlationId);
            return await SettleOrThrowSubscriptionAsync(claimed, targetPlan, correlationId, cancellationToken);
        }
        catch (SdkConnectionException ex)
        {
            LogTransportFailure(ex, "creating a subscription", correlationId);
            return await SettleOrThrowSubscriptionAsync(claimed, targetPlan, correlationId, cancellationToken);
        }
        catch (AuthSchemeException ex)
        {
            LogAuthFailure(ex, correlationId);
            await ReleaseSubscriptionClaimAsync(userId);
            throw new SubscriptionBillingException("The billing service is not configured correctly.", 502, SubscriptionBillingFailureKind.ProviderUnavailable, null, ex);
        }
        catch (SdkException ex)
        {
            LogUnexpectedSdkFailure(ex, "creating a subscription", correlationId);
            return await SettleOrThrowSubscriptionAsync(claimed, targetPlan, correlationId, cancellationToken);
        }
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> GetMySubscriptionsAsync(
        string userId,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        var customerLink = await _db.MaxioCustomerLinks
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.UserId == userId, cancellationToken);

        if (customerLink is null || customerLink.Status != MaxioClaimStatus.Completed || !customerLink.MaxioCustomerId.HasValue)
        {
            return [];
        }

        using var budget = CreateBudget(cancellationToken);
        try
        {
            var responses = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest
                {
                    CustomerId = customerLink.MaxioCustomerId.Value
                },
                cancellationToken: budget.Token);

            var subscriptions = new List<SubscriptionDetails>();
            if (responses is not null)
            {
                foreach (var response in responses)
                {
                    var subscription = response?.Subscription;
                    if (subscription is null)
                    {
                        continue;
                    }

                    subscriptions.Add(MapSubscription(subscription));
                }
            }

            _logger.LogInformation("Loaded {SubscriptionCount} subscriptions for customer. CustomerId={CustomerId}. CorrelationId={CorrelationId}", subscriptions.Count, customerLink.MaxioCustomerId.Value, correlationId);
            return subscriptions;
        }
        catch (ApiException<RawError> ex) when (ex.Error.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogWarning("Maxio customer {CustomerId} was not found while listing subscriptions. CorrelationId={CorrelationId}", customerLink.MaxioCustomerId.Value, correlationId);
            return [];
        }
        catch (ApiException<RawError> ex)
        {
            throw MapReadStatus((int)ex.StatusCode, "listing subscriptions", correlationId, ex);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && budget.IsCancellationRequested)
        {
            throw new SubscriptionBillingException("The billing provider is temporarily unavailable. Please retry.", 503, SubscriptionBillingFailureKind.ProviderUnavailable);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SdkException ex)
        {
            throw MapReadException(ex, "listing subscriptions", correlationId);
        }
    }

    private async Task<SubscriptionPlan> ResolveTargetPlanAsync(string? requestedPlanHandle, Guid correlationId, CancellationToken cancellationToken)
    {
        var catalog = await GetPlansAsync(correlationId, cancellationToken);
        if (catalog.Truncated)
        {
            throw new SubscriptionBillingException("The subscription plan catalog is temporarily unavailable.", 503, SubscriptionBillingFailureKind.ProviderUnavailable);
        }

        if (catalog.Plans.Count == 0)
        {
            throw new SubscriptionBillingException("No subscription plans are configured for this product family.", 503, SubscriptionBillingFailureKind.ProviderUnavailable);
        }

        if (!string.IsNullOrWhiteSpace(requestedPlanHandle))
        {
            var requested = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, requestedPlanHandle, StringComparison.Ordinal));
            if (requested is null)
            {
                throw new SubscriptionBillingException($"The requested plan '{requestedPlanHandle}' is not available.", 400, SubscriptionBillingFailureKind.PlanNotAvailable);
            }

            return requested;
        }

        var defaultPlan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, DefaultPlanHandlePreference, StringComparison.Ordinal));
        if (defaultPlan is not null)
        {
            return defaultPlan;
        }

        if (catalog.Plans.Count == 1)
        {
            return catalog.Plans[0];
        }

        throw new SubscriptionBillingException("A planHandle is required. Choose one from GET /api/subscription-plans.", 400, SubscriptionBillingFailureKind.InvalidRequest);
    }

    private async Task<SubscribeResult?> HandleExistingSubscriptionAsync(
        MaxioSubscriptionSignup existing,
        SubscriptionPlan targetPlan,
        string? requestedPlanHandle,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        if (existing.Status == MaxioClaimStatus.Completed)
        {
            return BuildCompletedSubscriptionResult(existing, targetPlan, requestedPlanHandle);
        }

        if (existing.Status == MaxioClaimStatus.Pending)
        {
            var current = await WaitForSubscriptionClaimAsync(existing.UserId, InProgressWait, cancellationToken);
            if (current is null)
            {
                return null;
            }

            if (current.Status == MaxioClaimStatus.Completed)
            {
                return BuildCompletedSubscriptionResult(current, targetPlan, requestedPlanHandle);
            }

            if (current.Status == MaxioClaimStatus.Pending && current.UpdatedAt >= DateTimeOffset.UtcNow - PendingStaleAfter)
            {
                var lookup = await LookupSubscriptionAsync(current.SubscriptionReference, correlationId, cancellationToken);
                if (lookup.Status == LookupStatus.Found && lookup.Subscription is not null)
                {
                    var details = MapSubscription(lookup.Subscription, current.PlanHandle, current.PlanName, current.PriceInCents);
                    await CompleteSubscriptionClaimAsync(current.UserId, details);
                    var completed = await LoadSubscriptionClaimAsync(current.UserId, cancellationToken) ?? current;
                    return BuildCompletedSubscriptionResult(completed, targetPlan, requestedPlanHandle);
                }

                if (lookup.Status == LookupStatus.NotFound)
                {
                    throw new SubscriptionBillingException("A subscription request is already in progress. Please retry.", 409, SubscriptionBillingFailureKind.InProgress);
                }

                await MarkSubscriptionUnknownAsync(current.UserId);
                throw new SubscriptionBillingException("The billing provider could not confirm the subscription state.", 503, SubscriptionBillingFailureKind.OutcomeUnknown, null, lookup.Error);
            }

            existing = current;
        }

        var existingLookup = await LookupSubscriptionAsync(existing.SubscriptionReference, correlationId, cancellationToken);
        if (existingLookup.Status == LookupStatus.Found && existingLookup.Subscription is not null)
        {
            var details = MapSubscription(existingLookup.Subscription, existing.PlanHandle, existing.PlanName, existing.PriceInCents);
            await CompleteSubscriptionClaimAsync(existing.UserId, details);
            var completed = await LoadSubscriptionClaimAsync(existing.UserId, cancellationToken) ?? existing;
            return BuildCompletedSubscriptionResult(completed, targetPlan, requestedPlanHandle);
        }

        if (existingLookup.Status == LookupStatus.NotFound)
        {
            await ReleaseSubscriptionClaimAsync(existing.UserId);
            return null;
        }

        await MarkSubscriptionUnknownAsync(existing.UserId);
        throw new SubscriptionBillingException("The billing provider could not confirm the subscription state.", 503, SubscriptionBillingFailureKind.OutcomeUnknown, null, existingLookup.Error);
    }

    private static SubscribeResult BuildCompletedSubscriptionResult(
        MaxioSubscriptionSignup claim,
        SubscriptionPlan targetPlan,
        string? requestedPlanHandle)
    {
        if (!string.IsNullOrWhiteSpace(requestedPlanHandle) && !string.Equals(claim.PlanHandle, targetPlan.Handle, StringComparison.Ordinal))
        {
            throw new SubscriptionBillingException("You already have a subscription to a different plan.", 409, SubscriptionBillingFailureKind.Conflict);
        }

        return new SubscribeResult
        {
            Subscription = MapClaimToDetails(claim),
            AlreadySubscribed = true
        };
    }

    private async Task<SubscribeResult> SettleOrThrowSubscriptionAsync(
        MaxioSubscriptionSignup claim,
        SubscriptionPlan targetPlan,
        Guid correlationId,
        CancellationToken callerToken)
    {
        var settled = await SettleSubscriptionAsync(claim, targetPlan, correlationId, callerToken);
        if (settled is not null)
        {
            return settled;
        }

        throw new SubscriptionBillingException("The billing provider did not confirm the subscription. Please retry.", 503, SubscriptionBillingFailureKind.ProviderUnavailable);
    }

    private async Task<SubscribeResult?> SettleSubscriptionAsync(
        MaxioSubscriptionSignup claim,
        SubscriptionPlan targetPlan,
        Guid correlationId,
        CancellationToken callerToken)
    {
        SubscriptionLookupOutcome lookup;
        try
        {
            lookup = await LookupSubscriptionAsync(claim.SubscriptionReference, correlationId, callerToken);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            await MarkSubscriptionUnknownAsync(claim.UserId);
            throw;
        }

        if (lookup.Status == LookupStatus.Found && lookup.Subscription is not null)
        {
            var details = MapSubscription(lookup.Subscription, claim.PlanHandle, claim.PlanName, claim.PriceInCents);
            await CompleteSubscriptionClaimAsync(claim.UserId, details);
            _logger.LogWarning("Settled unknown subscription create outcome by reference lookup. SubscriptionId={SubscriptionId}. CorrelationId={CorrelationId}", details.Id, correlationId);
            return new SubscribeResult { Subscription = details, AlreadySubscribed = false };
        }

        if (lookup.Status == LookupStatus.NotFound)
        {
            await ReleaseSubscriptionClaimAsync(claim.UserId);
            _logger.LogWarning("Settled unknown subscription create outcome as not created. CorrelationId={CorrelationId}", correlationId);
            return null;
        }

        await MarkSubscriptionUnknownAsync(claim.UserId);
        _logger.LogWarning("Unable to settle unknown subscription create outcome. CorrelationId={CorrelationId}", correlationId);
        throw new SubscriptionBillingException("The billing provider could not confirm the subscription state.", 503, SubscriptionBillingFailureKind.OutcomeUnknown, null, lookup.Error);
    }

    private async Task<SubscribeResult> HandleCreateSubscriptionApiErrorAsync(
        ApiException<CreateSubscriptionError> ex,
        MaxioSubscriptionSignup claim,
        SubscriptionPlan targetPlan,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        var status = (int)ex.StatusCode;
        if (ex.Error.TryGetErrorListResponseModel(out var errorList))
        {
            var message = errorList.Errors.Count > 0
                ? string.Join(" ", errorList.Errors)
                : "The subscription request was rejected by the billing provider.";
            _logger.LogWarning("Maxio rejected subscription creation with {StatusCode}. CorrelationId={CorrelationId}", status, correlationId);
            await ReleaseSubscriptionClaimAsync(claim.UserId);
            throw new SubscriptionBillingException(message, 422, SubscriptionBillingFailureKind.ProviderRejected, status, ex);
        }

        return await HandleWriteStatusAsync(status, claim, targetPlan, "creating a subscription", correlationId, cancellationToken, ex);
    }

    private async Task<SubscribeResult> HandleWriteStatusAsync(
        int status,
        MaxioSubscriptionSignup claim,
        SubscriptionPlan targetPlan,
        string operation,
        Guid correlationId,
        CancellationToken cancellationToken,
        Exception ex)
    {
        _logger.LogWarning("Maxio returned {StatusCode} while {Operation}. CorrelationId={CorrelationId}", status, operation, correlationId);

        if (status is 401 or 403)
        {
            await ReleaseSubscriptionClaimAsync(claim.UserId);
            throw new SubscriptionBillingException("The billing service is not configured correctly.", 502, SubscriptionBillingFailureKind.ProviderUnavailable, status, ex);
        }

        if (status == 429)
        {
            await ReleaseSubscriptionClaimAsync(claim.UserId);
            throw new SubscriptionBillingException("The billing provider is temporarily unavailable. Please retry.", 503, SubscriptionBillingFailureKind.ProviderUnavailable, status, ex);
        }

        if (status is >= 400 and < 500)
        {
            await ReleaseSubscriptionClaimAsync(claim.UserId);
            throw new SubscriptionBillingException("The subscription request was rejected by the billing provider.", 422, SubscriptionBillingFailureKind.ProviderRejected, status, ex);
        }

        return await SettleOrThrowSubscriptionAsync(claim, targetPlan, correlationId, cancellationToken);
    }

    private async Task<SubscribeResult> HandleCreateSubscriptionDeserializationAsync(
        ResponseDeserializationException ex,
        MaxioSubscriptionSignup claim,
        SubscriptionPlan targetPlan,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        var status = (int)ex.StatusCode;
        LogProviderFailure("creating a subscription", status, correlationId, ex);

        if (status is >= 200 and < 300)
        {
            return await SettleOrThrowSubscriptionAsync(claim, targetPlan, correlationId, cancellationToken);
        }

        if (status is 401 or 403)
        {
            await ReleaseSubscriptionClaimAsync(claim.UserId);
            throw new SubscriptionBillingException("The billing service is not configured correctly.", 502, SubscriptionBillingFailureKind.ProviderUnavailable, status, ex);
        }

        if (status == 429)
        {
            await ReleaseSubscriptionClaimAsync(claim.UserId);
            throw new SubscriptionBillingException("The billing provider is temporarily unavailable. Please retry.", 503, SubscriptionBillingFailureKind.ProviderUnavailable, status, ex);
        }

        if (status is >= 400 and < 500)
        {
            await ReleaseSubscriptionClaimAsync(claim.UserId);
            throw new SubscriptionBillingException("The subscription request was rejected by the billing provider.", 422, SubscriptionBillingFailureKind.ProviderRejected, status, ex);
        }

        return await SettleOrThrowSubscriptionAsync(claim, targetPlan, correlationId, cancellationToken);
    }

    private async Task<int> EnsureCustomerAsync(
        string userId,
        string userName,
        string? email,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        var reference = BuildCustomerReference(userId);
        var existing = await _db.MaxioCustomerLinks
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.UserId == userId, cancellationToken);
        if (existing is not null)
        {
            var resolved = await ResolveExistingCustomerAsync(existing, correlationId, cancellationToken);
            if (resolved.HasValue)
            {
                return resolved.Value;
            }
        }

        MaxioCustomerLink? claimed = null;
        for (var attempt = 0; attempt < 2 && claimed is null; attempt++)
        {
            var now = DateTimeOffset.UtcNow;
            var newClaim = new MaxioCustomerLink
            {
                UserId = userId,
                CustomerReference = reference,
                Status = MaxioClaimStatus.Pending,
                CreatedAt = now,
                UpdatedAt = now
            };

            var conflict = await TryInsertCustomerClaimAsync(newClaim, cancellationToken);
            if (conflict is null)
            {
                claimed = newClaim;
                break;
            }

            var resolved = await ResolveExistingCustomerAsync(conflict, correlationId, cancellationToken);
            if (resolved.HasValue)
            {
                return resolved.Value;
            }
        }

        if (claimed is null)
        {
            throw new SubscriptionBillingException("Customer setup is already in progress. Please retry.", 409, SubscriptionBillingFailureKind.InProgress);
        }

        using var budget = CreateBudget(cancellationToken);
        try
        {
            var response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = BuildFirstName(userName),
                            LastName = DefaultCustomerLastName,
                            Email = BuildEmail(userName, email),
                            Reference = reference
                        }
                    }
                },
                requestOptions: new RequestOptions { MaxRetries = 0 },
                cancellationToken: budget.Token);

            var customerId = response?.Customer?.Id;
            if (!customerId.HasValue)
            {
                var settled = await SettleOrThrowCustomerAsync(claimed, correlationId, cancellationToken);
                return settled;
            }

            await CompleteCustomerClaimAsync(userId, customerId.Value);
            _logger.LogInformation("Maxio customer resolved. CustomerId={CustomerId}. CorrelationId={CorrelationId}", customerId.Value, correlationId);
            return customerId.Value;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await MarkCustomerUnknownAsync(userId);
            throw;
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            return await SettleOrThrowCustomerAsync(claimed, correlationId, cancellationToken);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            return await HandleCreateCustomerApiErrorAsync(ex, claimed, reference, correlationId, cancellationToken);
        }
        catch (ApiException<RawError> ex)
        {
            return await HandleCreateCustomerStatusAsync((int)ex.StatusCode, claimed, reference, null, correlationId, cancellationToken, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            LogProviderFailure("creating a customer", status, correlationId, ex);

            if (status is >= 200 and < 300)
            {
                return await SettleOrThrowCustomerAsync(claimed, correlationId, cancellationToken);
            }

            if (status is 401 or 403)
            {
                await ReleaseCustomerClaimAsync(claimed.UserId);
                throw new SubscriptionBillingException("The billing service is not configured correctly.", 502, SubscriptionBillingFailureKind.ProviderUnavailable, status, ex);
            }

            if (status == 429)
            {
                await ReleaseCustomerClaimAsync(claimed.UserId);
                throw new SubscriptionBillingException("The billing provider is temporarily unavailable. Please retry.", 503, SubscriptionBillingFailureKind.ProviderUnavailable, status, ex);
            }

            if (status is >= 400 and < 500)
            {
                return await ReconcileOrRejectCustomerAsync(claimed, reference, status, null, correlationId, cancellationToken, ex);
            }

            return await SettleOrThrowCustomerAsync(claimed, correlationId, cancellationToken);
        }
        catch (SdkTimeoutException ex)
        {
            LogTransportFailure(ex, "creating a customer", correlationId);
            return await SettleOrThrowCustomerAsync(claimed, correlationId, cancellationToken);
        }
        catch (SdkConnectionException ex)
        {
            LogTransportFailure(ex, "creating a customer", correlationId);
            return await SettleOrThrowCustomerAsync(claimed, correlationId, cancellationToken);
        }
        catch (AuthSchemeException ex)
        {
            LogAuthFailure(ex, correlationId);
            await ReleaseCustomerClaimAsync(userId);
            throw new SubscriptionBillingException("The billing service is not configured correctly.", 502, SubscriptionBillingFailureKind.ProviderUnavailable, null, ex);
        }
        catch (SdkException ex)
        {
            LogUnexpectedSdkFailure(ex, "creating a customer", correlationId);
            return await SettleOrThrowCustomerAsync(claimed, correlationId, cancellationToken);
        }
    }

    private async Task<int?> ResolveExistingCustomerAsync(
        MaxioCustomerLink link,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        if (link.Status == MaxioClaimStatus.Completed)
        {
            if (link.MaxioCustomerId.HasValue)
            {
                return link.MaxioCustomerId.Value;
            }

            throw new SubscriptionBillingException("The billing provider could not confirm the customer state.", 503, SubscriptionBillingFailureKind.OutcomeUnknown);
        }

        if (link.Status == MaxioClaimStatus.Pending)
        {
            var current = await WaitForCustomerClaimAsync(link.UserId, InProgressWait, cancellationToken);
            if (current is null)
            {
                return null;
            }

            if (current.Status == MaxioClaimStatus.Completed && current.MaxioCustomerId.HasValue)
            {
                return current.MaxioCustomerId.Value;
            }

            if (current.Status == MaxioClaimStatus.Pending && current.UpdatedAt >= DateTimeOffset.UtcNow - PendingStaleAfter)
            {
                var quickLookup = await LookupCustomerAsync(current.CustomerReference, correlationId, cancellationToken);
                if (quickLookup.Status == LookupStatus.Found && quickLookup.CustomerId.HasValue)
                {
                    await CompleteCustomerClaimAsync(current.UserId, quickLookup.CustomerId.Value);
                    return quickLookup.CustomerId.Value;
                }

                if (quickLookup.Status == LookupStatus.NotFound)
                {
                    throw new SubscriptionBillingException("Customer setup is already in progress. Please retry.", 409, SubscriptionBillingFailureKind.InProgress);
                }

                await MarkCustomerUnknownAsync(current.UserId);
                throw new SubscriptionBillingException("The billing provider could not confirm the customer state.", 503, SubscriptionBillingFailureKind.OutcomeUnknown, null, quickLookup.Error);
            }

            link = current;
        }

        var lookup = await LookupCustomerAsync(link.CustomerReference, correlationId, cancellationToken);
        if (lookup.Status == LookupStatus.Found && lookup.CustomerId.HasValue)
        {
            await CompleteCustomerClaimAsync(link.UserId, lookup.CustomerId.Value);
            return lookup.CustomerId.Value;
        }

        if (lookup.Status == LookupStatus.NotFound)
        {
            await ReleaseCustomerClaimAsync(link.UserId);
            return null;
        }

        await MarkCustomerUnknownAsync(link.UserId);
        throw new SubscriptionBillingException("The billing provider could not confirm the customer state.", 503, SubscriptionBillingFailureKind.OutcomeUnknown, null, lookup.Error);
    }

    private async Task<int> SettleOrThrowCustomerAsync(MaxioCustomerLink claim, Guid correlationId, CancellationToken callerToken)
    {
        var settled = await SettleCustomerAsync(claim, correlationId, callerToken);
        if (settled.HasValue)
        {
            return settled.Value;
        }

        throw new SubscriptionBillingException("The billing provider did not confirm the customer. Please retry.", 503, SubscriptionBillingFailureKind.ProviderUnavailable);
    }

    private async Task<int?> SettleCustomerAsync(MaxioCustomerLink claim, Guid correlationId, CancellationToken callerToken)
    {
        CustomerLookupOutcome lookup;
        try
        {
            lookup = await LookupCustomerAsync(claim.CustomerReference, correlationId, callerToken);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            await MarkCustomerUnknownAsync(claim.UserId);
            throw;
        }

        if (lookup.Status == LookupStatus.Found && lookup.CustomerId.HasValue)
        {
            await CompleteCustomerClaimAsync(claim.UserId, lookup.CustomerId.Value);
            _logger.LogWarning("Settled unknown customer create outcome by reference lookup. CustomerId={CustomerId}. CorrelationId={CorrelationId}", lookup.CustomerId.Value, correlationId);
            return lookup.CustomerId.Value;
        }

        if (lookup.Status == LookupStatus.NotFound)
        {
            await ReleaseCustomerClaimAsync(claim.UserId);
            _logger.LogWarning("Settled unknown customer create outcome as not created. CorrelationId={CorrelationId}", correlationId);
            return null;
        }

        await MarkCustomerUnknownAsync(claim.UserId);
        _logger.LogWarning("Unable to settle unknown customer create outcome. CorrelationId={CorrelationId}", correlationId);
        throw new SubscriptionBillingException("The billing provider could not confirm the customer state.", 503, SubscriptionBillingFailureKind.OutcomeUnknown, null, lookup.Error);
    }

    private async Task<int> HandleCreateCustomerApiErrorAsync(
        ApiException<CreateCustomerError> ex,
        MaxioCustomerLink claim,
        string reference,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        var status = (int)ex.StatusCode;
        if (ex.Error.TryGetCustomerErrorResponseModel(out var model))
        {
            var message = DescribeCustomerError(model);
            _logger.LogWarning("Maxio rejected customer creation with {StatusCode}. CorrelationId={CorrelationId}", status, correlationId);
            return await ReconcileOrRejectCustomerAsync(claim, reference, status, message, correlationId, cancellationToken, ex);
        }

        return await HandleCreateCustomerStatusAsync(status, claim, reference, null, correlationId, cancellationToken, ex);
    }

    private async Task<int> HandleCreateCustomerStatusAsync(
        int status,
        MaxioCustomerLink claim,
        string reference,
        string? providerMessage,
        Guid correlationId,
        CancellationToken cancellationToken,
        Exception ex)
    {
        _logger.LogWarning("Maxio returned {StatusCode} while creating a customer. CorrelationId={CorrelationId}", status, correlationId);

        if (status is 401 or 403)
        {
            await ReleaseCustomerClaimAsync(claim.UserId);
            throw new SubscriptionBillingException("The billing service is not configured correctly.", 502, SubscriptionBillingFailureKind.ProviderUnavailable, status, ex);
        }

        if (status == 429)
        {
            await ReleaseCustomerClaimAsync(claim.UserId);
            throw new SubscriptionBillingException("The billing provider is temporarily unavailable. Please retry.", 503, SubscriptionBillingFailureKind.ProviderUnavailable, status, ex);
        }

        if (status is >= 400 and < 500)
        {
            return await ReconcileOrRejectCustomerAsync(claim, reference, status, providerMessage, correlationId, cancellationToken, ex);
        }

        return await SettleOrThrowCustomerAsync(claim, correlationId, cancellationToken);
    }

    private async Task<int> ReconcileOrRejectCustomerAsync(
        MaxioCustomerLink claim,
        string reference,
        int status,
        string? providerMessage,
        Guid correlationId,
        CancellationToken cancellationToken,
        Exception ex)
    {
        var lookup = await LookupCustomerAsync(reference, correlationId, cancellationToken);
        if (lookup.Status == LookupStatus.Found && lookup.CustomerId.HasValue)
        {
            await CompleteCustomerClaimAsync(claim.UserId, lookup.CustomerId.Value);
            return lookup.CustomerId.Value;
        }

        await ReleaseCustomerClaimAsync(claim.UserId);
        var message = string.IsNullOrWhiteSpace(providerMessage)
            ? "The customer request was rejected by the billing provider."
            : providerMessage;
        throw new SubscriptionBillingException(message, 422, SubscriptionBillingFailureKind.ProviderRejected, status, ex);
    }

    private async Task<CustomerLookupOutcome> LookupCustomerAsync(string reference, Guid correlationId, CancellationToken callerToken)
    {
        using var budget = CreateBudget(callerToken, SettlementBudget);
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                requestOptions: new RequestOptions { MaxRetries = 0 },
                cancellationToken: budget.Token);

            var customerId = response?.Customer?.Id;
            if (customerId.HasValue)
            {
                return new CustomerLookupOutcome(LookupStatus.Found, customerId.Value, null);
            }

            return new CustomerLookupOutcome(LookupStatus.Failed, null, new InvalidOperationException("Customer lookup returned no id."));
        }
        catch (ApiException<RawError> ex) when (ex.Error.StatusCode == HttpStatusCode.NotFound)
        {
            return new CustomerLookupOutcome(LookupStatus.NotFound, null, null);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            _logger.LogWarning("Customer reference lookup failed. CorrelationId={CorrelationId}", correlationId);
            return new CustomerLookupOutcome(LookupStatus.Failed, null, ex);
        }
    }

    private async Task<SubscriptionLookupOutcome> LookupSubscriptionAsync(string reference, Guid correlationId, CancellationToken callerToken)
    {
        using var budget = CreateBudget(callerToken, SettlementBudget);
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                requestOptions: new RequestOptions { MaxRetries = 0 },
                cancellationToken: budget.Token);

            var subscription = response?.Subscription;
            if (subscription is not null)
            {
                return new SubscriptionLookupOutcome(LookupStatus.Found, subscription, null);
            }

            return new SubscriptionLookupOutcome(LookupStatus.Failed, null, new InvalidOperationException("Subscription lookup returned no subscription."));
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
        {
            return new SubscriptionLookupOutcome(LookupStatus.NotFound, null, null);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            _logger.LogWarning("Subscription reference lookup failed. CorrelationId={CorrelationId}", correlationId);
            return new SubscriptionLookupOutcome(LookupStatus.Failed, null, ex);
        }
    }

    private async Task<MaxioCustomerLink?> TryInsertCustomerClaimAsync(MaxioCustomerLink claim, CancellationToken cancellationToken)
    {
        _db.MaxioCustomerLinks.Add(claim);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return null;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            var existing = await _db.MaxioCustomerLinks
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.UserId == claim.UserId, cancellationToken);
            if (existing is not null)
            {
                return existing;
            }

            throw;
        }
    }

    private async Task<MaxioSubscriptionSignup?> TryInsertSubscriptionClaimAsync(MaxioSubscriptionSignup claim, CancellationToken cancellationToken)
    {
        _db.MaxioSubscriptionSignups.Add(claim);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return null;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            var existing = await _db.MaxioSubscriptionSignups
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.UserId == claim.UserId, cancellationToken);
            if (existing is not null)
            {
                return existing;
            }

            throw;
        }
    }

    private async Task CompleteCustomerClaimAsync(string userId, int customerId)
    {
        var row = await _db.MaxioCustomerLinks.FirstOrDefaultAsync(x => x.UserId == userId, CancellationToken.None);
        if (row is null)
        {
            row = new MaxioCustomerLink
            {
                UserId = userId,
                CustomerReference = BuildCustomerReference(userId),
                CreatedAt = DateTimeOffset.UtcNow
            };
            _db.MaxioCustomerLinks.Add(row);
        }

        row.MaxioCustomerId = customerId;
        row.Status = MaxioClaimStatus.Completed;
        row.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task MarkCustomerUnknownAsync(string userId)
    {
        var row = await _db.MaxioCustomerLinks.FirstOrDefaultAsync(x => x.UserId == userId, CancellationToken.None);
        if (row is null)
        {
            return;
        }

        row.Status = MaxioClaimStatus.Unknown;
        row.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseCustomerClaimAsync(string userId)
    {
        var row = await _db.MaxioCustomerLinks.FirstOrDefaultAsync(x => x.UserId == userId, CancellationToken.None);
        if (row is null)
        {
            return;
        }

        _db.MaxioCustomerLinks.Remove(row);
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
        }
    }

    private async Task CompleteSubscriptionClaimAsync(string userId, SubscriptionDetails details)
    {
        var row = await _db.MaxioSubscriptionSignups.FirstOrDefaultAsync(x => x.UserId == userId, CancellationToken.None);
        if (row is null)
        {
            row = new MaxioSubscriptionSignup
            {
                UserId = userId,
                SubscriptionReference = BuildSubscriptionReference(userId),
                PlanHandle = details.PlanHandle,
                PlanName = details.PlanName,
                CreatedAt = DateTimeOffset.UtcNow
            };
            _db.MaxioSubscriptionSignups.Add(row);
        }

        row.MaxioSubscriptionId = details.Id;
        row.PlanHandle = details.PlanHandle;
        row.PlanName = details.PlanName;
        row.PriceInCents = details.PriceInCents;
        row.State = details.State;
        row.NextBillingAt = details.NextBillingAt;
        row.Status = MaxioClaimStatus.Completed;
        row.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task MarkSubscriptionUnknownAsync(string userId)
    {
        var row = await _db.MaxioSubscriptionSignups.FirstOrDefaultAsync(x => x.UserId == userId, CancellationToken.None);
        if (row is null)
        {
            return;
        }

        row.Status = MaxioClaimStatus.Unknown;
        row.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseSubscriptionClaimAsync(string userId)
    {
        var row = await _db.MaxioSubscriptionSignups.FirstOrDefaultAsync(x => x.UserId == userId, CancellationToken.None);
        if (row is null)
        {
            return;
        }

        _db.MaxioSubscriptionSignups.Remove(row);
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
        }
    }

    private async Task<MaxioCustomerLink?> WaitForCustomerClaimAsync(string userId, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var current = await _db.MaxioCustomerLinks
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.UserId == userId, cancellationToken);
            if (current is null || current.Status != MaxioClaimStatus.Pending)
            {
                return current;
            }

            await Task.Delay(100, cancellationToken);
        }

        return await _db.MaxioCustomerLinks
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.UserId == userId, cancellationToken);
    }

    private async Task<MaxioSubscriptionSignup?> WaitForSubscriptionClaimAsync(string userId, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var current = await _db.MaxioSubscriptionSignups
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.UserId == userId, cancellationToken);
            if (current is null || current.Status != MaxioClaimStatus.Pending)
            {
                return current;
            }

            await Task.Delay(100, cancellationToken);
        }

        return await _db.MaxioSubscriptionSignups
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.UserId == userId, cancellationToken);
    }

    private async Task<MaxioSubscriptionSignup?> LoadSubscriptionClaimAsync(string userId, CancellationToken cancellationToken)
    {
        return await _db.MaxioSubscriptionSignups
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.UserId == userId, cancellationToken);
    }

    private SubscriptionBillingException MapListProductsError(ApiException<ListProductsForProductFamilyError> ex, Guid correlationId)
    {
        var status = (int)ex.StatusCode;
        if (ex.Error.TryGetString(out _))
        {
            _logger.LogError("Maxio rejected the product family lookup with {StatusCode}. CorrelationId={CorrelationId}", status, correlationId);
            return new SubscriptionBillingException("The subscription plan catalog is unavailable.", 502, SubscriptionBillingFailureKind.ProviderUnavailable, status, ex);
        }

        return MapReadStatus(status, "reading subscription plans", correlationId, ex);
    }

    private SubscriptionBillingException MapReadStatus(int status, string operation, Guid correlationId, Exception ex)
    {
        _logger.LogError("Maxio returned {StatusCode} while {Operation}. CorrelationId={CorrelationId}", status, operation, correlationId);

        if (status is 401 or 403)
        {
            return new SubscriptionBillingException("The billing service is not configured correctly.", 502, SubscriptionBillingFailureKind.ProviderUnavailable, status, ex);
        }

        if (status == 429)
        {
            return new SubscriptionBillingException("The billing provider is temporarily unavailable. Please retry.", 503, SubscriptionBillingFailureKind.ProviderUnavailable, status, ex);
        }

        return new SubscriptionBillingException("The billing provider is unavailable.", 502, SubscriptionBillingFailureKind.ProviderUnavailable, status, ex);
    }

    private SubscriptionBillingException MapReadException(SdkException ex, string operation, Guid correlationId)
    {
        if (ex is ApiException apiException)
        {
            return MapReadStatus((int)apiException.StatusCode, operation, correlationId, ex);
        }

        if (ex is AuthSchemeException authException)
        {
            LogAuthFailure(authException, correlationId);
            return new SubscriptionBillingException("The billing service is not configured correctly.", 502, SubscriptionBillingFailureKind.ProviderUnavailable, null, ex);
        }

        LogTransportFailure(ex, operation, correlationId);
        return new SubscriptionBillingException("The billing provider is unavailable.", 502, SubscriptionBillingFailureKind.ProviderUnavailable, null, ex);
    }

    private void LogProviderFailure(string operation, int status, Guid correlationId, Exception ex)
    {
        _logger.LogError("Maxio returned {StatusCode} while {Operation}. CorrelationId={CorrelationId}", status, operation, correlationId);
    }

    private void LogTransportFailure(SdkException ex, string operation, Guid correlationId)
    {
        var status = ex is ApiException apiException ? (int?)apiException.StatusCode : null;
        _logger.LogWarning("Maxio transport failure while {Operation}. StatusCode={StatusCode}, Method={Method}. CorrelationId={CorrelationId}", operation, status, ex.Method, correlationId);
    }

    private void LogAuthFailure(AuthSchemeException ex, Guid correlationId)
    {
        _logger.LogError("Maxio authentication failure: {Message}. CorrelationId={CorrelationId}", ex.Message, correlationId);
    }

    private void LogUnexpectedSdkFailure(SdkException ex, string operation, Guid correlationId)
    {
        _logger.LogWarning("Maxio SDK failure while {Operation}. Method={Method}, Message={Message}. CorrelationId={CorrelationId}", operation, ex.Method, ex.Message, correlationId);
    }

    private static SubscriptionDetails MapSubscription(
        Subscription subscription,
        string? fallbackHandle = null,
        string? fallbackName = null,
        long? fallbackPriceInCents = null)
    {
        var handle = subscription.Product?.Handle ?? fallbackHandle ?? string.Empty;
        var name = subscription.Product?.Name ?? fallbackName ?? handle;
        return new SubscriptionDetails
        {
            Id = subscription.Id,
            PlanHandle = handle,
            PlanName = name,
            PriceInCents = subscription.ProductPriceInCents ?? fallbackPriceInCents,
            State = subscription.State?.Value,
            NextBillingAt = subscription.NextAssessmentAt
        };
    }

    private static SubscriptionDetails MapClaimToDetails(MaxioSubscriptionSignup claim)
    {
        return new SubscriptionDetails
        {
            Id = claim.MaxioSubscriptionId,
            PlanHandle = claim.PlanHandle,
            PlanName = claim.PlanName,
            PriceInCents = claim.PriceInCents,
            State = claim.State,
            NextBillingAt = claim.NextBillingAt
        };
    }

    private static string DescribeCustomerError(CustomerErrorResponseModel? model)
    {
        if (model?.Errors is null)
        {
            return "The customer request was rejected by the billing provider.";
        }

        return model.Errors.Match(
            onCustomerError: error => string.IsNullOrWhiteSpace(error.Customer)
                ? "The customer request was rejected by the billing provider."
                : error.Customer!,
            onListOfString: errors => errors.Count > 0
                ? string.Join(" ", errors)
                : "The customer request was rejected by the billing provider.",
            otherwise: _ => "The customer request was rejected by the billing provider.");
    }

    private static CancellationTokenSource CreateBudget(CancellationToken callerToken, TimeSpan? budget = null)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        cts.CancelAfter(budget ?? TotalCallBudget);
        return cts;
    }

    private static string BuildCustomerReference(string userId) => $"eshop-user:{userId}";

    private static string BuildSubscriptionReference(string userId) => $"eshop-sub:{userId}";

    private static string BuildFirstName(string userName)
    {
        var name = userName?.Trim() ?? string.Empty;
        var at = name.IndexOf('@');
        if (at > 0)
        {
            name = name[..at];
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            name = "Shopper";
        }

        return name.Length > 50 ? name[..50] : name;
    }

    private static string BuildEmail(string userName, string? email)
    {
        var candidate = !string.IsNullOrWhiteSpace(email)
            ? email!.Trim()
            : userName?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(candidate))
        {
            candidate = "shopper@eshop.local";
        }

        if (!candidate.Contains('@'))
        {
            candidate += "@eshop.local";
        }

        return candidate;
    }

    private enum LookupStatus
    {
        Found = 0,
        NotFound = 1,
        Failed = 2
    }

    private sealed record CustomerLookupOutcome(LookupStatus Status, int? CustomerId, Exception? Error);

    private sealed record SubscriptionLookupOutcome(LookupStatus Status, Subscription? Subscription, Exception? Error);
}
