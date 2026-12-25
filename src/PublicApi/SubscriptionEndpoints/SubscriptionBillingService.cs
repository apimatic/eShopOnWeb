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
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionBillingService
{
    private const int ProductsPerPage = 200;
    private const int MaxProductPages = 5;

    private static readonly RequestOptions NoWriteRetries = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _maxio;
    private readonly MaxioBillingSettings _settings;
    private readonly AppIdentityDbContext _identityDbContext;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(
        MaxioAdvancedBillingClient maxio,
        MaxioBillingSettings settings,
        AppIdentityDbContext identityDbContext,
        UserManager<ApplicationUser> userManager,
        ILogger<SubscriptionBillingService> logger)
    {
        _maxio = maxio;
        _settings = settings;
        _identityDbContext = identityDbContext;
        _userManager = userManager;
        _logger = logger;
    }

    public async Task<SubscriptionPlansResponse> ListPlansAsync(int startPage, CancellationToken cancellationToken)
    {
        if (startPage < 1 || startPage > int.MaxValue - MaxProductPages)
        {
            throw new ArgumentOutOfRangeException(nameof(startPage));
        }

        var products = new List<Product>();
        var isComplete = false;

        for (var page = startPage; page < startPage + MaxProductPages; page++)
        {
            var pageResult = await ExecuteMaxioAsync(
                "ListProductsForProductFamily",
                () => _maxio.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                        Page = page,
                        PerPage = ProductsPerPage,
                        IncludeArchived = false
                    },
                    cancellationToken: cancellationToken));

            foreach (var result in pageResult)
            {
                if (result?.Product is { ArchivedAt: null } product)
                {
                    products.Add(product);
                }
            }

            if (pageResult.Count < ProductsPerPage)
            {
                isComplete = true;
                break;
            }
        }

        var plans = products
            .Where(product =>
                !string.IsNullOrWhiteSpace(product.Handle) &&
                !string.IsNullOrWhiteSpace(product.Name) &&
                product.PriceInCents.HasValue &&
                product.Interval is > 0 &&
                product.IntervalUnit is not null)
            .Select(product => new SubscriptionPlanDto(
                product.Handle!,
                product.Name!,
                product.PriceInCents!.Value,
                product.PriceInCents.Value / 100m,
                product.Interval!.Value,
                product.IntervalUnit!.ToString()))
            .ToArray();

        return new SubscriptionPlansResponse(
            plans,
            isComplete,
            isComplete ? null : startPage + MaxProductPages);
    }

    public async Task<SubscriptionSummaryResponse> SubscribeAsync(
        string userId,
        string productHandle,
        CancellationToken cancellationToken,
        CancellationToken callerCancellationToken)
    {
        if (string.IsNullOrWhiteSpace(productHandle))
        {
            throw new SubscriptionPlanNotFoundException();
        }

        var plans = await ListPlansAsync(1, cancellationToken);
        var plan = plans.Plans.FirstOrDefault(candidate =>
            string.Equals(candidate.Handle, productHandle.Trim(), StringComparison.OrdinalIgnoreCase));

        if (plan is null)
        {
            throw new SubscriptionPlanNotFoundException();
        }

        var user = await _userManager.FindByIdAsync(userId);
        if (user is null)
        {
            throw new SubscriptionUserNotFoundException();
        }

        var customerId = await ResolveCustomerIdAsync(
            user,
            createIfMissing: true,
            cancellationToken,
            callerCancellationToken);

        if (customerId is null)
        {
            return Pending(plan);
        }

        var subscriptionKey = CreateSubscriptionKey(user.Id, plan.Handle);
        var subscriptionReference = $"eshop-subscription:{subscriptionKey}";
        var existingLink = await _identityDbContext.MaxioSubscriptionLinks.FindAsync(
            new object?[] { subscriptionKey },
            cancellationToken);

        if (existingLink is not null)
        {
            var existingSubscription = await FindSubscriptionOrNullAsync(subscriptionReference, cancellationToken, suppressFailures: true);
            if (existingSubscription?.Id is int existingId)
            {
                existingLink.MaxioSubscriptionId = existingId;
                existingLink.UpdatedAtUtc = DateTimeOffset.UtcNow;
                await _identityDbContext.SaveChangesAsync(cancellationToken);
                return Confirmed(plan, existingSubscription);
            }

            return Pending(plan);
        }

        var reservation = new MaxioSubscriptionLink
        {
            SubscriptionKey = subscriptionKey,
            UserId = user.Id,
            ProductHandle = plan.Handle,
            Reference = subscriptionReference,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };

        _identityDbContext.MaxioSubscriptionLinks.Add(reservation);
        try
        {
            await _identityDbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            _identityDbContext.Entry(reservation).State = EntityState.Detached;
            var competingReservation = await _identityDbContext.MaxioSubscriptionLinks.FindAsync(
                new object?[] { subscriptionKey },
                cancellationToken);

            if (competingReservation is null)
            {
                throw;
            }

            var competingSubscription = await FindSubscriptionOrNullAsync(subscriptionReference, cancellationToken, suppressFailures: true);
            if (competingSubscription?.Id is int competingId)
            {
                competingReservation.MaxioSubscriptionId = competingId;
                competingReservation.UpdatedAtUtc = DateTimeOffset.UtcNow;
                await _identityDbContext.SaveChangesAsync(cancellationToken);
                return Confirmed(plan, competingSubscription);
            }

            return Pending(plan);
        }

        Subscription? subscription;
        try
        {
            var response = await ExecuteMaxioAsync(
                "CreateSubscription",
                () => _maxio.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId.Value,
                                Reference = subscriptionReference,
                                PaymentCollectionMethod = CollectionMethod.Invoice
                            }
                        }
                    },
                    requestOptions: NoWriteRetries,
                    cancellationToken: cancellationToken));

            subscription = response?.Subscription;
        }
        catch (MaxioBillingFailureException exception) when (exception.IsDefiniteRejection || !exception.OutcomeUnknown)
        {
            await RemoveSubscriptionReservationAsync(reservation, cancellationToken);
            throw;
        }
        catch (MaxioBillingFailureException exception)
        {
            LogUnknownWrite("CreateSubscription", user.Id, subscriptionReference, exception.StatusCode);
            subscription = await FindSubscriptionOrNullAsync(
                subscriptionReference,
                cancellationToken,
                suppressFailures: true);

            if (subscription is null)
            {
                return Pending(plan);
            }
        }
        catch (OperationCanceledException) when (!callerCancellationToken.IsCancellationRequested)
        {
            LogUnknownWrite("CreateSubscription", user.Id, subscriptionReference, null);
            return Pending(plan);
        }

        if (subscription?.Id is not int subscriptionId)
        {
            LogUnknownWrite("CreateSubscription", user.Id, subscriptionReference, null);
            subscription = await FindSubscriptionOrNullAsync(
                subscriptionReference,
                cancellationToken,
                suppressFailures: true);

            if (subscription?.Id is not int)
            {
                return Pending(plan);
            }
        }

        reservation.MaxioSubscriptionId = subscription.Id;
        reservation.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await _identityDbContext.SaveChangesAsync(cancellationToken);
        return Confirmed(plan, subscription);
    }

    public async Task<MySubscriptionsResponse> GetMySubscriptionsAsync(
        string userId,
        CancellationToken cancellationToken,
        CancellationToken callerCancellationToken)
    {
        var user = await _userManager.FindByIdAsync(userId);
        if (user is null)
        {
            throw new SubscriptionUserNotFoundException();
        }

        var customerId = await ResolveCustomerIdAsync(
            user,
            createIfMissing: false,
            cancellationToken,
            callerCancellationToken);

        if (customerId is null)
        {
            return new MySubscriptionsResponse(Array.Empty<SubscriptionSummaryResponse>());
        }

        var results = await ExecuteMaxioAsync(
            "ListCustomerSubscriptions",
            () => _maxio.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value },
                cancellationToken: cancellationToken));

        var subscriptions = results
            .Where(result => result?.Subscription is not null)
            .Select(result => FromMaxioSubscription(result!.Subscription!, fallbackHandle: null, fallbackName: null, fallbackPrice: null))
            .ToArray();

        return new MySubscriptionsResponse(subscriptions);
    }

    private async Task<int?> ResolveCustomerIdAsync(
        ApplicationUser user,
        bool createIfMissing,
        CancellationToken cancellationToken,
        CancellationToken callerCancellationToken)
    {
        var reference = CreateCustomerReference(user.Id);
        var link = await _identityDbContext.MaxioCustomerLinks.FindAsync(
            new object?[] { user.Id },
            cancellationToken);

        if (link?.MaxioCustomerId is int linkedCustomerId)
        {
            return linkedCustomerId;
        }

        if (link is not null)
        {
            var pendingCustomer = await FindCustomerOrNullAsync(reference, cancellationToken, suppressFailures: true);
            if (pendingCustomer?.Id is int pendingCustomerId)
            {
                return await SaveCustomerLinkAsync(user.Id, reference, pendingCustomerId, cancellationToken);
            }

            return null;
        }

        var existingCustomer = await FindCustomerOrNullAsync(reference, cancellationToken, suppressFailures: false);
        if (existingCustomer?.Id is int existingCustomerId)
        {
            return await SaveCustomerLinkAsync(user.Id, reference, existingCustomerId, cancellationToken);
        }

        if (!createIfMissing)
        {
            return null;
        }

        var reservation = new MaxioCustomerLink
        {
            UserId = user.Id,
            Reference = reference,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };
        _identityDbContext.MaxioCustomerLinks.Add(reservation);

        try
        {
            await _identityDbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            _identityDbContext.Entry(reservation).State = EntityState.Detached;
            var competingReservation = await _identityDbContext.MaxioCustomerLinks.FindAsync(
                new object?[] { user.Id },
                cancellationToken);

            if (competingReservation is null)
            {
                throw;
            }

            if (competingReservation.MaxioCustomerId is int competingCustomerId)
            {
                return competingCustomerId;
            }

            var competingCustomer = await FindCustomerOrNullAsync(reference, cancellationToken, suppressFailures: true);
            if (competingCustomer?.Id is int recoveredCustomerId)
            {
                return await SaveCustomerLinkAsync(user.Id, reference, recoveredCustomerId, cancellationToken);
            }

            return null;
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            await RemoveCustomerReservationAsync(reservation, cancellationToken);
            throw new CustomerEmailRequiredException();
        }

        var emailName = user.Email.Split('@', 2)[0];
        var request = new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = string.IsNullOrWhiteSpace(emailName) ? "eShop" : emailName,
                    LastName = "Customer",
                    Email = user.Email,
                    Reference = reference
                }
            }
        };

        try
        {
            var response = await ExecuteMaxioAsync(
                "CreateCustomer",
                () => _maxio.Customers.CreateCustomer(
                    request,
                    requestOptions: NoWriteRetries,
                    cancellationToken: cancellationToken));

            if (response?.Customer?.Id is int createdCustomerId)
            {
                reservation.MaxioCustomerId = createdCustomerId;
                reservation.UpdatedAtUtc = DateTimeOffset.UtcNow;
                await _identityDbContext.SaveChangesAsync(cancellationToken);
                return createdCustomerId;
            }
        }
        catch (MaxioBillingFailureException exception) when (exception.IsDefiniteRejection || !exception.OutcomeUnknown)
        {
            await RemoveCustomerReservationAsync(reservation, cancellationToken);
            throw;
        }
        catch (MaxioBillingFailureException exception)
        {
            LogUnknownWrite("CreateCustomer", user.Id, reference, exception.StatusCode);
            var recoveredCustomer = await FindCustomerOrNullAsync(reference, cancellationToken, suppressFailures: true);
            if (recoveredCustomer?.Id is int recoveredCustomerId)
            {
                reservation.MaxioCustomerId = recoveredCustomerId;
                reservation.UpdatedAtUtc = DateTimeOffset.UtcNow;
                await _identityDbContext.SaveChangesAsync(cancellationToken);
                return recoveredCustomerId;
            }

            return null;
        }
        catch (OperationCanceledException) when (!callerCancellationToken.IsCancellationRequested)
        {
            LogUnknownWrite("CreateCustomer", user.Id, reference, null);
            return null;
        }

        var customer = await FindCustomerOrNullAsync(reference, cancellationToken, suppressFailures: true);
        if (customer?.Id is int confirmedCustomerId)
        {
            reservation.MaxioCustomerId = confirmedCustomerId;
            reservation.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await _identityDbContext.SaveChangesAsync(cancellationToken);
            return confirmedCustomerId;
        }

        LogUnknownWrite("CreateCustomer", user.Id, reference, null);
        return null;
    }

    private async Task<Customer?> FindCustomerOrNullAsync(
        string reference,
        CancellationToken cancellationToken,
        bool suppressFailures)
    {
        try
        {
            var response = await ExecuteMaxioAsync(
                "ReadCustomerByReference",
                () => _maxio.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference },
                    cancellationToken: cancellationToken));

            if (response?.Customer?.Id is null)
            {
                throw new MaxioBillingFailureException(
                    "ReadCustomerByReference",
                    HttpStatusCode.OK,
                    outcomeUnknown: true,
                    new InvalidOperationException("Maxio customer response did not include an ID."));
            }

            return response.Customer;
        }
        catch (MaxioBillingFailureException exception) when (
            exception.StatusCode == HttpStatusCode.NotFound && !exception.IsResponseDeserializationFailure)
        {
            return null;
        }
        catch (MaxioBillingFailureException exception) when (suppressFailures)
        {
            _logger.LogWarning(
                "Could not reconcile Maxio customer reference during {Operation}; HTTP status {StatusCode}.",
                exception.Operation,
                exception.StatusCode is null ? null : (int)exception.StatusCode.Value);
            return null;
        }
    }

    private async Task<Subscription?> FindSubscriptionOrNullAsync(
        string reference,
        CancellationToken cancellationToken,
        bool suppressFailures)
    {
        try
        {
            var response = await ExecuteMaxioAsync(
                "FindSubscription",
                () => _maxio.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = reference },
                    cancellationToken: cancellationToken));

            return response?.Subscription;
        }
        catch (MaxioBillingFailureException exception) when (
            exception.StatusCode == HttpStatusCode.NotFound && !exception.IsResponseDeserializationFailure)
        {
            return null;
        }
        catch (MaxioBillingFailureException exception) when (suppressFailures)
        {
            _logger.LogWarning(
                "Could not reconcile Maxio subscription reference during {Operation}; HTTP status {StatusCode}.",
                exception.Operation,
                exception.StatusCode is null ? null : (int)exception.StatusCode.Value);
            return null;
        }
    }

    private async Task<int> SaveCustomerLinkAsync(
        string userId,
        string reference,
        int customerId,
        CancellationToken cancellationToken)
    {
        var link = await _identityDbContext.MaxioCustomerLinks.FindAsync(
            new object?[] { userId },
            cancellationToken);
        var wasAdded = false;

        if (link is null)
        {
            link = new MaxioCustomerLink { UserId = userId, Reference = reference };
            _identityDbContext.MaxioCustomerLinks.Add(link);
            wasAdded = true;
        }

        link.Reference = reference;
        link.MaxioCustomerId = customerId;
        link.UpdatedAtUtc = DateTimeOffset.UtcNow;

        try
        {
            await _identityDbContext.SaveChangesAsync(cancellationToken);
            return customerId;
        }
        catch (DbUpdateException)
        {
            if (wasAdded)
            {
                _identityDbContext.Entry(link).State = EntityState.Detached;
            }

            var winner = await _identityDbContext.MaxioCustomerLinks.FindAsync(
                new object?[] { userId },
                cancellationToken);
            if (winner?.MaxioCustomerId is int winnerCustomerId)
            {
                return winnerCustomerId;
            }

            throw;
        }
    }

    private async Task RemoveCustomerReservationAsync(MaxioCustomerLink reservation, CancellationToken cancellationToken)
    {
        _identityDbContext.MaxioCustomerLinks.Remove(reservation);
        await _identityDbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task RemoveSubscriptionReservationAsync(MaxioSubscriptionLink reservation, CancellationToken cancellationToken)
    {
        _identityDbContext.MaxioSubscriptionLinks.Remove(reservation);
        await _identityDbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task SaveSubscriptionReservationAsync(
        MaxioSubscriptionLink reservation,
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        reservation.MaxioSubscriptionId = subscriptionId;
        reservation.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await _identityDbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task<T> ExecuteMaxioAsync<T>(string operation, Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (ResponseDeserializationException exception)
        {
            var unknown = IsUnknownResponseOutcome(exception.StatusCode);
            LogProviderFailure(operation, exception.StatusCode);
            throw new MaxioBillingFailureException(
                operation,
                exception.StatusCode,
                unknown,
                exception,
                isResponseDeserializationFailure: true);
        }
        catch (ApiException exception)
        {
            var unknown = (int)exception.StatusCode >= 500;
            LogProviderFailure(operation, exception.StatusCode);
            throw new MaxioBillingFailureException(operation, exception.StatusCode, unknown, exception);
        }
        catch (SdkTimeoutException exception)
        {
            _logger.LogWarning("Maxio {Operation} timed out after {Timeout}.", operation, exception.Timeout);
            throw new MaxioBillingFailureException(operation, null, outcomeUnknown: true, exception);
        }
        catch (SdkConnectionException exception)
        {
            _logger.LogWarning("Maxio {Operation} could not reach the provider.", operation);
            throw new MaxioBillingFailureException(operation, null, outcomeUnknown: true, exception);
        }
        catch (AuthSchemeException exception)
        {
            _logger.LogError("Maxio authentication could not be applied for {Operation}.", operation);
            throw new MaxioBillingFailureException(operation, null, outcomeUnknown: false, exception);
        }
        catch (SdkException exception)
        {
            _logger.LogError("Maxio SDK failed during {Operation}.", operation);
            throw new MaxioBillingFailureException(operation, null, outcomeUnknown: true, exception);
        }
    }

    private void LogUnknownWrite(string operation, string userId, string reference, HttpStatusCode? statusCode)
    {
        _logger.LogWarning(
            "Maxio {Operation} outcome is being reconciled for eShop user {UserId}; reference hash {ReferenceHash}; HTTP status {StatusCode}.",
            operation,
            userId,
            CreateHash(reference),
            statusCode is null ? null : (int)statusCode.Value);
    }

    private void LogProviderFailure(string operation, HttpStatusCode statusCode)
    {
        _logger.LogWarning("Maxio {Operation} returned HTTP status {StatusCode}.", operation, (int)statusCode);
    }

    private static bool IsUnknownResponseOutcome(HttpStatusCode statusCode)
    {
        var value = (int)statusCode;
        return value is >= 200 and < 300 or >= 500;
    }

    private static SubscriptionSummaryResponse Pending(SubscriptionPlanDto plan) =>
        new(
            "pending_confirmation",
            null,
            plan.Handle,
            plan.Name,
            plan.PriceInCents,
            plan.Price,
            null,
            null,
            null);

    private static SubscriptionSummaryResponse Confirmed(SubscriptionPlanDto plan, Subscription subscription) =>
        FromMaxioSubscription(subscription, plan.Handle, plan.Name, plan.PriceInCents);

    private static SubscriptionSummaryResponse FromMaxioSubscription(
        Subscription subscription,
        string? fallbackHandle,
        string? fallbackName,
        long? fallbackPrice)
    {
        var priceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? fallbackPrice;
        var handle = subscription.Product?.Handle ?? fallbackHandle ?? string.Empty;
        var name = subscription.Product?.Name ?? fallbackName ?? handle;

        return new SubscriptionSummaryResponse(
            "confirmed",
            subscription.Id,
            handle,
            name,
            priceInCents,
            priceInCents is null ? null : priceInCents.Value / 100m,
            subscription.Currency,
            subscription.State?.ToString(),
            subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt);
    }

    private static string CreateCustomerReference(string userId) => $"eshop-customer:{CreateHash(userId)}";

    private static string CreateSubscriptionKey(string userId, string productHandle) =>
        CreateHash($"{userId}\0{productHandle.ToUpperInvariant()}");

    private static string CreateHash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
