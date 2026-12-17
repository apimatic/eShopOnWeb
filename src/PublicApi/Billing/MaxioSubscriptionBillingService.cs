using System;
using System.Collections.Generic;
using System.Diagnostics;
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
using MaxioSubscription = MaxioAdvancedBilling.Models.Subscription;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscription;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 10;
    private const int ReadMaxRetries = 2;

    private static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PerAttemptTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ClaimLeaseDuration = TimeSpan.FromMinutes(5);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _dbContext;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        CatalogContext dbContext,
        UserManager<ApplicationUser> userManager,
        MaxioOptions options,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _dbContext = dbContext;
        _userManager = userManager;
        _options = options;
        _logger = logger;
    }

    public async Task<SubscriptionPlanListResult> ListPlansAsync(Guid correlationId, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        using var budget = new CallBudget(cancellationToken, TotalBudget);

        try
        {
            var (products, isTruncated) = await FetchPlansAsync(budget, correlationId, cancellationToken);
            var plans = products
                .Where(p => !string.IsNullOrWhiteSpace(p.Handle))
                .Select(ToPlanInfo)
                .ToList();

            _logger.LogInformation(
                "Listed {PlanCount} subscription plans for correlation {CorrelationId} in {DurationMs}ms (truncated: {IsTruncated}).",
                plans.Count, correlationId, stopwatch.ElapsedMilliseconds, isTruncated);

            return new SubscriptionPlanListResult(plans, isTruncated);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError("ListPlans timed out for correlation {CorrelationId} after {DurationMs}ms.", correlationId, stopwatch.ElapsedMilliseconds);
            throw new SubscriptionProviderException(504, "The billing provider did not respond in time.");
        }
    }

    public async Task<SubscribeResult> SubscribeAsync(
        string userName,
        string planHandle,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new SubscriptionRequestException(401, "Authentication is required.");
        }

        var requestedPlanHandle = planHandle?.Trim();
        if (string.IsNullOrWhiteSpace(requestedPlanHandle))
        {
            throw new SubscriptionRequestException(400, "planHandle is required.");
        }

        var userId = userName.Trim();
        var stopwatch = Stopwatch.StartNew();
        using var budget = new CallBudget(cancellationToken, TotalBudget);

        try
        {
            var (products, _) = await FetchPlansAsync(budget, correlationId, cancellationToken);
            var selectedPlan = products.FirstOrDefault(p =>
                !string.IsNullOrWhiteSpace(p.Handle) &&
                string.Equals(p.Handle, requestedPlanHandle, StringComparison.Ordinal));

            if (selectedPlan is null)
            {
                _logger.LogWarning(
                    "Subscribe rejected unknown or archived plan {PlanHandle} for correlation {CorrelationId}.",
                    requestedPlanHandle, correlationId);
                throw new SubscriptionRequestException(400, "The requested subscription plan is not available.");
            }

            var customerReference = CustomerReference(userId);
            var customerId = await ResolveCustomerIdAsync(userId, customerReference, correlationId, budget, cancellationToken);

            var subscriptionReference = SubscriptionReference(userId);
            var result = await CreateOrGetSubscriptionAsync(
                userId,
                subscriptionReference,
                requestedPlanHandle,
                selectedPlan,
                customerId,
                correlationId,
                budget,
                cancellationToken);

            _logger.LogInformation(
                "Subscribe completed for correlation {CorrelationId}: subscription {SubscriptionId}, plan {PlanHandle}, created {Created}, duration {DurationMs}ms.",
                correlationId, result.Subscription.Id, result.Subscription.PlanHandle, result.Created, stopwatch.ElapsedMilliseconds);

            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError("Subscribe timed out for correlation {CorrelationId} after {DurationMs}ms.", correlationId, stopwatch.ElapsedMilliseconds);
            throw new SubscriptionProviderException(504, "The billing provider did not respond in time.");
        }
    }

    public async Task<SubscriptionListResult> ListMySubscriptionsAsync(
        string userName,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new SubscriptionRequestException(401, "Authentication is required.");
        }

        var userId = userName.Trim();
        var stopwatch = Stopwatch.StartNew();
        using var budget = new CallBudget(cancellationToken, TotalBudget);

        try
        {
            var customerId = await TryReadCustomerByReferenceAsync(
                CustomerReference(userId), correlationId, budget, cancellationToken);

            if (!customerId.HasValue)
            {
                _logger.LogInformation(
                    "ListMySubscriptions found no billing customer for correlation {CorrelationId} in {DurationMs}ms.",
                    correlationId, stopwatch.ElapsedMilliseconds);
                return new SubscriptionListResult(Array.Empty<SubscriptionInfo>(), false);
            }

            var (subscriptions, isTruncated) = await FetchSubscriptionsAsync(
                customerId.Value, correlationId, budget, cancellationToken);

            var result = subscriptions
                .Select(s => MapSubscription(s, null, null, customerId.Value))
                .ToList();

            _logger.LogInformation(
                "Listed {SubscriptionCount} subscriptions for customer {CustomerId} and correlation {CorrelationId} in {DurationMs}ms (truncated: {IsTruncated}).",
                result.Count, customerId.Value, correlationId, stopwatch.ElapsedMilliseconds, isTruncated);

            return new SubscriptionListResult(result, isTruncated);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError("ListMySubscriptions timed out for correlation {CorrelationId} after {DurationMs}ms.", correlationId, stopwatch.ElapsedMilliseconds);
            throw new SubscriptionProviderException(504, "The billing provider did not respond in time.");
        }
    }

    private async Task<(List<Product> Products, bool IsTruncated)> FetchPlansAsync(
        CallBudget budget,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        var products = new List<Product>();
        var isTruncated = false;

        for (var page = 1; page <= MaxPages; page++)
        {
            var request = new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = $"handle:{_options.ProductFamilyHandle}",
                Page = page,
                PerPage = PageSize
            };

            IReadOnlyList<ProductResponse> response;
            try
            {
                response = await _client.ProductFamilies.ListProductsForProductFamily(
                    request, budget.Options(isWrite: false), budget.Token);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                if (ex.Error.TryGetString(out var providerMessage))
                {
                    _logger.LogError(
                        "ListProductsForProductFamily failed with HTTP {Status} for correlation {CorrelationId}: {ProviderMessage}.",
                        (int)ex.StatusCode, correlationId, providerMessage);
                    throw new SubscriptionProviderException(502, "Billing provider is unavailable.", innerException: ex);
                }

                throw MapProviderStatus(ex.StatusCode, "ListProductsForProductFamily", correlationId, ex);
            }
            catch (ResponseDeserializationException ex)
            {
                throw MapDeserializationError(ex, "ListProductsForProductFamily", correlationId);
            }
            catch (SdkTimeoutException ex)
            {
                _logger.LogError(ex, "ListProductsForProductFamily timed out for correlation {CorrelationId}.", correlationId);
                throw new SubscriptionProviderException(504, "The billing provider did not respond in time.", innerException: ex);
            }
            catch (SdkConnectionException ex)
            {
                _logger.LogError(ex, "ListProductsForProductFamily connection failed for correlation {CorrelationId}.", correlationId);
                throw new SubscriptionProviderException(502, "Billing provider is unavailable.", innerException: ex);
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError(ex, "ListProductsForProductFamily authentication failed for correlation {CorrelationId}.", correlationId);
                throw new SubscriptionProviderException(502, "Billing provider is unavailable.", innerException: ex);
            }

            foreach (var item in response)
            {
                var product = item.Product;
                if (product is not null && product.ArchivedAt is null)
                {
                    products.Add(product);
                }
            }

            if (response.Count < PageSize)
            {
                break;
            }

            if (page == MaxPages)
            {
                isTruncated = true;
                _logger.LogWarning(
                    "ListProductsForProductFamily stopped at page cap {MaxPages} for correlation {CorrelationId}; results are partial.",
                    MaxPages, correlationId);
            }
        }

        return (products, isTruncated);
    }

    private async Task<(List<MaxioSubscription> Subscriptions, bool IsTruncated)> FetchSubscriptionsAsync(
        int customerId,
        Guid correlationId,
        CallBudget budget,
        CancellationToken cancellationToken)
    {
        var subscriptions = new List<MaxioSubscription>();
        var isTruncated = false;

        for (var page = 1; page <= MaxPages; page++)
        {
            var request = new ListSubscriptionsRequest
            {
                CustomerId = customerId,
                Page = page,
                PerPage = PageSize
            };

            IReadOnlyList<SubscriptionResponse> response;
            try
            {
                response = await _client.Subscriptions.ListSubscriptions(
                    request, budget.Options(isWrite: false), budget.Token);
            }
            catch (ApiException<RawError> ex)
            {
                throw MapProviderStatus(ex.StatusCode, "ListSubscriptions", correlationId, ex);
            }
            catch (ResponseDeserializationException ex)
            {
                throw MapDeserializationError(ex, "ListSubscriptions", correlationId);
            }
            catch (SdkTimeoutException ex)
            {
                _logger.LogError(ex, "ListSubscriptions timed out for correlation {CorrelationId}.", correlationId);
                throw new SubscriptionProviderException(504, "The billing provider did not respond in time.", innerException: ex);
            }
            catch (SdkConnectionException ex)
            {
                _logger.LogError(ex, "ListSubscriptions connection failed for correlation {CorrelationId}.", correlationId);
                throw new SubscriptionProviderException(502, "Billing provider is unavailable.", innerException: ex);
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError(ex, "ListSubscriptions authentication failed for correlation {CorrelationId}.", correlationId);
                throw new SubscriptionProviderException(502, "Billing provider is unavailable.", innerException: ex);
            }

            foreach (var item in response)
            {
                if (item.Subscription is not null)
                {
                    subscriptions.Add(item.Subscription);
                }
            }

            if (response.Count < PageSize)
            {
                break;
            }

            if (page == MaxPages)
            {
                isTruncated = true;
                _logger.LogWarning(
                    "ListSubscriptions stopped at page cap {MaxPages} for correlation {CorrelationId}; results are partial.",
                    MaxPages, correlationId);
            }
        }

        return (subscriptions, isTruncated);
    }

    private async Task<int?> TryReadCustomerByReferenceAsync(
        string reference,
        Guid correlationId,
        CallBudget budget,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                budget.Options(isWrite: false),
                budget.Token);

            if (response.Customer?.Id is null)
            {
                throw new SubscriptionProviderException(502, "Billing provider returned an incomplete customer response.");
            }

            return response.Customer.Id.Value;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<RawError> ex)
        {
            throw MapProviderStatus(ex.StatusCode, "ReadCustomerByReference", correlationId, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserializationError(ex, "ReadCustomerByReference", correlationId);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "ReadCustomerByReference timed out for correlation {CorrelationId}.", correlationId);
            throw new SubscriptionProviderException(504, "The billing provider did not respond in time.", innerException: ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "ReadCustomerByReference connection failed for correlation {CorrelationId}.", correlationId);
            throw new SubscriptionProviderException(502, "Billing provider is unavailable.", innerException: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "ReadCustomerByReference authentication failed for correlation {CorrelationId}.", correlationId);
            throw new SubscriptionProviderException(502, "Billing provider is unavailable.", innerException: ex);
        }
    }

    private async Task<int> ResolveCustomerIdAsync(
        string userId,
        string customerReference,
        Guid correlationId,
        CallBudget budget,
        CancellationToken cancellationToken)
    {
        var existingCustomerId = await TryReadCustomerByReferenceAsync(
            customerReference, correlationId, budget, cancellationToken);

        if (existingCustomerId.HasValue)
        {
            return existingCustomerId.Value;
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var now = DateTimeOffset.UtcNow;
            var link = new MaxioCustomerLink(userId, customerReference, now);
            _dbContext.MaxioCustomerLinks.Add(link);

            try
            {
                await _dbContext.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
            {
                _dbContext.Entry(link).State = EntityState.Detached;
                _logger.LogWarning(
                    "Duplicate customer claim rejected for correlation {CorrelationId}: {ExceptionType}.",
                    correlationId, ex.GetType().Name);

                var existingLink = await _dbContext.MaxioCustomerLinks
                    .FirstOrDefaultAsync(x => x.UserId == userId, CancellationToken.None);

                if (existingLink is null)
                {
                    throw new SubscriptionConflictException("A customer claim is already in progress. Please try again.");
                }

                if (existingLink.Status == MaxioClaimStatus.Completed && existingLink.MaxioCustomerId.HasValue)
                {
                    return existingLink.MaxioCustomerId.Value;
                }

                var foundCustomerId = await TryReadCustomerByReferenceAsync(
                    customerReference, correlationId, budget, cancellationToken);

                if (foundCustomerId.HasValue)
                {
                    existingLink.MarkCompleted(foundCustomerId.Value, DateTimeOffset.UtcNow);
                    await _dbContext.SaveChangesAsync(CancellationToken.None);
                    return foundCustomerId.Value;
                }

                if (attempt == 0 && IsStale(existingLink.CreatedAt, DateTimeOffset.UtcNow))
                {
                    _dbContext.MaxioCustomerLinks.Remove(existingLink);
                    await _dbContext.SaveChangesAsync(CancellationToken.None);
                    continue;
                }

                throw new SubscriptionConflictException("A customer creation is already in progress. Please try again.");
            }

            return await CreateCustomerWithClaimAsync(
                link, userId, customerReference, correlationId, budget, cancellationToken);
        }

        throw new SubscriptionConflictException("A customer creation is already in progress. Please try again.");
    }

    private async Task<int> CreateCustomerWithClaimAsync(
        MaxioCustomerLink link,
        string userId,
        string customerReference,
        Guid correlationId,
        CallBudget budget,
        CancellationToken cancellationToken)
    {
        RequestOptions requestOptions;
        try
        {
            requestOptions = budget.Options(isWrite: true);
        }
        catch (OperationCanceledException)
        {
            await ReleaseCustomerLinkAsync(userId, correlationId);
            throw;
        }

        var contact = await ResolveUserContactAsync(userId, cancellationToken);

        CustomerResponse response;
        try
        {
            response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = contact.FirstName,
                            LastName = contact.LastName,
                            Email = contact.Email,
                            Reference = customerReference
                        }
                    }
                },
                requestOptions,
                budget.Token);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            if ((int)ex.StatusCode >= 500)
            {
                return await ReconcileCustomerAfterAmbiguousWriteAsync(
                    link, userId, customerReference, correlationId, budget, cancellationToken, ex);
            }

            var messages = ExtractCustomerErrorMessages(ex.Error);
            _logger.LogWarning(
                "CreateCustomer rejected with HTTP {Status} for correlation {CorrelationId}: {Messages}.",
                (int)ex.StatusCode, correlationId, string.Join("; ", messages));

            await ReleaseCustomerLinkAsync(userId, correlationId);

            if ((int)ex.StatusCode == 422)
            {
                throw new SubscriptionRequestException(
                    422, "The customer details were rejected by the billing provider.", messages);
            }

            throw MapProviderStatus(ex.StatusCode, nameof(CreateCustomer), correlationId, ex);
        }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode >= 200 && (int)ex.StatusCode < 300)
        {
            return await ReconcileCustomerAfterAmbiguousWriteAsync(
                link, userId, customerReference, correlationId, budget, cancellationToken, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            await ReleaseCustomerLinkAsync(userId, correlationId);
            throw MapDeserializationError(ex, nameof(CreateCustomer), correlationId);
        }
        catch (SdkTimeoutException ex)
        {
            return await ReconcileCustomerAfterAmbiguousWriteAsync(
                link, userId, customerReference, correlationId, budget, cancellationToken, ex);
        }
        catch (SdkConnectionException ex)
        {
            return await ReconcileCustomerAfterAmbiguousWriteAsync(
                link, userId, customerReference, correlationId, budget, cancellationToken, ex);
        }
        catch (AuthSchemeException ex)
        {
            await ReleaseCustomerLinkAsync(userId, correlationId);
            _logger.LogError(ex, "CreateCustomer authentication failed for correlation {CorrelationId}.", correlationId);
            throw new SubscriptionProviderException(502, "Billing provider is unavailable.", innerException: ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            await MarkCustomerLinkUnknownAsync(userId, correlationId);
            _logger.LogError(ex, "CreateCustomer outcome unknown after budget expiry for correlation {CorrelationId}.", correlationId);
            throw new SubscriptionProviderException(
                504, "The customer creation outcome is unknown. Please retry.", outcomeUnknown: true, innerException: ex);
        }

        if (response.Customer?.Id is null)
        {
            return await ReconcileCustomerAfterAmbiguousWriteAsync(
                link, userId, customerReference, correlationId, budget, cancellationToken,
                new SubscriptionProviderException(502, "Billing provider returned an incomplete customer response."));
        }

        await CompleteCustomerLinkAsync(userId, response.Customer.Id.Value, correlationId);
        _logger.LogInformation(
            "Created Maxio customer {CustomerId} for correlation {CorrelationId}.",
            response.Customer.Id.Value, correlationId);
        return response.Customer.Id.Value;
    }

    private async Task<int> ReconcileCustomerAfterAmbiguousWriteAsync(
        MaxioCustomerLink link,
        string userId,
        string customerReference,
        Guid correlationId,
        CallBudget budget,
        CancellationToken cancellationToken,
        Exception cause)
    {
        int? foundCustomerId;
        try
        {
            foundCustomerId = await TryReadCustomerByReferenceAsync(
                customerReference, correlationId, budget, cancellationToken);
        }
        catch (Exception ex) when (ex is SubscriptionProviderException or OperationCanceledException)
        {
            if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            await MarkCustomerLinkUnknownAsync(userId, correlationId);
            _logger.LogError(
                ex,
                "CreateCustomer outcome unknown and reconciliation lookup failed for correlation {CorrelationId}.",
                correlationId);
            throw new SubscriptionProviderException(
                504, "The customer creation outcome is unknown. Please retry.", outcomeUnknown: true, innerException: cause);
        }

        if (foundCustomerId.HasValue)
        {
            await CompleteCustomerLinkAsync(userId, foundCustomerId.Value, correlationId);
            _logger.LogInformation(
                "Reconciled Maxio customer {CustomerId} after ambiguous CreateCustomer for correlation {CorrelationId}.",
                foundCustomerId.Value, correlationId);
            return foundCustomerId.Value;
        }

        await ReleaseCustomerLinkAsync(userId, correlationId);
        throw MapProviderFailure(cause, nameof(CreateCustomer), correlationId);
    }

    private async Task<SubscribeResult> CreateOrGetSubscriptionAsync(
        string userId,
        string subscriptionReference,
        string planHandle,
        Product selectedPlan,
        int customerId,
        Guid correlationId,
        CallBudget budget,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var now = DateTimeOffset.UtcNow;
            var claim = new MaxioSubscriptionClaim(userId, subscriptionReference, planHandle, now);
            _dbContext.MaxioSubscriptionClaims.Add(claim);

            try
            {
                await _dbContext.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
            {
                _dbContext.Entry(claim).State = EntityState.Detached;
                _logger.LogWarning(
                    "Duplicate subscription claim rejected for correlation {CorrelationId}: {ExceptionType}.",
                    correlationId, ex.GetType().Name);

                var existingClaim = await _dbContext.MaxioSubscriptionClaims
                    .FirstOrDefaultAsync(x => x.UserId == userId, CancellationToken.None);

                if (existingClaim is null)
                {
                    throw new SubscriptionConflictException("A subscription request is already in progress. Please try again.");
                }

                var existingSubscription = await FindSubscriptionOrNullAsync(
                    subscriptionReference, correlationId, budget, cancellationToken);

                if (existingSubscription is not null && existingSubscription.Id.HasValue)
                {
                    if (existingClaim.Status != MaxioClaimStatus.Completed ||
                        existingClaim.MaxioSubscriptionId != existingSubscription.Id)
                    {
                        existingClaim.MarkCompleted(
                            existingSubscription.Id.Value,
                            existingSubscription.Product?.Handle ?? existingClaim.PlanHandle,
                            DateTimeOffset.UtcNow);
                        await _dbContext.SaveChangesAsync(CancellationToken.None);
                    }

                    return new SubscribeResult(
                        MapSubscription(
                            existingSubscription,
                            existingClaim.PlanHandle,
                            string.Equals(existingClaim.PlanHandle, planHandle, StringComparison.Ordinal) ? selectedPlan : null,
                            customerId),
                        false);
                }

                if (existingClaim.Status == MaxioClaimStatus.Completed && existingClaim.MaxioSubscriptionId.HasValue)
                {
                    if (attempt == 0 && IsStale(existingClaim.CreatedAt, DateTimeOffset.UtcNow))
                    {
                        _dbContext.MaxioSubscriptionClaims.Remove(existingClaim);
                        await _dbContext.SaveChangesAsync(CancellationToken.None);
                        continue;
                    }

                    throw new SubscriptionConflictException("A subscription is already being finalized. Please try again.");
                }

                if (attempt == 0 && IsStale(existingClaim.CreatedAt, DateTimeOffset.UtcNow))
                {
                    _dbContext.MaxioSubscriptionClaims.Remove(existingClaim);
                    await _dbContext.SaveChangesAsync(CancellationToken.None);
                    continue;
                }

                throw new SubscriptionConflictException("A subscription request is already in progress. Please try again.");
            }

            return await CreateSubscriptionWithClaimAsync(
                claim,
                userId,
                subscriptionReference,
                planHandle,
                selectedPlan,
                customerId,
                correlationId,
                budget,
                cancellationToken);
        }

        throw new SubscriptionConflictException("A subscription request is already in progress. Please try again.");
    }

    private async Task<SubscribeResult> CreateSubscriptionWithClaimAsync(
        MaxioSubscriptionClaim claim,
        string userId,
        string subscriptionReference,
        string planHandle,
        Product selectedPlan,
        int customerId,
        Guid correlationId,
        CallBudget budget,
        CancellationToken cancellationToken)
    {
        MaxioSubscription? existingSubscription;
        try
        {
            existingSubscription = await FindSubscriptionOrNullAsync(
                subscriptionReference, correlationId, budget, cancellationToken);
        }
        catch (Exception ex) when (ex is SubscriptionProviderException or OperationCanceledException)
        {
            await ReleaseSubscriptionClaimAsync(userId, correlationId);
            if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            if (ex is OperationCanceledException)
            {
                throw new SubscriptionProviderException(504, "The billing provider did not respond in time.");
            }
            throw;
        }

        if (existingSubscription is not null)
        {
            if (!existingSubscription.Id.HasValue)
            {
                await ReleaseSubscriptionClaimAsync(userId, correlationId);
                throw new SubscriptionProviderException(502, "Billing provider returned an incomplete subscription response.");
            }

            await CompleteSubscriptionClaimAsync(
                userId,
                existingSubscription.Id.Value,
                existingSubscription.Product?.Handle ?? planHandle,
                correlationId);

            _logger.LogInformation(
                "Found existing Maxio subscription {SubscriptionId} for correlation {CorrelationId}.",
                existingSubscription.Id.Value, correlationId);

            return new SubscribeResult(
                MapSubscription(existingSubscription, planHandle, selectedPlan, customerId),
                false);
        }

        RequestOptions requestOptions;
        try
        {
            requestOptions = budget.Options(isWrite: true);
        }
        catch (OperationCanceledException)
        {
            await ReleaseSubscriptionClaimAsync(userId, correlationId);
            throw;
        }

        SubscriptionResponse response;
        try
        {
            response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = planHandle,
                            CustomerId = customerId,
                            Reference = subscriptionReference,
                            PaymentCollectionMethod = CollectionMethod.Remittance
                        }
                    }
                },
                requestOptions,
                budget.Token);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            if ((int)ex.StatusCode >= 500)
            {
                return await ReconcileSubscriptionAfterAmbiguousWriteAsync(
                    claim, userId, subscriptionReference, planHandle, selectedPlan, customerId,
                    correlationId, budget, cancellationToken, ex);
            }

            var messages = ExtractSubscriptionErrorMessages(ex.Error);
            _logger.LogWarning(
                "CreateSubscription rejected with HTTP {Status} for correlation {CorrelationId}: {Messages}.",
                (int)ex.StatusCode, correlationId, string.Join("; ", messages));

            await ReleaseSubscriptionClaimAsync(userId, correlationId);

            if ((int)ex.StatusCode == 422)
            {
                throw new SubscriptionRequestException(
                    422, "The subscription request was rejected by the billing provider.", messages);
            }

            throw MapProviderStatus(ex.StatusCode, nameof(CreateSubscription), correlationId, ex);
        }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode >= 200 && (int)ex.StatusCode < 300)
        {
            return await ReconcileSubscriptionAfterAmbiguousWriteAsync(
                claim, userId, subscriptionReference, planHandle, selectedPlan, customerId,
                correlationId, budget, cancellationToken, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            await ReleaseSubscriptionClaimAsync(userId, correlationId);
            throw MapDeserializationError(ex, nameof(CreateSubscription), correlationId);
        }
        catch (SdkTimeoutException ex)
        {
            return await ReconcileSubscriptionAfterAmbiguousWriteAsync(
                claim, userId, subscriptionReference, planHandle, selectedPlan, customerId,
                correlationId, budget, cancellationToken, ex);
        }
        catch (SdkConnectionException ex)
        {
            return await ReconcileSubscriptionAfterAmbiguousWriteAsync(
                claim, userId, subscriptionReference, planHandle, selectedPlan, customerId,
                correlationId, budget, cancellationToken, ex);
        }
        catch (AuthSchemeException ex)
        {
            await ReleaseSubscriptionClaimAsync(userId, correlationId);
            _logger.LogError(ex, "CreateSubscription authentication failed for correlation {CorrelationId}.", correlationId);
            throw new SubscriptionProviderException(502, "Billing provider is unavailable.", innerException: ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            await MarkSubscriptionClaimUnknownAsync(userId, correlationId);
            _logger.LogError(ex, "CreateSubscription outcome unknown after budget expiry for correlation {CorrelationId}.", correlationId);
            throw new SubscriptionProviderException(
                504, "The subscription creation outcome is unknown. Please retry.", outcomeUnknown: true, innerException: ex);
        }

        var createdSubscription = response.Subscription;
        if (createdSubscription?.Id is null)
        {
            return await ReconcileSubscriptionAfterAmbiguousWriteAsync(
                claim, userId, subscriptionReference, planHandle, selectedPlan, customerId,
                correlationId, budget, cancellationToken,
                new SubscriptionProviderException(502, "Billing provider returned an incomplete subscription response."));
        }

        await CompleteSubscriptionClaimAsync(
            userId,
            createdSubscription.Id.Value,
            createdSubscription.Product?.Handle ?? planHandle,
            correlationId);

        _logger.LogInformation(
            "Created Maxio subscription {SubscriptionId} on plan {PlanHandle} for correlation {CorrelationId}.",
            createdSubscription.Id.Value, createdSubscription.Product?.Handle ?? planHandle, correlationId);

        return new SubscribeResult(
            MapSubscription(createdSubscription, planHandle, selectedPlan, customerId),
            true);
    }

    private async Task<SubscribeResult> ReconcileSubscriptionAfterAmbiguousWriteAsync(
        MaxioSubscriptionClaim claim,
        string userId,
        string subscriptionReference,
        string planHandle,
        Product selectedPlan,
        int customerId,
        Guid correlationId,
        CallBudget budget,
        CancellationToken cancellationToken,
        Exception cause)
    {
        MaxioSubscription? foundSubscription;
        try
        {
            foundSubscription = await FindSubscriptionOrNullAsync(
                subscriptionReference, correlationId, budget, cancellationToken);
        }
        catch (Exception ex) when (ex is SubscriptionProviderException or OperationCanceledException)
        {
            if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            await MarkSubscriptionClaimUnknownAsync(userId, correlationId);
            _logger.LogError(
                ex,
                "CreateSubscription outcome unknown and reconciliation lookup failed for correlation {CorrelationId}.",
                correlationId);
            throw new SubscriptionProviderException(
                504, "The subscription creation outcome is unknown. Please retry.", outcomeUnknown: true, innerException: cause);
        }

        if (foundSubscription is not null && foundSubscription.Id.HasValue)
        {
            await CompleteSubscriptionClaimAsync(
                userId,
                foundSubscription.Id.Value,
                foundSubscription.Product?.Handle ?? planHandle,
                correlationId);
            _logger.LogInformation(
                "Reconciled Maxio subscription {SubscriptionId} after ambiguous CreateSubscription for correlation {CorrelationId}.",
                foundSubscription.Id.Value, correlationId);
            return new SubscribeResult(
                MapSubscription(foundSubscription, planHandle, selectedPlan, customerId),
                false);
        }

        await ReleaseSubscriptionClaimAsync(userId, correlationId);
        throw MapProviderFailure(cause, nameof(CreateSubscription), correlationId);
    }

    private async Task<MaxioSubscription?> FindSubscriptionOrNullAsync(
        string reference,
        Guid correlationId,
        CallBudget budget,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                budget.Options(isWrite: false),
                budget.Token);

            if (response.Subscription is null)
            {
                throw new SubscriptionProviderException(502, "Billing provider returned an unreadable response.");
            }

            return response.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            if (ex.Error.TryGetNoContent(out _))
            {
                return null;
            }

            if (ex.Error.TryGetRawError(out var raw) && raw.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            throw MapProviderStatus(ex.StatusCode, "FindSubscription", correlationId, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapDeserializationError(ex, "FindSubscription", correlationId);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "FindSubscription timed out for correlation {CorrelationId}.", correlationId);
            throw new SubscriptionProviderException(504, "The billing provider did not respond in time.", innerException: ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "FindSubscription connection failed for correlation {CorrelationId}.", correlationId);
            throw new SubscriptionProviderException(502, "Billing provider is unavailable.", innerException: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "FindSubscription authentication failed for correlation {CorrelationId}.", correlationId);
            throw new SubscriptionProviderException(502, "Billing provider is unavailable.", innerException: ex);
        }
    }

    private async Task CompleteCustomerLinkAsync(string userId, int customerId, Guid correlationId)
    {
        var link = await _dbContext.MaxioCustomerLinks
            .FirstOrDefaultAsync(x => x.UserId == userId, CancellationToken.None);

        if (link is null)
        {
            link = new MaxioCustomerLink(userId, CustomerReference(userId), DateTimeOffset.UtcNow);
            _dbContext.MaxioCustomerLinks.Add(link);
        }

        link.MarkCompleted(customerId, DateTimeOffset.UtcNow);
        try
        {
            await _dbContext.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(
                ex,
                "Could not persist completed customer claim for correlation {CorrelationId}; provider reference remains the source of truth.",
                correlationId);
        }
    }

    private async Task ReleaseCustomerLinkAsync(string userId, Guid correlationId)
    {
        var link = await _dbContext.MaxioCustomerLinks
            .FirstOrDefaultAsync(x => x.UserId == userId, CancellationToken.None);
        if (link is null)
        {
            return;
        }

        _dbContext.MaxioCustomerLinks.Remove(link);
        try
        {
            await _dbContext.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(ex, "Could not release customer claim for correlation {CorrelationId}.", correlationId);
        }
    }

    private async Task MarkCustomerLinkUnknownAsync(string userId, Guid correlationId)
    {
        var link = await _dbContext.MaxioCustomerLinks
            .FirstOrDefaultAsync(x => x.UserId == userId, CancellationToken.None);
        if (link is null)
        {
            return;
        }

        link.MarkUnknown(DateTimeOffset.UtcNow);
        try
        {
            await _dbContext.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(ex, "Could not mark customer claim unknown for correlation {CorrelationId}.", correlationId);
        }
    }

    private async Task CompleteSubscriptionClaimAsync(
        string userId,
        int subscriptionId,
        string planHandle,
        Guid correlationId)
    {
        var claim = await _dbContext.MaxioSubscriptionClaims
            .FirstOrDefaultAsync(x => x.UserId == userId, CancellationToken.None);

        if (claim is null)
        {
            claim = new MaxioSubscriptionClaim(
                userId, SubscriptionReference(userId), planHandle, DateTimeOffset.UtcNow);
            _dbContext.MaxioSubscriptionClaims.Add(claim);
        }

        claim.MarkCompleted(subscriptionId, planHandle, DateTimeOffset.UtcNow);
        try
        {
            await _dbContext.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(
                ex,
                "Could not persist completed subscription claim for correlation {CorrelationId}; provider reference remains the source of truth.",
                correlationId);
        }
    }

    private async Task ReleaseSubscriptionClaimAsync(string userId, Guid correlationId)
    {
        var claim = await _dbContext.MaxioSubscriptionClaims
            .FirstOrDefaultAsync(x => x.UserId == userId, CancellationToken.None);
        if (claim is null)
        {
            return;
        }

        _dbContext.MaxioSubscriptionClaims.Remove(claim);
        try
        {
            await _dbContext.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(ex, "Could not release subscription claim for correlation {CorrelationId}.", correlationId);
        }
    }

    private async Task MarkSubscriptionClaimUnknownAsync(string userId, Guid correlationId)
    {
        var claim = await _dbContext.MaxioSubscriptionClaims
            .FirstOrDefaultAsync(x => x.UserId == userId, CancellationToken.None);
        if (claim is null)
        {
            return;
        }

        claim.MarkUnknown(DateTimeOffset.UtcNow);
        try
        {
            await _dbContext.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(ex, "Could not mark subscription claim unknown for correlation {CorrelationId}.", correlationId);
        }
    }

    private async Task<UserContact> ResolveUserContactAsync(string userId, CancellationToken cancellationToken)
    {
        var user = await _userManager.FindByNameAsync(userId);
        var email = !string.IsNullOrWhiteSpace(user?.Email) ? user!.Email! : userId;
        if (!email.Contains('@'))
        {
            email = $"{email}@eshop.local";
        }

        var localPart = email.Split('@')[0];
        var parts = localPart.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
        var firstName = parts.Length > 0 ? parts[0] : "eShop";
        var lastName = parts.Length > 1 ? parts[1] : "User";

        return new UserContact(firstName, lastName, email);
    }

    private SubscriptionProviderException MapProviderStatus(
        HttpStatusCode statusCode,
        string operation,
        Guid correlationId,
        Exception innerException)
    {
        var code = (int)statusCode;
        _logger.LogError(
            innerException,
            "{Operation} failed with HTTP {Status} for correlation {CorrelationId}.",
            operation, code, correlationId);

        if (code is 401 or 403)
        {
            return new SubscriptionProviderException(502, "Billing provider is unavailable.", innerException: innerException);
        }

        if (code == 429)
        {
            return new SubscriptionProviderException(
                503, "Billing provider is temporarily unavailable. Please try again later.", innerException: innerException);
        }

        if (code >= 500)
        {
            return new SubscriptionProviderException(502, "Billing provider is unavailable.", innerException: innerException);
        }

        return new SubscriptionProviderException(502, "Billing provider request failed.", innerException: innerException);
    }

    private SubscriptionProviderException MapDeserializationError(
        ResponseDeserializationException ex,
        string operation,
        Guid correlationId)
    {
        var code = (int)ex.StatusCode;
        _logger.LogError(
            ex,
            "{Operation} returned an unreadable body with HTTP {Status} for correlation {CorrelationId}.",
            operation, code, correlationId);

        if (code is >= 400 and < 500)
        {
            return new SubscriptionProviderException(
                code, "Billing provider rejected the request.", innerException: ex);
        }

        return new SubscriptionProviderException(
            502, "Billing provider returned an unreadable response.", innerException: ex);
    }

    private SubscriptionProviderException MapProviderFailure(
        Exception cause,
        string operation,
        Guid correlationId)
    {
        return cause switch
        {
            SubscriptionProviderException providerException => providerException,
            SdkTimeoutException timeoutException => new SubscriptionProviderException(
                504, "The billing provider did not respond in time.", innerException: timeoutException),
            SdkConnectionException connectionException => new SubscriptionProviderException(
                502, "Billing provider is unavailable.", innerException: connectionException),
            ResponseDeserializationException deserializationException => MapDeserializationError(
                deserializationException, operation, correlationId),
            ApiException apiException => MapProviderStatus(apiException.StatusCode, operation, correlationId, apiException),
            _ => new SubscriptionProviderException(502, "Billing provider request failed.", innerException: cause)
        };
    }

    private static IReadOnlyList<string> ExtractCustomerErrorMessages(CreateCustomerError error)
    {
        var messages = new List<string>();

        if (error.TryGetCustomerErrorResponseModel(out var model) && model.Errors is not null)
        {
            model.Errors.Match(
                onCustomerError: customerError =>
                {
                    if (!string.IsNullOrWhiteSpace(customerError.Customer))
                    {
                        messages.Add(customerError.Customer!);
                    }
                },
                onListOfString: list =>
                {
                    messages.AddRange(list.Where(m => !string.IsNullOrWhiteSpace(m)));
                },
                otherwise: _ => { });
        }

        return messages;
    }

    private static IReadOnlyList<string> ExtractSubscriptionErrorMessages(CreateSubscriptionError error)
    {
        if (error.TryGetErrorListResponseModel(out var model))
        {
            return model.Errors.Where(m => !string.IsNullOrWhiteSpace(m)).ToList();
        }

        return Array.Empty<string>();
    }

    private static SubscriptionPlanInfo ToPlanInfo(Product product)
    {
        return new SubscriptionPlanInfo(
            product.Handle ?? string.Empty,
            product.Name ?? string.Empty,
            product.Description,
            product.PriceInCents,
            ToPrice(product.PriceInCents),
            product.Interval,
            product.IntervalUnit?.Value,
            product.TrialPriceInCents,
            product.TrialInterval,
            product.TrialIntervalUnit?.Value,
            product.ExpirationInterval,
            product.ExpirationIntervalUnit?.Value,
            product.RequireCreditCard,
            product.Taxable);
    }

    private static SubscriptionInfo MapSubscription(
        MaxioSubscription? subscription,
        string? fallbackPlanHandle,
        Product? fallbackPlan,
        int? fallbackCustomerId)
    {
        if (subscription is null)
        {
            return new SubscriptionInfo(
                null, null, fallbackCustomerId, fallbackPlanHandle, fallbackPlan?.Name,
                fallbackPlan?.PriceInCents, ToPrice(fallbackPlan?.PriceInCents),
                null, null, null, null, null, null, null);
        }

        var priceInCents = subscription.ProductPriceInCents
            ?? subscription.Product?.PriceInCents
            ?? fallbackPlan?.PriceInCents;

        return new SubscriptionInfo(
            subscription.Id,
            subscription.Reference,
            subscription.Customer?.Id ?? fallbackCustomerId,
            subscription.Product?.Handle ?? fallbackPlanHandle,
            subscription.Product?.Name ?? fallbackPlan?.Name,
            priceInCents,
            ToPrice(priceInCents),
            subscription.State?.Value,
            subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            subscription.CurrentPeriodEndsAt,
            subscription.ActivatedAt,
            subscription.CreatedAt,
            subscription.ExpiresAt,
            subscription.PaymentCollectionMethod?.Value);
    }

    private static decimal? ToPrice(long? priceInCents) =>
        priceInCents.HasValue ? priceInCents.Value / 100m : null;

    private static bool IsStale(DateTimeOffset createdAt, DateTimeOffset now) =>
        now - createdAt > ClaimLeaseDuration;

    private static string CustomerReference(string userId) => $"eshop-user:{userId}";

    private static string SubscriptionReference(string userId) => $"eshop-sub:{userId}";

    private sealed record UserContact(string FirstName, string LastName, string Email);

    private sealed class CallBudget : IDisposable
    {
        private readonly CancellationTokenSource _cts;
        private readonly CancellationToken _callerToken;
        private readonly DateTimeOffset _deadline;

        public CallBudget(CancellationToken callerToken, TimeSpan total)
        {
            _callerToken = callerToken;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
            _cts.CancelAfter(total);
            _deadline = DateTimeOffset.UtcNow + total;
        }

        public CancellationToken Token => _cts.Token;

        public RequestOptions Options(bool isWrite)
        {
            var remaining = _deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero || _callerToken.IsCancellationRequested)
            {
                throw new OperationCanceledException("The billing call budget was exhausted.", _cts.Token);
            }

            var attemptTimeout = remaining < PerAttemptTimeout ? remaining : PerAttemptTimeout;
            return new RequestOptions
            {
                Timeout = attemptTimeout,
                MaxRetries = isWrite ? 0 : ReadMaxRetries
            };
        }

        public void Dispose() => _cts.Dispose();
    }
}
