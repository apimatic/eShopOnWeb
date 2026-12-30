using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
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
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionBillingService
{
    private const int ProductPageSize = 100;
    private const int MaximumProductPages = 20;

    private readonly MaxioAdvancedBillingClient _maxio;
    private readonly MaxioBillingSettings _settings;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly AppIdentityDbContext _identityDb;
    private readonly BillingRequestLocks _requestLocks;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(
        MaxioAdvancedBillingClient maxio,
        Microsoft.Extensions.Options.IOptions<MaxioBillingSettings> settings,
        UserManager<ApplicationUser> userManager,
        AppIdentityDbContext identityDb,
        BillingRequestLocks requestLocks,
        ILogger<SubscriptionBillingService> logger)
    {
        _maxio = maxio;
        _settings = settings.Value;
        _userManager = userManager;
        _identityDb = identityDb;
        _requestLocks = requestLocks;
        _logger = logger;
    }

    public async Task<SubscriptionPlansResponse> GetPlansAsync(string traceId, CancellationToken cancellationToken)
    {
        var products = await LoadFamilyProductsAsync(traceId, cancellationToken);
        var plans = new List<SubscriptionPlanDto>();

        foreach (var productResponse in products.Products)
        {
            var product = productResponse!.Product!;
            if (product.ArchivedAt is not null)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(product.Handle))
            {
                RejectMalformedProviderResponse("ListProductsForProductFamily", traceId);
            }

            var handle = product.Handle!;

            plans.Add(new SubscriptionPlanDto(
                handle,
                string.IsNullOrWhiteSpace(product.Name) ? handle : product.Name!,
                product.PriceInCents,
                product.PriceInCents is long priceInCents ? priceInCents / 100m : null,
                product.Interval,
                product.IntervalUnit is null ? null : IntervalUnitValue(product.IntervalUnit),
                product.RequireCreditCard));
        }

        return new SubscriptionPlansResponse(plans, products.Truncated);
    }

    public async Task<SubscriptionDto> SubscribeAsync(
        ClaimsPrincipal principal,
        SubscribeRequest request,
        string traceId,
        CancellationToken cancellationToken)
    {
        ValidateSubscribeRequest(request);
        var user = await ResolveUserAsync(principal);
        using var userLock = await _requestLocks.AcquireAsync($"user:{user.Id}", cancellationToken);

        var catalog = await LoadFamilyProductsAsync(traceId, cancellationToken);
        var plan = catalog.Products
            .Where(item => item?.Product is { ArchivedAt: null, Handle: not null })
            .Select(item => item!.Product!)
            .FirstOrDefault(product => string.Equals(product.Handle, request.PlanHandle.Trim(), StringComparison.Ordinal));

        if (plan is null || string.IsNullOrWhiteSpace(plan.Handle))
        {
            throw new SubscriptionBillingException(new BillingProblem(400, "That plan is not available."));
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new SubscriptionBillingException(new BillingProblem(422, "Your account needs an email address before subscribing."));
        }

        var customer = await EnsureCustomerAsync(user, request, traceId, cancellationToken);
        if (customer.Id is not int customerId)
        {
            throw UnknownWriteOutcome("Your Maxio customer record is still being confirmed.");
        }

        var subscriptionReference = StableReference("eshop-subscription", $"{user.Id}\n{plan.Handle}");
        var claim = await ClaimSubscriptionAsync(user.Id, plan.Handle, subscriptionReference, traceId, cancellationToken);
        if (!claim.OwnsClaim)
        {
            var existing = await FindSubscriptionByReferenceAsync(subscriptionReference, traceId, cancellationToken);
            if (existing is null)
            {
                throw UnknownWriteOutcome("Your subscription request is still being confirmed.");
            }

            await RecordSubscriptionAsync(claim.Claim, existing, cancellationToken);
            return MapSubscription(existing);
        }

        return await CreateSubscriptionWithCollectionMethodAsync(
            claim.Claim,
            plan,
            customerId,
            CollectionMethod.Invoice,
            traceId,
            cancellationToken);
    }

    private async Task<SubscriptionDto> CreateSubscriptionWithCollectionMethodAsync(
        BillingSubscriptionClaim claim,
        Product plan,
        int customerId,
        CollectionMethod collectionMethod,
        string traceId,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _maxio.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = collectionMethod,
                            Reference = claim.SubscriptionReference
                        }
                    }
                },
                new RequestOptions { MaxRetries = 0 },
                cancellationToken);

            if (response.Subscription is null)
            {
                return await ReconcileSubscriptionWriteAsync(claim, null, traceId, cancellationToken);
            }

            await RecordSubscriptionAsync(claim, response.Subscription, cancellationToken);
            _logger.LogInformation("Maxio subscription was created for trace {TraceId}.", traceId);
            return MapSubscription(response.Subscription);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            if (ex.Error.TryGetErrorListResponseModel(out var errorList))
            {
                LogSubscriptionValidationCategories(errorList.Errors, (int)ex.StatusCode, traceId);
                if (ex.StatusCode == HttpStatusCode.UnprocessableEntity &&
                    collectionMethod == CollectionMethod.Invoice &&
                    IsUnsupportedCollectionMethodValidation(errorList.Errors))
                {
                    _logger.LogInformation(
                        "Maxio requires the Relationship Invoicing collection mode; trace {TraceId}.",
                        traceId);
                    return await CreateSubscriptionWithCollectionMethodAsync(
                        claim,
                        plan,
                        customerId,
                        CollectionMethod.Remittance,
                        traceId,
                        cancellationToken);
                }
            }
            else if (ex.Error.TryGetRawError(out var rawError))
            {
                ConsumeRawError(rawError);
            }

            return await ReconcileSubscriptionWriteAsync(claim, ex.StatusCode, traceId, cancellationToken);
        }
        catch (ResponseDeserializationException ex)
        {
            return await ReconcileSubscriptionWriteAsync(claim, ex.StatusCode, traceId, cancellationToken);
        }
        catch (AuthSchemeException)
        {
            await ReleaseSubscriptionClaimAsync(claim, cancellationToken);
            LogProviderFailure("CreateSubscription", null, traceId);
            throw ProviderFailure(null);
        }
        catch (SdkTimeoutException)
        {
            return await ReconcileSubscriptionWriteAsync(claim, null, traceId, cancellationToken);
        }
        catch (SdkConnectionException)
        {
            return await ReconcileSubscriptionWriteAsync(claim, null, traceId, cancellationToken);
        }
        catch (SdkException ex)
        {
            HttpStatusCode? status = ex is ApiException apiException ? apiException.StatusCode : null;
            return await ReconcileSubscriptionWriteAsync(claim, status, traceId, cancellationToken);
        }
    }

    public async Task<MySubscriptionsResponse> GetMySubscriptionsAsync(
        ClaimsPrincipal principal,
        string traceId,
        CancellationToken cancellationToken)
    {
        var user = await ResolveUserAsync(principal);
        var customerReference = CustomerReference(user.Id);
        var customer = await FindCustomerByReferenceAsync(customerReference, traceId, cancellationToken);

        if (customer is null)
        {
            var pendingCustomer = await _identityDb.BillingCustomerClaims
                .AsNoTracking()
                .SingleOrDefaultAsync(claim => claim.UserId == user.Id, cancellationToken);

            if (pendingCustomer is { Completed: false })
            {
                throw UnknownWriteOutcome("Your Maxio customer record is still being confirmed.");
            }

            return new MySubscriptionsResponse(Array.Empty<SubscriptionDto>());
        }

        if (customer.Id is not int customerId)
        {
            throw ProviderFailure(null);
        }

        var subscriptions = await ReadRawAsync(
            "ListCustomerSubscriptions",
            token => _maxio.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: token),
            traceId,
            cancellationToken);

        if (subscriptions is null || subscriptions.Any(item => item?.Subscription is null))
        {
            RejectMalformedProviderResponse("ListCustomerSubscriptions", traceId);
        }

        var result = subscriptions
            .Select(item => MapSubscription(item.Subscription!))
            .ToArray();

        return new MySubscriptionsResponse(result);
    }

    private async Task<(IReadOnlyList<ProductResponse> Products, bool Truncated)> LoadFamilyProductsAsync(
        string traceId,
        CancellationToken cancellationToken)
    {
        var families = await ReadRawAsync(
            "ListProductFamilies",
            token => _maxio.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: token),
            traceId,
            cancellationToken);

        if (families is null || families.Any(item => item?.ProductFamily is null))
        {
            RejectMalformedProviderResponse("ListProductFamilies", traceId);
        }

        var matchedFamily = families
            .Select(item => item.ProductFamily!)
            .Where(family => family.ArchivedAt is null)
            .FirstOrDefault(family => string.Equals(
                family.Handle,
                _settings.ProductFamilyHandle,
                StringComparison.Ordinal));

        if (matchedFamily is null || string.IsNullOrWhiteSpace(matchedFamily.Handle))
        {
            _logger.LogError("Configured Maxio product family was not returned; trace {TraceId}.", traceId);
            throw new SubscriptionBillingException(new BillingProblem(503, "Subscription plans are temporarily unavailable."));
        }

        var products = new List<ProductResponse>();
        var truncated = false;
        var familyReference = $"handle:{matchedFamily.Handle}";

        for (var page = 1; page <= MaximumProductPages; page++)
        {
            var pageProducts = await ReadProductPageAsync(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = familyReference,
                    Page = page,
                    PerPage = ProductPageSize,
                    IncludeArchived = false
                },
                traceId,
                cancellationToken);

            products.AddRange(pageProducts);
            if (pageProducts.Count < ProductPageSize)
            {
                break;
            }

            if (page == MaximumProductPages)
            {
                truncated = true;
                _logger.LogWarning("Maxio plan catalog reached its page cap; trace {TraceId}.", traceId);
            }
        }

        return (products, truncated);
    }

    private async Task<IReadOnlyList<ProductResponse>> ReadProductPageAsync(
        ListProductsForProductFamilyRequest request,
        string traceId,
        CancellationToken cancellationToken)
    {
        try
        {
            var products = await _maxio.ProductFamilies.ListProductsForProductFamily(
                request,
                cancellationToken: cancellationToken);
            if (products is null || products.Any(item =>
                    item?.Product is null ||
                    item.Product.ArchivedAt is null && string.IsNullOrWhiteSpace(item.Product.Handle)))
            {
                RejectMalformedProviderResponse("ListProductsForProductFamily", traceId);
            }

            _logger.LogInformation("Maxio ListProductsForProductFamily completed; trace {TraceId}.", traceId);
            return products;
        }
        catch (ApiException<ListProductsForProductFamilyError> ex)
        {
            if (ex.Error.TryGetString(out _))
            {
                // Avoid logging a provider error string that might contain customer data.
            }
            else if (ex.Error.TryGetRawError(out var rawError))
            {
                ConsumeRawError(rawError);
            }

            LogProviderFailure("ListProductsForProductFamily", (int)ex.StatusCode, traceId);
            if (ex.StatusCode == HttpStatusCode.NotFound)
            {
                throw new SubscriptionBillingException(new BillingProblem(503, "Subscription plans are temporarily unavailable."));
            }

            throw ProviderFailure((int)ex.StatusCode);
        }
        catch (ResponseDeserializationException ex)
        {
            LogProviderFailure("ListProductsForProductFamily", (int)ex.StatusCode, traceId);
            throw ProviderFailure((int)ex.StatusCode);
        }
        catch (SdkTimeoutException)
        {
            LogProviderFailure("ListProductsForProductFamily", null, traceId);
            throw ProviderFailure(null);
        }
        catch (SdkConnectionException)
        {
            LogProviderFailure("ListProductsForProductFamily", null, traceId);
            throw ProviderFailure(null);
        }
        catch (AuthSchemeException)
        {
            LogProviderFailure("ListProductsForProductFamily", null, traceId);
            throw ProviderFailure(null);
        }
        catch (SdkException ex)
        {
            var status = ex is ApiException apiException ? (int)apiException.StatusCode : (int?)null;
            LogProviderFailure("ListProductsForProductFamily", status, traceId);
            throw ProviderFailure(status);
        }
    }

    private async Task<Customer?> FindCustomerByReferenceAsync(
        string reference,
        string traceId,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _maxio.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
            _logger.LogInformation("Maxio ReadCustomerByReference completed; trace {TraceId}.", traceId);
            if (response.Customer is null)
            {
                throw ProviderFailure(null);
            }

            return response.Customer;
        }
        catch (ApiException<RawError> ex)
        {
            ConsumeRawError(ex.Error);
            if (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            LogProviderFailure("ReadCustomerByReference", (int)ex.StatusCode, traceId);
            throw ProviderFailure((int)ex.StatusCode);
        }
        catch (ResponseDeserializationException ex)
        {
            LogProviderFailure("ReadCustomerByReference", (int)ex.StatusCode, traceId);
            throw ProviderFailure((int)ex.StatusCode);
        }
        catch (SdkTimeoutException)
        {
            LogProviderFailure("ReadCustomerByReference", null, traceId);
            throw ProviderFailure(null);
        }
        catch (SdkConnectionException)
        {
            LogProviderFailure("ReadCustomerByReference", null, traceId);
            throw ProviderFailure(null);
        }
        catch (AuthSchemeException)
        {
            LogProviderFailure("ReadCustomerByReference", null, traceId);
            throw ProviderFailure(null);
        }
        catch (SdkException ex)
        {
            var status = ex is ApiException apiException ? (int)apiException.StatusCode : (int?)null;
            LogProviderFailure("ReadCustomerByReference", status, traceId);
            throw ProviderFailure(status);
        }
    }

    private async Task<Subscription?> FindSubscriptionByReferenceAsync(
        string reference,
        string traceId,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _maxio.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
            _logger.LogInformation("Maxio FindSubscription completed; trace {TraceId}.", traceId);
            if (response?.Subscription is null)
            {
                RejectMalformedProviderResponse("FindSubscription", traceId);
            }

            return response!.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            if (ex.Error.TryGetNoContent(out _))
            {
                return null;
            }

            if (ex.Error.TryGetRawError(out var rawError))
            {
                ConsumeRawError(rawError);
            }

            LogProviderFailure("FindSubscription", (int)ex.StatusCode, traceId);
            throw ProviderFailure((int)ex.StatusCode);
        }
        catch (ResponseDeserializationException ex)
        {
            LogProviderFailure("FindSubscription", (int)ex.StatusCode, traceId);
            throw ProviderFailure((int)ex.StatusCode);
        }
        catch (SdkTimeoutException)
        {
            LogProviderFailure("FindSubscription", null, traceId);
            throw ProviderFailure(null);
        }
        catch (SdkConnectionException)
        {
            LogProviderFailure("FindSubscription", null, traceId);
            throw ProviderFailure(null);
        }
        catch (AuthSchemeException)
        {
            LogProviderFailure("FindSubscription", null, traceId);
            throw ProviderFailure(null);
        }
        catch (SdkException ex)
        {
            var status = ex is ApiException apiException ? (int)apiException.StatusCode : (int?)null;
            LogProviderFailure("FindSubscription", status, traceId);
            throw ProviderFailure(status);
        }
    }

    private async Task<Customer> EnsureCustomerAsync(
        ApplicationUser user,
        SubscribeRequest request,
        string traceId,
        CancellationToken cancellationToken)
    {
        var reference = CustomerReference(user.Id);
        var claim = await _identityDb.BillingCustomerClaims
            .SingleOrDefaultAsync(item => item.UserId == user.Id, cancellationToken);

        if (claim is not null)
        {
            var providerCustomer = await FindCustomerByReferenceAsync(reference, traceId, cancellationToken);
            if (providerCustomer?.Id is int existingId)
            {
                await RecordCustomerAsync(claim, existingId, cancellationToken);
                return providerCustomer;
            }

            throw UnknownWriteOutcome("Your Maxio customer record is still being confirmed.");
        }

        var alreadyExists = await FindCustomerByReferenceAsync(reference, traceId, cancellationToken);
        if (alreadyExists?.Id is int alreadyExistsId)
        {
            var completedClaim = NewCustomerClaim(user.Id, reference, alreadyExistsId, completed: true);
            await InsertOrReadCustomerClaimAsync(completedClaim, cancellationToken);
            return alreadyExists;
        }

        if (alreadyExists is not null)
        {
            throw UnknownWriteOutcome("Your Maxio customer record is still being confirmed.");
        }

        claim = NewCustomerClaim(user.Id, reference, customerId: null, completed: false);
        if (!await InsertCustomerClaimIfOwnerAsync(claim, cancellationToken))
        {
            var concurrentCustomer = await FindCustomerByReferenceAsync(reference, traceId, cancellationToken);
            if (concurrentCustomer?.Id is int concurrentId)
            {
                var existingClaim = await _identityDb.BillingCustomerClaims
                    .SingleAsync(item => item.UserId == user.Id, cancellationToken);
                await RecordCustomerAsync(existingClaim, concurrentId, cancellationToken);
                return concurrentCustomer;
            }

            throw UnknownWriteOutcome("Your Maxio customer record is still being confirmed.");
        }

        var (firstName, lastName) = ContactName(user, request);
        try
        {
            var response = await _maxio.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = firstName,
                            LastName = lastName,
                            Email = user.Email!,
                            Reference = reference
                        }
                    }
                },
                new RequestOptions { MaxRetries = 0 },
                cancellationToken);

            if (response.Customer?.Id is int customerId)
            {
                await RecordCustomerAsync(claim, customerId, cancellationToken);
                _logger.LogInformation("Maxio customer was created for trace {TraceId}.", traceId);
                return response.Customer;
            }

            return await ReconcileCustomerWriteAsync(claim, null, traceId, cancellationToken);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            if (ex.Error.TryGetCustomerErrorResponseModel(out _))
            {
                // The typed validation body is not logged because it may include personal data.
            }
            else if (ex.Error.TryGetRawError(out var rawError))
            {
                ConsumeRawError(rawError);
            }

            return await ReconcileCustomerWriteAsync(claim, ex.StatusCode, traceId, cancellationToken);
        }
        catch (ResponseDeserializationException ex)
        {
            return await ReconcileCustomerWriteAsync(claim, ex.StatusCode, traceId, cancellationToken);
        }
        catch (AuthSchemeException)
        {
            await ReleaseCustomerClaimAsync(claim, cancellationToken);
            LogProviderFailure("CreateCustomer", null, traceId);
            throw ProviderFailure(null);
        }
        catch (SdkTimeoutException)
        {
            return await ReconcileCustomerWriteAsync(claim, null, traceId, cancellationToken);
        }
        catch (SdkConnectionException)
        {
            return await ReconcileCustomerWriteAsync(claim, null, traceId, cancellationToken);
        }
        catch (SdkException ex)
        {
            HttpStatusCode? status = ex is ApiException apiException ? apiException.StatusCode : null;
            return await ReconcileCustomerWriteAsync(claim, status, traceId, cancellationToken);
        }
    }

    private async Task<Customer> ReconcileCustomerWriteAsync(
        BillingCustomerClaim claim,
        HttpStatusCode? status,
        string traceId,
        CancellationToken cancellationToken)
    {
        if (IsDefiniteClientRejection(status))
        {
            await ReleaseCustomerClaimAsync(claim, cancellationToken);
            LogProviderFailure("CreateCustomer", (int)status!.Value, traceId);
            throw ProviderFailure((int)status.Value);
        }

        try
        {
            var customer = await FindCustomerByReferenceAsync(claim.CustomerReference, traceId, cancellationToken);
            if (customer?.Id is int customerId)
            {
                await RecordCustomerAsync(claim, customerId, cancellationToken);
                return customer;
            }
        }
        catch (SubscriptionBillingException ex)
        {
            _logger.LogWarning("Maxio customer outcome remains unresolved; trace {TraceId}, HTTP {StatusCode}.", traceId, ex.Problem.StatusCode);
        }

        LogProviderFailure("CreateCustomer", status is null ? null : (int)status.Value, traceId);
        throw UnknownWriteOutcome("Your Maxio customer record is still being confirmed.");
    }

    private async Task<SubscriptionDto> ReconcileSubscriptionWriteAsync(
        BillingSubscriptionClaim claim,
        HttpStatusCode? status,
        string traceId,
        CancellationToken cancellationToken)
    {
        if (IsDefiniteClientRejection(status))
        {
            await ReleaseSubscriptionClaimAsync(claim, cancellationToken);
            LogProviderFailure("CreateSubscription", (int)status!.Value, traceId);
            throw ProviderFailure((int)status.Value);
        }

        try
        {
            var existing = await FindSubscriptionByReferenceAsync(claim.SubscriptionReference, traceId, cancellationToken);
            if (existing is not null)
            {
                await RecordSubscriptionAsync(claim, existing, cancellationToken);
                return MapSubscription(existing);
            }
        }
        catch (SubscriptionBillingException ex)
        {
            _logger.LogWarning("Maxio subscription outcome remains unresolved; trace {TraceId}, HTTP {StatusCode}.", traceId, ex.Problem.StatusCode);
        }

        LogProviderFailure("CreateSubscription", status is null ? null : (int)status.Value, traceId);
        throw UnknownWriteOutcome("Your subscription request is still being confirmed.");
    }

    private async Task<(BillingSubscriptionClaim Claim, bool OwnsClaim)> ClaimSubscriptionAsync(
        string userId,
        string productHandle,
        string reference,
        string traceId,
        CancellationToken cancellationToken)
    {
        var existingClaim = await _identityDb.BillingSubscriptionClaims.SingleOrDefaultAsync(
            item => item.UserId == userId && item.ProductHandle == productHandle,
            cancellationToken);

        if (existingClaim is not null)
        {
            var existing = await FindSubscriptionByReferenceAsync(reference, traceId, cancellationToken);
            if (existing is null)
            {
                throw UnknownWriteOutcome("Your subscription request is still being confirmed.");
            }

            await RecordSubscriptionAsync(existingClaim, existing, cancellationToken);
            return (existingClaim, false);
        }

        var providerSubscription = await FindSubscriptionByReferenceAsync(reference, traceId, cancellationToken);
        if (providerSubscription is not null)
        {
            var completedClaim = new BillingSubscriptionClaim
            {
                UserId = userId,
                ProductHandle = productHandle,
                SubscriptionReference = reference,
                MaxioSubscriptionId = providerSubscription.Id,
                Completed = true,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };

            if (await InsertSubscriptionClaimIfOwnerAsync(completedClaim, cancellationToken))
            {
                return (completedClaim, false);
            }

            existingClaim = await _identityDb.BillingSubscriptionClaims.SingleAsync(
                item => item.UserId == userId && item.ProductHandle == productHandle,
                cancellationToken);
            await RecordSubscriptionAsync(existingClaim, providerSubscription, cancellationToken);
            return (existingClaim, false);
        }

        var claim = new BillingSubscriptionClaim
        {
            UserId = userId,
            ProductHandle = productHandle,
            SubscriptionReference = reference,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        if (await InsertSubscriptionClaimIfOwnerAsync(claim, cancellationToken))
        {
            return (claim, true);
        }

        existingClaim = await _identityDb.BillingSubscriptionClaims.SingleAsync(
            item => item.UserId == userId && item.ProductHandle == productHandle,
            cancellationToken);
        var concurrentlyCreated = await FindSubscriptionByReferenceAsync(reference, traceId, cancellationToken);
        if (concurrentlyCreated is not null)
        {
            await RecordSubscriptionAsync(existingClaim, concurrentlyCreated, cancellationToken);
            return (existingClaim, false);
        }

        throw UnknownWriteOutcome("Your subscription request is still being confirmed.");
    }

    private async Task<T> ReadRawAsync<T>(
        string operation,
        Func<CancellationToken, Task<T>> action,
        string traceId,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await action(cancellationToken);
            _logger.LogInformation("Maxio {Operation} completed; trace {TraceId}.", operation, traceId);
            return result;
        }
        catch (ApiException<RawError> ex)
        {
            ConsumeRawError(ex.Error);
            LogProviderFailure(operation, (int)ex.StatusCode, traceId);
            throw ProviderFailure((int)ex.StatusCode);
        }
        catch (ResponseDeserializationException ex)
        {
            LogProviderFailure(operation, (int)ex.StatusCode, traceId);
            throw ProviderFailure((int)ex.StatusCode);
        }
        catch (SdkTimeoutException)
        {
            LogProviderFailure(operation, null, traceId);
            throw ProviderFailure(null);
        }
        catch (SdkConnectionException)
        {
            LogProviderFailure(operation, null, traceId);
            throw ProviderFailure(null);
        }
        catch (AuthSchemeException)
        {
            LogProviderFailure(operation, null, traceId);
            throw ProviderFailure(null);
        }
        catch (SdkException ex)
        {
            var status = ex is ApiException apiException ? (int)apiException.StatusCode : (int?)null;
            LogProviderFailure(operation, status, traceId);
            throw ProviderFailure(status);
        }
    }

    private async Task<ApplicationUser> ResolveUserAsync(ClaimsPrincipal principal)
    {
        var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? principal.FindFirstValue("sub");
        if (!string.IsNullOrWhiteSpace(userId))
        {
            var user = await _userManager.FindByIdAsync(userId);
            if (user is not null)
            {
                return user;
            }
        }

        var userName = principal.Identity?.Name ?? principal.FindFirstValue(ClaimTypes.Name);
        if (!string.IsNullOrWhiteSpace(userName))
        {
            var user = await _userManager.FindByNameAsync(userName);
            if (user is not null)
            {
                return user;
            }
        }

        throw new SubscriptionBillingException(new BillingProblem(401, "The authenticated account could not be resolved."));
    }

    private async Task<bool> InsertCustomerClaimIfOwnerAsync(
        BillingCustomerClaim claim,
        CancellationToken cancellationToken)
    {
        _identityDb.BillingCustomerClaims.Add(claim);
        try
        {
            await _identityDb.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException)
        {
            _identityDb.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    private async Task<BillingCustomerClaim> InsertOrReadCustomerClaimAsync(BillingCustomerClaim claim, CancellationToken cancellationToken)
    {
        if (await InsertCustomerClaimIfOwnerAsync(claim, cancellationToken))
        {
            return claim;
        }

        var currentClaim = await _identityDb.BillingCustomerClaims.SingleAsync(
            item => item.UserId == claim.UserId,
            cancellationToken);
        await RecordCustomerAsync(currentClaim, claim.MaxioCustomerId!.Value, cancellationToken);
        return currentClaim;
    }

    private async Task<bool> InsertSubscriptionClaimIfOwnerAsync(
        BillingSubscriptionClaim claim,
        CancellationToken cancellationToken)
    {
        _identityDb.BillingSubscriptionClaims.Add(claim);
        try
        {
            await _identityDb.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException)
        {
            _identityDb.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    private async Task RecordCustomerAsync(BillingCustomerClaim claim, int customerId, CancellationToken cancellationToken)
    {
        claim.MaxioCustomerId = customerId;
        claim.Completed = true;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await _identityDb.SaveChangesAsync(cancellationToken);
    }

    private async Task RecordSubscriptionAsync(BillingSubscriptionClaim claim, Subscription subscription, CancellationToken cancellationToken)
    {
        claim.MaxioSubscriptionId = subscription.Id;
        claim.Completed = true;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await _identityDb.SaveChangesAsync(cancellationToken);
    }

    private async Task ReleaseCustomerClaimAsync(BillingCustomerClaim claim, CancellationToken cancellationToken)
    {
        _identityDb.BillingCustomerClaims.Remove(claim);
        await _identityDb.SaveChangesAsync(cancellationToken);
    }

    private async Task ReleaseSubscriptionClaimAsync(BillingSubscriptionClaim claim, CancellationToken cancellationToken)
    {
        _identityDb.BillingSubscriptionClaims.Remove(claim);
        await _identityDb.SaveChangesAsync(cancellationToken);
    }

    private BillingCustomerClaim NewCustomerClaim(string userId, string reference, int? customerId, bool completed)
    {
        var now = DateTimeOffset.UtcNow;
        return new BillingCustomerClaim
        {
            UserId = userId,
            CustomerReference = reference,
            MaxioCustomerId = customerId,
            Completed = completed,
            CreatedAt = now,
            UpdatedAt = now
        };
    }

    private static SubscriptionDto MapSubscription(Subscription subscription)
    {
        var priceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents;
        return new SubscriptionDto(
            subscription.Id,
            subscription.Product?.Handle,
            subscription.Product?.Name ?? subscription.Product?.Handle ?? "Subscription",
            priceInCents,
            priceInCents is long price ? price / 100m : null,
            subscription.Currency,
            subscription.State is null ? null : SubscriptionStateValue(subscription.State),
            subscription.NextAssessmentAt);
    }

    private static string IntervalUnitValue(IntervalUnit unit) => unit.Match(
        onDay: static () => "day",
        onMonth: static () => "month",
        otherwise: static value => value);

    private static string SubscriptionStateValue(SubscriptionState state) => state.Match(
        onPending: static () => "pending",
        onFailedToCreate: static () => "failed_to_create",
        onTrialing: static () => "trialing",
        onAssessing: static () => "assessing",
        onActive: static () => "active",
        onSoftFailure: static () => "soft_failure",
        onPastDue: static () => "past_due",
        onSuspended: static () => "suspended",
        onCanceled: static () => "canceled",
        onExpired: static () => "expired",
        onPaused: static () => "paused",
        onUnpaid: static () => "unpaid",
        onTrialEnded: static () => "trial_ended",
        onOnHold: static () => "on_hold",
        onAwaitingSignup: static () => "awaiting_signup",
        otherwise: static value => value);

    private static void ValidateSubscribeRequest(SubscribeRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle) || request.PlanHandle.Length > 255)
        {
            throw new SubscriptionBillingException(new BillingProblem(400, "A valid plan handle is required."));
        }

        if (request.FirstName?.Length > 100 || request.LastName?.Length > 100)
        {
            throw new SubscriptionBillingException(new BillingProblem(400, "Contact names must be 100 characters or fewer."));
        }
    }

    private static (string FirstName, string LastName) ContactName(ApplicationUser user, SubscribeRequest request)
    {
        var localPart = user.Email!.Split('@', 2)[0];
        var pieces = localPart.Split(['.', '_', '-', '+'], StringSplitOptions.RemoveEmptyEntries);
        var firstName = string.IsNullOrWhiteSpace(request.FirstName) ? pieces.FirstOrDefault() ?? "Shopper" : request.FirstName.Trim();
        var lastName = string.IsNullOrWhiteSpace(request.LastName) ? pieces.Skip(1).LastOrDefault() ?? "Shopper" : request.LastName.Trim();
        return (firstName, lastName);
    }

    private static string CustomerReference(string userId) => StableReference("eshop-customer", userId);

    private static string StableReference(string prefix, string value)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return $"{prefix}-{Convert.ToHexString(digest).ToLowerInvariant()}";
    }

    private void LogProviderFailure(string operation, int? statusCode, string traceId)
    {
        _logger.LogWarning("Maxio {Operation} failed with HTTP {StatusCode}; trace {TraceId}.", operation, statusCode, traceId);
    }

    private void LogSubscriptionValidationCategories(
        IReadOnlyList<string> errors,
        int statusCode,
        string traceId)
    {
        var categories = errors
            .Select(ClassifySubscriptionValidationError)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(category => category, StringComparer.Ordinal)
            .ToArray();

        _logger.LogWarning(
            "Maxio CreateSubscription was rejected with HTTP {StatusCode}; validation categories {Categories}; trace {TraceId}.",
            statusCode,
            string.Join(",", categories),
            traceId);
    }

    private static string ClassifySubscriptionValidationError(string error)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return "provider_validation";
        }

        var value = error.ToLowerInvariant();
        var required = value.Contains("required", StringComparison.Ordinal);
        if (value.Contains("payment profile", StringComparison.Ordinal))
        {
            return required ? "payment_profile_required" : "payment_profile";
        }

        if (value.Contains("payment method", StringComparison.Ordinal))
        {
            return required ? "payment_method_required" : "payment_method";
        }

        if (value.Contains("credit card", StringComparison.Ordinal))
        {
            return required ? "credit_card_required" : "credit_card";
        }

        if (value.Contains("collection method", StringComparison.Ordinal))
        {
            return "payment_collection_method";
        }

        if (value.Contains("payment", StringComparison.Ordinal) ||
            value.Contains("bank account", StringComparison.Ordinal))
        {
            return "payment";
        }

        if (value.Contains("product", StringComparison.Ordinal) ||
            value.Contains("plan", StringComparison.Ordinal) ||
            value.Contains("price", StringComparison.Ordinal))
        {
            return "plan";
        }

        if (value.Contains("customer", StringComparison.Ordinal) ||
            value.Contains("email", StringComparison.Ordinal) ||
            value.Contains("name", StringComparison.Ordinal))
        {
            return "customer";
        }

        if (value.Contains("reference", StringComparison.Ordinal))
        {
            return "reference";
        }

        return "provider_validation";
    }

    private static bool IsUnsupportedCollectionMethodValidation(IReadOnlyList<string> errors)
    {
        foreach (var error in errors)
        {
            if (string.IsNullOrWhiteSpace(error))
            {
                continue;
            }

            var value = error.ToLowerInvariant();
            var mentionsCollectionMethod =
                value.Contains("collection method", StringComparison.Ordinal) ||
                value.Contains("payment_collection_method", StringComparison.Ordinal) ||
                value.Contains("invoice", StringComparison.Ordinal) && value.Contains("method", StringComparison.Ordinal);
            var rejectsCollectionMethod =
                value.Contains("invalid", StringComparison.Ordinal) ||
                value.Contains("unsupported", StringComparison.Ordinal) ||
                value.Contains("not supported", StringComparison.Ordinal) ||
                value.Contains("not allowed", StringComparison.Ordinal) ||
                value.Contains("not permitted", StringComparison.Ordinal) ||
                value.Contains("not available", StringComparison.Ordinal) ||
                value.Contains("not compatible", StringComparison.Ordinal) ||
                value.Contains("only valid", StringComparison.Ordinal) ||
                value.Contains("only supports", StringComparison.Ordinal);

            if (mentionsCollectionMethod && rejectsCollectionMethod)
            {
                return true;
            }
        }

        return false;
    }

    [DoesNotReturn]
    private void RejectMalformedProviderResponse(string operation, string traceId)
    {
        LogProviderFailure(operation, null, traceId);
        throw ProviderFailure(null);
    }

    private static bool IsDefiniteClientRejection(HttpStatusCode? statusCode)
    {
        var status = statusCode is null ? 0 : (int)statusCode.Value;
        return status is >= 400 and < 500 &&
            status is not (408 or 409 or 425);
    }

    private static SubscriptionBillingException ProviderFailure(int? statusCode)
    {
        if (statusCode is 401 or 403)
        {
            return new SubscriptionBillingException(new BillingProblem(502, "The billing provider is unavailable."));
        }

        if (statusCode == 429)
        {
            return new SubscriptionBillingException(new BillingProblem(503, "The billing provider is temporarily busy."));
        }

        if (statusCode is >= 400 and < 500)
        {
            return new SubscriptionBillingException(new BillingProblem(statusCode.Value, "The billing provider rejected the request."));
        }

        return new SubscriptionBillingException(new BillingProblem(502, "The billing provider is temporarily unavailable."));
    }

    private static SubscriptionBillingException UnknownWriteOutcome(string message) =>
        new(new BillingProblem(503, message, OutcomeUnknown: true));

    private static void ConsumeRawError(RawError rawError)
    {
        _ = rawError.StatusCode;
        _ = rawError.ReadAsString();
    }
}
