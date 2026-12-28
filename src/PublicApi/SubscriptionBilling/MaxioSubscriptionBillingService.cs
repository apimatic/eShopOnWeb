using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Claims;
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
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MaxioCreateCustomer = MaxioAdvancedBilling.Models.CreateCustomer;
using MaxioCustomerRequest = MaxioAdvancedBilling.Models.CreateCustomerRequest;
using MaxioCreateSubscription = MaxioAdvancedBilling.Models.CreateSubscription;
using MaxioSubscriptionRequest = MaxioAdvancedBilling.Models.CreateSubscriptionRequest;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

public sealed class MaxioSubscriptionBillingService
{
    private const int MaxProductPages = 10;
    private const int ProductPageSize = 200;
    private static readonly TimeSpan OperationBudget = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ClaimLease = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ReconciliationBudget = TimeSpan.FromSeconds(5);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly AppIdentityDbContext _identityDb;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly MaxioBillingSettings _settings;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        AppIdentityDbContext identityDb,
        UserManager<ApplicationUser> userManager,
        IOptions<MaxioBillingSettings> settings,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _identityDb = identityDb;
        _userManager = userManager;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<SubscriptionPlansResponse> GetPlansAsync(HttpContext context)
    {
        using var deadline = CreateDeadline(context.RequestAborted);
        try
        {
            var user = await ResolveUserAsync(context.User, deadline.Token);
            var catalog = await LoadCatalogAsync(user.Id, context.TraceIdentifier, deadline.Token);
            var plans = catalog.Products
                .Where(product => product.Handle is not null && product.Name is not null && product.PriceInCents is not null)
                .Select(product => new SubscriptionPlanResponse(
                    product.Handle!,
                    product.Name!,
                    ToAmount(product.PriceInCents),
                    product.Interval,
                    product.IntervalUnit?.Value,
                    product.RequireCreditCard))
                .ToArray();

            return new SubscriptionPlansResponse(plans, catalog.IsComplete, catalog.NextPage);
        }
        catch (SubscriptionBillingException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            throw DeadlineExceeded();
        }
    }

    public async Task<MySubscriptionResponse> SubscribeAsync(
        SubscribeRequest request,
        HttpContext context)
    {
        using var deadline = CreateDeadline(context.RequestAborted);
        try
        {
            var user = await ResolveUserAsync(context.User, deadline.Token);
            var productHandle = request.ProductHandle;
            if (string.IsNullOrWhiteSpace(productHandle))
            {
                throw new SubscriptionBillingException(StatusCodes.Status400BadRequest, "product_handle_required", "A plan handle is required.");
            }

            var idempotencyHash = Hash(ReadIdempotencyKey(context));
            var priorAttempt = await _identityDb.MaxioSubscriptionAttempts.SingleOrDefaultAsync(
                attempt => attempt.UserId == user.Id && attempt.IdempotencyKeyHash == idempotencyHash,
                deadline.Token);
            if (priorAttempt is not null)
            {
                if (!string.Equals(priorAttempt.ProductHandle, productHandle, StringComparison.Ordinal))
                {
                    throw new SubscriptionBillingException(StatusCodes.Status409Conflict, "idempotency_key_reused", "This Idempotency-Key was already used for a different plan.");
                }

                return await ReplayOrReconcileAttemptAsync(priorAttempt, context.TraceIdentifier, deadline.Token);
            }

            var catalog = await LoadCatalogAsync(user.Id, context.TraceIdentifier, deadline.Token);
            var selectedProduct = catalog.Products.FirstOrDefault(product =>
                string.Equals(product.Handle, productHandle, StringComparison.Ordinal));

            if (selectedProduct is null)
            {
                throw new SubscriptionBillingException(StatusCodes.Status404NotFound, "plan_not_found", "The selected plan is not currently available.");
            }

            var nextBillingAt = CalculateNextBillingAt(selectedProduct);

            var attemptClaim = await ClaimSubscriptionAttemptAsync(
                user.Id,
                productHandle,
                idempotencyHash,
                context.TraceIdentifier,
                deadline.Token);

            if (!attemptClaim.IsOwner)
            {
                return await ReplayOrReconcileAttemptAsync(
                    attemptClaim.Attempt,
                    context.TraceIdentifier,
                    deadline.Token);
            }

            int customerId;
            try
            {
                customerId = await EnsureCustomerAsync(user, context.TraceIdentifier, deadline.Token);
            }
            catch (SubscriptionBillingException exception)
            {
                if (exception.Code != "customer_outcome_unknown")
                {
                    await ReleaseSubscriptionAttemptAsync(attemptClaim.Attempt, deadline.Token);
                }

                throw;
            }

            attemptClaim.Attempt.Status = MaxioBillingClaimStatus.Submitted;
            attemptClaim.Attempt.UpdatedAt = DateTimeOffset.UtcNow;
            attemptClaim.Attempt.ConcurrencyStamp = Guid.NewGuid();
            await _identityDb.SaveChangesAsync(deadline.Token);

            var providerRequest = new CreateSubscriptionOperationRequest
            {
                Body = new MaxioSubscriptionRequest
                {
                    Subscription = new MaxioCreateSubscription
                    {
                        ProductHandle = selectedProduct.Handle,
                        CustomerId = customerId,
                        Reference = attemptClaim.Attempt.SubscriptionReference,
                        NextBillingAt = nextBillingAt
                    }
                }
            };

            try
            {
                var created = await _client.Subscriptions.CreateSubscription(
                    providerRequest,
                    new RequestOptions { MaxRetries = 0 },
                    deadline.Token);

                if (created.Subscription is { Id: not null } subscription)
                {
                    await CompleteSubscriptionAttemptAsync(attemptClaim.Attempt, subscription.Id.Value, deadline.Token);
                    return ToSubscriptionResponse(subscription);
                }

                return await ReconcileUnknownSubscriptionAsync(
                    attemptClaim.Attempt,
                    user.Id,
                    context.TraceIdentifier,
                    new InvalidOperationException("Maxio returned a subscription response without a subscription ID."));
            }
            catch (ApiException<CreateSubscriptionError> exception) when (IsDefinitiveRejection(exception.StatusCode))
            {
                await ReleaseSubscriptionAttemptAsync(attemptClaim.Attempt, CancellationToken.None);
                throw MapProviderError("Subscriptions.CreateSubscription", user.Id, context.TraceIdentifier, exception, preserveClientStatus: true);
            }
            catch (ResponseDeserializationException exception) when (IsDefinitiveRejection(exception.StatusCode))
            {
                await ReleaseSubscriptionAttemptAsync(attemptClaim.Attempt, CancellationToken.None);
                throw MapProviderError("Subscriptions.CreateSubscription", user.Id, context.TraceIdentifier, exception, preserveClientStatus: true);
            }
            catch (AuthSchemeException exception)
            {
                await ReleaseSubscriptionAttemptAsync(attemptClaim.Attempt, CancellationToken.None);
                LogProviderFailure("Subscriptions.CreateSubscription", user.Id, context.TraceIdentifier, null, exception);
                throw new SubscriptionBillingException(StatusCodes.Status502BadGateway, "provider_authentication_failed", "Subscription billing is temporarily unavailable.", exception);
            }
            catch (Exception exception) when (IsUnknownWriteFailure(exception))
            {
                return await ReconcileUnknownSubscriptionAsync(
                    attemptClaim.Attempt,
                    user.Id,
                    context.TraceIdentifier,
                    exception);
            }
        }
        catch (SubscriptionBillingException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            throw DeadlineExceeded();
        }
    }

    public async Task<MySubscriptionsResponse> GetMySubscriptionsAsync(HttpContext context)
    {
        using var deadline = CreateDeadline(context.RequestAborted);
        try
        {
            var user = await ResolveUserAsync(context.User, deadline.Token);
            var link = await _identityDb.MaxioCustomerLinks.SingleOrDefaultAsync(item => item.UserId == user.Id, deadline.Token);
            int? customerId = link?.Status == MaxioBillingClaimStatus.Completed ? link.MaxioCustomerId : null;

            if (customerId is null)
            {
                var providerCustomer = await ReadCustomerByReferenceAsync(user.Id, user.Id, context.TraceIdentifier, deadline.Token);
                if (providerCustomer is null)
                {
                    if (link is not null)
                    {
                        throw UnknownCustomerOutcome(user.Id, context.TraceIdentifier, null);
                    }

                    return new MySubscriptionsResponse(Array.Empty<MySubscriptionResponse>());
                }

                if (providerCustomer.Customer.Id is not int resolvedCustomerId || resolvedCustomerId <= 0)
                {
                    throw new SubscriptionBillingException(StatusCodes.Status502BadGateway, "provider_response_invalid", "Subscription billing returned an incomplete customer record.");
                }

                customerId = resolvedCustomerId;
                await RestoreCustomerLinkAsync(user.Id, resolvedCustomerId, deadline.Token);
            }

            var subscriptions = await ReadProviderAsync<IReadOnlyList<SubscriptionResponse>, RawError>(
                "Customers.ListCustomerSubscriptions",
                user.Id,
                context.TraceIdentifier,
                token => _client.Customers.ListCustomerSubscriptions(
                    new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value },
                    cancellationToken: token),
                deadline.Token);

            var mapped = (subscriptions ?? Array.Empty<SubscriptionResponse>())
                .Where(item => item.Subscription is { Id: not null })
                .Select(item => ToSubscriptionResponse(item.Subscription!))
                .ToArray();

            return new MySubscriptionsResponse(mapped);
        }
        catch (SubscriptionBillingException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            throw DeadlineExceeded();
        }
    }

    private async Task<CatalogSnapshot> LoadCatalogAsync(string userId, string traceId, CancellationToken cancellationToken)
    {
        var families = await ReadProviderAsync<IReadOnlyList<ProductFamilyResponse>, RawError>(
            "ProductFamilies.ListProductFamilies",
            userId,
            traceId,
            token => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: token),
            cancellationToken);

        if (families is null)
        {
            throw new SubscriptionBillingException(StatusCodes.Status502BadGateway, "provider_response_invalid", "Maxio returned an incomplete product family response.");
        }

        var family = families.FirstOrDefault(item =>
            string.Equals(item.ProductFamily?.Handle, _settings.ProductFamilyHandle, StringComparison.Ordinal))?.ProductFamily;

        if (family?.Id is null)
        {
            _logger.LogError(
                "Configured Maxio product family was not found. TraceId {TraceId} UserId {UserId}",
                traceId,
                userId);
            throw new SubscriptionBillingException(StatusCodes.Status503ServiceUnavailable, "catalog_unavailable", "Subscription plans are temporarily unavailable.");
        }

        var products = new List<MaxioAdvancedBilling.Models.Product>();
        var isComplete = false;
        int? nextPage = null;

        for (var page = 1; page <= MaxProductPages; page++)
        {
            var pageItems = await ReadProviderAsync<IReadOnlyList<ProductResponse>, ListProductsForProductFamilyError>(
                "ProductFamilies.ListProductsForProductFamily",
                userId,
                traceId,
                token => _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = family.Id.Value.ToString(CultureInfo.InvariantCulture),
                        Page = page,
                        PerPage = ProductPageSize,
                        IncludeArchived = false
                    },
                    cancellationToken: token),
                cancellationToken);

            pageItems ??= Array.Empty<ProductResponse>();
            products.AddRange(pageItems
                .Where(item => item.Product.ArchivedAt is null)
                .Select(item => item.Product));

            if (pageItems.Count < ProductPageSize)
            {
                isComplete = true;
                break;
            }

            if (page == MaxProductPages)
            {
                nextPage = page + 1;
            }
        }

        return new CatalogSnapshot(products, isComplete, nextPage);
    }

    private async Task<int> EnsureCustomerAsync(ApplicationUser user, string traceId, CancellationToken cancellationToken)
    {
        var claim = await ClaimCustomerAsync(user.Id, traceId, cancellationToken);
        if (!claim.IsOwner && claim.Link.Status == MaxioBillingClaimStatus.Completed && claim.Link.MaxioCustomerId is > 0)
        {
            var existingProviderCustomer = await ReadCustomerByReferenceAsync(user.Id, user.Id, traceId, cancellationToken);
            if (existingProviderCustomer?.Customer.Id is int existingProviderId && existingProviderId > 0)
            {
                if (claim.Link.MaxioCustomerId != existingProviderId)
                {
                    await CompleteCustomerLinkAsync(claim.Link, existingProviderId, cancellationToken);
                }

                return existingProviderId;
            }

            await ReclaimCustomerClaimAsync(claim.Link, cancellationToken);
            claim = (claim.Link, true);
        }

        var customer = await ReadCustomerByReferenceAsync(user.Id, user.Id, traceId, cancellationToken);
        if (customer?.Customer.Id is int existingCustomerId && existingCustomerId > 0)
        {
            await CompleteCustomerLinkAsync(claim.Link, existingCustomerId, cancellationToken);
            return existingCustomerId;
        }

        if (!claim.IsOwner)
        {
            if (DateTimeOffset.UtcNow - claim.Link.UpdatedAt < ClaimLease)
            {
                throw InProgress("Customer provisioning is already in progress.");
            }

            await ReclaimCustomerClaimAsync(claim.Link, cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            await ReleaseCustomerClaimAsync(claim.Link, cancellationToken);
            throw new SubscriptionBillingException(StatusCodes.Status422UnprocessableEntity, "account_email_required", "Your account needs an email address before you can subscribe.");
        }

        claim.Link.Status = MaxioBillingClaimStatus.Submitted;
        claim.Link.UpdatedAt = DateTimeOffset.UtcNow;
        claim.Link.ConcurrencyStamp = Guid.NewGuid();
        await _identityDb.SaveChangesAsync(cancellationToken);

        var providerRequest = new CreateCustomerOperationRequest
        {
            Body = new MaxioCustomerRequest
            {
                Customer = new MaxioCreateCustomer
                {
                    FirstName = "eShop",
                    LastName = "Shopper",
                    Email = user.Email,
                    Reference = user.Id
                }
            }
        };

        try
        {
            var created = await _client.Customers.CreateCustomer(
                providerRequest,
                new RequestOptions { MaxRetries = 0 },
                cancellationToken);

            if (created.Customer.Id is int customerId && customerId > 0)
            {
                await CompleteCustomerLinkAsync(claim.Link, customerId, cancellationToken);
                return customerId;
            }

            return await ReconcileUnknownCustomerAsync(
                claim.Link,
                user.Id,
                traceId,
                new InvalidOperationException("Maxio returned a customer response without an ID."));
        }
        catch (ApiException<CreateCustomerError> exception) when (IsDefinitiveRejection(exception.StatusCode))
        {
            await ReleaseCustomerClaimAsync(claim.Link, CancellationToken.None);
            throw MapProviderError("Customers.CreateCustomer", user.Id, traceId, exception, preserveClientStatus: true);
        }
        catch (ResponseDeserializationException exception) when (IsDefinitiveRejection(exception.StatusCode))
        {
            await ReleaseCustomerClaimAsync(claim.Link, CancellationToken.None);
            throw MapProviderError("Customers.CreateCustomer", user.Id, traceId, exception, preserveClientStatus: true);
        }
        catch (AuthSchemeException exception)
        {
            await ReleaseCustomerClaimAsync(claim.Link, CancellationToken.None);
            LogProviderFailure("Customers.CreateCustomer", user.Id, traceId, null, exception);
            throw new SubscriptionBillingException(StatusCodes.Status502BadGateway, "provider_authentication_failed", "Subscription billing is temporarily unavailable.", exception);
        }
        catch (Exception exception) when (IsUnknownWriteFailure(exception))
        {
            return await ReconcileUnknownCustomerAsync(claim.Link, user.Id, traceId, exception);
        }
    }

    private async Task<(MaxioSubscriptionAttempt Attempt, bool IsOwner)> ClaimSubscriptionAttemptAsync(
        string userId,
        string productHandle,
        string idempotencyHash,
        string traceId,
        CancellationToken cancellationToken)
    {
        var byKey = await _identityDb.MaxioSubscriptionAttempts.SingleOrDefaultAsync(
            attempt => attempt.UserId == userId && attempt.IdempotencyKeyHash == idempotencyHash,
            cancellationToken);

        if (byKey is not null && !string.Equals(byKey.ProductHandle, productHandle, StringComparison.Ordinal))
        {
            throw new SubscriptionBillingException(StatusCodes.Status409Conflict, "idempotency_key_reused", "This Idempotency-Key was already used for a different plan.");
        }

        var existing = byKey;

        if (existing is not null)
        {
            _logger.LogInformation(
                "A Maxio subscription claim already exists. TraceId {TraceId} UserId {UserId} ProductHandle {ProductHandle}",
                traceId,
                userId,
                productHandle);
            return (existing, false);
        }

        var attemptClaim = new MaxioSubscriptionAttempt
        {
            UserId = userId,
            IdempotencyKeyHash = idempotencyHash,
            ProductHandle = productHandle,
            SubscriptionReference = CreateSubscriptionReference(userId, productHandle, idempotencyHash),
            Status = MaxioBillingClaimStatus.Pending,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        _identityDb.MaxioSubscriptionAttempts.Add(attemptClaim);
        try
        {
            await _identityDb.SaveChangesAsync(cancellationToken);
            return (attemptClaim, true);
        }
        catch (Exception exception) when (IsPersistenceCollision(exception))
        {
            _identityDb.Entry(attemptClaim).State = EntityState.Detached;
            existing = await _identityDb.MaxioSubscriptionAttempts.SingleOrDefaultAsync(
                attempt => attempt.UserId == userId && attempt.IdempotencyKeyHash == idempotencyHash,
                cancellationToken);

            if (existing is null)
            {
                throw;
            }

            if (!string.Equals(existing.ProductHandle, productHandle, StringComparison.Ordinal))
            {
                throw new SubscriptionBillingException(StatusCodes.Status409Conflict, "idempotency_key_reused", "This Idempotency-Key was already used for a different plan.");
            }

            return (existing, false);
        }
    }

    private async Task<MySubscriptionResponse> ContinueSubscriptionAttemptAsync(
        MaxioSubscriptionAttempt attempt,
        string traceId,
        CancellationToken cancellationToken)
    {
        var user = await FindUserByIdAsync(attempt.UserId, cancellationToken);
        if (user is null)
        {
            await ReleaseSubscriptionAttemptAsync(attempt, cancellationToken);
            throw new SubscriptionBillingException(StatusCodes.Status401Unauthorized, "user_not_found", "The authenticated account could not be found.");
        }

        var catalog = await LoadCatalogAsync(user.Id, traceId, cancellationToken);
        var product = catalog.Products.FirstOrDefault(item =>
            string.Equals(item.Handle, attempt.ProductHandle, StringComparison.Ordinal));
        if (product is null)
        {
            await ReleaseSubscriptionAttemptAsync(attempt, cancellationToken);
            throw new SubscriptionBillingException(StatusCodes.Status404NotFound, "plan_not_found", "The selected plan is no longer available.");
        }

        var nextBillingAt = CalculateNextBillingAt(product);

        int customerId;
        try
        {
            customerId = await EnsureCustomerAsync(user, traceId, cancellationToken);
        }
        catch (SubscriptionBillingException exception)
        {
            if (exception.Code != "customer_outcome_unknown")
            {
                await ReleaseSubscriptionAttemptAsync(attempt, cancellationToken);
            }

            throw;
        }

        attempt.Status = MaxioBillingClaimStatus.Submitted;
        attempt.UpdatedAt = DateTimeOffset.UtcNow;
        attempt.ConcurrencyStamp = Guid.NewGuid();
        await _identityDb.SaveChangesAsync(cancellationToken);

        var request = new CreateSubscriptionOperationRequest
        {
            Body = new MaxioSubscriptionRequest
            {
                Subscription = new MaxioCreateSubscription
                {
                    ProductHandle = attempt.ProductHandle,
                    CustomerId = customerId,
                    Reference = attempt.SubscriptionReference,
                    NextBillingAt = nextBillingAt
                }
            }
        };

        try
        {
            var created = await _client.Subscriptions.CreateSubscription(request, new RequestOptions { MaxRetries = 0 }, cancellationToken);
            if (created.Subscription is { Id: not null } subscription)
            {
                await CompleteSubscriptionAttemptAsync(attempt, subscription.Id.Value, cancellationToken);
                return ToSubscriptionResponse(subscription);
            }

            return await ReconcileUnknownSubscriptionAsync(
                attempt,
                attempt.UserId,
                traceId,
                new InvalidOperationException("Maxio returned a subscription response without a subscription ID."));
        }
        catch (ApiException<CreateSubscriptionError> exception) when (IsDefinitiveRejection(exception.StatusCode))
        {
            await ReleaseSubscriptionAttemptAsync(attempt, CancellationToken.None);
            throw MapProviderError("Subscriptions.CreateSubscription", user.Id, traceId, exception, preserveClientStatus: true);
        }
        catch (ResponseDeserializationException exception) when (IsDefinitiveRejection(exception.StatusCode))
        {
            await ReleaseSubscriptionAttemptAsync(attempt, CancellationToken.None);
            throw MapProviderError("Subscriptions.CreateSubscription", user.Id, traceId, exception, preserveClientStatus: true);
        }
        catch (AuthSchemeException exception)
        {
            await ReleaseSubscriptionAttemptAsync(attempt, CancellationToken.None);
            LogProviderFailure("Subscriptions.CreateSubscription", user.Id, traceId, null, exception);
            throw new SubscriptionBillingException(StatusCodes.Status502BadGateway, "provider_authentication_failed", "Subscription billing is temporarily unavailable.", exception);
        }
        catch (Exception exception) when (IsUnknownWriteFailure(exception))
        {
            return await ReconcileUnknownSubscriptionAsync(attempt, user.Id, traceId, exception);
        }
    }

    private async Task<MySubscriptionResponse> ReconcileUnknownSubscriptionAsync(
        MaxioSubscriptionAttempt attempt,
        string userId,
        string traceId,
        Exception originalException)
    {
        LogProviderFailure("Subscriptions.CreateSubscription", userId, traceId, GetStatusCode(originalException), originalException);
        using var reconciliation = new CancellationTokenSource(ReconciliationBudget);

        try
        {
            var found = await FindSubscriptionByReferenceAsync(
                attempt.SubscriptionReference,
                userId,
                traceId,
                reconciliation.Token);

            if (found?.Subscription is { Id: not null } subscription)
            {
                await CompleteSubscriptionAttemptAsync(attempt, subscription.Id.Value, CancellationToken.None);
                return ToSubscriptionResponse(subscription);
            }
        }
        catch (SubscriptionBillingException reconciliationError)
        {
            LogProviderFailure("Subscriptions.FindSubscription", userId, traceId, reconciliationError.StatusCode, reconciliationError);
        }
        catch (OperationCanceledException reconciliationError)
        {
            LogProviderFailure("Subscriptions.FindSubscription", userId, traceId, null, reconciliationError);
        }

        await MarkSubscriptionOutcomeUnknownAsync(attempt);
        throw UnknownSubscriptionOutcome(userId, traceId, originalException);
    }

    private async Task<int> ReconcileUnknownCustomerAsync(
        MaxioCustomerLink link,
        string userId,
        string traceId,
        Exception originalException)
    {
        LogProviderFailure("Customers.CreateCustomer", userId, traceId, GetStatusCode(originalException), originalException);
        using var reconciliation = new CancellationTokenSource(ReconciliationBudget);

        try
        {
            var found = await ReadCustomerByReferenceAsync(userId, userId, traceId, reconciliation.Token);
            if (found?.Customer.Id is int customerId && customerId > 0)
            {
                await CompleteCustomerLinkAsync(link, customerId, CancellationToken.None);
                return customerId;
            }
        }
        catch (SubscriptionBillingException reconciliationError)
        {
            LogProviderFailure("Customers.ReadCustomerByReference", userId, traceId, reconciliationError.StatusCode, reconciliationError);
        }
        catch (OperationCanceledException reconciliationError)
        {
            LogProviderFailure("Customers.ReadCustomerByReference", userId, traceId, null, reconciliationError);
        }

        link.Status = MaxioBillingClaimStatus.OutcomeUnknown;
        link.UpdatedAt = DateTimeOffset.UtcNow;
        link.ConcurrencyStamp = Guid.NewGuid();
        await TrySaveUnknownStateAsync(link);
        throw UnknownCustomerOutcome(userId, traceId, originalException);
    }

    private async Task<CustomerResponse?> ReadCustomerByReferenceAsync(
        string reference,
        string userId,
        string traceId,
        CancellationToken cancellationToken) =>
        await ReadProviderAsync<CustomerResponse, RawError>(
            "Customers.ReadCustomerByReference",
            userId,
            traceId,
            token => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: token),
            cancellationToken,
            notFoundIsEmpty: true);

    private async Task<SubscriptionResponse?> FindSubscriptionByReferenceAsync(
        string reference,
        string userId,
        string traceId,
        CancellationToken cancellationToken) =>
        await ReadProviderAsync<SubscriptionResponse, FindSubscriptionError>(
            "Subscriptions.FindSubscription",
            userId,
            traceId,
            token => _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: token),
            cancellationToken,
            notFoundIsEmpty: true);

    private async Task<TResponse?> ReadProviderAsync<TResponse, TError>(
        string operation,
        string userId,
        string traceId,
        Func<CancellationToken, Task<TResponse>> call,
        CancellationToken cancellationToken,
        bool notFoundIsEmpty = false)
        where TResponse : class
        where TError : class
    {
        try
        {
            return await call(cancellationToken);
        }
        catch (ResponseDeserializationException exception)
        {
            LogProviderFailure(operation, userId, traceId, (int)exception.StatusCode, exception);
            throw MapProviderError(operation, userId, traceId, exception);
        }
        catch (ApiException<TError> exception) when (notFoundIsEmpty && exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<TError> exception)
        {
            throw MapProviderError(operation, userId, traceId, exception);
        }
        catch (SdkTimeoutException exception)
        {
            LogProviderFailure(operation, userId, traceId, null, exception);
            throw new SubscriptionBillingException(StatusCodes.Status504GatewayTimeout, "provider_timeout", "Subscription billing did not respond in time.", exception);
        }
        catch (SdkConnectionException exception)
        {
            LogProviderFailure(operation, userId, traceId, null, exception);
            throw new SubscriptionBillingException(StatusCodes.Status502BadGateway, "provider_unavailable", "Subscription billing is temporarily unavailable.", exception);
        }
        catch (AuthSchemeException exception)
        {
            LogProviderFailure(operation, userId, traceId, null, exception);
            throw new SubscriptionBillingException(StatusCodes.Status502BadGateway, "provider_authentication_failed", "Subscription billing is temporarily unavailable.", exception);
        }
        catch (SdkException exception)
        {
            LogProviderFailure(operation, userId, traceId, GetStatusCode(exception), exception);
            throw new SubscriptionBillingException(StatusCodes.Status502BadGateway, "provider_error", "Subscription billing is temporarily unavailable.", exception);
        }
    }

    private SubscriptionBillingException MapProviderError(
        string operation,
        string userId,
        string traceId,
        ApiException exception,
        bool preserveClientStatus = false)
    {
        var status = (int)exception.StatusCode;
        LogProviderFailure(operation, userId, traceId, status, exception);
        var publicStatus = status switch
        {
            StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden => StatusCodes.Status502BadGateway,
            StatusCodes.Status408RequestTimeout or 425 => StatusCodes.Status503ServiceUnavailable,
            StatusCodes.Status429TooManyRequests => StatusCodes.Status503ServiceUnavailable,
            >= 400 and < 500 when preserveClientStatus => status,
            >= 400 and < 500 => StatusCodes.Status502BadGateway,
            _ => StatusCodes.Status502BadGateway
        };

        var code = status is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden
            ? "provider_authentication_failed"
            : status == StatusCodes.Status429TooManyRequests
                ? "provider_rate_limited"
                : "provider_rejected_request";
        var message = publicStatus == StatusCodes.Status422UnprocessableEntity
            ? "Maxio rejected the subscription request."
            : publicStatus >= 500
                ? "Subscription billing is temporarily unavailable."
                : "The subscription request could not be completed.";

        return new SubscriptionBillingException(publicStatus, code, message, exception);
    }

    private void LogProviderFailure(string operation, string userId, string traceId, int? statusCode, Exception exception)
    {
        _logger.LogError(
            exception,
            "Maxio operation {Operation} failed. TraceId {TraceId} UserId {UserId} StatusCode {StatusCode}",
            operation,
            traceId,
            userId,
            statusCode);
    }

    private async Task<ApplicationUser> ResolveUserAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        var username = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new SubscriptionBillingException(StatusCodes.Status401Unauthorized, "identity_claim_missing", "The authenticated account could not be identified.");
        }

        var normalizedName = _userManager.NormalizeName(username);
        var user = await _identityDb.Users.SingleOrDefaultAsync(
            account => account.NormalizedUserName == normalizedName,
            cancellationToken);

        return user ?? throw new SubscriptionBillingException(StatusCodes.Status401Unauthorized, "user_not_found", "The authenticated account could not be found.");
    }

    private Task<ApplicationUser?> FindUserByIdAsync(string userId, CancellationToken cancellationToken) =>
        _identityDb.Users.SingleOrDefaultAsync(user => user.Id == userId, cancellationToken);

    private static string ReadIdempotencyKey(HttpContext context)
    {
        var value = context.Request.Headers["Idempotency-Key"].FirstOrDefault();
        if (!Guid.TryParse(value, out var idempotencyKey))
        {
            throw new SubscriptionBillingException(StatusCodes.Status400BadRequest, "idempotency_key_required", "Send a valid GUID in the Idempotency-Key header and reuse it when retrying this request.");
        }

        return idempotencyKey.ToString("N");
    }

    private async Task<(MaxioCustomerLink Link, bool IsOwner)> ClaimCustomerAsync(
        string userId,
        string traceId,
        CancellationToken cancellationToken)
    {
        var claim = await _identityDb.MaxioCustomerLinks.SingleOrDefaultAsync(link => link.UserId == userId, cancellationToken);
        if (claim is not null)
        {
            return (claim, false);
        }

        claim = new MaxioCustomerLink
        {
            UserId = userId,
            Status = MaxioBillingClaimStatus.Pending,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        _identityDb.MaxioCustomerLinks.Add(claim);
        try
        {
            await _identityDb.SaveChangesAsync(cancellationToken);
            return (claim, true);
        }
        catch (Exception exception) when (IsPersistenceCollision(exception))
        {
            _identityDb.Entry(claim).State = EntityState.Detached;
            var existing = await _identityDb.MaxioCustomerLinks.SingleOrDefaultAsync(link => link.UserId == userId, cancellationToken);
            if (existing is null)
            {
                throw;
            }

            _logger.LogInformation("A Maxio customer claim already exists. TraceId {TraceId} UserId {UserId}", traceId, userId);
            return (existing, false);
        }
    }

    private async Task ReclaimCustomerClaimAsync(MaxioCustomerLink link, CancellationToken cancellationToken)
    {
        link.Status = MaxioBillingClaimStatus.Pending;
        link.MaxioCustomerId = null;
        link.UpdatedAt = DateTimeOffset.UtcNow;
        link.ConcurrencyStamp = Guid.NewGuid();
        try
        {
            await _identityDb.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw InProgress("Customer provisioning is already in progress.");
        }
    }

    private async Task<bool> RestoreCustomerLinkAsync(string userId, int customerId, CancellationToken cancellationToken)
    {
        var link = await _identityDb.MaxioCustomerLinks.SingleOrDefaultAsync(item => item.UserId == userId, cancellationToken);
        if (link is null)
        {
            link = new MaxioCustomerLink
            {
                UserId = userId,
                MaxioCustomerId = customerId,
                Status = MaxioBillingClaimStatus.Completed,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            _identityDb.MaxioCustomerLinks.Add(link);
            try
            {
                await _identityDb.SaveChangesAsync(cancellationToken);
            }
            catch (Exception exception) when (IsPersistenceCollision(exception))
            {
                _identityDb.Entry(link).State = EntityState.Detached;
            }

            return true;
        }

        link.MaxioCustomerId = customerId;
        link.Status = MaxioBillingClaimStatus.Completed;
        link.UpdatedAt = DateTimeOffset.UtcNow;
        link.ConcurrencyStamp = Guid.NewGuid();
        await _identityDb.SaveChangesAsync(cancellationToken);
        return true;
    }

    private async Task CompleteCustomerLinkAsync(MaxioCustomerLink link, int customerId, CancellationToken cancellationToken)
    {
        link.MaxioCustomerId = customerId;
        link.Status = MaxioBillingClaimStatus.Completed;
        link.UpdatedAt = DateTimeOffset.UtcNow;
        link.ConcurrencyStamp = Guid.NewGuid();
        await _identityDb.SaveChangesAsync(cancellationToken);
    }

    private async Task ReleaseCustomerClaimAsync(MaxioCustomerLink link, CancellationToken cancellationToken)
    {
        _identityDb.MaxioCustomerLinks.Remove(link);
        await _identityDb.SaveChangesAsync(cancellationToken);
    }

    private async Task CompleteSubscriptionAttemptAsync(
        MaxioSubscriptionAttempt attempt,
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        attempt.MaxioSubscriptionId = subscriptionId;
        attempt.Status = MaxioBillingClaimStatus.Completed;
        attempt.UpdatedAt = DateTimeOffset.UtcNow;
        attempt.ConcurrencyStamp = Guid.NewGuid();
        await _identityDb.SaveChangesAsync(cancellationToken);
    }

    private async Task MarkSubscriptionOutcomeUnknownAsync(MaxioSubscriptionAttempt attempt)
    {
        attempt.Status = MaxioBillingClaimStatus.OutcomeUnknown;
        attempt.UpdatedAt = DateTimeOffset.UtcNow;
        attempt.ConcurrencyStamp = Guid.NewGuid();
        await TrySaveUnknownStateAsync(attempt);
    }

    private async Task ReleaseSubscriptionAttemptAsync(MaxioSubscriptionAttempt attempt, CancellationToken cancellationToken)
    {
        _identityDb.MaxioSubscriptionAttempts.Remove(attempt);
        await _identityDb.SaveChangesAsync(cancellationToken);
    }

    private async Task TrySaveUnknownStateAsync(object entity)
    {
        try
        {
            using var persistenceDeadline = new CancellationTokenSource(ReconciliationBudget);
            await _identityDb.SaveChangesAsync(persistenceDeadline.Token);
        }
        catch (Exception exception) when (exception is DbUpdateException or DbUpdateConcurrencyException or OperationCanceledException)
        {
            _logger.LogError(exception, "Could not persist an unknown Maxio write outcome.");
        }
    }

    private async Task<MySubscriptionResponse> ReplayOrReconcileAttemptAsync(
        MaxioSubscriptionAttempt attempt,
        string traceId,
        CancellationToken cancellationToken)
    {
        if (attempt.Status == MaxioBillingClaimStatus.Pending)
        {
            if (DateTimeOffset.UtcNow - attempt.UpdatedAt < ClaimLease)
            {
                throw InProgress("A subscription for this plan is already being created.");
            }

            attempt.ConcurrencyStamp = Guid.NewGuid();
            attempt.UpdatedAt = DateTimeOffset.UtcNow;
            try
            {
                await _identityDb.SaveChangesAsync(cancellationToken);
                return await ContinueSubscriptionAttemptAsync(attempt, traceId, cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                throw InProgress("A subscription for this plan is already being created.");
            }
        }

        if (attempt.Status == MaxioBillingClaimStatus.Submitted && DateTimeOffset.UtcNow - attempt.UpdatedAt < ClaimLease)
        {
            throw InProgress("A subscription for this plan is already being created.");
        }

        using var reconciliation = new CancellationTokenSource(ReconciliationBudget);
        var found = await FindSubscriptionByReferenceAsync(attempt.SubscriptionReference, attempt.UserId, traceId, reconciliation.Token);
        if (found?.Subscription is { Id: not null } subscription)
        {
            await CompleteSubscriptionAttemptAsync(attempt, subscription.Id.Value, CancellationToken.None);
            return ToSubscriptionResponse(subscription);
        }

        await MarkSubscriptionOutcomeUnknownAsync(attempt);
        throw UnknownSubscriptionOutcome(attempt.UserId, traceId, null);
    }

    private static bool IsPersistenceCollision(Exception exception) =>
        exception is DbUpdateException or ArgumentException or InvalidOperationException;

    private static bool IsUnknownWriteFailure(Exception exception) =>
        exception is ResponseDeserializationException or SdkException or OperationCanceledException;

    private static bool IsDefinitiveRejection(HttpStatusCode statusCode)
    {
        var numeric = (int)statusCode;
        return numeric >= 400 && numeric < 500 && numeric != 408 && numeric != 425 && numeric != 429;
    }

    private static int? GetStatusCode(Exception exception) => exception switch
    {
        ApiException apiException => (int)apiException.StatusCode,
        _ => null
    };

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static DateTimeOffset CalculateNextBillingAt(MaxioAdvancedBilling.Models.Product product)
    {
        if (product.Interval is not int interval || interval <= 0 || product.IntervalUnit is null)
        {
            throw new SubscriptionBillingException(StatusCodes.Status422UnprocessableEntity, "plan_cadence_unsupported", "This plan does not have a supported recurring billing cadence.");
        }

        var now = DateTimeOffset.UtcNow;
        try
        {
            return product.IntervalUnit.Value switch
            {
                "day" => now.AddDays(interval),
                "month" => now.AddMonths(interval),
                _ => throw new SubscriptionBillingException(StatusCodes.Status422UnprocessableEntity, "plan_cadence_unsupported", "This plan does not have a supported recurring billing cadence.")
            };
        }
        catch (ArgumentOutOfRangeException exception)
        {
            throw new SubscriptionBillingException(StatusCodes.Status422UnprocessableEntity, "plan_cadence_unsupported", "This plan does not have a supported recurring billing cadence.", exception);
        }
    }

    private static string CreateSubscriptionReference(string userId, string productHandle, string idempotencyHash) =>
        "eshop-sub-" + Hash(userId + "\0" + productHandle + "\0" + idempotencyHash);

    private static decimal? ToAmount(long? cents) => cents is null ? null : cents.Value / 100m;

    private static MySubscriptionResponse ToSubscriptionResponse(MaxioAdvancedBilling.Models.Subscription subscription)
    {
        var amount = subscription.ProductPriceInCents ?? subscription.CurrentBillingAmountInCents;
        return new MySubscriptionResponse(
            subscription.Id,
            subscription.Reference,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            ToAmount(amount),
            subscription.Currency,
            subscription.State?.Value,
            subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            subscription.NextAssessmentAt);
    }

    private static CancellationTokenSource CreateDeadline(CancellationToken requestAborted)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        deadline.CancelAfter(OperationBudget);
        return deadline;
    }

    private static SubscriptionBillingException InProgress(string message) =>
        new(StatusCodes.Status409Conflict, "operation_in_progress", message);

    private static SubscriptionBillingException DeadlineExceeded() =>
        new(StatusCodes.Status504GatewayTimeout, "operation_deadline_exceeded", "Subscription billing did not complete before the request deadline.");

    private SubscriptionBillingException UnknownCustomerOutcome(string userId, string traceId, Exception? innerException)
    {
        _logger.LogError("Maxio customer outcome remains unknown. TraceId {TraceId} UserId {UserId}", traceId, userId);
        return new SubscriptionBillingException(StatusCodes.Status503ServiceUnavailable, "customer_outcome_unknown", "Customer setup is being reconciled. Retry with the same Idempotency-Key.", innerException);
    }

    private SubscriptionBillingException UnknownSubscriptionOutcome(string userId, string traceId, Exception? innerException)
    {
        _logger.LogError("Maxio subscription outcome remains unknown. TraceId {TraceId} UserId {UserId}", traceId, userId);
        return new SubscriptionBillingException(StatusCodes.Status503ServiceUnavailable, "subscription_outcome_unknown", "Maxio may have accepted the request. Retry later with the same Idempotency-Key.", innerException);
    }

    private sealed record CatalogSnapshot(
        IReadOnlyList<MaxioAdvancedBilling.Models.Product> Products,
        bool IsComplete,
        int? NextPage);
}
