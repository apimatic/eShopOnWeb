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
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MaxioSubscription = MaxioAdvancedBilling.Models.Subscription;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioSubscriptionService
{
    private const int ProductsPerPage = 200;
    private const int MaximumPlans = 1000;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly AppIdentityDbContext _identityContext;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        MaxioAdvancedBillingClient client,
        AppIdentityDbContext identityContext,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _identityContext = identityContext;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<SubscriptionPlansResponse> GetAvailablePlansAsync(string traceId, CancellationToken cancellationToken)
    {
        var plans = new List<SubscriptionPlanDto>();
        var isTruncated = false;

        // Six pages lets the application keep 1,000 entries and use the final page only as a lookahead.
        for (var page = 1; page <= (MaximumPlans / ProductsPerPage) + 1; page++)
        {
            var result = await ExecuteReadAsync(
                "ListProductsForProductFamily",
                token => _client.ProductFamilies.ListProductsForProductFamilyAsResult(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                        Page = page,
                        PerPage = ProductsPerPage,
                        IncludeArchived = false
                    },
                    cancellationToken: token),
                traceId,
                cancellationToken);

            if (!result.TryGetResponse(out var pageProducts))
            {
                if (result.TryGetError(out var error))
                {
                    if (error.TryGetString(out _) && result.StatusCode == HttpStatusCode.NotFound)
                    {
                        _logger.LogError("Maxio product family lookup returned 404. TraceId={TraceId}", traceId);
                    }
                    else if (error.TryGetRawError(out _))
                    {
                        _logger.LogWarning("Maxio product family lookup failed with status {StatusCode}. TraceId={TraceId}", (int)result.StatusCode, traceId);
                    }
                }

                throw new MaxioBillingException(StatusCodes.Status502BadGateway, "The subscription catalog is temporarily unavailable.");
            }

            if (page > MaximumPlans / ProductsPerPage)
            {
                isTruncated = pageProducts.Count > 0;
                break;
            }

            plans.AddRange(pageProducts
                .Select(response => response.Product)
                .Where(product => product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle))
                .Select(ToPlanDto));

            if (pageProducts.Count < ProductsPerPage)
            {
                break;
            }
        }

        return new SubscriptionPlansResponse(plans, isTruncated);
    }

    public async Task<SubscriptionEnrollmentResponse> SubscribeAsync(
        ApplicationUser user,
        string productHandle,
        string traceId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(user.Id))
        {
            throw new MaxioBillingException(StatusCodes.Status401Unauthorized, "The authenticated account could not be resolved.");
        }

        if (string.IsNullOrWhiteSpace(productHandle) || productHandle.Length > 255)
        {
            throw new MaxioBillingException(StatusCodes.Status400BadRequest, "A valid plan handle is required.");
        }

        var subscriptionReference = MakeReference("subscription", $"{user.Id}:{productHandle}");

        // A repeated request first checks the system of record, so replaying a completed enrollment stays idempotent.
        var existingSubscription = await FindSubscriptionByReferenceAsync(subscriptionReference, traceId, cancellationToken);
        if (existingSubscription is not null)
        {
            await RecordSubscriptionAsync(user.Id, productHandle, subscriptionReference, existingSubscription, cancellationToken);
            return Completed(existingSubscription, plan: null);
        }

        var catalog = await GetAvailablePlansAsync(traceId, cancellationToken);
        var selectedPlan = catalog.Plans.FirstOrDefault(plan => string.Equals(plan.Handle, productHandle, StringComparison.Ordinal));
        if (selectedPlan is null)
        {
            throw new MaxioBillingException(StatusCodes.Status404NotFound, "That plan is not currently available.");
        }

        var customer = await EnsureCustomerAsync(user, traceId, cancellationToken);
        if (customer.IsPending)
        {
            return Pending("Customer setup is still being reconciled. Retry this request shortly.");
        }

        var concurrentSubscription = await FindSubscriptionByReferenceAsync(subscriptionReference, traceId, cancellationToken);
        if (concurrentSubscription is not null)
        {
            await RecordSubscriptionAsync(user.Id, productHandle, subscriptionReference, concurrentSubscription, cancellationToken);
            return Completed(concurrentSubscription, selectedPlan);
        }

        var existingClaim = await _identityContext.MaxioSubscriptionClaims.SingleOrDefaultAsync(
            claim => claim.UserId == user.Id && claim.ProductHandle == productHandle,
            cancellationToken);
        if (existingClaim is not null)
        {
            return Pending("A previous enrollment is still being reconciled. Retry this request shortly.");
        }

        var claim = new MaxioSubscriptionClaim
        {
            UserId = user.Id,
            ProductHandle = productHandle,
            SubscriptionReference = subscriptionReference,
            IsComplete = false,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };

        if (!await TryClaimSubscriptionAsync(claim, cancellationToken))
        {
            var reconciled = await TryReconcileSubscriptionAsync(subscriptionReference, traceId, cancellationToken);
            if (reconciled?.Id is not null)
            {
                await RecordSubscriptionAsync(user.Id, productHandle, subscriptionReference, reconciled, cancellationToken);
                return Completed(reconciled, selectedPlan);
            }

            return Pending("A previous enrollment is still being reconciled. Retry this request shortly.");
        }

        if (customer.CustomerId is not int customerId)
        {
            return Pending("Customer setup is still being reconciled. Retry this request shortly.");
        }

        try
        {
            var createResult = await _client.Subscriptions.CreateSubscriptionAsResult(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = selectedPlan.Handle,
                            CustomerId = customerId,
                            Reference = subscriptionReference,
                            PaymentCollectionMethod = CollectionMethod.Invoice
                        }
                    }
                },
                new RequestOptions { MaxRetries = 0 },
                cancellationToken);

            if (createResult.TryGetResponse(out var createResponse) && createResponse.Subscription is { } created)
            {
                if (created.Id is not null)
                {
                    await RecordSubscriptionAsync(user.Id, productHandle, subscriptionReference, created, cancellationToken);
                    return Completed(created, selectedPlan);
                }

                _logger.LogWarning("Maxio created a subscription without returning its ID. Reconciling by reference. TraceId={TraceId}", traceId);
                var reconciled = await TryReconcileSubscriptionAsync(subscriptionReference, traceId, cancellationToken);
                if (reconciled?.Id is not null)
                {
                    await RecordSubscriptionAsync(user.Id, productHandle, subscriptionReference, reconciled, cancellationToken);
                    return Completed(reconciled, selectedPlan);
                }

                return Pending("Enrollment was accepted and is still being reconciled. Retry this request shortly.");
            }

            if (createResult.TryGetError(out var createError))
            {
                if (createError.TryGetErrorListResponseModel(out _))
                {
                    // Keep provider validation details out of application logs and responses.
                }
                else if (createError.TryGetRawError(out _))
                {
                    // Unknown provider error bodies are also kept out of logs.
                }

                if (IsAmbiguousStatus(createResult.StatusCode))
                {
                    _logger.LogWarning("Maxio subscription create returned ambiguous status {StatusCode}; reconciling. TraceId={TraceId}", (int)createResult.StatusCode, traceId);
                    var reconciled = await TryReconcileSubscriptionAsync(subscriptionReference, traceId, cancellationToken);
                    if (reconciled?.Id is not null)
                    {
                        await RecordSubscriptionAsync(user.Id, productHandle, subscriptionReference, reconciled, cancellationToken);
                        return Completed(reconciled, selectedPlan);
                    }

                    return Pending("Enrollment was accepted and is still being reconciled. Retry this request shortly.");
                }

                await ReleaseSubscriptionClaimAsync(claim, cancellationToken);
                _logger.LogWarning("Maxio rejected subscription create with status {StatusCode}. TraceId={TraceId}", (int)createResult.StatusCode, traceId);
                var responseStatus = MapProviderRejectionStatus(createResult.StatusCode);
                throw new MaxioBillingException(responseStatus, "The billing provider could not enroll this plan.");
            }

            return Pending("Enrollment is still being reconciled. Retry this request shortly.");
        }
        catch (ResponseDeserializationException exception)
        {
            _logger.LogWarning(exception, "Maxio subscription create returned an unreadable response. Reconciling by reference. TraceId={TraceId}", traceId);
            if (!IsUnknownWriteOutcome(exception.StatusCode))
            {
                await ReleaseSubscriptionClaimAsync(claim, cancellationToken);
                throw new MaxioBillingException(
                    MapProviderRejectionStatus(exception.StatusCode),
                    "The billing provider could not enroll this plan.");
            }

            var reconciled = await TryReconcileSubscriptionAsync(subscriptionReference, traceId, cancellationToken);
            if (reconciled?.Id is not null)
            {
                await RecordSubscriptionAsync(user.Id, productHandle, subscriptionReference, reconciled, cancellationToken);
                return Completed(reconciled, selectedPlan);
            }

            return Pending("Enrollment was accepted and is still being reconciled. Retry this request shortly.");
        }
        catch (SdkTimeoutException exception)
        {
            _logger.LogWarning(exception, "Maxio subscription create timed out. Reconciling by reference. TraceId={TraceId}", traceId);
            var reconciled = await TryReconcileSubscriptionAsync(subscriptionReference, traceId, cancellationToken);
            if (reconciled?.Id is not null)
            {
                await RecordSubscriptionAsync(user.Id, productHandle, subscriptionReference, reconciled, cancellationToken);
                return Completed(reconciled, selectedPlan);
            }

            return Pending("Enrollment was accepted and is still being reconciled. Retry this request shortly.");
        }
        catch (SdkConnectionException exception)
        {
            _logger.LogWarning(exception, "Maxio subscription create lost its response. Reconciling by reference. TraceId={TraceId}", traceId);
            var reconciled = await TryReconcileSubscriptionAsync(subscriptionReference, traceId, cancellationToken);
            if (reconciled?.Id is not null)
            {
                await RecordSubscriptionAsync(user.Id, productHandle, subscriptionReference, reconciled, cancellationToken);
                return Completed(reconciled, selectedPlan);
            }

            return Pending("Enrollment was accepted and is still being reconciled. Retry this request shortly.");
        }
        catch (AuthSchemeException exception)
        {
            await ReleaseSubscriptionClaimAsync(claim, cancellationToken);
            _logger.LogError(exception, "Maxio subscription create could not apply configured authentication. TraceId={TraceId}", traceId);
            throw new MaxioBillingException(StatusCodes.Status502BadGateway, "The billing provider is temporarily unavailable.", exception);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The durable claim remains pending; a later request will resolve the outcome by the subscription reference.
            return Pending("Enrollment is still being reconciled. Retry this request shortly.");
        }
        catch (SdkException exception)
        {
            _logger.LogError(exception, "Maxio subscription create failed before a usable result. Reconciling by reference. TraceId={TraceId}", traceId);
            var reconciled = await TryReconcileSubscriptionAsync(subscriptionReference, traceId, cancellationToken);
            if (reconciled?.Id is not null)
            {
                await RecordSubscriptionAsync(user.Id, productHandle, subscriptionReference, reconciled, cancellationToken);
                return Completed(reconciled, selectedPlan);
            }

            return Pending("Enrollment is still being reconciled. Retry this request shortly.");
        }
    }

    public async Task<MySubscriptionsResponse> GetMySubscriptionsAsync(
        ApplicationUser user,
        string traceId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(user.Id))
        {
            throw new MaxioBillingException(StatusCodes.Status401Unauthorized, "The authenticated account could not be resolved.");
        }

        var customerReference = MakeReference("customer", user.Id);
        var customer = await FindCustomerByReferenceAsync(customerReference, traceId, cancellationToken);
        if (customer is null)
        {
            return new MySubscriptionsResponse(Array.Empty<SubscriptionSummary>());
        }

        if (customer.Id is not int customerId)
        {
            throw new MaxioBillingException(StatusCodes.Status502BadGateway, "The billing provider returned an incomplete customer record.");
        }

        var result = await ExecuteReadAsync(
            "ListCustomerSubscriptions",
            token => _client.Customers.ListCustomerSubscriptionsAsResult(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: token),
            traceId,
            cancellationToken);

        if (!result.TryGetResponse(out var subscriptionResponses))
        {
            if (result.TryGetError(out var error))
            {
                _logger.LogWarning("Maxio list customer subscriptions failed with status {StatusCode}. TraceId={TraceId}", (int)result.StatusCode, traceId);
                _ = error.StatusCode;
            }

            throw new MaxioBillingException(StatusCodes.Status502BadGateway, "The subscription account is temporarily unavailable.");
        }

        var subscriptions = subscriptionResponses
            .Where(item => item.Subscription is not null)
            .Select(item => ToSummary(item.Subscription!, plan: null))
            .ToArray();

        _logger.LogInformation("Listed {SubscriptionCount} Maxio subscriptions for the authenticated account. TraceId={TraceId}", subscriptions.Length, traceId);
        return new MySubscriptionsResponse(subscriptions);
    }

    private async Task<EnsureCustomerResult> EnsureCustomerAsync(
        ApplicationUser user,
        string traceId,
        CancellationToken cancellationToken)
    {
        var reference = MakeReference("customer", user.Id);
        var customer = await FindCustomerByReferenceAsync(reference, traceId, cancellationToken);
        if (customer?.Id is int existingCustomerId)
        {
            await RecordCustomerAsync(user.Id, reference, existingCustomerId, cancellationToken);
            return new EnsureCustomerResult(existingCustomerId, false);
        }

        var storedLink = await _identityContext.MaxioCustomerLinks.SingleOrDefaultAsync(
            link => link.UserId == user.Id,
            cancellationToken);
        if (storedLink is not null)
        {
            if (!storedLink.IsComplete)
            {
                return new EnsureCustomerResult(null, true);
            }

            // Maxio confirmed the stored customer reference no longer exists; discard this stale local mapping.
            _identityContext.MaxioCustomerLinks.Remove(storedLink);
            await _identityContext.SaveChangesAsync(cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new MaxioBillingException(StatusCodes.Status422UnprocessableEntity, "Add an email address to your account before subscribing.");
        }

        var claim = new MaxioCustomerLink
        {
            UserId = user.Id,
            CustomerReference = reference,
            IsComplete = false,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };

        if (!await TryClaimCustomerAsync(claim, cancellationToken))
        {
            return new EnsureCustomerResult(null, true);
        }

        var firstName = !string.IsNullOrWhiteSpace(user.UserName)
            ? user.UserName
            : "Shopper";

        try
        {
            var result = await _client.Customers.CreateCustomerAsResult(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = firstName,
                            LastName = "eShopOnWeb",
                            Email = user.Email,
                            Reference = reference
                        }
                    }
                },
                new RequestOptions { MaxRetries = 0 },
                cancellationToken);

            if (result.TryGetResponse(out var customerResponse) && customerResponse.Customer.Id is int customerId)
            {
                claim.MaxioCustomerId = customerId;
                claim.IsComplete = true;
                claim.UpdatedAtUtc = DateTimeOffset.UtcNow;
                await _identityContext.SaveChangesAsync(cancellationToken);
                _logger.LogInformation("Created Maxio customer for an authenticated eShop account. TraceId={TraceId}", traceId);
                return new EnsureCustomerResult(customerId, false);
            }

            if (result.TryGetError(out var createError))
            {
                if (createError.TryGetCustomerErrorResponseModel(out _))
                {
                    // Keep provider validation details out of application logs and HTTP responses.
                }
                else if (createError.TryGetRawError(out _))
                {
                    // Do not log raw error bodies, which may contain customer data.
                }

                if (IsAmbiguousStatus(result.StatusCode))
                {
                    var reconciled = await TryReconcileCustomerAsync(user.Id, reference, traceId, cancellationToken);
                    return reconciled is null
                        ? new EnsureCustomerResult(null, true)
                        : new EnsureCustomerResult(reconciled, false);
                }

                await ReleaseCustomerClaimAsync(claim, cancellationToken);
                _logger.LogWarning("Maxio rejected customer create with status {StatusCode}. TraceId={TraceId}", (int)result.StatusCode, traceId);
                var responseStatus = MapProviderRejectionStatus(result.StatusCode);
                throw new MaxioBillingException(responseStatus, "The billing provider could not create the customer.");
            }

            var foundCustomerId = await TryReconcileCustomerAsync(user.Id, reference, traceId, cancellationToken);
            return foundCustomerId is null
                ? new EnsureCustomerResult(null, true)
                : new EnsureCustomerResult(foundCustomerId, false);
        }
        catch (ResponseDeserializationException exception)
        {
            _logger.LogWarning(exception, "Maxio customer create returned an unreadable response. Reconciling by reference. TraceId={TraceId}", traceId);
            if (!IsUnknownWriteOutcome(exception.StatusCode))
            {
                await ReleaseCustomerClaimAsync(claim, cancellationToken);
                throw new MaxioBillingException(
                    MapProviderRejectionStatus(exception.StatusCode),
                    "The billing provider could not create the customer.");
            }

            var reconciled = await TryReconcileCustomerAsync(user.Id, reference, traceId, cancellationToken);
            return reconciled is null
                ? new EnsureCustomerResult(null, true)
                : new EnsureCustomerResult(reconciled, false);
        }
        catch (SdkTimeoutException exception)
        {
            _logger.LogWarning(exception, "Maxio customer create timed out. Reconciling by reference. TraceId={TraceId}", traceId);
            var reconciled = await TryReconcileCustomerAsync(user.Id, reference, traceId, cancellationToken);
            return reconciled is null
                ? new EnsureCustomerResult(null, true)
                : new EnsureCustomerResult(reconciled, false);
        }
        catch (SdkConnectionException exception)
        {
            _logger.LogWarning(exception, "Maxio customer create lost its response. Reconciling by reference. TraceId={TraceId}", traceId);
            var reconciled = await TryReconcileCustomerAsync(user.Id, reference, traceId, cancellationToken);
            return reconciled is null
                ? new EnsureCustomerResult(null, true)
                : new EnsureCustomerResult(reconciled, false);
        }
        catch (AuthSchemeException exception)
        {
            await ReleaseCustomerClaimAsync(claim, cancellationToken);
            _logger.LogError(exception, "Maxio customer create could not apply configured authentication. TraceId={TraceId}", traceId);
            throw new MaxioBillingException(StatusCodes.Status502BadGateway, "The billing provider is temporarily unavailable.", exception);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The persistent claim prevents a retry from sending another create while the outcome is unknown.
            return new EnsureCustomerResult(null, true);
        }
        catch (SdkException exception)
        {
            _logger.LogError(exception, "Maxio customer create failed before a usable result. Reconciling by reference. TraceId={TraceId}", traceId);
            var reconciled = await TryReconcileCustomerAsync(user.Id, reference, traceId, cancellationToken);
            return reconciled is null
                ? new EnsureCustomerResult(null, true)
                : new EnsureCustomerResult(reconciled, false);
        }
    }

    private async Task<int?> TryReconcileCustomerAsync(
        string userId,
        string reference,
        string traceId,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        try
        {
            var customer = await FindCustomerByReferenceAsync(reference, traceId, cancellationToken);
            if (customer?.Id is not int customerId)
            {
                return null;
            }

            await RecordCustomerAsync(userId, reference, customerId, cancellationToken);
            return customerId;
        }
        catch (MaxioBillingException)
        {
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<Customer?> FindCustomerByReferenceAsync(
        string reference,
        string traceId,
        CancellationToken cancellationToken)
    {
        var result = await ExecuteReadAsync(
            "ReadCustomerByReference",
            token => _client.Customers.ReadCustomerByReferenceAsResult(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: token),
            traceId,
            cancellationToken);

        if (result.TryGetResponse(out var customerResponse))
        {
            return customerResponse.Customer;
        }

        if (result.TryGetError(out var error))
        {
            if (result.StatusCode == HttpStatusCode.NotFound || error.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            _logger.LogWarning("Maxio customer lookup failed with status {StatusCode}. TraceId={TraceId}", (int)result.StatusCode, traceId);
        }

        throw new MaxioBillingException(StatusCodes.Status502BadGateway, "The billing provider is temporarily unavailable.");
    }

    private async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(
        string reference,
        string traceId,
        CancellationToken cancellationToken)
    {
        var result = await ExecuteReadAsync(
            "FindSubscription",
            token => _client.Subscriptions.FindSubscriptionAsResult(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: token),
            traceId,
            cancellationToken);

        if (result.TryGetResponse(out var response))
        {
            return response.Subscription;
        }

        if (result.TryGetError(out var error))
        {
            if (error.TryGetNoContent(out _) && result.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (error.TryGetRawError(out _))
            {
                _logger.LogWarning("Maxio subscription lookup failed with status {StatusCode}. TraceId={TraceId}", (int)result.StatusCode, traceId);
            }
        }

        throw new MaxioBillingException(StatusCodes.Status502BadGateway, "The billing provider is temporarily unavailable.");
    }

    private async Task<MaxioSubscription?> TryReconcileSubscriptionAsync(
        string reference,
        string traceId,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        try
        {
            return await FindSubscriptionByReferenceAsync(reference, traceId, cancellationToken);
        }
        catch (MaxioBillingException)
        {
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<bool> TryClaimCustomerAsync(MaxioCustomerLink claim, CancellationToken cancellationToken)
    {
        _identityContext.MaxioCustomerLinks.Add(claim);
        try
        {
            await _identityContext.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception exception) when (IsPossibleKeyConflict(exception))
        {
            _identityContext.ChangeTracker.Clear();
            var existing = await _identityContext.MaxioCustomerLinks.AsNoTracking()
                .SingleOrDefaultAsync(link => link.UserId == claim.UserId, cancellationToken);
            if (existing is not null)
            {
                return false;
            }

            throw;
        }
    }

    private async Task<bool> TryClaimSubscriptionAsync(MaxioSubscriptionClaim claim, CancellationToken cancellationToken)
    {
        _identityContext.MaxioSubscriptionClaims.Add(claim);
        try
        {
            await _identityContext.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception exception) when (IsPossibleKeyConflict(exception))
        {
            _identityContext.ChangeTracker.Clear();
            var existing = await _identityContext.MaxioSubscriptionClaims.AsNoTracking()
                .SingleOrDefaultAsync(
                    item => item.UserId == claim.UserId && item.ProductHandle == claim.ProductHandle,
                    cancellationToken);
            if (existing is not null)
            {
                return false;
            }

            throw;
        }
    }

    private async Task RecordCustomerAsync(
        string userId,
        string reference,
        int customerId,
        CancellationToken cancellationToken)
    {
        var link = await _identityContext.MaxioCustomerLinks.SingleOrDefaultAsync(
            item => item.UserId == userId,
            cancellationToken);
        if (link is null)
        {
            link = new MaxioCustomerLink
            {
                UserId = userId,
                CustomerReference = reference
            };
            _identityContext.MaxioCustomerLinks.Add(link);
        }

        link.CustomerReference = reference;
        link.MaxioCustomerId = customerId;
        link.IsComplete = true;
        link.UpdatedAtUtc = DateTimeOffset.UtcNow;

        try
        {
            await _identityContext.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception) when (IsPossibleKeyConflict(exception))
        {
            _identityContext.ChangeTracker.Clear();
            var current = await _identityContext.MaxioCustomerLinks.SingleOrDefaultAsync(
                item => item.UserId == userId,
                cancellationToken);
            if (current is null)
            {
                throw;
            }

            current.CustomerReference = reference;
            current.MaxioCustomerId = customerId;
            current.IsComplete = true;
            current.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await _identityContext.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task RecordSubscriptionAsync(
        string userId,
        string productHandle,
        string reference,
        MaxioSubscription subscription,
        CancellationToken cancellationToken)
    {
        if (subscription.Id is not int subscriptionId)
        {
            return;
        }

        var claim = await _identityContext.MaxioSubscriptionClaims.SingleOrDefaultAsync(
            item => item.UserId == userId && item.ProductHandle == productHandle,
            cancellationToken);
        if (claim is null)
        {
            claim = new MaxioSubscriptionClaim
            {
                UserId = userId,
                ProductHandle = productHandle,
                SubscriptionReference = reference
            };
            _identityContext.MaxioSubscriptionClaims.Add(claim);
        }

        claim.SubscriptionReference = reference;
        claim.MaxioSubscriptionId = subscriptionId;
        claim.IsComplete = true;
        claim.UpdatedAtUtc = DateTimeOffset.UtcNow;

        try
        {
            await _identityContext.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception) when (IsPossibleKeyConflict(exception))
        {
            _identityContext.ChangeTracker.Clear();
            var current = await _identityContext.MaxioSubscriptionClaims.SingleOrDefaultAsync(
                item => item.UserId == userId && item.ProductHandle == productHandle,
                cancellationToken);
            if (current is null)
            {
                throw;
            }

            current.SubscriptionReference = reference;
            current.MaxioSubscriptionId = subscriptionId;
            current.IsComplete = true;
            current.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await _identityContext.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task ReleaseCustomerClaimAsync(MaxioCustomerLink claim, CancellationToken cancellationToken)
    {
        _identityContext.MaxioCustomerLinks.Remove(claim);
        await _identityContext.SaveChangesAsync(cancellationToken);
    }

    private async Task ReleaseSubscriptionClaimAsync(MaxioSubscriptionClaim claim, CancellationToken cancellationToken)
    {
        _identityContext.MaxioSubscriptionClaims.Remove(claim);
        await _identityContext.SaveChangesAsync(cancellationToken);
    }

    private async Task<T> ExecuteReadAsync<T>(
        string operation,
        Func<CancellationToken, Task<T>> execute,
        string traceId,
        CancellationToken cancellationToken)
    {
        try
        {
            return await execute(cancellationToken);
        }
        catch (ResponseDeserializationException exception)
        {
            _logger.LogError(exception, "Maxio {Operation} returned a body that did not match its generated model. TraceId={TraceId}", operation, traceId);
            throw new MaxioBillingException(StatusCodes.Status502BadGateway, "The billing provider returned an unreadable response.", exception);
        }
        catch (SdkTimeoutException exception)
        {
            _logger.LogWarning(exception, "Maxio {Operation} timed out. TraceId={TraceId}", operation, traceId);
            throw new MaxioBillingException(StatusCodes.Status504GatewayTimeout, "The billing provider did not respond in time.", exception);
        }
        catch (SdkConnectionException exception)
        {
            _logger.LogWarning(exception, "Maxio {Operation} could not be reached. TraceId={TraceId}", operation, traceId);
            throw new MaxioBillingException(StatusCodes.Status502BadGateway, "The billing provider is temporarily unavailable.", exception);
        }
        catch (SdkException exception)
        {
            _logger.LogError(exception, "Maxio {Operation} failed. TraceId={TraceId}", operation, traceId);
            throw new MaxioBillingException(StatusCodes.Status502BadGateway, "The billing provider is temporarily unavailable.", exception);
        }
    }

    private async Task<T?> ExecuteReadResultAsync<T>(
        string operation,
        Func<CancellationToken, Task<T>> execute,
        string traceId,
        CancellationToken cancellationToken) where T : class
    {
        return await ExecuteReadAsync(operation, execute, traceId, cancellationToken);
    }

    private static bool IsPossibleKeyConflict(Exception exception) =>
        exception is DbUpdateException or ArgumentException or InvalidOperationException;

    private static bool IsAmbiguousStatus(HttpStatusCode statusCode) =>
        statusCode == HttpStatusCode.RequestTimeout || (int)statusCode >= 500;

    private static bool IsUnknownWriteOutcome(HttpStatusCode statusCode) =>
        ((int)statusCode >= 200 && (int)statusCode < 300) || IsAmbiguousStatus(statusCode);

    private static int MapProviderRejectionStatus(HttpStatusCode statusCode) => statusCode switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => StatusCodes.Status502BadGateway,
        HttpStatusCode.TooManyRequests => StatusCodes.Status503ServiceUnavailable,
        _ when (int)statusCode is >= 400 and < 500 => (int)statusCode,
        _ => StatusCodes.Status502BadGateway
    };

    private static string MakeReference(string purpose, string value)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"{purpose}:{value}"));
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    private static SubscriptionPlanDto ToPlanDto(Product product)
    {
        var priceInCents = product.PriceInCents;
        return new SubscriptionPlanDto(
            product.Handle!,
            product.Name ?? product.Handle!,
            product.Description,
            priceInCents is long cents ? cents / 100m : null,
            priceInCents,
            product.Interval,
            product.IntervalUnit?.Value,
            product.RequireCreditCard);
    }

    private static SubscriptionEnrollmentResponse Completed(MaxioSubscription subscription, SubscriptionPlanDto? plan) =>
        new("completed", ToSummary(subscription, plan), null);

    private static SubscriptionEnrollmentResponse Pending(string message) =>
        new("pending", null, message);

    private static SubscriptionSummary ToSummary(MaxioSubscription subscription, SubscriptionPlanDto? plan)
    {
        var priceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? plan?.PriceInCents;
        return new SubscriptionSummary(
            subscription.Id,
            subscription.Product?.Handle ?? plan?.Handle,
            subscription.Product?.Name ?? plan?.Name,
            priceInCents is long cents ? cents / 100m : null,
            priceInCents,
            subscription.Currency,
            subscription.State?.Value,
            subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt);
    }

    private readonly record struct EnsureCustomerResult(int? CustomerId, bool IsPending);
}
