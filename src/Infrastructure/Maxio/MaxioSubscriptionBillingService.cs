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
using Microsoft.eShopWeb.ApplicationCore.Entities.Maxio;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private static readonly TimeSpan OperationBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ClaimLease = TimeSpan.FromMinutes(2);
    private const int PlanPageSize = 200;
    private const int MaxPlanPages = 10;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly IUserAccountLookup _users;
    private readonly IOptions<MaxioSettings> _settings;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        CatalogContext db,
        IUserAccountLookup users,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _db = db;
        _users = users;
        _settings = settings;
        _logger = logger;
    }

    public Task<SubscriptionPlansResult> GetPlansAsync(CancellationToken cancellationToken = default) =>
        Bounded(token => GetPlansCoreAsync(token), cancellationToken);

    public Task<SubscribeResult> SubscribeAsync(
        string userName,
        string planHandle,
        CancellationToken cancellationToken = default) =>
        Bounded(token => SubscribeCoreAsync(userName, planHandle, token), cancellationToken);

    public Task<IReadOnlyList<SubscriptionSummary>> GetMySubscriptionsAsync(
        string userName,
        CancellationToken cancellationToken = default) =>
        Bounded(token => GetMySubscriptionsCoreAsync(userName, token), cancellationToken);

    private static async Task<T> Bounded<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(OperationBudget);
        return await operation(cts.Token);
    }

    private async Task<SubscriptionPlansResult> GetPlansCoreAsync(CancellationToken token)
    {
        var plans = new List<SubscriptionPlan>();
        var isPartial = false;
        var productFamilyId = "handle:" + _settings.Value.ProductFamilyHandle;

        try
        {
            for (var page = 1; page <= MaxPlanPages; page++)
            {
                var pageItems = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = productFamilyId,
                        Page = page,
                        PerPage = PlanPageSize
                    },
                    cancellationToken: token);
                var items = pageItems ?? [];
                foreach (var item in items)
                {
                    var product = item?.Product;
                    if (product is null
                        || product.ArchivedAt is not null
                        || string.IsNullOrWhiteSpace(product.Handle))
                    {
                        continue;
                    }

                    plans.Add(MapPlan(product));
                }

                if (items.Count < PlanPageSize)
                {
                    break;
                }

                if (page == MaxPlanPages)
                {
                    isPartial = true;
                }
            }
        }
        catch (ApiException<ListProductsForProductFamilyError> ex)
        {
            var detail = ex.Error.Match(
                onString: value => value,
                otherwise: raw => $"Maxio returned HTTP {(int)raw.StatusCode}.");
            if (ex.StatusCode == HttpStatusCode.NotFound)
            {
                _logger.LogError("Maxio product family was not found for the configured handle.");
                throw new MaxioBillingException("The configured Maxio product family was not found.", innerException: ex);
            }

            _logger.LogWarning(
                "Maxio ListProductsForProductFamily failed with HTTP {StatusCode}: {Detail}",
                (int)ex.StatusCode,
                detail);
            throw new MaxioBillingException(
                "Maxio could not list subscription plans.",
                (int)ex.StatusCode,
                [detail],
                innerException: ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio ListProductsForProductFamily response could not be read.");
            throw new MaxioBillingException(
                "Maxio returned an unreadable subscription plan response.",
                (int)ex.StatusCode,
                innerException: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are not configured.");
            throw new MaxioBillingException("Maxio credentials are not configured.", innerException: ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio ListProductsForProductFamily connection failure.");
            throw new MaxioBillingException("Maxio could not be reached.", isTransportFailure: true, innerException: ex);
        }

        return new SubscriptionPlansResult
        {
            Plans = plans,
            IsPartial = isPartial
        };
    }

    private async Task<SubscribeResult> SubscribeCoreAsync(
        string userName,
        string planHandle,
        CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionPlanNotAvailableException("A plan handle is required.");
        }

        var profile = await _users.FindByUserNameAsync(userName, token);
        if (profile is null)
        {
            throw new SubscriberNotFoundException("The authenticated user account was not found.");
        }

        var plansResult = await GetPlansCoreAsync(token);
        var plan = plansResult.Plans.FirstOrDefault(
            candidate => string.Equals(candidate.PlanHandle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            throw new SubscriptionPlanNotAvailableException($"Plan '{planHandle}' is not available.");
        }

        var userReference = BuildCustomerReference(profile.UserName);
        var subscriptionReference = BuildSubscriptionReference(userReference, plan.PlanHandle);
        var customerId = await EnsureCustomerIdAsync(profile, userReference, token);
        return await EnsureSubscriptionAsync(userReference, plan, subscriptionReference, customerId, token);
    }

    private async Task<int> EnsureCustomerIdAsync(
        SubscriberProfile profile,
        string userReference,
        CancellationToken token)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var existing = await _db.MaxioCustomerClaims.FirstOrDefaultAsync(
                claim => claim.Reference == userReference,
                token);
            if (existing is not null)
            {
                if (existing.Status == MaxioClaimStatus.Completed && existing.MaxioCustomerId is int completedId)
                {
                    return completedId;
                }

                if (existing.Status == MaxioClaimStatus.Pending && IsFresh(existing.UpdatedAt))
                {
                    throw new SubscriptionOperationInProgressException(
                        "Customer enrollment is already in progress. Retry shortly.");
                }

                var settledId = await SettleCustomerClaimAsync(existing, token);
                if (settledId is int id)
                {
                    return id;
                }

                continue;
            }

            var claim = new MaxioCustomerClaim
            {
                Reference = userReference,
                Status = MaxioClaimStatus.Pending,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            _db.MaxioCustomerClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(token);
            }
            catch (Exception ex) when (IsClaimInsertConflict(ex))
            {
                _db.Entry(claim).State = EntityState.Detached;
                continue;
            }

            return await CreateOrAdoptCustomerAsync(profile, userReference, claim, token);
        }

        throw new SubscriptionOperationInProgressException(
            "Customer enrollment is already in progress. Retry shortly.");
    }

    private async Task<int?> SettleCustomerClaimAsync(MaxioCustomerClaim claim, CancellationToken token)
    {
        try
        {
            var customerId = await ReadCustomerIdByReferenceAsync(claim.Reference, token);
            if (customerId is int id)
            {
                await CompleteCustomerClaimAsync(claim, id);
                return id;
            }

            await ReleaseCustomerClaimAsync(claim);
            return null;
        }
        catch (MaxioOutcomeUnknownException)
        {
            await MarkCustomerClaimUnknownAsync(claim);
            throw;
        }
        catch (OperationCanceledException)
        {
            await MarkCustomerClaimUnknownAsync(claim);
            throw;
        }
        catch (MaxioBillingException ex)
        {
            await MarkCustomerClaimUnknownAsync(claim);
            throw new MaxioOutcomeUnknownException(
                "Maxio customer enrollment status could not be confirmed.",
                ex);
        }
        catch (SdkException ex)
        {
            await MarkCustomerClaimUnknownAsync(claim);
            throw new MaxioOutcomeUnknownException(
                "Maxio customer enrollment status could not be confirmed.",
                ex);
        }
    }

    private async Task<int> CreateOrAdoptCustomerAsync(
        SubscriberProfile profile,
        string reference,
        MaxioCustomerClaim claim,
        CancellationToken token)
    {
        int? existingId;
        try
        {
            existingId = await ReadCustomerIdByReferenceAsync(reference, token);
        }
        catch (OperationCanceledException)
        {
            await ReleaseCustomerClaimAsync(claim);
            throw;
        }
        catch (MaxioBillingException ex)
        {
            await ReleaseCustomerClaimAsync(claim);
            if (ex is MaxioOutcomeUnknownException)
            {
                throw new MaxioOutcomeUnknownException("Maxio customer lookup status could not be confirmed.", ex);
            }

            throw;
        }

        if (existingId is int id)
        {
            await CompleteCustomerClaimAsync(claim, id);
            return id;
        }

        try
        {
            var response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = profile.FirstName,
                            LastName = profile.LastName,
                            Email = profile.Email,
                            Reference = reference
                        }
                    }
                },
                new RequestOptions { MaxRetries = 0 },
                token);
            var createdId = response.Customer.Id;
            if (createdId is null)
            {
                var reconciledId = await TryReconcileCustomerForClaimAsync(reference, claim, token);
                if (reconciledId is int adoptedId)
                {
                    await CompleteCustomerClaimAsync(claim, adoptedId);
                    return adoptedId;
                }

                await MarkCustomerClaimUnknownAsync(claim);
                throw new MaxioOutcomeUnknownException("Maxio returned a customer without an identifier.");
            }

            await CompleteCustomerClaimAsync(claim, createdId.Value);
            return createdId.Value;
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            var errors = ExtractCustomerErrors(ex.Error);
            _logger.LogWarning("Maxio CreateCustomer failed with HTTP {StatusCode}.", (int)ex.StatusCode);
            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity || (int)ex.StatusCode >= 500)
            {
                var reconciledId = await TryReconcileCustomerForClaimAsync(reference, claim, token);
                if (reconciledId is int adoptedId)
                {
                    await CompleteCustomerClaimAsync(claim, adoptedId);
                    return adoptedId;
                }

                if ((int)ex.StatusCode >= 500)
                {
                    await MarkCustomerClaimUnknownAsync(claim);
                    throw new MaxioOutcomeUnknownException("Maxio could not confirm customer creation.", ex);
                }
            }

            await ReleaseCustomerClaimAsync(claim);
            throw new MaxioBillingException(
                "Maxio rejected the customer request.",
                (int)ex.StatusCode,
                errors,
                innerException: ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio CreateCustomer response could not be read.");
            if ((int)ex.StatusCode >= 200 && (int)ex.StatusCode < 300)
            {
                var reconciledId = await TryReconcileCustomerForClaimAsync(reference, claim, token);
                if (reconciledId is int adoptedId)
                {
                    await CompleteCustomerClaimAsync(claim, adoptedId);
                    return adoptedId;
                }

                await MarkCustomerClaimUnknownAsync(claim);
                throw new MaxioOutcomeUnknownException("Maxio customer creation status could not be confirmed.", ex);
            }

            await ReleaseCustomerClaimAsync(claim);
            throw new MaxioBillingException(
                "Maxio returned an unreadable error response.",
                (int)ex.StatusCode,
                innerException: ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio CreateCustomer connection failure.");
            var reconciledId = await TryReconcileCustomerForClaimAsync(reference, claim, token);
            if (reconciledId is int adoptedId)
            {
                await CompleteCustomerClaimAsync(claim, adoptedId);
                return adoptedId;
            }

            await ReleaseCustomerClaimAsync(claim);
            throw new MaxioBillingException(
                "Maxio did not respond; the customer was not created.",
                isTransportFailure: true,
                innerException: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are not configured.");
            await ReleaseCustomerClaimAsync(claim);
            throw new MaxioBillingException("Maxio credentials are not configured.", innerException: ex);
        }
        catch (OperationCanceledException)
        {
            await MarkCustomerClaimUnknownAsync(claim);
            throw;
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Maxio CreateCustomer failed.");
            await MarkCustomerClaimUnknownAsync(claim);
            throw new MaxioOutcomeUnknownException("Maxio customer creation status could not be confirmed.", ex);
        }
    }

    private async Task<int?> TryReconcileCustomerForClaimAsync(
        string reference,
        MaxioCustomerClaim claim,
        CancellationToken token)
    {
        try
        {
            return await ReconcileCustomerAfterWriteAsync(reference, token);
        }
        catch (MaxioOutcomeUnknownException)
        {
            await MarkCustomerClaimUnknownAsync(claim);
            throw;
        }
        catch (OperationCanceledException)
        {
            await MarkCustomerClaimUnknownAsync(claim);
            throw;
        }
        catch (MaxioBillingException ex)
        {
            await MarkCustomerClaimUnknownAsync(claim);
            throw new MaxioOutcomeUnknownException("Maxio customer creation status could not be confirmed.", ex);
        }
        catch (SdkException ex)
        {
            await MarkCustomerClaimUnknownAsync(claim);
            throw new MaxioOutcomeUnknownException("Maxio customer creation status could not be confirmed.", ex);
        }
    }

    private async Task<int?> ReconcileCustomerAfterWriteAsync(string reference, CancellationToken token)
    {
        try
        {
            return await ReadCustomerIdByReferenceAsync(reference, token);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (MaxioOutcomeUnknownException)
        {
            throw;
        }
        catch (MaxioBillingException ex)
        {
            throw new MaxioOutcomeUnknownException("Maxio customer creation status could not be confirmed.", ex);
        }
        catch (SdkException ex)
        {
            throw new MaxioOutcomeUnknownException("Maxio customer creation status could not be confirmed.", ex);
        }
    }

    private async Task<int?> ReadCustomerIdByReferenceAsync(string reference, CancellationToken token)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: token);
            var id = response.Customer.Id;
            if (id is null)
            {
                throw new MaxioOutcomeUnknownException("Maxio returned a customer without an identifier.");
            }

            return id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning("Maxio ReadCustomerByReference failed with HTTP {StatusCode}.", (int)ex.StatusCode);
            throw new MaxioBillingException(
                "Maxio could not read the customer.",
                (int)ex.StatusCode,
                innerException: ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio ReadCustomerByReference response could not be read.");
            throw new MaxioOutcomeUnknownException("Maxio returned an unreadable customer response.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are not configured.");
            throw new MaxioBillingException("Maxio credentials are not configured.", innerException: ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio ReadCustomerByReference connection failure.");
            throw new MaxioBillingException("Maxio could not be reached.", isTransportFailure: true, innerException: ex);
        }
    }

    private async Task<SubscribeResult> EnsureSubscriptionAsync(
        string userReference,
        SubscriptionPlan plan,
        string reference,
        int customerId,
        CancellationToken token)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var existing = await _db.MaxioSubscriptionClaims.FirstOrDefaultAsync(
                claim => claim.Reference == reference,
                token);
            if (existing is not null)
            {
                if (existing.Status == MaxioClaimStatus.Completed && existing.MaxioSubscriptionId is int existingId)
                {
                    var existingSubscription = await ReadSubscriptionForCompletedClaimAsync(existingId, token);
                    if (existingSubscription is not null)
                    {
                        return new SubscribeResult
                        {
                            Subscription = MapSubscription(existingSubscription, plan, existing),
                            Created = false
                        };
                    }

                    await ReleaseSubscriptionClaimAsync(existing);
                    continue;
                }

                if (existing.Status == MaxioClaimStatus.Pending && IsFresh(existing.UpdatedAt))
                {
                    throw new SubscriptionOperationInProgressException(
                        "Subscription enrollment is already in progress. Retry shortly.");
                }

                var settled = await SettleSubscriptionClaimAsync(existing, token);
                if (settled is not null)
                {
                    return new SubscribeResult
                    {
                        Subscription = MapSubscription(settled, plan, existing),
                        Created = false
                    };
                }

                continue;
            }

            var claim = new MaxioSubscriptionClaim
            {
                Reference = reference,
                UserReference = userReference,
                PlanHandle = plan.PlanHandle,
                MaxioCustomerId = customerId,
                Status = MaxioClaimStatus.Pending,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            _db.MaxioSubscriptionClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(token);
            }
            catch (Exception ex) when (IsClaimInsertConflict(ex))
            {
                _db.Entry(claim).State = EntityState.Detached;
                continue;
            }

            var created = await CreateSubscriptionAsync(plan, reference, customerId, claim, token);
            return new SubscribeResult
            {
                Subscription = created,
                Created = true
            };
        }

        throw new SubscriptionOperationInProgressException(
            "Subscription enrollment is already in progress. Retry shortly.");
    }

    private async Task<Subscription?> SettleSubscriptionClaimAsync(
        MaxioSubscriptionClaim claim,
        CancellationToken token)
    {
        try
        {
            var subscription = await ReconcileSubscriptionAfterWriteAsync(
                claim.Reference,
                claim.MaxioCustomerId,
                token);
            if (subscription is not null)
            {
                if (subscription.Id is int id)
                {
                    await CompleteSubscriptionClaimAsync(claim, id);
                    return subscription;
                }

                await MarkSubscriptionClaimUnknownAsync(claim);
                throw new MaxioOutcomeUnknownException("Maxio returned a subscription without an identifier.");
            }

            await ReleaseSubscriptionClaimAsync(claim);
            return null;
        }
        catch (MaxioOutcomeUnknownException)
        {
            await MarkSubscriptionClaimUnknownAsync(claim);
            throw;
        }
        catch (OperationCanceledException)
        {
            await MarkSubscriptionClaimUnknownAsync(claim);
            throw;
        }
        catch (MaxioBillingException ex)
        {
            await MarkSubscriptionClaimUnknownAsync(claim);
            throw new MaxioOutcomeUnknownException("Maxio subscription status could not be confirmed.", ex);
        }
        catch (SdkException ex)
        {
            await MarkSubscriptionClaimUnknownAsync(claim);
            throw new MaxioOutcomeUnknownException("Maxio subscription status could not be confirmed.", ex);
        }
    }

    private async Task<SubscriptionSummary> CreateSubscriptionAsync(
        SubscriptionPlan plan,
        string reference,
        int customerId,
        MaxioSubscriptionClaim claim,
        CancellationToken token)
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
                            ProductHandle = plan.PlanHandle,
                            CustomerId = customerId,
                            Reference = reference,
                            PaymentCollectionMethod = plan.RequireCreditCard == true
                                ? null
                                : CollectionMethod.Remittance
                        }
                    }
                },
                new RequestOptions { MaxRetries = 0 },
                token);
            var subscription = response.Subscription;
            if (subscription?.Id is int id)
            {
                await CompleteSubscriptionClaimAsync(claim, id);
                return MapSubscription(subscription, plan, claim);
            }

            var reconciled = await TryReconcileSubscriptionForClaimAsync(reference, customerId, claim, token);
            if (reconciled?.Id is int reconciledId)
            {
                await CompleteSubscriptionClaimAsync(claim, reconciledId);
                return MapSubscription(reconciled, plan, claim);
            }

            await MarkSubscriptionClaimUnknownAsync(claim);
            throw new MaxioOutcomeUnknownException("Maxio returned a subscription without an identifier.");
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var errors = ExtractSubscriptionErrors(ex.Error);
            _logger.LogWarning("Maxio CreateSubscription failed with HTTP {StatusCode}.", (int)ex.StatusCode);
            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity || (int)ex.StatusCode >= 500)
            {
                var reconciled = await TryReconcileSubscriptionForClaimAsync(reference, customerId, claim, token);
                if (reconciled?.Id is int reconciledId)
                {
                    await CompleteSubscriptionClaimAsync(claim, reconciledId);
                    return MapSubscription(reconciled, plan, claim);
                }

                if ((int)ex.StatusCode >= 500)
                {
                    await MarkSubscriptionClaimUnknownAsync(claim);
                    throw new MaxioOutcomeUnknownException("Maxio could not confirm subscription creation.", ex);
                }
            }

            await ReleaseSubscriptionClaimAsync(claim);
            throw new MaxioBillingException(
                "Maxio rejected the subscription request.",
                (int)ex.StatusCode,
                errors,
                innerException: ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio CreateSubscription response could not be read.");
            if ((int)ex.StatusCode >= 200 && (int)ex.StatusCode < 300)
            {
                var reconciled = await TryReconcileSubscriptionForClaimAsync(reference, customerId, claim, token);
                if (reconciled?.Id is int reconciledId)
                {
                    await CompleteSubscriptionClaimAsync(claim, reconciledId);
                    return MapSubscription(reconciled, plan, claim);
                }

                await MarkSubscriptionClaimUnknownAsync(claim);
                throw new MaxioOutcomeUnknownException("Maxio subscription creation status could not be confirmed.", ex);
            }

            await ReleaseSubscriptionClaimAsync(claim);
            throw new MaxioBillingException(
                "Maxio returned an unreadable error response.",
                (int)ex.StatusCode,
                innerException: ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio CreateSubscription connection failure.");
            var reconciled = await TryReconcileSubscriptionForClaimAsync(reference, customerId, claim, token);
            if (reconciled?.Id is int reconciledId)
            {
                await CompleteSubscriptionClaimAsync(claim, reconciledId);
                return MapSubscription(reconciled, plan, claim);
            }

            await ReleaseSubscriptionClaimAsync(claim);
            throw new MaxioBillingException(
                "Maxio did not respond; the subscription was not created.",
                isTransportFailure: true,
                innerException: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are not configured.");
            await ReleaseSubscriptionClaimAsync(claim);
            throw new MaxioBillingException("Maxio credentials are not configured.", innerException: ex);
        }
        catch (OperationCanceledException)
        {
            await MarkSubscriptionClaimUnknownAsync(claim);
            throw;
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Maxio CreateSubscription failed.");
            await MarkSubscriptionClaimUnknownAsync(claim);
            throw new MaxioOutcomeUnknownException("Maxio subscription creation status could not be confirmed.", ex);
        }
    }

    private async Task<Subscription?> TryReconcileSubscriptionForClaimAsync(
        string reference,
        int customerId,
        MaxioSubscriptionClaim claim,
        CancellationToken token)
    {
        try
        {
            return await ReconcileSubscriptionAfterWriteAsync(reference, customerId, token);
        }
        catch (MaxioOutcomeUnknownException)
        {
            await MarkSubscriptionClaimUnknownAsync(claim);
            throw;
        }
        catch (OperationCanceledException)
        {
            await MarkSubscriptionClaimUnknownAsync(claim);
            throw;
        }
        catch (MaxioBillingException ex)
        {
            await MarkSubscriptionClaimUnknownAsync(claim);
            throw new MaxioOutcomeUnknownException("Maxio subscription status could not be confirmed.", ex);
        }
        catch (SdkException ex)
        {
            await MarkSubscriptionClaimUnknownAsync(claim);
            throw new MaxioOutcomeUnknownException("Maxio subscription status could not be confirmed.", ex);
        }
    }

    private async Task<Subscription?> ReconcileSubscriptionAfterWriteAsync(
        string reference,
        int customerId,
        CancellationToken token)
    {
        try
        {
            var found = await FindSubscriptionByReferenceAsync(reference, token);
            if (found is not null)
            {
                return found;
            }

            var subscriptions = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: token);
            foreach (var item in subscriptions ?? [])
            {
                var subscription = item?.Subscription;
                if (subscription is not null
                    && string.Equals(subscription.Reference, reference, StringComparison.Ordinal))
                {
                    return subscription;
                }
            }

            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (MaxioOutcomeUnknownException)
        {
            throw;
        }
        catch (SdkException ex)
        {
            throw new MaxioOutcomeUnknownException("Maxio subscription status could not be confirmed.", ex);
        }
    }

    private async Task<Subscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken token)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: token);
            return response.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<SubscriptionSummary>> GetMySubscriptionsCoreAsync(
        string userName,
        CancellationToken token)
    {
        var userReference = BuildCustomerReference(userName);
        await SettleUserClaimsBestEffortAsync(userReference, token);

        var customerId = await ReadCustomerIdByReferenceAsync(userReference, token);
        if (customerId is null)
        {
            return [];
        }

        IReadOnlyList<SubscriptionResponse> subscriptions;
        try
        {
            subscriptions = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value },
                cancellationToken: token);
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning("Maxio ListCustomerSubscriptions failed with HTTP {StatusCode}.", (int)ex.StatusCode);
            throw new MaxioBillingException(
                "Maxio could not list subscriptions.",
                (int)ex.StatusCode,
                innerException: ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio ListCustomerSubscriptions response could not be read.");
            throw new MaxioBillingException(
                "Maxio returned an unreadable subscription list.",
                (int)ex.StatusCode,
                innerException: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are not configured.");
            throw new MaxioBillingException("Maxio credentials are not configured.", innerException: ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio ListCustomerSubscriptions connection failure.");
            throw new MaxioBillingException("Maxio could not be reached.", isTransportFailure: true, innerException: ex);
        }

        var claims = await _db.MaxioSubscriptionClaims
            .AsNoTracking()
            .Where(claim => claim.UserReference == userReference)
            .ToListAsync(token);
        var claimsByReference = claims.ToDictionary(claim => claim.Reference, StringComparer.Ordinal);
        var summaries = new List<SubscriptionSummary>();
        foreach (var item in subscriptions ?? [])
        {
            var subscription = item?.Subscription;
            if (subscription is null)
            {
                continue;
            }

            if (NeedsRefresh(subscription) && subscription.Id is int subscriptionId)
            {
                try
                {
                    var refreshed = await ReadSubscriptionForCompletedClaimAsync(subscriptionId, token);
                    if (refreshed is not null)
                    {
                        subscription = refreshed;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (MaxioBillingException ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Maxio subscription refresh failed for subscription {SubscriptionId}.",
                        subscriptionId);
                }
            }

            claimsByReference.TryGetValue(subscription.Reference ?? string.Empty, out var claim);
            summaries.Add(MapSubscription(subscription, null, claim));
        }

        return summaries;
    }

    private async Task SettleUserClaimsBestEffortAsync(string userReference, CancellationToken token)
    {
        try
        {
            var customerClaim = await _db.MaxioCustomerClaims.FirstOrDefaultAsync(
                claim => claim.Reference == userReference,
                token);
            if (customerClaim is not null
                && (customerClaim.Status == MaxioClaimStatus.Unknown
                    || (customerClaim.Status == MaxioClaimStatus.Pending && !IsFresh(customerClaim.UpdatedAt))))
            {
                try
                {
                    await SettleCustomerClaimAsync(customerClaim, token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(
                        ex,
                        "Maxio customer claim settlement failed for {UserReference}.",
                        userReference);
                }
            }

            var subscriptionClaims = await _db.MaxioSubscriptionClaims
                .Where(claim => claim.UserReference == userReference
                    && (claim.Status == MaxioClaimStatus.Unknown || claim.Status == MaxioClaimStatus.Pending))
                .ToListAsync(token);
            foreach (var claim in subscriptionClaims)
            {
                if (claim.Status == MaxioClaimStatus.Pending && IsFresh(claim.UpdatedAt))
                {
                    continue;
                }

                try
                {
                    await SettleSubscriptionClaimAsync(claim, token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(
                        ex,
                        "Maxio subscription claim settlement failed for {UserReference}.",
                        userReference);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Maxio claim settlement pass failed for {UserReference}.", userReference);
        }
    }

    private async Task<Subscription?> ReadSubscriptionForCompletedClaimAsync(
        int subscriptionId,
        CancellationToken token)
    {
        try
        {
            var response = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: token);
            var subscription = response.Subscription;
            if (subscription is null)
            {
                throw new MaxioBillingException("Maxio returned an unreadable subscription response.");
            }

            return subscription;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning("Maxio ReadSubscription failed with HTTP {StatusCode}.", (int)ex.StatusCode);
            throw new MaxioBillingException(
                "Maxio could not read the subscription.",
                (int)ex.StatusCode,
                innerException: ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio ReadSubscription response could not be read.");
            throw new MaxioBillingException(
                "Maxio returned an unreadable subscription response.",
                (int)ex.StatusCode,
                innerException: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are not configured.");
            throw new MaxioBillingException("Maxio credentials are not configured.", innerException: ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio ReadSubscription connection failure.");
            throw new MaxioBillingException("Maxio could not be reached.", isTransportFailure: true, innerException: ex);
        }
    }

    private async Task CompleteCustomerClaimAsync(MaxioCustomerClaim claim, int customerId)
    {
        claim.MaxioCustomerId = customerId;
        claim.Status = MaxioClaimStatus.Completed;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task MarkCustomerClaimUnknownAsync(MaxioCustomerClaim claim)
    {
        claim.Status = MaxioClaimStatus.Unknown;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseCustomerClaimAsync(MaxioCustomerClaim claim)
    {
        _db.MaxioCustomerClaims.Remove(claim);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task CompleteSubscriptionClaimAsync(MaxioSubscriptionClaim claim, int subscriptionId)
    {
        claim.MaxioSubscriptionId = subscriptionId;
        claim.Status = MaxioClaimStatus.Completed;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task MarkSubscriptionClaimUnknownAsync(MaxioSubscriptionClaim claim)
    {
        claim.Status = MaxioClaimStatus.Unknown;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseSubscriptionClaimAsync(MaxioSubscriptionClaim claim)
    {
        _db.MaxioSubscriptionClaims.Remove(claim);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private static bool IsFresh(DateTimeOffset updatedAt) =>
        DateTimeOffset.UtcNow - updatedAt < ClaimLease;

    private static bool IsClaimInsertConflict(Exception exception) =>
        exception is DbUpdateException
        || (exception is ArgumentException
            && (exception.Message.Contains("same key", StringComparison.OrdinalIgnoreCase)
                || exception.Message.Contains("duplicate", StringComparison.OrdinalIgnoreCase)));

    private static bool NeedsRefresh(Subscription subscription) =>
        subscription.Product is null
        || subscription.ProductPriceInCents is null
        || subscription.State is null
        || (subscription.CurrentPeriodEndsAt is null && subscription.NextAssessmentAt is null);

    private static SubscriptionPlan MapPlan(Product product) =>
        new()
        {
            PlanHandle = product.Handle ?? string.Empty,
            Name = product.Name,
            Description = product.Description,
            PriceInCents = product.PriceInCents,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit?.Value,
            ProductPricePointId = product.ProductPricePointId,
            ProductPricePointHandle = product.ProductPricePointHandle,
            RequireCreditCard = product.RequireCreditCard
        };

    private static SubscriptionSummary MapSubscription(
        Subscription? subscription,
        SubscriptionPlan? plan,
        MaxioSubscriptionClaim? claim)
    {
        var product = subscription?.Product;
        return new SubscriptionSummary
        {
            SubscriptionId = subscription?.Id ?? claim?.MaxioSubscriptionId,
            Reference = subscription?.Reference ?? claim?.Reference,
            PlanHandle = product?.Handle ?? claim?.PlanHandle ?? plan?.PlanHandle,
            PlanName = product?.Name ?? plan?.Name,
            PriceInCents = subscription?.ProductPriceInCents ?? product?.PriceInCents ?? plan?.PriceInCents,
            State = subscription?.State?.Value,
            NextBillingDate = subscription?.CurrentPeriodEndsAt ?? subscription?.NextAssessmentAt,
            NextAssessmentAt = subscription?.NextAssessmentAt,
            CurrentPeriodEndsAt = subscription?.CurrentPeriodEndsAt,
            ActivatedAt = subscription?.ActivatedAt
        };
    }

    private static string BuildCustomerReference(string userName)
    {
        var normalized = (userName ?? string.Empty).Trim().ToLowerInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("eshoponweb:user:" + normalized));
        return "eshop-user-" + Convert.ToHexString(hash).ToLowerInvariant()[..32];
    }

    private static string BuildSubscriptionReference(string userReference, string planHandle)
    {
        var normalizedPlan = (planHandle ?? string.Empty).Trim().ToLowerInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(
            "eshoponweb:subscription:" + userReference + ":" + normalizedPlan));
        return "eshop-sub-" + Convert.ToHexString(hash).ToLowerInvariant()[..32];
    }

    private static IReadOnlyList<string> ExtractCustomerErrors(CreateCustomerError error) =>
        error.Match<IReadOnlyList<string>>(
            onCustomerErrorResponseModel: model => ExtractCustomerErrorModel(model),
            otherwise: raw => new List<string> { $"Maxio returned HTTP {(int)raw.StatusCode}." });

    private static IReadOnlyList<string> ExtractCustomerErrorModel(CustomerErrorResponseModel model)
    {
        if (model.Errors is null)
        {
            return ["Maxio rejected the customer request."];
        }

        return model.Errors.Match<IReadOnlyList<string>>(
            onCustomerError: customerError => string.IsNullOrWhiteSpace(customerError.Customer)
                ? new List<string> { "Maxio rejected the customer request." }
                : new List<string> { customerError.Customer },
            onListOfString: messages => messages.Count == 0
                ? new List<string> { "Maxio rejected the customer request." }
                : messages,
            otherwise: _ => new List<string> { "Maxio rejected the customer request." });
    }

    private static IReadOnlyList<string> ExtractSubscriptionErrors(CreateSubscriptionError error) =>
        error.Match<IReadOnlyList<string>>(
            onErrorListResponseModel: model => model.Errors.Count == 0
                ? new List<string> { "Maxio rejected the subscription request." }
                : model.Errors,
            otherwise: raw => new List<string> { $"Maxio returned HTTP {(int)raw.StatusCode}." });
}
