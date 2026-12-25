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
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

public sealed class MaxioSubscriptionService
{
    private const int ProductsPerPage = 200;
    private const int MaxProductPagesPerResponse = 100;
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(45);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioConfiguration _configuration;
    private readonly AppIdentityDbContext _identityContext;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly AsyncKeyedLock _userLock;

    public MaxioSubscriptionService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioConfiguration> configuration,
        AppIdentityDbContext identityContext,
        UserManager<ApplicationUser> userManager,
        AsyncKeyedLock userLock)
    {
        _client = client;
        _configuration = configuration.Value;
        _identityContext = identityContext;
        _userManager = userManager;
        _userLock = userLock;
    }

    public Task<SubscriptionPlansResponse> GetPlansAsync(int page, CancellationToken cancellationToken)
    {
        return WithRequestBudgetAsync(
            token => GetPlansWithinBudgetAsync(page, token), cancellationToken);
    }

    public Task<SubscriptionDto> SubscribeAsync(
        string userId,
        string planHandle,
        CancellationToken cancellationToken)
    {
        return WithRequestBudgetAsync(async token =>
        {
            using var userLock = await _userLock.LockAsync(userId, token);
            var user = await FindUserAsync(userId);
            var selectedPlan = await FindOfferedPlanAsync(planHandle, token);
            var customer = await EnsureCustomerAsync(user, token);
            var customerReference = await _identityContext.MaxioCustomerLinks
                .Where(link => link.UserId == userId)
                .Select(link => link.CustomerReference)
                .SingleAsync(token);
            return await EnsureSubscriptionAsync(
                userId,
                RequireId(customer.Id, "customer"),
                customerReference,
                selectedPlan,
                token);
        }, cancellationToken);
    }

    public Task<MySubscriptionsResponse> GetMySubscriptionsAsync(
        string userId,
        CancellationToken cancellationToken)
    {
        return WithRequestBudgetAsync(async token =>
        {
            using var userLock = await _userLock.LockAsync(userId, token);
            var user = await FindUserAsync(userId);
            var customerId = await FindCustomerForAccountAsync(user, token);
            if (customerId is null)
            {
                return new MySubscriptionsResponse(Array.Empty<SubscriptionDto>());
            }

            var subscriptions = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value },
                cancellationToken: token);

            var enrollments = await _identityContext.MaxioSubscriptionEnrollments
                .Where(enrollment => enrollment.UserId == userId && enrollment.SubscriptionId != null)
                .ToDictionaryAsync(enrollment => enrollment.SubscriptionId!.Value, token);

            var result = subscriptions
                .Where(response => response.Subscription is not null)
                .Select(response => ToSubscriptionDto(
                    response.Subscription!,
                    FindStoredPlanHandle(response.Subscription!, enrollments)))
                .ToArray();

            return new MySubscriptionsResponse(result);
        }, cancellationToken);
    }

    private async Task<SubscriptionPlansResponse> GetPlansWithinBudgetAsync(
        int firstPage,
        CancellationToken cancellationToken)
    {
        var plans = new List<SubscriptionPlanDto>();
        var page = firstPage;

        for (var pagesRead = 0; pagesRead < MaxProductPagesPerResponse; pagesRead++, page++)
        {
            var responses = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _configuration.ProductFamilyHandle,
                    Page = page,
                    PerPage = ProductsPerPage,
                    IncludeArchived = false
                },
                cancellationToken: cancellationToken);

            foreach (var response in responses)
            {
                var product = response.Product;
                if (product.ArchivedAt is not null
                    || string.IsNullOrWhiteSpace(product.Handle)
                    || string.IsNullOrWhiteSpace(product.Name)
                    || product.Id is null
                    || product.PriceInCents is null
                    || product.Interval is null or <= 0
                    || product.IntervalUnit is null)
                {
                    continue;
                }

                plans.Add(new SubscriptionPlanDto(
                    product.Handle,
                    product.Name,
                    product.PriceInCents.Value,
                    product.PriceInCents.Value / 100m,
                    product.Interval.Value,
                    product.IntervalUnit.Value));
            }

            if (responses.Count < ProductsPerPage)
            {
                return new SubscriptionPlansResponse(plans, IsTruncated: false, NextPage: null);
            }
        }

        return new SubscriptionPlansResponse(plans, IsTruncated: true, NextPage: page);
    }

    private async Task<Product> FindOfferedPlanAsync(string planHandle, CancellationToken cancellationToken)
    {
        var page = 1;
        for (var pagesRead = 0; pagesRead < MaxProductPagesPerResponse; pagesRead++, page++)
        {
            var responses = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _configuration.ProductFamilyHandle,
                    Page = page,
                    PerPage = ProductsPerPage,
                    IncludeArchived = false
                },
                cancellationToken: cancellationToken);

            foreach (var response in responses)
            {
                var product = response.Product;
                if (product.ArchivedAt is null
                    && string.Equals(product.Handle, planHandle, StringComparison.Ordinal))
                {
                    if (product.Id is null
                        || string.IsNullOrWhiteSpace(product.Name)
                        || product.PriceInCents is null
                        || product.Interval is null or <= 0
                        || product.IntervalUnit is null)
                    {
                        throw new SubscriptionBillingException(
                            StatusCodes.Status502BadGateway,
                            "The selected plan is missing billing information.");
                    }

                    return product;
                }
            }

            if (responses.Count < ProductsPerPage)
            {
                throw new SubscriptionBillingException(
                    StatusCodes.Status400BadRequest,
                    "Choose a plan from the available subscription plans.");
            }
        }

        throw new SubscriptionBillingException(
            StatusCodes.Status503ServiceUnavailable,
            "The subscription catalog is too large to validate right now.");
    }

    private async Task<ApplicationUser> FindUserAsync(string userId)
    {
        var user = await _userManager.FindByIdAsync(userId);
        if (user is null)
        {
            throw new SubscriptionBillingException(StatusCodes.Status401Unauthorized, "The signed-in user could not be found.");
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new SubscriptionBillingException(StatusCodes.Status422UnprocessableEntity, "Add an email address to your account before subscribing.");
        }

        return user;
    }

    private async Task<Customer> EnsureCustomerAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var userId = user.Id;
        var reference = CustomerReferenceFor(user.Email!);
        var link = await _identityContext.MaxioCustomerLinks
            .SingleOrDefaultAsync(item => item.UserId == userId, cancellationToken);
        if (link is not null)
        {
            reference = link.CustomerReference;
        }
        var ownsClaim = false;

        if (link is null)
        {
            link = new MaxioCustomerLink
            {
                UserId = userId,
                CustomerReference = reference,
                CreatedAtUtc = DateTimeOffset.UtcNow
            };
            _identityContext.MaxioCustomerLinks.Add(link);

            try
            {
                await _identityContext.SaveChangesAsync(cancellationToken);
                ownsClaim = true;
            }
            catch (DbUpdateException)
            {
                _identityContext.Entry(link).State = EntityState.Detached;
                link = await _identityContext.MaxioCustomerLinks
                    .SingleOrDefaultAsync(item => item.UserId == userId, cancellationToken);
                if (link is null)
                {
                    throw;
                }
            }
        }

        var existingCustomer = await TryReadCustomerByReferenceAsync(reference, cancellationToken);
        if (existingCustomer is not null)
        {
            link.CustomerId = RequireId(existingCustomer.Id, "customer");
            await _identityContext.SaveChangesAsync(cancellationToken);
            return existingCustomer;
        }

        if (!ownsClaim && link.CustomerId is null)
        {
            throw new SubscriptionBillingException(
                StatusCodes.Status409Conflict,
                "Your Maxio customer setup is still being reconciled. Retry in a moment.");
        }

        var emailLocalPart = user.Email!.Split('@', 2)[0];
        var customerRequest = new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new MaxioAdvancedBilling.Models.CreateCustomer
                {
                    FirstName = string.IsNullOrWhiteSpace(emailLocalPart) ? "eShop" : emailLocalPart,
                    LastName = "Customer",
                    Email = user.Email,
                    Reference = reference
                }
            }
        };

        try
        {
            var response = await _client.Customers.CreateCustomer(
                customerRequest,
                new RequestOptions { MaxRetries = 0 },
                cancellationToken);
            var customer = response.Customer;
            link.CustomerId = RequireId(customer.Id, "customer");
            await _identityContext.SaveChangesAsync(cancellationToken);
            return customer;
        }
        catch (ApiException<CreateCustomerError> exception)
        {
            var reconciled = await TryReadCustomerByReferenceAsync(reference, cancellationToken);
            if (reconciled is not null)
            {
                link.CustomerId = RequireId(reconciled.Id, "customer");
                await _identityContext.SaveChangesAsync(cancellationToken);
                return reconciled;
            }

            if ((int)exception.StatusCode is >= 400 and < 500)
            {
                await RemoveCustomerClaimAsync(link, cancellationToken);
            }

            throw;
        }
        catch (ResponseDeserializationException exception)
        {
            var reconciled = await TryReadCustomerByReferenceAsync(reference, cancellationToken);
            if (reconciled is not null)
            {
                link.CustomerId = RequireId(reconciled.Id, "customer");
                await _identityContext.SaveChangesAsync(cancellationToken);
                return reconciled;
            }

            if ((int)exception.StatusCode is >= 400 and < 500)
            {
                await RemoveCustomerClaimAsync(link, cancellationToken);
                throw;
            }

            throw new SubscriptionBillingException(
                StatusCodes.Status503ServiceUnavailable,
                "Maxio customer creation could not be confirmed. Retry to reconcile the result.");
        }
        catch (SdkConnectionException)
        {
            var reconciled = await TryReadCustomerByReferenceAsync(reference, cancellationToken);
            if (reconciled is not null)
            {
                link.CustomerId = RequireId(reconciled.Id, "customer");
                await _identityContext.SaveChangesAsync(cancellationToken);
                return reconciled;
            }

            throw new SubscriptionBillingException(
                StatusCodes.Status503ServiceUnavailable,
                "Maxio customer creation could not be confirmed. Retry to reconcile the result.");
        }
    }

    private async Task<Customer?> TryReadCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response.Customer;
        }
        catch (ApiException<RawError> exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<int?> FindCustomerForAccountAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var userId = user.Id;
        var link = await _identityContext.MaxioCustomerLinks
            .SingleOrDefaultAsync(item => item.UserId == userId, cancellationToken);
        var reference = link?.CustomerReference ?? CustomerReferenceFor(user.Email!);
        var customer = await TryReadCustomerByReferenceAsync(reference, cancellationToken);

        if (customer is null)
        {
            if (link is not null && link.CustomerId is null)
            {
                throw new SubscriptionBillingException(
                    StatusCodes.Status409Conflict,
                    "Your Maxio customer setup is still being reconciled. Retry in a moment.");
            }

            return null;
        }

        var customerId = RequireId(customer.Id, "customer");
        if (link is null)
        {
            link = new MaxioCustomerLink
            {
                UserId = userId,
                CustomerReference = reference,
                CustomerId = customerId,
                CreatedAtUtc = DateTimeOffset.UtcNow
            };
            _identityContext.MaxioCustomerLinks.Add(link);
        }
        else
        {
            link.CustomerId = customerId;
        }

        await _identityContext.SaveChangesAsync(cancellationToken);
        return customerId;
    }

    private async Task<SubscriptionDto> EnsureSubscriptionAsync(
        string userId,
        int customerId,
        string customerReference,
        Product product,
        CancellationToken cancellationToken)
    {
        var planHandle = product.Handle!;
        var reference = SubscriptionReferenceFor(customerReference, planHandle);
        var enrollment = await _identityContext.MaxioSubscriptionEnrollments
            .SingleOrDefaultAsync(
                item => item.UserId == userId && item.PlanHandle == planHandle,
                cancellationToken);
        var ownsClaim = false;

        if (enrollment is null)
        {
            enrollment = new MaxioSubscriptionEnrollment
            {
                UserId = userId,
                PlanHandle = planHandle,
                CustomerId = customerId,
                SubscriptionReference = reference,
                State = "Pending",
                CreatedAtUtc = DateTimeOffset.UtcNow
            };
            _identityContext.MaxioSubscriptionEnrollments.Add(enrollment);

            try
            {
                await _identityContext.SaveChangesAsync(cancellationToken);
                ownsClaim = true;
            }
            catch (DbUpdateException)
            {
                _identityContext.Entry(enrollment).State = EntityState.Detached;
                enrollment = await _identityContext.MaxioSubscriptionEnrollments
                    .SingleOrDefaultAsync(
                        item => item.UserId == userId && item.PlanHandle == planHandle,
                        cancellationToken);
                if (enrollment is null)
                {
                    throw;
                }
            }
        }

        var existing = await TryFindSubscriptionByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            enrollment.CustomerId = customerId;
            enrollment.SubscriptionId = RequireId(existing.Id, "subscription");
            enrollment.State = existing.State?.Value ?? "Unknown";
            await _identityContext.SaveChangesAsync(cancellationToken);
            return ToSubscriptionDto(existing, planHandle);
        }

        if (!ownsClaim)
        {
            throw new SubscriptionBillingException(
                StatusCodes.Status409Conflict,
                "This subscription is being set up or reconciled. Retry in a moment.");
        }

        try
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new MaxioAdvancedBilling.Models.CreateSubscription
                        {
                            CustomerId = customerId,
                            ProductId = product.Id,
                            PaymentCollectionMethod = CollectionMethod.Remittance,
                            Reference = reference
                        }
                    }
                },
                new RequestOptions { MaxRetries = 0 },
                cancellationToken);

            var subscription = response.Subscription;
            if (subscription is null)
            {
                throw new SubscriptionBillingException(
                    StatusCodes.Status503ServiceUnavailable,
                    "Maxio created the subscription but did not return its details. Retry to reconcile the result.");
            }

            enrollment.SubscriptionId = RequireId(subscription.Id, "subscription");
            enrollment.CustomerId = customerId;
            enrollment.State = subscription.State?.Value ?? "Unknown";
            await _identityContext.SaveChangesAsync(cancellationToken);
            return ToSubscriptionDto(subscription, planHandle);
        }
        catch (ApiException<CreateSubscriptionError> exception)
        {
            var reconciled = await TryFindSubscriptionByReferenceAsync(reference, cancellationToken);
            if (reconciled is not null)
            {
                enrollment.SubscriptionId = RequireId(reconciled.Id, "subscription");
                enrollment.CustomerId = customerId;
                enrollment.State = reconciled.State?.Value ?? "Unknown";
                await _identityContext.SaveChangesAsync(cancellationToken);
                return ToSubscriptionDto(reconciled, planHandle);
            }

            if ((int)exception.StatusCode is >= 400 and < 500)
            {
                await RemoveSubscriptionClaimAsync(enrollment, cancellationToken);
            }

            throw;
        }
        catch (ResponseDeserializationException exception)
        {
            var reconciled = await TryFindSubscriptionByReferenceAsync(reference, cancellationToken);
            if (reconciled is not null)
            {
                enrollment.SubscriptionId = RequireId(reconciled.Id, "subscription");
                enrollment.CustomerId = customerId;
                enrollment.State = reconciled.State?.Value ?? "Unknown";
                await _identityContext.SaveChangesAsync(cancellationToken);
                return ToSubscriptionDto(reconciled, planHandle);
            }

            if ((int)exception.StatusCode is >= 400 and < 500)
            {
                await RemoveSubscriptionClaimAsync(enrollment, cancellationToken);
                throw;
            }

            throw new SubscriptionBillingException(
                StatusCodes.Status503ServiceUnavailable,
                "Maxio subscription creation could not be confirmed. Retry to reconcile the result.");
        }
        catch (SdkConnectionException)
        {
            var reconciled = await TryFindSubscriptionByReferenceAsync(reference, cancellationToken);
            if (reconciled is not null)
            {
                enrollment.SubscriptionId = RequireId(reconciled.Id, "subscription");
                enrollment.CustomerId = customerId;
                enrollment.State = reconciled.State?.Value ?? "Unknown";
                await _identityContext.SaveChangesAsync(cancellationToken);
                return ToSubscriptionDto(reconciled, planHandle);
            }

            throw new SubscriptionBillingException(
                StatusCodes.Status503ServiceUnavailable,
                "Maxio subscription creation could not be confirmed. Retry to reconcile the result.");
        }
    }

    private async Task<Subscription?> TryFindSubscriptionByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
        return response.Subscription
            ?? throw new SubscriptionBillingException(
                StatusCodes.Status502BadGateway,
                "Maxio returned a subscription lookup without subscription details.");
        }
        catch (ApiException<FindSubscriptionError> exception)
            when (exception.StatusCode == HttpStatusCode.NotFound
                && exception.Error.TryGetNoContent(out _))
        {
            return null;
        }
    }

    private async Task RemoveCustomerClaimAsync(MaxioCustomerLink link, CancellationToken cancellationToken)
    {
        _identityContext.MaxioCustomerLinks.Remove(link);
        await _identityContext.SaveChangesAsync(cancellationToken);
    }

    private async Task RemoveSubscriptionClaimAsync(
        MaxioSubscriptionEnrollment enrollment,
        CancellationToken cancellationToken)
    {
        _identityContext.MaxioSubscriptionEnrollments.Remove(enrollment);
        await _identityContext.SaveChangesAsync(cancellationToken);
    }

    private static SubscriptionDto ToSubscriptionDto(Subscription subscription, string? fallbackPlanHandle)
    {
        var product = subscription.Product;
        var price = subscription.ProductPriceInCents;
        var planHandle = product?.Handle ?? fallbackPlanHandle ?? "Unknown";
        return new SubscriptionDto(
            RequireId(subscription.Id, "subscription"),
            planHandle,
            product?.Name ?? fallbackPlanHandle ?? "Unknown plan",
            price,
            price is null ? null : price.Value / 100m,
            subscription.Currency,
            subscription.State?.Value,
            subscription.NextAssessmentAt,
            subscription.CurrentPeriodEndsAt);
    }

    private static string? FindStoredPlanHandle(
        Subscription subscription,
        IReadOnlyDictionary<int, MaxioSubscriptionEnrollment> enrollments)
    {
        return subscription.Id is int id
            && enrollments.TryGetValue(id, out var enrollment)
                ? enrollment.PlanHandle
                : null;
    }

    private static int RequireId(int? id, string resource)
    {
        return id ?? throw new SubscriptionBillingException(
            StatusCodes.Status502BadGateway,
            $"Maxio returned a {resource} without an identifier.");
    }

    private static string CustomerReferenceFor(string email) => "eshop-user:" + StableReferenceHash(email.Trim().ToUpperInvariant());

    private static string SubscriptionReferenceFor(string customerReference, string planHandle) =>
        "eshop-subscription:" + StableReferenceHash(customerReference + "\0" + planHandle);

    private static string StableReferenceHash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static async Task<T> WithRequestBudgetAsync<T>(
        Func<CancellationToken, Task<T>> action,
        CancellationToken requestCancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(requestCancellationToken);
        budget.CancelAfter(RequestBudget);

        try
        {
            return await action(budget.Token);
        }
        catch (OperationCanceledException) when (!requestCancellationToken.IsCancellationRequested)
        {
            throw new SubscriptionBillingException(
                StatusCodes.Status504GatewayTimeout,
                "The subscription request timed out. Retry to check the current billing state.");
        }
    }
}
