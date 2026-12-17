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
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Configuration;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Services;

public sealed class SubscriptionBillingService : ISubscriptionBillingService
{
    private const int TotalBudgetSeconds = 30;
    private const int ReconcileBudgetSeconds = 10;
    private const int MaxPages = 10;
    private const int PageSize = 200;
    private const string CustomerClaimKind = "customer";
    private const string SubscriptionClaimKind = "subscription";

    private static readonly TimeSpan PendingClaimStaleAfter = TimeSpan.FromMinutes(2);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _dbContext;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        CatalogContext dbContext,
        MaxioSettings settings,
        ILogger<SubscriptionBillingService> logger)
    {
        _client = client;
        _dbContext = dbContext;
        _settings = settings;
        _logger = logger;
    }

    public async Task<SubscriptionPlanListResult> GetAvailablePlansAsync(
        string userName,
        Guid correlationId,
        CancellationToken cancellationToken = default)
    {
        EnsureUserName(userName);

        using var budget = CreateBudget(cancellationToken);
        try
        {
            return await LoadPlansAsync(correlationId, budget.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing provider did not respond in time.");
        }
        catch (BillingException)
        {
            throw;
        }
        catch (SdkException ex)
        {
            LogUnexpectedSdkFailure("GetAvailablePlans", correlationId, ex);
            throw new BillingException(502, "The billing provider is unavailable.", ex);
        }
    }

    public async Task<SubscribeResult> SubscribeAsync(
        string userName,
        string planHandle,
        Guid correlationId,
        CancellationToken cancellationToken = default)
    {
        EnsureUserName(userName);
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingException(400, "A plan handle is required.");
        }

        using var budget = CreateBudget(cancellationToken);
        var ct = budget.Token;

        try
        {
            var catalog = await LoadPlansAsync(correlationId, ct);
            var requestedHandle = planHandle.Trim();
            var plan = catalog.Plans.FirstOrDefault(p =>
                string.Equals(p.PlanHandle, requestedHandle, StringComparison.OrdinalIgnoreCase));

            if (plan is null)
            {
                throw new BillingException(400, "The requested subscription plan is not available.");
            }

            var userReference = MaxioReferenceGenerator.BuildUserReference(userName);
            var customerId = await EnsureCustomerAsync(userName, userReference, correlationId, ct, cancellationToken);
            var subscriptionReference = MaxioReferenceGenerator.BuildSubscriptionReference(userReference, plan.PlanHandle);

            return await EnsureSubscriptionAsync(
                userReference,
                plan,
                customerId,
                subscriptionReference,
                correlationId,
                ct,
                cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing provider did not respond in time.");
        }
        catch (BillingException)
        {
            throw;
        }
        catch (SdkException ex)
        {
            LogUnexpectedSdkFailure("Subscribe", correlationId, ex);
            throw new BillingException(502, "The billing provider is unavailable.", ex);
        }
    }

    public async Task<IReadOnlyList<SubscriptionInfo>> GetSubscriptionsAsync(
        string userName,
        Guid correlationId,
        CancellationToken cancellationToken = default)
    {
        EnsureUserName(userName);

        using var budget = CreateBudget(cancellationToken);
        var ct = budget.Token;

        try
        {
            var userReference = MaxioReferenceGenerator.BuildUserReference(userName);
            var customer = await ReadCustomerByReferenceAsync(userReference, correlationId, ct);
            if (customer is null)
            {
                return Array.Empty<SubscriptionInfo>();
            }

            var customerId = customer.Id
                ?? throw new BillingException(502, "The billing provider returned an invalid customer response.");

            IReadOnlyList<SubscriptionResponse> responses;
            try
            {
                responses = await _client.Customers.ListCustomerSubscriptions(
                    new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                    cancellationToken: ct);
            }
            catch (ApiException<RawError> ex)
            {
                var detail = ex.Error?.ReadAsString();
                _logger.LogWarning(
                    "Maxio ListCustomerSubscriptions failed with HTTP {StatusCode} for correlation {CorrelationId}.",
                    (int)ex.StatusCode,
                    correlationId);
                throw MapApiError(ex.StatusCode, "list customer subscriptions", correlationId, detail, ex);
            }
            catch (ResponseDeserializationException ex)
            {
                throw MapDeserializationReadError(ex, "list customer subscriptions", correlationId);
            }
            catch (SdkTimeoutException ex)
            {
                _logger.LogWarning(ex, "Maxio ListCustomerSubscriptions timed out for correlation {CorrelationId}.", correlationId);
                throw new BillingException(504, "The billing provider did not respond in time.", ex);
            }
            catch (SdkConnectionException ex)
            {
                _logger.LogWarning(ex, "Maxio ListCustomerSubscriptions connection failed for correlation {CorrelationId}.", correlationId);
                throw new BillingException(502, "The billing provider is unavailable.", ex);
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError(ex, "Maxio ListCustomerSubscriptions authentication failed for correlation {CorrelationId}.", correlationId);
                throw new BillingException(502, "The billing provider is not configured correctly.", ex);
            }

            var subscriptions = new List<SubscriptionInfo>();
            foreach (var item in responses)
            {
                if (item?.Subscription is not null)
                {
                    subscriptions.Add(MapSubscription(item.Subscription, null));
                }
            }

            _logger.LogInformation(
                "Maxio ListCustomerSubscriptions succeeded for correlation {CorrelationId}; customer {CustomerId}, {Count} subscription(s).",
                correlationId,
                customerId,
                subscriptions.Count);

            return subscriptions;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing provider did not respond in time.");
        }
        catch (BillingException)
        {
            throw;
        }
        catch (SdkException ex)
        {
            LogUnexpectedSdkFailure("GetSubscriptions", correlationId, ex);
            throw new BillingException(502, "The billing provider is unavailable.", ex);
        }
    }

    private async Task<SubscriptionPlanListResult> LoadPlansAsync(Guid correlationId, CancellationToken ct)
    {
        var products = new List<Product>();
        var isPartial = false;

        for (var page = 1; page <= MaxPages; page++)
        {
            IReadOnlyList<ProductResponse> pageResponse;
            try
            {
                pageResponse = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                        Page = page,
                        PerPage = PageSize,
                        IncludeArchived = false
                    },
                    cancellationToken: ct);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                var detail = ex.Error.Match(
                    onString: value => value,
                    otherwise: raw => raw.ReadAsString());
                _logger.LogWarning(
                    "Maxio ListProductsForProductFamily failed with HTTP {StatusCode} for correlation {CorrelationId}.",
                    (int)ex.StatusCode,
                    correlationId);
                throw MapApiError(ex.StatusCode, "list plans", correlationId, detail, ex);
            }
            catch (ResponseDeserializationException ex)
            {
                throw MapDeserializationReadError(ex, "list plans", correlationId);
            }
            catch (SdkTimeoutException ex)
            {
                _logger.LogWarning(ex, "Maxio ListProductsForProductFamily timed out for correlation {CorrelationId}.", correlationId);
                throw new BillingException(504, "The billing provider did not respond in time.", ex);
            }
            catch (SdkConnectionException ex)
            {
                _logger.LogWarning(ex, "Maxio ListProductsForProductFamily connection failed for correlation {CorrelationId}.", correlationId);
                throw new BillingException(502, "The billing provider is unavailable.", ex);
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError(ex, "Maxio ListProductsForProductFamily authentication failed for correlation {CorrelationId}.", correlationId);
                throw new BillingException(502, "The billing provider is not configured correctly.", ex);
            }

            foreach (var item in pageResponse)
            {
                if (item?.Product is not null)
                {
                    products.Add(item.Product);
                }
            }

            if (pageResponse.Count < PageSize)
            {
                break;
            }

            if (page == MaxPages)
            {
                isPartial = true;
            }
        }

        var plans = new List<SubscriptionPlanInfo>();
        var seenHandles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var product in products)
        {
            if (string.IsNullOrWhiteSpace(product.Handle) || product.ArchivedAt is not null)
            {
                continue;
            }

            if (!seenHandles.Add(product.Handle))
            {
                continue;
            }

            var pricePoints = new List<ProductPricePoint>();
            for (var page = 1; page <= MaxPages; page++)
            {
                ListProductPricePointsResponse pricePointResponse;
                try
                {
                    pricePointResponse = await _client.ProductPricePoints.ListProductPricePoints(
                        new ListProductPricePointsRequest
                        {
                            ProductId = ProductId.String("handle:" + product.Handle),
                            Page = page,
                            PerPage = PageSize,
                            Archived = false
                        },
                        cancellationToken: ct);
                }
                catch (ApiException<RawError> ex)
                {
                    var detail = ex.Error?.ReadAsString();
                    _logger.LogWarning(
                        "Maxio ListProductPricePoints failed with HTTP {StatusCode} for correlation {CorrelationId}.",
                        (int)ex.StatusCode,
                        correlationId);
                    throw MapApiError(ex.StatusCode, "list price points", correlationId, detail, ex);
                }
                catch (ResponseDeserializationException ex)
                {
                    throw MapDeserializationReadError(ex, "list price points", correlationId);
                }
                catch (SdkTimeoutException ex)
                {
                    _logger.LogWarning(ex, "Maxio ListProductPricePoints timed out for correlation {CorrelationId}.", correlationId);
                    throw new BillingException(504, "The billing provider did not respond in time.", ex);
                }
                catch (SdkConnectionException ex)
                {
                    _logger.LogWarning(ex, "Maxio ListProductPricePoints connection failed for correlation {CorrelationId}.", correlationId);
                    throw new BillingException(502, "The billing provider is unavailable.", ex);
                }
                catch (AuthSchemeException ex)
                {
                    _logger.LogError(ex, "Maxio ListProductPricePoints authentication failed for correlation {CorrelationId}.", correlationId);
                    throw new BillingException(502, "The billing provider is not configured correctly.", ex);
                }

                var pricePointsOnPage = pricePointResponse.PricePoints;
                if (pricePointsOnPage is not null)
                {
                    pricePoints.AddRange(pricePointsOnPage.Where(p => p is not null));
                }

                if (pricePointsOnPage is null || pricePointsOnPage.Count < PageSize)
                {
                    break;
                }

                if (page == MaxPages)
                {
                    isPartial = true;
                }
            }

            var defaultPricePoint = pricePoints.FirstOrDefault(p =>
                p.ArchivedAt is null && p.Type is not null && p.Type == PricePointType.Default);

            var priceInCents = defaultPricePoint?.PriceInCents ?? product.PriceInCents;
            var interval = defaultPricePoint?.Interval ?? product.Interval;
            var intervalUnit = (defaultPricePoint?.IntervalUnit ?? product.IntervalUnit)?.Value;
            var pricePointHandle = defaultPricePoint?.Handle ?? product.ProductPricePointHandle;

            plans.Add(new SubscriptionPlanInfo(
                product.Handle,
                product.Name ?? product.Handle,
                priceInCents,
                priceInCents.HasValue ? priceInCents.Value / 100m : null,
                interval,
                intervalUnit,
                pricePointHandle));
        }

        _logger.LogInformation(
            "Maxio plan catalog loaded for correlation {CorrelationId}: {Count} plan(s), partial={IsPartial}.",
            correlationId,
            plans.Count,
            isPartial);

        return new SubscriptionPlanListResult(plans, isPartial);
    }

    private async Task<int> EnsureCustomerAsync(
        string userName,
        string userReference,
        Guid correlationId,
        CancellationToken ct,
        CancellationToken requestAborted)
    {
        var (email, firstName, lastName) = MaxioReferenceGenerator.BuildCustomerIdentity(userName);
        var claimKey = "customer:" + userReference;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var claim = await TryLoadClaimAsync(claimKey, ct);
            if (claim is null)
            {
                var newClaim = new MaxioClaim
                {
                    Id = claimKey,
                    Kind = CustomerClaimKind,
                    UserReference = userReference,
                    Reference = userReference,
                    Status = MaxioClaimStatus.Pending,
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow
                };

                if (await TryAcquireClaimAsync(newClaim, ct))
                {
                    return await ProvisionCustomerAsync(
                        newClaim,
                        userReference,
                        email,
                        firstName,
                        lastName,
                        correlationId,
                        ct,
                        requestAborted);
                }

                continue;
            }

            if (claim.Status == MaxioClaimStatus.Completed && claim.CustomerId.HasValue)
            {
                return claim.CustomerId.Value;
            }

            Customer? existing;
            try
            {
                existing = await ReadCustomerByReferenceAsync(userReference, correlationId, ct);
            }
            catch (BillingException ex)
            {
                _logger.LogWarning(ex, "Maxio customer status could not be confirmed for correlation {CorrelationId}.", correlationId);
                throw new BillingException(503, "The customer status could not be confirmed. Please retry.", ex);
            }

            if (existing?.Id is int existingId)
            {
                claim.CustomerId = existingId;
                claim.Status = MaxioClaimStatus.Completed;
                claim.UpdatedAt = DateTimeOffset.UtcNow;
                await TrySaveClaimAsync(claim, correlationId);
                return existingId;
            }

            if (claim.Status == MaxioClaimStatus.Unknown || IsStalePending(claim))
            {
                await ReleaseClaimAsync(claim, correlationId);
                continue;
            }

            throw new BillingException(409, "Customer provisioning is already in progress. Please retry.");
        }

        throw new BillingException(409, "Customer provisioning is already in progress. Please retry.");
    }

    private async Task<int> ProvisionCustomerAsync(
        MaxioClaim claim,
        string userReference,
        string email,
        string firstName,
        string lastName,
        Guid correlationId,
        CancellationToken ct,
        CancellationToken requestAborted)
    {
        try
        {
            var existing = await ReadCustomerByReferenceAsync(userReference, correlationId, ct);
            if (existing?.Id is int existingId)
            {
                claim.CustomerId = existingId;
                claim.Status = MaxioClaimStatus.Completed;
                claim.UpdatedAt = DateTimeOffset.UtcNow;
                await TrySaveClaimAsync(claim, correlationId);
                return existingId;
            }

            CustomerResponse created;
            try
            {
                created = await CreateCustomerAsync(
                    userReference,
                    email,
                    firstName,
                    lastName,
                    correlationId,
                    ct);
            }
            catch (MaxioWriteRejectedException ex)
            {
                if (ex.StatusCode == 422)
                {
                    try
                    {
                        var afterRejection = await ReadCustomerByReferenceAsync(userReference, correlationId, ct);
                        if (afterRejection?.Id is int settledId)
                        {
                            claim.CustomerId = settledId;
                            claim.Status = MaxioClaimStatus.Completed;
                            claim.UpdatedAt = DateTimeOffset.UtcNow;
                            await TrySaveClaimAsync(claim, correlationId);
                            return settledId;
                        }
                    }
                    catch (BillingException reconcileException)
                    {
                        claim.Status = MaxioClaimStatus.Unknown;
                        claim.UpdatedAt = DateTimeOffset.UtcNow;
                        await TrySaveClaimAsync(claim, correlationId);
                        throw new BillingException(503, "The customer could not be confirmed. Please retry.", reconcileException);
                    }
                }

                await ReleaseClaimAsync(claim, correlationId);
                throw new BillingException(ex.StatusCode, ex.SafeMessage, ex.InnerException);
            }

            var customer = created.Customer;
            if (customer?.Id is not int createdId)
            {
                throw new MaxioWriteOutcomeUnknownException("The billing provider returned an invalid customer response.");
            }

            claim.CustomerId = createdId;
            claim.Status = MaxioClaimStatus.Completed;
            claim.UpdatedAt = DateTimeOffset.UtcNow;
            await TrySaveClaimAsync(claim, correlationId);

            _logger.LogInformation(
                "Maxio customer ensured for correlation {CorrelationId}; customer {CustomerId}.",
                correlationId,
                createdId);

            return createdId;
        }
        catch (MaxioWriteOutcomeUnknownException ex)
        {
            return await SettleCustomerUnknownAsync(claim, userReference, correlationId, ct, ex);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            using var reconcileBudget = CreateReconcileBudget(requestAborted);
            return await SettleCustomerUnknownAsync(
                claim,
                userReference,
                correlationId,
                reconcileBudget.Token,
                new MaxioWriteOutcomeUnknownException("Customer creation timed out."));
        }
        catch (BillingException)
        {
            await ReleaseClaimAsync(claim, correlationId);
            throw;
        }
        catch (Exception)
        {
            await ReleaseClaimAsync(claim, correlationId);
            throw;
        }
    }

    private async Task<int> SettleCustomerUnknownAsync(
        MaxioClaim claim,
        string userReference,
        Guid correlationId,
        CancellationToken ct,
        Exception cause)
    {
        try
        {
            var existing = await ReadCustomerByReferenceAsync(userReference, correlationId, ct);
            if (existing?.Id is int settledId)
            {
                claim.CustomerId = settledId;
                claim.Status = MaxioClaimStatus.Completed;
                claim.UpdatedAt = DateTimeOffset.UtcNow;
                await TrySaveClaimAsync(claim, correlationId);

                _logger.LogInformation(
                    "Maxio customer creation settled by reference lookup for correlation {CorrelationId}; customer {CustomerId}.",
                    correlationId,
                    settledId);

                return settledId;
            }
        }
        catch (BillingException ex)
        {
            _logger.LogWarning(ex, "Maxio customer outcome reconciliation failed for correlation {CorrelationId}.", correlationId);
        }

        claim.Status = MaxioClaimStatus.Unknown;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await TrySaveClaimAsync(claim, correlationId);

        throw new BillingException(503, "The customer creation could not be confirmed. Please retry.", cause);
    }

    private async Task<SubscribeResult> EnsureSubscriptionAsync(
        string userReference,
        SubscriptionPlanInfo plan,
        int customerId,
        string subscriptionReference,
        Guid correlationId,
        CancellationToken ct,
        CancellationToken requestAborted)
    {
        var claimKey = "subscription:" + userReference + ":" + plan.PlanHandle;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var claim = await TryLoadClaimAsync(claimKey, ct);
            if (claim is null)
            {
                var newClaim = new MaxioClaim
                {
                    Id = claimKey,
                    Kind = SubscriptionClaimKind,
                    UserReference = userReference,
                    Reference = subscriptionReference,
                    PlanHandle = plan.PlanHandle,
                    CustomerId = customerId,
                    Status = MaxioClaimStatus.Pending,
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow
                };

                if (await TryAcquireClaimAsync(newClaim, ct))
                {
                    return await ProvisionSubscriptionAsync(
                        newClaim,
                        plan,
                        customerId,
                        subscriptionReference,
                        correlationId,
                        ct,
                        requestAborted);
                }

                continue;
            }

            if (claim.Status == MaxioClaimStatus.Completed && claim.SubscriptionId.HasValue)
            {
                var existing = await FindSubscriptionAsync(subscriptionReference, correlationId, ct);
                if (existing is not null)
                {
                    return new SubscribeResult(MapSubscription(existing, plan), false);
                }

                await ReleaseClaimAsync(claim, correlationId);
                continue;
            }

            Subscription? found;
            try
            {
                found = await FindSubscriptionAsync(subscriptionReference, correlationId, ct);
            }
            catch (BillingException ex)
            {
                _logger.LogWarning(ex, "Maxio subscription status could not be confirmed for correlation {CorrelationId}.", correlationId);
                throw new BillingException(503, "The subscription status could not be confirmed. Please retry.", ex);
            }

            if (found is not null)
            {
                claim.SubscriptionId = found.Id;
                claim.CustomerId = customerId;
                claim.Status = MaxioClaimStatus.Completed;
                claim.UpdatedAt = DateTimeOffset.UtcNow;
                await TrySaveClaimAsync(claim, correlationId);
                return new SubscribeResult(MapSubscription(found, plan), false);
            }

            if (claim.Status == MaxioClaimStatus.Unknown || IsStalePending(claim))
            {
                await ReleaseClaimAsync(claim, correlationId);
                continue;
            }

            throw new BillingException(409, "A subscription for this plan is already being processed. Please retry.");
        }

        throw new BillingException(409, "A subscription for this plan is already being processed. Please retry.");
    }

    private async Task<SubscribeResult> ProvisionSubscriptionAsync(
        MaxioClaim claim,
        SubscriptionPlanInfo plan,
        int customerId,
        string subscriptionReference,
        Guid correlationId,
        CancellationToken ct,
        CancellationToken requestAborted)
    {
        try
        {
            var existing = await FindSubscriptionAsync(subscriptionReference, correlationId, ct);
            if (existing is not null)
            {
                claim.SubscriptionId = existing.Id;
                claim.Status = MaxioClaimStatus.Completed;
                claim.UpdatedAt = DateTimeOffset.UtcNow;
                await TrySaveClaimAsync(claim, correlationId);
                return new SubscribeResult(MapSubscription(existing, plan), false);
            }

            SubscriptionResponse createdResponse;
            try
            {
                createdResponse = await CreateSubscriptionAsync(
                    plan,
                    customerId,
                    subscriptionReference,
                    correlationId,
                    ct);
            }
            catch (MaxioWriteRejectedException ex)
            {
                if (ex.StatusCode == 422)
                {
                    try
                    {
                        var afterRejection = await FindSubscriptionAsync(subscriptionReference, correlationId, ct);
                        if (afterRejection is not null)
                        {
                            claim.SubscriptionId = afterRejection.Id;
                            claim.Status = MaxioClaimStatus.Completed;
                            claim.UpdatedAt = DateTimeOffset.UtcNow;
                            await TrySaveClaimAsync(claim, correlationId);
                            return new SubscribeResult(MapSubscription(afterRejection, plan), false);
                        }
                    }
                    catch (BillingException reconcileException)
                    {
                        claim.Status = MaxioClaimStatus.Unknown;
                        claim.UpdatedAt = DateTimeOffset.UtcNow;
                        await TrySaveClaimAsync(claim, correlationId);
                        throw new BillingException(503, "The subscription request could not be confirmed. Please retry.", reconcileException);
                    }
                }

                await ReleaseClaimAsync(claim, correlationId);
                throw new BillingException(ex.StatusCode, ex.SafeMessage, ex.InnerException);
            }

            var subscription = createdResponse.Subscription;
            if (subscription?.Id is null)
            {
                throw new MaxioWriteOutcomeUnknownException("The billing provider returned an invalid subscription response.");
            }

            claim.SubscriptionId = subscription.Id;
            claim.Status = MaxioClaimStatus.Completed;
            claim.UpdatedAt = DateTimeOffset.UtcNow;
            await TrySaveClaimAsync(claim, correlationId);

            _logger.LogInformation(
                "Maxio CreateSubscription succeeded for correlation {CorrelationId}; subscription {SubscriptionId} for plan {PlanHandle}.",
                correlationId,
                subscription.Id,
                plan.PlanHandle);

            return new SubscribeResult(MapSubscription(subscription, plan), true);
        }
        catch (MaxioWriteOutcomeUnknownException ex)
        {
            return await SettleSubscriptionUnknownAsync(claim, plan, subscriptionReference, correlationId, ct, ex);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            using var reconcileBudget = CreateReconcileBudget(requestAborted);
            return await SettleSubscriptionUnknownAsync(
                claim,
                plan,
                subscriptionReference,
                correlationId,
                reconcileBudget.Token,
                new MaxioWriteOutcomeUnknownException("Subscription creation timed out."));
        }
        catch (BillingException)
        {
            await ReleaseClaimAsync(claim, correlationId);
            throw;
        }
        catch (Exception)
        {
            await ReleaseClaimAsync(claim, correlationId);
            throw;
        }
    }

    private async Task<SubscribeResult> SettleSubscriptionUnknownAsync(
        MaxioClaim claim,
        SubscriptionPlanInfo plan,
        string subscriptionReference,
        Guid correlationId,
        CancellationToken ct,
        Exception cause)
    {
        try
        {
            var existing = await FindSubscriptionAsync(subscriptionReference, correlationId, ct);
            if (existing is not null)
            {
                claim.SubscriptionId = existing.Id;
                claim.Status = MaxioClaimStatus.Completed;
                claim.UpdatedAt = DateTimeOffset.UtcNow;
                await TrySaveClaimAsync(claim, correlationId);

                _logger.LogInformation(
                    "Maxio subscription creation settled by reference lookup for correlation {CorrelationId}; subscription {SubscriptionId}.",
                    correlationId,
                    existing.Id);

                return new SubscribeResult(MapSubscription(existing, plan), false);
            }
        }
        catch (BillingException ex)
        {
            _logger.LogWarning(ex, "Maxio subscription outcome reconciliation failed for correlation {CorrelationId}.", correlationId);
        }

        claim.Status = MaxioClaimStatus.Unknown;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await TrySaveClaimAsync(claim, correlationId);

        throw new BillingException(503, "The subscription request could not be confirmed. Please retry to check its status.", cause);
    }

    private async Task<Customer?> ReadCustomerByReferenceAsync(string reference, Guid correlationId, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct);

            if (response.Customer?.Id is null)
            {
                throw new BillingException(502, "The billing provider returned an invalid customer response.");
            }

            return response.Customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<RawError> ex)
        {
            var detail = ex.Error?.ReadAsString();
            _logger.LogWarning(
                "Maxio ReadCustomerByReference failed with HTTP {StatusCode} for correlation {CorrelationId}.",
                (int)ex.StatusCode,
                correlationId);
            throw MapApiError(ex.StatusCode, "read customer by reference", correlationId, detail, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserializationReadError(ex, "read customer by reference", correlationId);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "Maxio ReadCustomerByReference timed out for correlation {CorrelationId}.", correlationId);
            throw new BillingException(504, "The billing provider did not respond in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio ReadCustomerByReference connection failed for correlation {CorrelationId}.", correlationId);
            throw new BillingException(502, "The billing provider is unavailable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio ReadCustomerByReference authentication failed for correlation {CorrelationId}.", correlationId);
            throw new BillingException(502, "The billing provider is not configured correctly.", ex);
        }
    }

    private async Task<CustomerResponse> CreateCustomerAsync(
        string reference,
        string email,
        string firstName,
        string lastName,
        Guid correlationId,
        CancellationToken ct)
    {
        var request = new CreateCustomerOperationRequest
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
        };

        try
        {
            return await _client.Customers.CreateCustomer(
                request,
                new RequestOptions { MaxRetries = 0 },
                cancellationToken: ct);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            var detail = DescribeCustomerError(ex.Error);
            _logger.LogWarning(
                "Maxio CreateCustomer failed with HTTP {StatusCode} for correlation {CorrelationId}. Detail: {Detail}",
                (int)ex.StatusCode,
                correlationId,
                detail);

            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                throw new MaxioWriteRejectedException(422, "The billing provider rejected the customer details.", ex);
            }

            if ((int)ex.StatusCode >= 500)
            {
                throw new MaxioWriteOutcomeUnknownException("The billing provider did not confirm customer creation.", ex);
            }

            throw new MaxioWriteRejectedException(MapSafeStatus(ex.StatusCode), "The billing provider rejected the customer request.", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogWarning(
                ex,
                "Maxio CreateCustomer response deserialization failed with HTTP {StatusCode} for correlation {CorrelationId}.",
                (int)ex.StatusCode,
                correlationId);

            if (IsSuccess(ex.StatusCode))
            {
                throw new MaxioWriteOutcomeUnknownException("The billing provider returned an unreadable customer response.", ex);
            }

            throw new MaxioWriteRejectedException(MapSafeStatus(ex.StatusCode), "The billing provider rejected the customer request.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "Maxio CreateCustomer timed out for correlation {CorrelationId}.", correlationId);
            throw new MaxioWriteOutcomeUnknownException("The billing provider timed out while creating the customer.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio CreateCustomer connection failed for correlation {CorrelationId}.", correlationId);
            throw new MaxioWriteOutcomeUnknownException("The billing provider connection failed while creating the customer.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio CreateCustomer authentication failed for correlation {CorrelationId}.", correlationId);
            throw new BillingException(502, "The billing provider is not configured correctly.", ex);
        }
    }

    private async Task<Subscription?> FindSubscriptionAsync(string reference, Guid correlationId, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: ct);
            return response.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            var detail = ex.Error.Match(
                onNoContent: raw => raw.ReadAsString(),
                otherwise: raw => raw.ReadAsString());
            _logger.LogWarning(
                "Maxio FindSubscription failed with HTTP {StatusCode} for correlation {CorrelationId}.",
                (int)ex.StatusCode,
                correlationId);
            throw MapApiError(ex.StatusCode, "find subscription", correlationId, detail, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserializationReadError(ex, "find subscription", correlationId);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "Maxio FindSubscription timed out for correlation {CorrelationId}.", correlationId);
            throw new BillingException(504, "The billing provider did not respond in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio FindSubscription connection failed for correlation {CorrelationId}.", correlationId);
            throw new BillingException(502, "The billing provider is unavailable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio FindSubscription authentication failed for correlation {CorrelationId}.", correlationId);
            throw new BillingException(502, "The billing provider is not configured correctly.", ex);
        }
    }

    private async Task<SubscriptionResponse> CreateSubscriptionAsync(
        SubscriptionPlanInfo plan,
        int customerId,
        string subscriptionReference,
        Guid correlationId,
        CancellationToken ct)
    {
        var request = new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = plan.PlanHandle,
                    CustomerId = customerId,
                    Reference = subscriptionReference,
                    PaymentCollectionMethod = CollectionMethod.Remittance,
                    ProductPricePointHandle = string.IsNullOrWhiteSpace(plan.PricePointHandle)
                        ? null
                        : plan.PricePointHandle
                }
            }
        };

        try
        {
            return await _client.Subscriptions.CreateSubscription(
                request,
                new RequestOptions { MaxRetries = 0 },
                cancellationToken: ct);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var detail = DescribeCreateSubscriptionError(ex.Error);
            _logger.LogWarning(
                "Maxio CreateSubscription failed with HTTP {StatusCode} for correlation {CorrelationId}. Detail: {Detail}",
                (int)ex.StatusCode,
                correlationId,
                detail);

            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                throw new MaxioWriteRejectedException(422, "The billing provider rejected the subscription request.", ex);
            }

            if ((int)ex.StatusCode >= 500)
            {
                throw new MaxioWriteOutcomeUnknownException("The billing provider did not confirm subscription creation.", ex);
            }

            throw new MaxioWriteRejectedException(MapSafeStatus(ex.StatusCode), "The billing provider rejected the subscription request.", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogWarning(
                ex,
                "Maxio CreateSubscription response deserialization failed with HTTP {StatusCode} for correlation {CorrelationId}.",
                (int)ex.StatusCode,
                correlationId);

            if (IsSuccess(ex.StatusCode))
            {
                throw new MaxioWriteOutcomeUnknownException("The billing provider returned an unreadable subscription response.", ex);
            }

            throw new MaxioWriteRejectedException(MapSafeStatus(ex.StatusCode), "The billing provider rejected the subscription request.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "Maxio CreateSubscription timed out for correlation {CorrelationId}.", correlationId);
            throw new MaxioWriteOutcomeUnknownException("The billing provider timed out while creating the subscription.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio CreateSubscription connection failed for correlation {CorrelationId}.", correlationId);
            throw new MaxioWriteOutcomeUnknownException("The billing provider connection failed while creating the subscription.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio CreateSubscription authentication failed for correlation {CorrelationId}.", correlationId);
            throw new BillingException(502, "The billing provider is not configured correctly.", ex);
        }
    }

    private async Task<MaxioClaim?> TryLoadClaimAsync(string claimKey, CancellationToken ct)
    {
        return await _dbContext.MaxioClaims.FirstOrDefaultAsync(c => c.Id == claimKey, ct);
    }

    private async Task<bool> TryAcquireClaimAsync(MaxioClaim claim, CancellationToken ct)
    {
        _dbContext.MaxioClaims.Add(claim);
        try
        {
            await _dbContext.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            _dbContext.Entry(claim).State = EntityState.Detached;
            return false;
        }
        catch (InvalidOperationException)
        {
            _dbContext.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    private async Task TrySaveClaimAsync(MaxioClaim claim, Guid correlationId)
    {
        try
        {
            claim.UpdatedAt = DateTimeOffset.UtcNow;
            await _dbContext.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _dbContext.Entry(claim).State = EntityState.Detached;
            _logger.LogWarning(
                ex,
                "Maxio claim update could not be persisted for correlation {CorrelationId}; claim {ClaimId}.",
                correlationId,
                claim.Id);
        }
    }

    private async Task ReleaseClaimAsync(MaxioClaim claim, Guid correlationId)
    {
        try
        {
            _dbContext.MaxioClaims.Remove(claim);
            await _dbContext.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            _dbContext.Entry(claim).State = EntityState.Detached;
        }
        catch (Exception ex)
        {
            _dbContext.Entry(claim).State = EntityState.Detached;
            _logger.LogWarning(
                ex,
                "Maxio claim could not be released for correlation {CorrelationId}; claim {ClaimId}.",
                correlationId,
                claim.Id);
        }
    }

    private static bool IsStalePending(MaxioClaim claim)
    {
        return claim.Status == MaxioClaimStatus.Pending &&
               DateTimeOffset.UtcNow - claim.UpdatedAt > PendingClaimStaleAfter;
    }

    private static CancellationTokenSource CreateBudget(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(TimeSpan.FromSeconds(TotalBudgetSeconds));
        return cts;
    }

    private static CancellationTokenSource CreateReconcileBudget(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(TimeSpan.FromSeconds(ReconcileBudgetSeconds));
        return cts;
    }

    private static void EnsureUserName(string userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new BillingException(401, "The authenticated user has no identity.");
        }
    }

    private static bool IsSuccess(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        return code >= 200 && code < 300;
    }

    private static int MapSafeStatus(HttpStatusCode statusCode)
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

        return 502;
    }

    private BillingException MapApiError(
        HttpStatusCode statusCode,
        string action,
        Guid correlationId,
        string? detail,
        Exception? innerException)
    {
        var code = (int)statusCode;
        _logger.LogWarning(
            "Maxio {Action} failed with HTTP {StatusCode} for correlation {CorrelationId}. Detail: {Detail}",
            action,
            code,
            correlationId,
            detail);

        if (code is 401 or 403)
        {
            return new BillingException(502, "The billing provider rejected the service credentials.", innerException);
        }

        if (code == 429)
        {
            return new BillingException(503, "The billing provider is rate limiting requests. Please retry.", innerException);
        }

        if (code >= 400 && code < 500)
        {
            return new BillingException(code, "The billing provider rejected the request.", innerException);
        }

        return new BillingException(502, "The billing provider is unavailable.", innerException);
    }

    private BillingException MapDeserializationReadError(
        ResponseDeserializationException ex,
        string action,
        Guid correlationId)
    {
        _logger.LogWarning(
            ex,
            "Maxio {Action} response deserialization failed with HTTP {StatusCode} for correlation {CorrelationId}.",
            action,
            (int)ex.StatusCode,
            correlationId);

        if (IsSuccess(ex.StatusCode))
        {
            return new BillingException(502, "The billing provider returned a response that could not be processed.", ex);
        }

        return MapApiError(ex.StatusCode, action, correlationId, null, ex);
    }

    private void LogUnexpectedSdkFailure(string operation, Guid correlationId, SdkException ex)
    {
        _logger.LogError(
            ex,
            "Maxio {Operation} failed for correlation {CorrelationId} with {ExceptionType} on {Method} {RequestUri}.",
            operation,
            correlationId,
            ex.GetType().Name,
            ex.Method,
            ex.RequestUri);
    }

    private static string DescribeCustomerError(CreateCustomerError error)
    {
        return error.Match(
            onCustomerErrorResponseModel: model => DescribeCustomerErrorModel(model),
            otherwise: raw => raw.ReadAsString());
    }

    private static string DescribeCustomerErrorModel(CustomerErrorResponseModel model)
    {
        var errors = model.Errors;
        if (errors is null)
        {
            return string.Empty;
        }

        return errors.Match(
            onCustomerError: customerError => customerError.Customer ?? string.Empty,
            onListOfString: messages => string.Join("; ", messages),
            otherwise: raw => raw.ToString());
    }

    private static string DescribeCreateSubscriptionError(CreateSubscriptionError error)
    {
        return error.Match(
            onErrorListResponseModel: model => string.Join("; ", model.Errors),
            otherwise: raw => raw.ReadAsString());
    }

    private static SubscriptionInfo MapSubscription(Subscription subscription, SubscriptionPlanInfo? plan)
    {
        var product = subscription.Product;
        var priceInCents = subscription.ProductPriceInCents ?? product?.PriceInCents ?? plan?.PriceInCents;

        return new SubscriptionInfo(
            subscription.Id,
            subscription.Reference,
            product?.Handle ?? plan?.PlanHandle,
            product?.Name ?? plan?.Name,
            priceInCents,
            priceInCents.HasValue ? priceInCents.Value / 100m : null,
            subscription.State?.Value,
            subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            subscription.NextAssessmentAt,
            subscription.CurrentPeriodEndsAt,
            subscription.ProductPricePointId,
            subscription.ProductPricePointType?.Value);
    }

    private sealed class MaxioWriteRejectedException : Exception
    {
        public MaxioWriteRejectedException(int statusCode, string safeMessage, Exception? innerException)
            : base(safeMessage, innerException)
        {
            StatusCode = statusCode;
            SafeMessage = safeMessage;
        }

        public int StatusCode { get; }

        public string SafeMessage { get; }
    }

    private sealed class MaxioWriteOutcomeUnknownException : Exception
    {
        public MaxioWriteOutcomeUnknownException(string message, Exception? innerException = null)
            : base(message, innerException)
        {
        }
    }
}
