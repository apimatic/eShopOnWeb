using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MaxioSubscriptionBillingService
{
    private const string CustomerLoginProvider = "Maxio";
    private const string CustomerTokenName = "Customer";
    private const string SubscriptionLoginProvider = "MaxioSubscription";
    private const int ProductPageSize = 200;
    private const int MaximumProductPages = 10;
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(25);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly AppIdentityDbContext _identityDb;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        AppIdentityDbContext identityDb,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _identityDb = identityDb;
        _settings = settings.Value;
        _logger = logger;
    }

    public Task<SubscriptionPlansResponse> GetPlansAsync(CancellationToken cancellationToken) =>
        WithRequestBudgetAsync(GetPlansCoreAsync, cancellationToken);

    public Task<SubscriptionOperationResponse> SubscribeAsync(
        ApplicationUser user,
        string productHandle,
        CancellationToken cancellationToken) =>
        WithRequestBudgetAsync(ct => SubscribeCoreAsync(user, productHandle, cancellationToken, ct), cancellationToken);

    public Task<MySubscriptionsResponse> GetMySubscriptionsAsync(
        ApplicationUser user,
        CancellationToken cancellationToken) =>
        WithRequestBudgetAsync(ct => GetMySubscriptionsCoreAsync(user, ct), cancellationToken);

    public async Task ReconcilePendingClaimsAsync(int maximumClaims, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(RequestBudget);

        var pendingClaims = await _identityDb.UserTokens
            .Where(token =>
                (token.LoginProvider == CustomerLoginProvider && token.Name == CustomerTokenName && token.Value == PendingCustomerValue) ||
                (token.LoginProvider == SubscriptionLoginProvider && token.Value != null && token.Value.StartsWith(PendingSubscriptionPrefix)))
            .OrderBy(token => token.UserId)
            .Take(maximumClaims)
            .ToListAsync(budget.Token);

        foreach (var claim in pendingClaims)
        {
            if (budget.IsCancellationRequested)
            {
                break;
            }

            try
            {
                if (claim.LoginProvider == CustomerLoginProvider)
                {
                    var customer = await ReadCustomerByReferenceAsync(CustomerReference(claim.UserId), budget.Token);
                    if (customer?.Id is int customerId)
                    {
                        await ConfirmCustomerClaimAsync(claim, customerId, budget.Token);
                    }
                }
                else if (TryGetPendingProductHandle(claim.Value, out var productHandle))
                {
                    var subscription = await FindSubscriptionByReferenceAsync(
                        SubscriptionReference(claim.UserId, productHandle), budget.Token);
                    if (subscription?.Id is int subscriptionId)
                    {
                        await ConfirmSubscriptionClaimAsync(claim, subscriptionId, budget.Token);
                    }
                }
            }
            catch (MaxioBillingException exception)
            {
                _logger.LogWarning(
                    "Maxio reconciliation for {ClaimKind} remains pending after provider status {ProviderStatusCode}.",
                    claim.LoginProvider,
                    exception.ProviderStatusCode);
            }
        }
    }

    private async Task<SubscriptionPlansResponse> GetPlansCoreAsync(CancellationToken cancellationToken)
    {
        var plans = new List<SubscriptionPlanDto>();

        for (var pageNumber = 1; pageNumber <= MaximumProductPages; pageNumber++)
        {
            var result = await InvokeSdkAsync(
                "ListProductsForProductFamily",
                isWrite: false,
                ct => _client.ProductFamilies.ListProductsForProductFamilyAsResult(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                        Page = pageNumber,
                        PerPage = ProductPageSize
                    },
                    cancellationToken: ct),
                cancellationToken);

            if (!result.TryGetResponse(out var products))
            {
                var correlationId = result.TryGetError(out var error)
                    ? CorrelationId(error)
                    : null;
                throw ProviderFailure(
                    "ListProductsForProductFamily",
                    (int)result.StatusCode,
                    correlationId,
                    outcomeMayBeUnknown: false);
            }

            foreach (var response in products)
            {
                var product = response.Product;
                if (product.ArchivedAt is not null || string.IsNullOrWhiteSpace(product.Handle))
                {
                    continue;
                }

                plans.Add(new SubscriptionPlanDto(
                    product.Handle,
                    product.Name,
                    product.Description,
                    product.PriceInCents,
                    product.Interval,
                    product.IntervalUnit?.Value));
            }

            if (products.Count < ProductPageSize)
            {
                return new SubscriptionPlansResponse(plans, IsTruncated: false, NextPage: null);
            }
        }

        return new SubscriptionPlansResponse(
            plans,
            IsTruncated: true,
            NextPage: MaximumProductPages + 1);
    }

    private async Task<SubscriptionOperationResponse> SubscribeCoreAsync(
        ApplicationUser user,
        string requestedProductHandle,
        CancellationToken callerCancellationToken,
        CancellationToken cancellationToken)
    {
        var productHandle = requestedProductHandle.Trim();
        if (productHandle.Length == 0)
        {
            throw new MaxioBillingException("ValidateProductHandle", "A subscription plan handle is required.", 400);
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new MaxioBillingException("ValidateCustomerEmail", "Add an email address to your account before subscribing.", 400);
        }

        var planList = await GetPlansCoreAsync(cancellationToken);
        var plan = planList.Plans.FirstOrDefault(candidate =>
            string.Equals(candidate.Handle, productHandle, StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            if (planList.IsTruncated)
            {
                throw new MaxioBillingException(
                    "ValidateProductHandle",
                    "The available plan list is incomplete. Try again shortly.",
                    503);
            }

            throw new MaxioBillingException("ValidateProductHandle", "That subscription plan is not available.", 404);
        }

        var customerResolution = await EnsureCustomerAsync(user, callerCancellationToken, cancellationToken);
        if (customerResolution.IsPending)
        {
            return PendingOperation("Your customer account is being reconciled. Check your subscriptions shortly.");
        }

        var normalizedHandle = plan.Handle!.ToLowerInvariant();
        var subscriptionTokenName = Hash(normalizedHandle);
        var subscriptionReference = SubscriptionReference(user.Id, normalizedHandle);
        var subscriptionClaim = await TryClaimAsync(
            user.Id,
            SubscriptionLoginProvider,
            subscriptionTokenName,
            PendingSubscriptionValue(normalizedHandle),
            cancellationToken);

        if (!subscriptionClaim.IsOwner)
        {
            return await ReconcileSubscriptionClaimAsync(
                subscriptionClaim.Token!,
                plan,
                subscriptionReference,
                cancellationToken);
        }

        var preexisting = await FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
        if (preexisting?.Id is int priorId)
        {
            await ConfirmSubscriptionClaimAsync(subscriptionClaim.Token!, priorId, cancellationToken);
            return ExistingOperation(plan, preexisting);
        }

        try
        {
            var result = await InvokeSdkAsync(
                "CreateSubscription",
                isWrite: true,
                ct => _client.Subscriptions.CreateSubscriptionAsResult(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerResolution.CustomerId,
                                PaymentCollectionMethod = CollectionMethod.Invoice,
                                Reference = subscriptionReference
                            }
                        }
                    },
                    new RequestOptions { MaxRetries = 0 },
                    ct),
                cancellationToken);

            if (result.TryGetResponse(out var response))
            {
                if (response.Subscription?.Id is int subscriptionId)
                {
                    await ConfirmSubscriptionClaimAsync(subscriptionClaim.Token!, subscriptionId, cancellationToken);
                    return CreatedOperation(plan, response.Subscription);
                }

                throw ProviderFailure("CreateSubscription", (int)result.StatusCode, null, outcomeMayBeUnknown: true);
            }

            if (result.TryGetError(out var error))
            {
                var failure = ProviderFailure(
                    "CreateSubscription",
                    (int)result.StatusCode,
                    CorrelationId(error),
                    outcomeMayBeUnknown: IsAmbiguousWriteStatus((int)result.StatusCode),
                    callerSafeMessage: error.TryGetErrorListResponseModel(out var errorList) && errorList.Errors.Count > 0
                        ? string.Join(" ", errorList.Errors)
                        : null);
                throw failure;
            }

            throw ProviderFailure(
                "CreateSubscription",
                (int)result.StatusCode,
                correlationId: null,
                outcomeMayBeUnknown: true);
        }
        catch (MaxioBillingException failure)
        {
            var resolved = await TryReconcileSubscriptionAsync(
                subscriptionClaim.Token!,
                plan,
                subscriptionReference,
                failure,
                cancellationToken);
            if (resolved is not null)
            {
                return resolved;
            }

            if (failure.OutcomeMayBeUnknown || callerCancellationToken.IsCancellationRequested)
            {
                return PendingOperation("Your subscription request may still be processing. Check your subscriptions shortly.");
            }

            await ReleaseClaimAsync(subscriptionClaim.Token!, cancellationToken);
            throw;
        }
    }

    private async Task<MySubscriptionsResponse> GetMySubscriptionsCoreAsync(
        ApplicationUser user,
        CancellationToken cancellationToken)
    {
        var customerClaim = await FindClaimAsync(user.Id, CustomerLoginProvider, CustomerTokenName, cancellationToken);
        int? customerId = customerClaim is not null && TryReadConfirmedId(customerClaim.Value, out var mappedId)
            ? mappedId
            : null;

        if (customerId is null)
        {
            var customer = await ReadCustomerByReferenceAsync(CustomerReference(user.Id), cancellationToken);
            if (customer is null)
            {
                if (customerClaim?.Value == PendingCustomerValue)
                {
                    return new MySubscriptionsResponse(IsPending: true, [], "Customer creation is being reconciled.");
                }

                return new MySubscriptionsResponse(IsPending: false, [], "No subscriptions found.");
            }

            if (customer.Id is not int foundCustomerId)
            {
                throw new MaxioBillingException("ReadCustomerByReference", "The billing provider returned an incomplete customer record.", 502);
            }

            if (customerClaim is null)
            {
                var claim = await TryClaimAsync(
                    user.Id,
                    CustomerLoginProvider,
                    CustomerTokenName,
                    PendingCustomerValue,
                    cancellationToken);
                customerClaim = claim.Token;
            }

            await ConfirmCustomerClaimAsync(customerClaim!, foundCustomerId, cancellationToken);
            customerId = foundCustomerId;
        }

        var subscriptions = await ListCustomerSubscriptionsAsync(customerId.Value, cancellationToken);
        if (subscriptions is null)
        {
            var customer = await ReadCustomerByReferenceAsync(CustomerReference(user.Id), cancellationToken);
            if (customer is null)
            {
                return new MySubscriptionsResponse(IsPending: false, [], "No subscriptions found.");
            }

            if (customer.Id is not int recoveredCustomerId)
            {
                throw new MaxioBillingException("ReadCustomerByReference", "The billing provider returned an incomplete customer record.", 502);
            }

            customerClaim ??= await FindClaimAsync(user.Id, CustomerLoginProvider, CustomerTokenName, cancellationToken);
            if (customerClaim is not null)
            {
                await ConfirmCustomerClaimAsync(customerClaim, recoveredCustomerId, cancellationToken);
            }

            subscriptions = await ListCustomerSubscriptionsAsync(recoveredCustomerId, cancellationToken) ?? [];
        }

        return new MySubscriptionsResponse(
            IsPending: false,
            subscriptions.Select(ToSummary).ToArray(),
            "Current subscriptions loaded from Maxio.");
    }

    private async Task<CustomerResolution> EnsureCustomerAsync(
        ApplicationUser user,
        CancellationToken callerCancellationToken,
        CancellationToken cancellationToken)
    {
        var claim = await FindClaimAsync(user.Id, CustomerLoginProvider, CustomerTokenName, cancellationToken);
        if (claim is not null)
        {
            if (TryReadConfirmedId(claim.Value, out var existingId))
            {
                return new CustomerResolution(existingId, IsPending: false);
            }

            var reconciled = await ReadCustomerByReferenceAsync(CustomerReference(user.Id), cancellationToken);
            if (reconciled?.Id is int reconciledId)
            {
                await ConfirmCustomerClaimAsync(claim, reconciledId, cancellationToken);
                return new CustomerResolution(reconciledId, IsPending: false);
            }

            return new CustomerResolution(null, IsPending: true);
        }

        var newClaim = await TryClaimAsync(
            user.Id,
            CustomerLoginProvider,
            CustomerTokenName,
            PendingCustomerValue,
            cancellationToken);
        if (!newClaim.IsOwner)
        {
            return await EnsureCustomerAsync(user, callerCancellationToken, cancellationToken);
        }

        try
        {
            var existingCustomer = await ReadCustomerByReferenceAsync(CustomerReference(user.Id), cancellationToken);
            if (existingCustomer?.Id is int existingCustomerId)
            {
                await ConfirmCustomerClaimAsync(newClaim.Token!, existingCustomerId, cancellationToken);
                return new CustomerResolution(existingCustomerId, IsPending: false);
            }

            var displaySuffix = Hash(user.Id)[..12];
            var result = await InvokeSdkAsync(
                "CreateCustomer",
                isWrite: true,
                ct => _client.Customers.CreateCustomerAsResult(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = "eShopOnWeb",
                                LastName = "Customer-" + displaySuffix,
                                Email = user.Email!,
                                Reference = CustomerReference(user.Id)
                            }
                        }
                    },
                    new RequestOptions { MaxRetries = 0 },
                    ct),
                cancellationToken);

            if (result.TryGetResponse(out var response))
            {
                if (response.Customer.Id is int customerId)
                {
                    await ConfirmCustomerClaimAsync(newClaim.Token!, customerId, cancellationToken);
                    return new CustomerResolution(customerId, IsPending: false);
                }

                throw ProviderFailure("CreateCustomer", (int)result.StatusCode, null, outcomeMayBeUnknown: true);
            }

            if (result.TryGetError(out var error))
            {
                var failure = ProviderFailure(
                    "CreateCustomer",
                    (int)result.StatusCode,
                    CorrelationId(error),
                    outcomeMayBeUnknown: IsAmbiguousWriteStatus((int)result.StatusCode));

                var reconciled = await TryReconcileCustomerAsync(newClaim.Token!, failure, cancellationToken);
                if (reconciled is int recoveredId)
                {
                    return new CustomerResolution(recoveredId, IsPending: false);
                }

                if (failure.OutcomeMayBeUnknown)
                {
                    return new CustomerResolution(null, IsPending: true);
                }

                throw failure;
            }

            throw ProviderFailure(
                "CreateCustomer",
                (int)result.StatusCode,
                correlationId: null,
                outcomeMayBeUnknown: true);
        }
        catch (MaxioBillingException failure)
        {
            var reconciled = await TryReconcileCustomerAsync(newClaim.Token!, failure, cancellationToken);
            if (reconciled is int recoveredId)
            {
                return new CustomerResolution(recoveredId, IsPending: false);
            }

            if (failure.OutcomeMayBeUnknown || callerCancellationToken.IsCancellationRequested)
            {
                return new CustomerResolution(null, IsPending: true);
            }

            await ReleaseClaimAsync(newClaim.Token!, cancellationToken);
            throw;
        }
    }

    private async Task<SubscriptionOperationResponse> ReconcileSubscriptionClaimAsync(
        IdentityUserToken<string> claim,
        SubscriptionPlanDto plan,
        string subscriptionReference,
        CancellationToken cancellationToken)
    {
        try
        {
            var subscription = await FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
            if (subscription?.Id is int subscriptionId)
            {
                await ConfirmSubscriptionClaimAsync(claim, subscriptionId, cancellationToken);
                return ExistingOperation(plan, subscription);
            }

            claim.Value = PendingSubscriptionValue(plan.Handle!.ToLowerInvariant());
            await _identityDb.SaveChangesAsync(cancellationToken);
            return PendingOperation("Your subscription request is being reconciled. Check your subscriptions shortly.");
        }
        catch (MaxioBillingException)
        {
            return PendingOperation("Your subscription request is being reconciled. Check your subscriptions shortly.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return PendingOperation("Your subscription request is being reconciled. Check your subscriptions shortly.");
        }
    }

    private async Task<SubscriptionOperationResponse?> TryReconcileSubscriptionAsync(
        IdentityUserToken<string> claim,
        SubscriptionPlanDto plan,
        string subscriptionReference,
        MaxioBillingException originalFailure,
        CancellationToken cancellationToken)
    {
        if (!originalFailure.OutcomeMayBeUnknown && !IsDefiniteProviderRejection(originalFailure.ProviderStatusCode))
        {
            return null;
        }

        try
        {
            var subscription = await FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
            if (subscription?.Id is int subscriptionId)
            {
                await ConfirmSubscriptionClaimAsync(claim, subscriptionId, cancellationToken);
                return ExistingOperation(plan, subscription);
            }

            if (originalFailure.OutcomeMayBeUnknown)
            {
                claim.Value = PendingSubscriptionValue(plan.Handle!.ToLowerInvariant());
                await _identityDb.SaveChangesAsync(cancellationToken);
                return PendingOperation("Your subscription request may still be processing. Check your subscriptions shortly.");
            }
        }
        catch (MaxioBillingException)
        {
            if (originalFailure.OutcomeMayBeUnknown)
            {
                return PendingOperation("Your subscription request may still be processing. Check your subscriptions shortly.");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (originalFailure.OutcomeMayBeUnknown)
            {
                return PendingOperation("Your subscription request may still be processing. Check your subscriptions shortly.");
            }
        }

        return null;
    }

    private async Task<int?> TryReconcileCustomerAsync(
        IdentityUserToken<string> claim,
        MaxioBillingException originalFailure,
        CancellationToken cancellationToken)
    {
        try
        {
            var customer = await ReadCustomerByReferenceAsync(CustomerReference(claim.UserId), cancellationToken);
            if (customer?.Id is int customerId)
            {
                await ConfirmCustomerClaimAsync(claim, customerId, cancellationToken);
                return customerId;
            }
        }
        catch (MaxioBillingException)
        {
            // The provider lookup failed too. Keep the existing claim for the background sweep.
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        if (originalFailure.OutcomeMayBeUnknown)
        {
            return null;
        }

        return null;
    }

    private async Task<Customer?> ReadCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var result = await InvokeSdkAsync(
            "ReadCustomerByReference",
            isWrite: false,
            ct => _client.Customers.ReadCustomerByReferenceAsResult(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct),
            cancellationToken);

        if (result.TryGetResponse(out var response))
        {
            return response.Customer;
        }

        if ((int)result.StatusCode == StatusCodes.Status404NotFound)
        {
            return null;
        }

        var correlationId = result.TryGetError(out var error) ? CorrelationId(error) : null;
        throw ProviderFailure("ReadCustomerByReference", (int)result.StatusCode, correlationId, outcomeMayBeUnknown: false);
    }

    private async Task<Subscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var result = await InvokeSdkAsync(
            "FindSubscription",
            isWrite: false,
            ct => _client.Subscriptions.FindSubscriptionAsResult(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: ct),
            cancellationToken);

        if (result.TryGetResponse(out var response))
        {
            return response.Subscription;
        }

        if ((int)result.StatusCode == StatusCodes.Status404NotFound)
        {
            return null;
        }

        var correlationId = result.TryGetError(out var error) ? CorrelationId(error) : null;
        throw ProviderFailure("FindSubscription", (int)result.StatusCode, correlationId, outcomeMayBeUnknown: false);
    }

    private async Task<IReadOnlyList<Subscription>?> ListCustomerSubscriptionsAsync(
        int customerId,
        CancellationToken cancellationToken)
    {
        var result = await InvokeSdkAsync(
            "ListCustomerSubscriptions",
            isWrite: false,
            ct => _client.Customers.ListCustomerSubscriptionsAsResult(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: ct),
            cancellationToken);

        if (result.TryGetResponse(out var subscriptions))
        {
            return subscriptions
                .Where(response => response.Subscription is not null)
                .Select(response => response.Subscription!)
                .ToArray();
        }

        if ((int)result.StatusCode == StatusCodes.Status404NotFound)
        {
            return null;
        }

        var correlationId = result.TryGetError(out var error) ? CorrelationId(error) : null;
        throw ProviderFailure("ListCustomerSubscriptions", (int)result.StatusCode, correlationId, outcomeMayBeUnknown: false);
    }

    private async Task<ClaimResult> TryClaimAsync(
        string userId,
        string loginProvider,
        string name,
        string value,
        CancellationToken cancellationToken)
    {
        var claim = new IdentityUserToken<string>
        {
            UserId = userId,
            LoginProvider = loginProvider,
            Name = name,
            Value = value
        };
        _identityDb.UserTokens.Add(claim);

        try
        {
            await _identityDb.SaveChangesAsync(cancellationToken);
            return new ClaimResult(claim, IsOwner: true);
        }
        catch (Exception exception) when (exception is DbUpdateException or ArgumentException)
        {
            _identityDb.Entry(claim).State = EntityState.Detached;
            var existingClaim = await FindClaimAsync(userId, loginProvider, name, cancellationToken);
            if (existingClaim is null)
            {
                throw;
            }

            return new ClaimResult(existingClaim, IsOwner: false);
        }
    }

    private Task<IdentityUserToken<string>?> FindClaimAsync(
        string userId,
        string loginProvider,
        string name,
        CancellationToken cancellationToken) =>
        _identityDb.UserTokens.FindAsync(new object?[] { userId, loginProvider, name }, cancellationToken).AsTask();

    private async Task ConfirmCustomerClaimAsync(
        IdentityUserToken<string> claim,
        int customerId,
        CancellationToken cancellationToken)
    {
        claim.Value = ConfirmedValue(customerId);
        await _identityDb.SaveChangesAsync(cancellationToken);
    }

    private async Task ConfirmSubscriptionClaimAsync(
        IdentityUserToken<string> claim,
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        claim.Value = ConfirmedValue(subscriptionId);
        await _identityDb.SaveChangesAsync(cancellationToken);
    }

    private async Task ReleaseClaimAsync(IdentityUserToken<string> claim, CancellationToken cancellationToken)
    {
        _identityDb.UserTokens.Remove(claim);
        await _identityDb.SaveChangesAsync(cancellationToken);
    }

    private async Task<T> InvokeSdkAsync<T>(
        string operation,
        bool isWrite,
        Func<CancellationToken, Task<T>> call,
        CancellationToken cancellationToken)
    {
        try
        {
            return await call(cancellationToken);
        }
        catch (ResponseDeserializationException exception)
        {
            var status = (int)exception.StatusCode;
            throw ProviderFailure(
                operation,
                status,
                correlationId: null,
                outcomeMayBeUnknown: isWrite && (status is >= 200 and < 300 || IsAmbiguousWriteStatus(status)),
                innerException: exception);
        }
        catch (SdkTimeoutException exception)
        {
            throw ProviderFailure(operation, null, null, outcomeMayBeUnknown: isWrite, exception);
        }
        catch (SdkConnectionException exception)
        {
            throw ProviderFailure(operation, null, null, outcomeMayBeUnknown: isWrite, exception);
        }
        catch (OperationCanceledException exception) when (isWrite && cancellationToken.IsCancellationRequested)
        {
            throw ProviderFailure(operation, null, null, outcomeMayBeUnknown: true, exception);
        }
        catch (AuthSchemeException exception)
        {
            throw ProviderFailure(operation, null, null, outcomeMayBeUnknown: false, exception);
        }
        catch (ApiException exception)
        {
            var status = (int)exception.StatusCode;
            throw ProviderFailure(operation, status, null, isWrite && IsAmbiguousWriteStatus(status), exception);
        }
        catch (SdkException exception)
        {
            throw ProviderFailure(operation, null, null, outcomeMayBeUnknown: isWrite, exception);
        }
    }

    private MaxioBillingException ProviderFailure(
        string operation,
        int? providerStatusCode,
        string? correlationId,
        bool outcomeMayBeUnknown,
        Exception? innerException = null,
        string? callerSafeMessage = null)
    {
        if (providerStatusCode is int status)
        {
            if (string.IsNullOrWhiteSpace(correlationId))
            {
                _logger.LogWarning(
                    "Maxio operation {Operation} returned status {ProviderStatusCode}.",
                    operation,
                    status);
            }
            else
            {
                _logger.LogWarning(
                    "Maxio operation {Operation} returned status {ProviderStatusCode}; provider correlation {ProviderCorrelationId}.",
                    operation,
                    status,
                    correlationId);
            }
        }
        else
        {
            _logger.LogError(innerException, "Maxio operation {Operation} did not return a usable response.", operation);
        }

        return new MaxioBillingException(
            operation,
            callerSafeMessage ?? (outcomeMayBeUnknown
                ? "The billing provider may have processed this request. The result is being reconciled."
                : "The billing provider could not complete the request."),
            providerStatusCode,
            outcomeMayBeUnknown,
            innerException);
    }

    private static bool IsAmbiguousWriteStatus(int statusCode) =>
        statusCode is 408 or 425 or 429 or 503 || statusCode >= 500;

    private static bool IsDefiniteProviderRejection(int? statusCode) =>
        statusCode is >= 400 and < 500 && !IsAmbiguousWriteStatus(statusCode.Value);

    private static string? CorrelationId(ListProductsForProductFamilyError error) =>
        error.TryGetRawError(out var raw) ? CorrelationId(raw) : null;

    private static string? CorrelationId(CreateCustomerError error)
    {
        if (error.TryGetCustomerErrorResponseModel(out var response))
        {
            return CorrelationId(response.AdditionalProperties);
        }

        return error.TryGetRawError(out var raw) ? CorrelationId(raw) : null;
    }

    private static string? CorrelationId(CreateSubscriptionError error)
    {
        if (error.TryGetErrorListResponseModel(out var response))
        {
            return CorrelationId(response.AdditionalProperties);
        }

        return error.TryGetRawError(out var raw) ? CorrelationId(raw) : null;
    }

    private static string? CorrelationId(FindSubscriptionError error)
    {
        if (error.TryGetNoContent(out var notFound))
        {
            return CorrelationId(notFound);
        }

        return error.TryGetRawError(out var raw) ? CorrelationId(raw) : null;
    }

    private static string? CorrelationId(RawError raw)
    {
        try
        {
            using var document = JsonDocument.Parse(raw.ReadAsString());
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("correlation_id", out var value) &&
                value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? CorrelationId(CustomerErrorResponseModel error) =>
        CorrelationId(error.AdditionalProperties);

    private static string? CorrelationId(ErrorListResponseModel error) =>
        CorrelationId(error.AdditionalProperties);

    private static string? CorrelationId(MaxioAdvancedBilling.Core.Models.AdditionalProperties properties) =>
        properties.TryGetValue<string>("correlation_id", out var correlationId) ? correlationId : null;

    private static SubscriptionSummaryDto ToSummary(Subscription subscription) => new(
        subscription.Id,
        subscription.Product?.Handle,
        subscription.Product?.Name,
        subscription.ProductPriceInCents,
        subscription.Product?.Interval,
        subscription.Product?.IntervalUnit?.Value,
        subscription.State?.Value,
        subscription.NextAssessmentAt);

    private static SubscriptionOperationResponse CreatedOperation(SubscriptionPlanDto plan, Subscription subscription) =>
        new(false, false, ToSummary(subscription) with
        {
            ProductHandle = subscription.Product?.Handle ?? plan.Handle,
            PlanName = subscription.Product?.Name ?? plan.Name,
            PriceInCents = subscription.ProductPriceInCents ?? plan.PriceInCents,
            Interval = subscription.Product?.Interval ?? plan.Interval,
            IntervalUnit = subscription.Product?.IntervalUnit?.Value ?? plan.IntervalUnit
        }, "Subscription created by Maxio.");

    private static SubscriptionOperationResponse ExistingOperation(SubscriptionPlanDto plan, Subscription subscription) =>
        new(false, true, CreatedOperation(plan, subscription).Subscription, "Subscription already exists in Maxio.");

    private static SubscriptionOperationResponse PendingOperation(string message) =>
        new(true, false, new SubscriptionSummaryDto(null, null, null, null, null, null, "pending", null, IsPending: true), message);

    private static string CustomerReference(string userId) => "eshop-customer-" + Hash(userId);

    private static string SubscriptionReference(string userId, string productHandle) =>
        "eshop-subscription-" + Hash(userId + "\n" + productHandle.ToLowerInvariant());

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string ConfirmedValue(int providerId) =>
        "confirmed|" + providerId.ToString(CultureInfo.InvariantCulture);

    private static bool TryReadConfirmedId(string? value, out int providerId)
    {
        providerId = default;
        return value is not null &&
            value.StartsWith("confirmed|", StringComparison.Ordinal) &&
            int.TryParse(value.AsSpan("confirmed|".Length), NumberStyles.None, CultureInfo.InvariantCulture, out providerId);
    }

    private const string PendingCustomerValue = "pending";
    private const string PendingSubscriptionPrefix = "pending|";

    private static string PendingSubscriptionValue(string productHandle) =>
        PendingSubscriptionPrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(productHandle));

    private static bool TryGetPendingProductHandle(string? value, out string productHandle)
    {
        productHandle = string.Empty;
        if (value is null || !value.StartsWith(PendingSubscriptionPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            productHandle = Encoding.UTF8.GetString(Convert.FromBase64String(value[PendingSubscriptionPrefix.Length..]));
            return productHandle.Length > 0;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private async Task<T> WithRequestBudgetAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken callerCancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(callerCancellationToken);
        budget.CancelAfter(RequestBudget);

        try
        {
            return await operation(budget.Token);
        }
        catch (OperationCanceledException exception) when (!callerCancellationToken.IsCancellationRequested)
        {
            throw ProviderFailure("RequestBudget", null, null, outcomeMayBeUnknown: false, exception);
        }
    }

    private sealed record ClaimResult(IdentityUserToken<string>? Token, bool IsOwner);

    private sealed record CustomerResolution(int? CustomerId, bool IsPending);
}
