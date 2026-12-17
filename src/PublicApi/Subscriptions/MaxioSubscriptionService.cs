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
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioSubscriptionService : IMaxioSubscriptionService
{
    private static readonly TimeSpan TotalRequestBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PendingClaimStaleAfter = TimeSpan.FromMinutes(2);
    private const int PlanPageSize = 200;
    private const int MaxPlanPages = 10;

    private readonly CatalogContext _db;
    private readonly MaxioAdvancedBillingClient _client;
    private readonly ILogger<MaxioSubscriptionService> _logger;
    private readonly IOptions<MaxioOptions> _options;
    private readonly UserManager<ApplicationUser> _userManager;

    public MaxioSubscriptionService(
        CatalogContext db,
        MaxioAdvancedBillingClient client,
        ILogger<MaxioSubscriptionService> logger,
        IOptions<MaxioOptions> options,
        UserManager<ApplicationUser> userManager)
    {
        _db = db;
        _client = client;
        _logger = logger;
        _options = options;
        _userManager = userManager;
    }

    public Task<SubscriptionPlansResult> GetPlansAsync(Guid correlationId, CancellationToken cancellationToken)
    {
        return ExecuteWithBudgetAsync(
            token => LoadPlansAsync(token, correlationId),
            correlationId,
            cancellationToken);
    }

    public Task<SubscriptionDto> SubscribeAsync(
        string userReference,
        string? email,
        string planHandle,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userReference))
        {
            throw new MaxioBillingException("The authenticated user could not be identified.", 401);
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new MaxioBillingException("planHandle is required.", 400);
        }

        var normalizedPlanHandle = planHandle.Trim();

        return ExecuteWithBudgetAsync(
            token => SubscribeInternalAsync(userReference, email, normalizedPlanHandle, correlationId, token),
            correlationId,
            cancellationToken);
    }

    public Task<IReadOnlyList<SubscriptionDto>> GetSubscriptionsAsync(
        string userReference,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userReference))
        {
            throw new MaxioBillingException("The authenticated user could not be identified.", 401);
        }

        return ExecuteWithBudgetAsync(
            token => GetSubscriptionsInternalAsync(userReference, correlationId, token),
            correlationId,
            cancellationToken);
    }

    private async Task<T> ExecuteWithBudgetAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TotalRequestBudget);
        try
        {
            return await operation(cts.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex,
                "Maxio billing operation exceeded the {BudgetSeconds}s request budget. CorrelationId={CorrelationId}",
                TotalRequestBudget.TotalSeconds,
                correlationId);
            throw new MaxioBillingException(
                "The billing provider did not respond within the allowed time.",
                504,
                innerException: ex);
        }
    }

    private async Task<SubscriptionPlansResult> LoadPlansAsync(CancellationToken token, Guid correlationId)
    {
        var plans = new List<SubscriptionPlanDto>();
        var isTruncated = false;
        var productFamilyId = "handle:" + _options.Value.ProductFamilyHandle.Trim();

        for (var page = 1; page <= MaxPlanPages; page++)
        {
            IReadOnlyList<ProductResponse> response;
            try
            {
                response = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = productFamilyId,
                        Page = page,
                        PerPage = PlanPageSize
                    },
                    cancellationToken: token);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                var detail = ex.Error.Match(
                    onString: value => value,
                    otherwise: raw => SafeBody(raw));
                throw MapProviderFailure(
                    "ListProductsForProductFamily",
                    (int)ex.StatusCode,
                    detail,
                    ex,
                    correlationId);
            }
            catch (ResponseDeserializationException ex)
            {
                throw MapProviderFailure(
                    "ListProductsForProductFamily",
                    (int)ex.StatusCode,
                    null,
                    ex,
                    correlationId);
            }
            catch (SdkConnectionException ex)
            {
                throw MapProviderFailure(
                    "ListProductsForProductFamily",
                    null,
                    null,
                    ex,
                    correlationId);
            }
            catch (AuthSchemeException ex)
            {
                throw MapProviderFailure(
                    "ListProductsForProductFamily",
                    null,
                    null,
                    ex,
                    correlationId);
            }
            catch (ApiException ex)
            {
                throw MapProviderFailure(
                    "ListProductsForProductFamily",
                    (int)ex.StatusCode,
                    null,
                    ex,
                    correlationId);
            }

            var pageItems = response ?? Array.Empty<ProductResponse>();
            foreach (var item in pageItems)
            {
                var product = item.Product;
                if (product is null || product.ArchivedAt is not null)
                {
                    continue;
                }

                plans.Add(MapPlan(product));
            }

            if (pageItems.Count < PlanPageSize)
            {
                break;
            }

            if (page == MaxPlanPages)
            {
                isTruncated = true;
                _logger.LogWarning(
                    "Maxio product family listing reached the page cap of {MaxPlanPages} pages; the returned plan list is truncated. CorrelationId={CorrelationId}",
                    MaxPlanPages,
                    correlationId);
            }
        }

        return new SubscriptionPlansResult
        {
            Plans = plans,
            IsTruncated = isTruncated
        };
    }

    private async Task<SubscriptionDto> SubscribeInternalAsync(
        string userReference,
        string? email,
        string planHandle,
        Guid correlationId,
        CancellationToken token)
    {
        var plansResult = await LoadPlansAsync(token, correlationId);
        var plan = plansResult.Plans.FirstOrDefault(p =>
            string.Equals(p.Handle, planHandle, StringComparison.Ordinal));

        if (plan is null)
        {
            throw new MaxioBillingException("The requested plan is not available.", 400);
        }

        var claimKey = BuildClaimKey(userReference, planHandle);
        var existing = await _db.MaxioSubscriptionRecords
            .AsNoTracking()
            .FirstOrDefaultAsync(record => record.ClaimKey == claimKey, token);

        if (existing is not null)
        {
            var resolved = await TryResolveExistingSubscriptionAsync(existing, correlationId, token);
            if (resolved is not null)
            {
                return resolved;
            }
        }

        var customerId = await EnsureCustomerAsync(userReference, email, correlationId, token);
        var now = DateTimeOffset.UtcNow;
        var subscriptionReference = BuildSubscriptionReference(userReference, planHandle);

        var claim = new MaxioSubscriptionRecord
        {
            ClaimKey = claimKey,
            UserReference = userReference,
            PlanHandle = planHandle,
            SubscriptionReference = subscriptionReference,
            MaxioCustomerId = customerId,
            PlanName = plan.Name,
            PriceInCents = plan.PriceInCents,
            ProductPricePointId = plan.ProductPricePointId,
            Status = MaxioClaimStatus.Pending,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };

        try
        {
            _db.MaxioSubscriptionRecords.Add(claim);
            await _db.SaveChangesAsync(token);
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return await ResolveSubscriptionClaimConflictAsync(claimKey, correlationId, token);
        }

        return await CreateSubscriptionWithClaimAsync(claim, customerId, planHandle, correlationId, token);
    }

    private async Task<SubscriptionDto> CreateSubscriptionWithClaimAsync(
        MaxioSubscriptionRecord claim,
        int customerId,
        string planHandle,
        Guid correlationId,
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
                            ProductHandle = planHandle,
                            CustomerId = customerId,
                            Reference = claim.SubscriptionReference,
                            PaymentCollectionMethod = CollectionMethod.Remittance
                        }
                    }
                },
                requestOptions: new RequestOptions { MaxRetries = 0 },
                cancellationToken: token);

            var subscription = response.Subscription;
            if (subscription is null || !subscription.Id.HasValue)
            {
                return await ReconcileSubscriptionCreationAsync(
                    claim,
                    customerId,
                    correlationId,
                    token,
                    null,
                    "The billing provider returned an empty subscription response.");
            }

            return await CompleteSubscriptionClaimAsync(claim.ClaimKey, subscription, customerId, correlationId, token);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var detail = ex.Error.Match(
                onErrorListResponseModel: model => string.Join("; ", model.Errors),
                otherwise: raw => SafeBody(raw));
            var mapped = MapProviderFailure(
                "CreateSubscription",
                (int)ex.StatusCode,
                detail,
                ex,
                correlationId);
            await ReleaseSubscriptionClaimAsync(claim.ClaimKey, token);
            throw mapped;
        }
        catch (ResponseDeserializationException ex)
        {
            if (IsSuccessStatusCode((int)ex.StatusCode))
            {
                return await ReconcileSubscriptionCreationAsync(
                    claim,
                    customerId,
                    correlationId,
                    token,
                    ex,
                    "The billing provider returned an unreadable subscription response.");
            }

            var mapped = MapProviderFailure(
                "CreateSubscription",
                (int)ex.StatusCode,
                null,
                ex,
                correlationId);
            await ReleaseSubscriptionClaimAsync(claim.ClaimKey, token);
            throw mapped;
        }
        catch (SdkConnectionException ex)
        {
            return await ReconcileSubscriptionCreationAsync(
                claim,
                customerId,
                correlationId,
                token,
                ex,
                "The subscription request could not be confirmed.");
        }
        catch (AuthSchemeException ex)
        {
            var mapped = MapProviderFailure("CreateSubscription", null, null, ex, correlationId);
            await ReleaseSubscriptionClaimAsync(claim.ClaimKey, token);
            throw mapped;
        }
        catch (ApiException ex)
        {
            var mapped = MapProviderFailure(
                "CreateSubscription",
                (int)ex.StatusCode,
                null,
                ex,
                correlationId);
            await ReleaseSubscriptionClaimAsync(claim.ClaimKey, token);
            throw mapped;
        }
    }

    private async Task<SubscriptionDto> ReconcileSubscriptionCreationAsync(
        MaxioSubscriptionRecord claim,
        int customerId,
        Guid correlationId,
        CancellationToken token,
        Exception? original,
        string unknownMessage)
    {
        var lookup = await TryFindSubscriptionAsync(claim.SubscriptionReference, correlationId, token);
        if (lookup.Kind == LookupKind.Found && lookup.Subscription is not null)
        {
            _logger.LogInformation(
                "Reconciled Maxio subscription {MaxioSubscriptionId} for customer {MaxioCustomerId} after an ambiguous create. CorrelationId={CorrelationId}",
                lookup.Subscription.Id,
                customerId,
                correlationId);
            return await CompleteSubscriptionClaimAsync(claim.ClaimKey, lookup.Subscription, customerId, correlationId, token);
        }

        if (lookup.Kind == LookupKind.NotFound)
        {
            await ReleaseSubscriptionClaimAsync(claim.ClaimKey, token);
            if (original is not null)
            {
                throw MapProviderFailure(
                    "CreateSubscription",
                    original is ResponseDeserializationException rde ? (int)rde.StatusCode : null,
                    null,
                    original,
                    correlationId);
            }

            throw new MaxioBillingException(unknownMessage, 502, isUnknownOutcome: true);
        }

        await MarkSubscriptionClaimUnknownAsync(claim.ClaimKey, token);
        _logger.LogError(original,
            "Maxio subscription creation outcome remains unknown for subscription reference {SubscriptionReference}. CorrelationId={CorrelationId}",
            claim.SubscriptionReference,
            correlationId);
        throw new MaxioBillingException(
            "The billing provider could not be reached and the subscription creation outcome could not be confirmed.",
            502,
            isUnknownOutcome: true,
            innerException: original ?? lookup.Exception);
    }

    private async Task<SubscriptionDto?> TryResolveExistingSubscriptionAsync(
        MaxioSubscriptionRecord existing,
        Guid correlationId,
        CancellationToken token)
    {
        if (string.Equals(existing.Status, MaxioClaimStatus.Completed, StringComparison.Ordinal)
            && existing.MaxioSubscriptionId.HasValue)
        {
            return MapRecord(existing);
        }

        var isStale = DateTimeOffset.UtcNow - existing.UpdatedAtUtc >= PendingClaimStaleAfter;
        var lookup = await TryFindSubscriptionAsync(existing.SubscriptionReference, correlationId, token);
        if (lookup.Kind == LookupKind.Found && lookup.Subscription is not null)
        {
            return await CompleteSubscriptionClaimAsync(
                existing.ClaimKey,
                lookup.Subscription,
                existing.MaxioCustomerId,
                correlationId,
                token);
        }

        if (lookup.Kind == LookupKind.Error)
        {
            throw lookup.Exception ?? new MaxioBillingException(
                "The billing provider is temporarily unavailable.",
                502);
        }

        if (!isStale)
        {
            throw new MaxioBillingException(
                "A subscription request for this plan is already in progress.",
                409);
        }

        await ReleaseSubscriptionClaimAsync(existing.ClaimKey, token);
        return null;
    }

    private async Task<SubscriptionDto> ResolveSubscriptionClaimConflictAsync(
        string claimKey,
        Guid correlationId,
        CancellationToken token)
    {
        var existing = await _db.MaxioSubscriptionRecords
            .AsNoTracking()
            .FirstOrDefaultAsync(record => record.ClaimKey == claimKey, token);

        if (existing is null)
        {
            throw new MaxioBillingException(
                "A subscription request for this plan is already in progress.",
                409);
        }

        var resolved = await TryResolveExistingSubscriptionAsync(existing, correlationId, token);
        if (resolved is not null)
        {
            return resolved;
        }

        throw new MaxioBillingException(
            "A subscription request for this plan is already in progress.",
            409);
    }

    private async Task<int> EnsureCustomerAsync(
        string userReference,
        string? email,
        Guid correlationId,
        CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        var existing = await _db.MaxioCustomerRecords
            .AsNoTracking()
            .FirstOrDefaultAsync(record => record.Reference == userReference, token);

        if (existing is not null)
        {
            if (existing.MaxioCustomerId.HasValue)
            {
                return existing.MaxioCustomerId.Value;
            }

            var isStale = now - existing.UpdatedAtUtc >= PendingClaimStaleAfter;
            if (!isStale)
            {
                throw new MaxioBillingException(
                    "A subscription request for this account is already in progress.",
                    409);
            }

            var lookup = await TryReadCustomerByReferenceAsync(userReference, correlationId, token);
            if (lookup.Kind == LookupKind.Found)
            {
                await CompleteCustomerClaimAsync(userReference, lookup.Id, token);
                return lookup.Id;
            }

            if (lookup.Kind == LookupKind.Error)
            {
                throw lookup.Exception ?? new MaxioBillingException(
                    "The billing provider is temporarily unavailable.",
                    502);
            }

            await ReleaseCustomerClaimAsync(userReference, token);
        }

        var claim = new MaxioCustomerRecord
        {
            Reference = userReference,
            Status = MaxioClaimStatus.Pending,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };

        try
        {
            _db.MaxioCustomerRecords.Add(claim);
            await _db.SaveChangesAsync(token);
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return await ResolveCustomerClaimConflictAsync(userReference, correlationId, token);
        }

        var readResult = await TryReadCustomerByReferenceAsync(userReference, correlationId, token);
        if (readResult.Kind == LookupKind.Found)
        {
            await CompleteCustomerClaimAsync(userReference, readResult.Id, token);
            return readResult.Id;
        }

        if (readResult.Kind == LookupKind.Error)
        {
            await ReleaseCustomerClaimAsync(userReference, token);
            throw readResult.Exception ?? new MaxioBillingException(
                "The billing provider is temporarily unavailable.",
                502);
        }

        var resolvedEmail = await ResolveEmailAsync(userReference, email);
        var profile = BuildCustomerProfile(userReference, resolvedEmail);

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
                            Reference = userReference
                        }
                    }
                },
                requestOptions: new RequestOptions { MaxRetries = 0 },
                cancellationToken: token);

            var customerId = response.Customer.Id;
            if (!customerId.HasValue)
            {
                return await ReconcileCustomerCreationAsync(
                    userReference,
                    correlationId,
                    token,
                    null,
                    "The billing provider returned an empty customer response.");
            }

            await CompleteCustomerClaimAsync(userReference, customerId.Value, token);
            _logger.LogInformation(
                "Maxio customer {MaxioCustomerId} ensured for subscription checkout. CorrelationId={CorrelationId}",
                customerId.Value,
                correlationId);
            return customerId.Value;
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            var detail = ex.Error.Match(
                onCustomerErrorResponseModel: model => DescribeCustomerErrors(model),
                otherwise: raw => SafeBody(raw));
            var mapped = MapProviderFailure(
                "CreateCustomer",
                (int)ex.StatusCode,
                detail,
                ex,
                correlationId);
            await ReleaseCustomerClaimAsync(userReference, token);
            throw mapped;
        }
        catch (ResponseDeserializationException ex)
        {
            if (IsSuccessStatusCode((int)ex.StatusCode))
            {
                return await ReconcileCustomerCreationAsync(
                    userReference,
                    correlationId,
                    token,
                    ex,
                    "The billing provider returned an unreadable customer response.");
            }

            var mapped = MapProviderFailure(
                "CreateCustomer",
                (int)ex.StatusCode,
                null,
                ex,
                correlationId);
            await ReleaseCustomerClaimAsync(userReference, token);
            throw mapped;
        }
        catch (SdkConnectionException ex)
        {
            return await ReconcileCustomerCreationAsync(
                userReference,
                correlationId,
                token,
                ex,
                "The customer request could not be confirmed.");
        }
        catch (AuthSchemeException ex)
        {
            var mapped = MapProviderFailure("CreateCustomer", null, null, ex, correlationId);
            await ReleaseCustomerClaimAsync(userReference, token);
            throw mapped;
        }
        catch (ApiException ex)
        {
            var mapped = MapProviderFailure(
                "CreateCustomer",
                (int)ex.StatusCode,
                null,
                ex,
                correlationId);
            await ReleaseCustomerClaimAsync(userReference, token);
            throw mapped;
        }
    }

    private async Task<int> ResolveCustomerClaimConflictAsync(
        string userReference,
        Guid correlationId,
        CancellationToken token)
    {
        var existing = await _db.MaxioCustomerRecords
            .AsNoTracking()
            .FirstOrDefaultAsync(record => record.Reference == userReference, token);

        if (existing?.MaxioCustomerId is int customerId)
        {
            return customerId;
        }

        if (existing is null)
        {
            throw new MaxioBillingException(
                "A subscription request for this account is already in progress.",
                409);
        }

        var lookup = await TryReadCustomerByReferenceAsync(userReference, correlationId, token);
        if (lookup.Kind == LookupKind.Found)
        {
            await CompleteCustomerClaimAsync(userReference, lookup.Id, token);
            return lookup.Id;
        }

        if (lookup.Kind == LookupKind.NotFound)
        {
            throw new MaxioBillingException(
                "A subscription request for this account is already in progress.",
                409);
        }

        throw lookup.Exception ?? new MaxioBillingException(
            "The billing provider is temporarily unavailable.",
            502);
    }

    private async Task<int> ReconcileCustomerCreationAsync(
        string userReference,
        Guid correlationId,
        CancellationToken token,
        Exception? original,
        string unknownMessage)
    {
        var lookup = await TryReadCustomerByReferenceAsync(userReference, correlationId, token);
        if (lookup.Kind == LookupKind.Found)
        {
            await CompleteCustomerClaimAsync(userReference, lookup.Id, token);
            _logger.LogInformation(
                "Reconciled Maxio customer {MaxioCustomerId} after an ambiguous create. CorrelationId={CorrelationId}",
                lookup.Id,
                correlationId);
            return lookup.Id;
        }

        if (lookup.Kind == LookupKind.NotFound)
        {
            await ReleaseCustomerClaimAsync(userReference, token);
            if (original is not null)
            {
                throw MapProviderFailure(
                    "CreateCustomer",
                    original is ResponseDeserializationException rde ? (int)rde.StatusCode : null,
                    null,
                    original,
                    correlationId);
            }

            throw new MaxioBillingException(unknownMessage, 502, isUnknownOutcome: true);
        }

        await MarkCustomerClaimUnknownAsync(userReference, token);
        _logger.LogError(original,
            "Maxio customer creation outcome remains unknown. CorrelationId={CorrelationId}",
            correlationId);
        throw new MaxioBillingException(
            "The billing provider could not be reached and the customer creation outcome could not be confirmed.",
            502,
            isUnknownOutcome: true,
            innerException: original ?? lookup.Exception);
    }

    private async Task<IReadOnlyList<SubscriptionDto>> GetSubscriptionsInternalAsync(
        string userReference,
        Guid correlationId,
        CancellationToken token)
    {
        var lookup = await TryReadCustomerByReferenceAsync(userReference, correlationId, token);
        if (lookup.Kind == LookupKind.NotFound)
        {
            return Array.Empty<SubscriptionDto>();
        }

        if (lookup.Kind == LookupKind.Error)
        {
            throw lookup.Exception ?? new MaxioBillingException(
                "The billing provider is temporarily unavailable.",
                502);
        }

        var customerId = lookup.Id;
        IReadOnlyList<SubscriptionResponse> responses;
        try
        {
            responses = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: token);
        }
        catch (ApiException<RawError> ex)
        {
            throw MapProviderFailure(
                "ListCustomerSubscriptions",
                (int)ex.StatusCode,
                SafeBody(ex.Error),
                ex,
                correlationId);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MapProviderFailure(
                "ListCustomerSubscriptions",
                (int)ex.StatusCode,
                null,
                ex,
                correlationId);
        }
        catch (SdkConnectionException ex)
        {
            throw MapProviderFailure(
                "ListCustomerSubscriptions",
                null,
                null,
                ex,
                correlationId);
        }
        catch (AuthSchemeException ex)
        {
            throw MapProviderFailure(
                "ListCustomerSubscriptions",
                null,
                null,
                ex,
                correlationId);
        }
        catch (ApiException ex)
        {
            throw MapProviderFailure(
                "ListCustomerSubscriptions",
                (int)ex.StatusCode,
                null,
                ex,
                correlationId);
        }

        var subscriptions = new List<SubscriptionDto>();
        foreach (var response in responses ?? Array.Empty<SubscriptionResponse>())
        {
            if (response?.Subscription is null)
            {
                continue;
            }

            subscriptions.Add(MapLiveSubscription(response.Subscription, customerId));
        }

        return subscriptions;
    }

    private async Task<(LookupKind Kind, int Id, MaxioBillingException? Exception)> TryReadCustomerByReferenceAsync(
        string reference,
        Guid correlationId,
        CancellationToken token)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: token);

            if (response.Customer.Id is not int customerId)
            {
                _logger.LogError(
                    "Maxio customer lookup returned no customer id. CorrelationId={CorrelationId}",
                    correlationId);
                return (
                    LookupKind.Error,
                    0,
                    new MaxioBillingException(
                        "The billing provider returned an unreadable customer response.",
                        502));
            }

            return (LookupKind.Found, customerId, null);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return (LookupKind.NotFound, 0, null);
        }
        catch (ApiException<RawError> ex)
        {
            return (
                LookupKind.Error,
                0,
                MapProviderFailure(
                    "ReadCustomerByReference",
                    (int)ex.StatusCode,
                    SafeBody(ex.Error),
                    ex,
                    correlationId));
        }
        catch (ResponseDeserializationException ex)
        {
            return (
                LookupKind.Error,
                0,
                MapProviderFailure(
                    "ReadCustomerByReference",
                    (int)ex.StatusCode,
                    null,
                    ex,
                    correlationId));
        }
        catch (SdkConnectionException ex)
        {
            return (
                LookupKind.Error,
                0,
                MapProviderFailure(
                    "ReadCustomerByReference",
                    null,
                    null,
                    ex,
                    correlationId));
        }
        catch (AuthSchemeException ex)
        {
            return (
                LookupKind.Error,
                0,
                MapProviderFailure(
                    "ReadCustomerByReference",
                    null,
                    null,
                    ex,
                    correlationId));
        }
        catch (ApiException ex)
        {
            return (
                LookupKind.Error,
                0,
                MapProviderFailure(
                    "ReadCustomerByReference",
                    (int)ex.StatusCode,
                    null,
                    ex,
                    correlationId));
        }
    }

    private async Task<(LookupKind Kind, Subscription? Subscription, MaxioBillingException? Exception)> TryFindSubscriptionAsync(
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
                _logger.LogError(
                    "Maxio subscription lookup returned no subscription. CorrelationId={CorrelationId}",
                    correlationId);
                return (
                    LookupKind.Error,
                    null,
                    new MaxioBillingException(
                        "The billing provider returned an empty subscription response.",
                        502));
            }

            return (LookupKind.Found, response.Subscription, null);
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            var isNotFound = false;
            var detail = ex.Error.Match(
                onNoContent: raw =>
                {
                    isNotFound = true;
                    return SafeBody(raw);
                },
                otherwise: raw => SafeBody(raw));

            if (isNotFound)
            {
                return (LookupKind.NotFound, null, null);
            }

            return (
                LookupKind.Error,
                null,
                MapProviderFailure(
                    "FindSubscription",
                    (int)ex.StatusCode,
                    detail,
                    ex,
                    correlationId));
        }
        catch (ResponseDeserializationException ex)
        {
            return (
                LookupKind.Error,
                null,
                MapProviderFailure(
                    "FindSubscription",
                    (int)ex.StatusCode,
                    null,
                    ex,
                    correlationId));
        }
        catch (SdkConnectionException ex)
        {
            return (
                LookupKind.Error,
                null,
                MapProviderFailure(
                    "FindSubscription",
                    null,
                    null,
                    ex,
                    correlationId));
        }
        catch (AuthSchemeException ex)
        {
            return (
                LookupKind.Error,
                null,
                MapProviderFailure(
                    "FindSubscription",
                    null,
                    null,
                    ex,
                    correlationId));
        }
        catch (ApiException ex)
        {
            return (
                LookupKind.Error,
                null,
                MapProviderFailure(
                    "FindSubscription",
                    (int)ex.StatusCode,
                    null,
                    ex,
                    correlationId));
        }
    }

    private async Task CompleteCustomerClaimAsync(string reference, int customerId, CancellationToken token)
    {
        var record = await _db.MaxioCustomerRecords
            .FirstOrDefaultAsync(row => row.Reference == reference, token);
        if (record is null)
        {
            return;
        }

        record.MaxioCustomerId = customerId;
        record.Status = MaxioClaimStatus.Completed;
        record.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(token);
    }

    private async Task MarkCustomerClaimUnknownAsync(string reference, CancellationToken token)
    {
        var record = await _db.MaxioCustomerRecords
            .FirstOrDefaultAsync(row => row.Reference == reference, token);
        if (record is null)
        {
            return;
        }

        record.Status = MaxioClaimStatus.Unknown;
        record.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(token);
    }

    private async Task ReleaseCustomerClaimAsync(string reference, CancellationToken token)
    {
        var record = await _db.MaxioCustomerRecords
            .FirstOrDefaultAsync(row => row.Reference == reference, token);
        if (record is null)
        {
            return;
        }

        _db.MaxioCustomerRecords.Remove(record);
        await _db.SaveChangesAsync(token);
    }

    private async Task<SubscriptionDto> CompleteSubscriptionClaimAsync(
        string claimKey,
        Subscription subscription,
        int customerId,
        Guid correlationId,
        CancellationToken token)
    {
        var record = await _db.MaxioSubscriptionRecords
            .FirstOrDefaultAsync(row => row.ClaimKey == claimKey, token);
        if (record is null)
        {
            throw new MaxioBillingException("The subscription record could not be located.", 500);
        }

        if (!subscription.Id.HasValue)
        {
            throw new MaxioBillingException("The billing provider returned a subscription without an id.", 502);
        }

        record.MaxioSubscriptionId = subscription.Id;
        record.MaxioCustomerId = customerId;
        record.State = subscription.State?.Value;
        record.PriceInCents = subscription.ProductPriceInCents ?? record.PriceInCents;
        record.PlanName = subscription.Product?.Name ?? record.PlanName;
        record.NextBillingDate = subscription.NextAssessmentAt
            ?? subscription.CurrentPeriodEndsAt
            ?? record.NextBillingDate;
        record.CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt ?? record.CurrentPeriodEndsAt;
        record.ProductPricePointId = subscription.ProductPricePointId ?? record.ProductPricePointId;
        record.Status = MaxioClaimStatus.Completed;
        record.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(token);

        _logger.LogInformation(
            "Maxio subscription {MaxioSubscriptionId} created for customer {MaxioCustomerId} on plan {PlanHandle} in state {State}. CorrelationId={CorrelationId}",
            record.MaxioSubscriptionId,
            record.MaxioCustomerId,
            record.PlanHandle,
            record.State,
            correlationId);

        return MapRecord(record);
    }

    private async Task MarkSubscriptionClaimUnknownAsync(string claimKey, CancellationToken token)
    {
        var record = await _db.MaxioSubscriptionRecords
            .FirstOrDefaultAsync(row => row.ClaimKey == claimKey, token);
        if (record is null)
        {
            return;
        }

        record.Status = MaxioClaimStatus.Unknown;
        record.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(token);
    }

    private async Task ReleaseSubscriptionClaimAsync(string claimKey, CancellationToken token)
    {
        var record = await _db.MaxioSubscriptionRecords
            .FirstOrDefaultAsync(row => row.ClaimKey == claimKey, token);
        if (record is null)
        {
            return;
        }

        _db.MaxioSubscriptionRecords.Remove(record);
        await _db.SaveChangesAsync(token);
    }

    private async Task<string> ResolveEmailAsync(string userReference, string? providedEmail)
    {
        if (!string.IsNullOrWhiteSpace(providedEmail))
        {
            return providedEmail.Trim();
        }

        var user = await _userManager.FindByNameAsync(userReference);
        if (user is not null && !string.IsNullOrWhiteSpace(user.Email))
        {
            return user.Email.Trim();
        }

        return userReference.Trim();
    }

    private static (string FirstName, string LastName, string Email) BuildCustomerProfile(
        string userReference,
        string resolvedEmail)
    {
        var email = resolvedEmail;
        if (!email.Contains('@'))
        {
            email = $"{email}@eshop.local";
        }

        var localPart = email.Split('@')[0];
        var parts = localPart.Split(
            new[] { '.', '_', '-' },
            StringSplitOptions.RemoveEmptyEntries);

        var firstName = parts.Length > 0 ? parts[0] : "eShop";
        var lastName = parts.Length > 1 ? parts[parts.Length - 1] : "Customer";

        if (string.IsNullOrWhiteSpace(firstName))
        {
            firstName = "eShop";
        }

        if (string.IsNullOrWhiteSpace(lastName))
        {
            lastName = "Customer";
        }

        return (Truncate(firstName, 50), Truncate(lastName, 50), email);
    }

    private static SubscriptionPlanDto MapPlan(Product product)
    {
        return new SubscriptionPlanDto
        {
            Id = product.Id,
            Handle = product.Handle,
            Name = product.Name,
            Description = product.Description,
            PriceInCents = product.PriceInCents,
            Price = product.PriceInCents.HasValue ? product.PriceInCents.Value / 100m : null,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit?.Value,
            ProductPricePointId = product.ProductPricePointId,
            ProductPricePointHandle = product.ProductPricePointHandle,
            DefaultProductPricePointId = product.DefaultProductPricePointId
        };
    }

    private static SubscriptionDto MapRecord(MaxioSubscriptionRecord record)
    {
        return new SubscriptionDto
        {
            SubscriptionId = record.MaxioSubscriptionId,
            SubscriptionReference = record.SubscriptionReference,
            CustomerId = record.MaxioCustomerId,
            PlanHandle = record.PlanHandle,
            PlanName = record.PlanName,
            PriceInCents = record.PriceInCents,
            Price = record.PriceInCents.HasValue ? record.PriceInCents.Value / 100m : null,
            State = record.State,
            NextBillingDate = record.NextBillingDate,
            CurrentPeriodEndsAt = record.CurrentPeriodEndsAt,
            ProductPricePointId = record.ProductPricePointId,
            CreatedAt = record.CreatedAtUtc
        };
    }

    private static SubscriptionDto MapLiveSubscription(Subscription subscription, int customerId)
    {
        var priceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents;
        return new SubscriptionDto
        {
            SubscriptionId = subscription.Id,
            SubscriptionReference = subscription.Reference,
            CustomerId = customerId,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            PriceInCents = priceInCents,
            Price = priceInCents.HasValue ? priceInCents.Value / 100m : null,
            State = subscription.State?.Value,
            NextBillingDate = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            ProductPricePointId = subscription.ProductPricePointId,
            CreatedAt = subscription.CreatedAt
        };
    }

    private MaxioBillingException MapProviderFailure(
        string operation,
        int? providerStatusCode,
        string? providerDetail,
        Exception exception,
        Guid correlationId,
        bool outcomeUnknown = false)
    {
        var detail = Truncate(providerDetail);

        if (exception is AuthSchemeException)
        {
            _logger.LogError(exception,
                "Maxio {Operation} could not authenticate with the configured credentials. CorrelationId={CorrelationId}",
                operation,
                correlationId);
            return new MaxioBillingException(
                "The billing provider credentials are missing or rejected.",
                502,
                providerStatusCode,
                false,
                exception);
        }

        if (exception is ResponseDeserializationException rde)
        {
            var statusCode = (int)rde.StatusCode;
            if (IsSuccessStatusCode(statusCode))
            {
                _logger.LogError(exception,
                    "Maxio {Operation} returned an unreadable success response. StatusCode={ProviderStatusCode} CorrelationId={CorrelationId}",
                    operation,
                    statusCode,
                    correlationId);
                return new MaxioBillingException(
                    "The billing provider returned a response that could not be processed.",
                    502,
                    statusCode,
                    true,
                    exception);
            }

            return MapApiStatusFailure(operation, statusCode, detail, exception, correlationId);
        }

        if (exception is SdkConnectionException)
        {
            _logger.LogError(exception,
                "Maxio {Operation} did not produce a usable response. OutcomeUnknown={OutcomeUnknown} CorrelationId={CorrelationId}",
                operation,
                outcomeUnknown,
                correlationId);
            return new MaxioBillingException(
                "The billing provider could not be reached.",
                502,
                providerStatusCode,
                outcomeUnknown,
                exception);
        }

        if (providerStatusCode is int status)
        {
            return MapApiStatusFailure(operation, status, detail, exception, correlationId);
        }

        _logger.LogError(exception,
            "Maxio {Operation} failed unexpectedly. CorrelationId={CorrelationId}",
            operation,
            correlationId);
        return new MaxioBillingException(
            "The billing provider is temporarily unavailable.",
            502,
            providerStatusCode,
            outcomeUnknown,
            exception);
    }

    private MaxioBillingException MapApiStatusFailure(
        string operation,
        int providerStatusCode,
        string? detail,
        Exception exception,
        Guid correlationId)
    {
        if (providerStatusCode is >= 400 and < 500)
        {
            _logger.LogWarning(exception,
                "Maxio {Operation} rejected the request. ProviderStatusCode={ProviderStatusCode} ProviderDetail={ProviderDetail} CorrelationId={CorrelationId}",
                operation,
                providerStatusCode,
                detail,
                correlationId);

            var callerStatus = providerStatusCode switch
            {
                401 or 403 => 502,
                429 => 503,
                _ => providerStatusCode
            };

            var message = providerStatusCode switch
            {
                401 or 403 => "The billing provider rejected the integration credentials.",
                429 => "The billing provider is rate limiting requests. Please try again shortly.",
                400 or 404 or 422 when !string.IsNullOrWhiteSpace(detail) =>
                    $"The billing provider rejected the request: {detail}",
                400 or 404 or 422 => "The billing provider rejected the request.",
                _ => "The billing provider rejected the request."
            };

            return new MaxioBillingException(
                message,
                callerStatus,
                providerStatusCode,
                false,
                exception);
        }

        _logger.LogError(exception,
            "Maxio {Operation} returned a provider error. ProviderStatusCode={ProviderStatusCode} ProviderDetail={ProviderDetail} CorrelationId={CorrelationId}",
            operation,
            providerStatusCode,
            detail,
            correlationId);
        return new MaxioBillingException(
            "The billing provider is temporarily unavailable.",
            502,
            providerStatusCode,
            false,
            exception);
    }

    private static string DescribeCustomerErrors(CustomerErrorResponseModel model)
    {
        if (model.Errors is null)
        {
            return string.Empty;
        }

        return model.Errors.Match(
            onCustomerError: error => error.Customer ?? string.Empty,
            onListOfString: list => string.Join("; ", list),
            otherwise: _ => string.Empty);
    }

    private static string SafeBody(RawError? error)
    {
        if (error is null)
        {
            return string.Empty;
        }

        try
        {
            return Truncate(error.ReadAsString());
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string Truncate(string? value, int maxLength = 512)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed.Substring(0, maxLength);
    }

    private static bool IsSuccessStatusCode(int statusCode)
    {
        return statusCode >= 200 && statusCode < 300;
    }

    private static string BuildClaimKey(string userReference, string planHandle)
    {
        return $"{userReference}|{planHandle}";
    }

    private static string BuildSubscriptionReference(string userReference, string planHandle)
    {
        var input = $"{userReference}|{planHandle}";
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(input));
        var hex = new StringBuilder(32);
        for (var i = 0; i < 16; i++)
        {
            hex.Append(hash[i].ToString("x2"));
        }

        return "eshop-" + hex;
    }

    private enum LookupKind
    {
        Found,
        NotFound,
        Error
    }
}
