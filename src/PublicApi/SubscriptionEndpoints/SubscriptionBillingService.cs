using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MaxioSubscriptionResponse = MaxioAdvancedBilling.Models.SubscriptionResponse;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionBillingService(
    MaxioAdvancedBillingClient client,
    AppIdentityDbContext identityDb,
    MaxioSettings settings,
    ILogger<SubscriptionBillingService> logger)
{
    private const int ProductPageSize = 200;
    private const int MaximumProductPages = 50;
    private static readonly TimeSpan RequestDeadline = TimeSpan.FromSeconds(30);

    public Task<SubscriptionPlansResponse> GetPlansAsync(CancellationToken cancellationToken) =>
        RunBoundedAsync(GetPlansCoreAsync, cancellationToken);

    public Task<SubscriptionResponse> SubscribeAsync(
        ApplicationUser shopper,
        string planHandle,
        CancellationToken cancellationToken) =>
        RunBoundedAsync(ct => SubscribeCoreAsync(shopper, planHandle, ct), cancellationToken);

    public Task<MySubscriptionsResponse> GetMySubscriptionsAsync(
        ApplicationUser shopper,
        CancellationToken cancellationToken) =>
        RunBoundedAsync(ct => GetMySubscriptionsCoreAsync(shopper, ct), cancellationToken);

    private async Task<SubscriptionPlansResponse> GetPlansCoreAsync(CancellationToken cancellationToken)
    {
        var products = new List<Product>();
        for (var page = 1; page <= MaximumProductPages; page++)
        {
            var response = await client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = $"handle:{settings.ProductFamilyHandle}",
                    Page = page,
                    PerPage = ProductPageSize,
                    IncludeArchived = false
                },
                cancellationToken: cancellationToken);

            products.AddRange(response.Select(item => item.Product));

            if (response.Count < ProductPageSize)
            {
                var plans = products
                    .Where(product => product.ArchivedAt is null
                        && !string.IsNullOrWhiteSpace(product.Handle)
                        && !string.IsNullOrWhiteSpace(product.Name)
                        && product.PriceInCents.HasValue
                        && product.Interval.HasValue
                        && product.IntervalUnit is not null)
                    .Select(product => new SubscriptionPlanResponse(
                        product.Handle!,
                        product.Name!,
                        product.PriceInCents!.Value,
                        product.Interval!.Value,
                        product.IntervalUnit!.Value))
                    .OrderBy(plan => plan.Name, StringComparer.Ordinal)
                    .ThenBy(plan => plan.Handle, StringComparer.Ordinal)
                    .ToArray();

                return new SubscriptionPlansResponse(plans);
            }

            if (page == MaximumProductPages)
            {
                logger.LogWarning("Maxio plan listing reached the {MaximumPages}-page limit.", MaximumProductPages);
                throw new SubscriptionBillingException(503, "The subscription plan list exceeded its safe page limit.");
            }
        }

        throw new SubscriptionBillingException(503, "The subscription plan list could not be completed.");
    }

    private async Task<SubscriptionResponse> SubscribeCoreAsync(
        ApplicationUser shopper,
        string planHandle,
        CancellationToken cancellationToken)
    {
        var plan = (await GetPlansCoreAsync(cancellationToken)).Plans
            .SingleOrDefault(candidate => string.Equals(candidate.Handle, planHandle, StringComparison.Ordinal));

        if (plan is null)
        {
            throw new SubscriptionBillingException(400, "Choose a plan from the available subscription plans.");
        }

        var customer = await EnsureCustomerAsync(shopper, cancellationToken);
        var customerId = customer.Id
            ?? throw new SubscriptionBillingException(502, "Maxio returned a customer without an identifier.");
        var reference = SubscriptionReference(shopper.Id, plan.Handle);

        var found = await TryFindSubscriptionAsync(reference, cancellationToken);
        if (found is not null)
        {
            await RecordSubscriptionClaimAsync(shopper.Id, plan.Handle, found.Subscription?.Id, cancellationToken);
            return ToSubscriptionResponse(found, plan);
        }

        var claim = new MaxioSubscriptionClaim
        {
            UserId = shopper.Id,
            PlanHandle = plan.Handle,
            CreatedAtUtc = DateTime.UtcNow
        };

        if (!await TryInsertSubscriptionClaimAsync(claim, cancellationToken))
        {
            found = await TryFindSubscriptionAsync(reference, cancellationToken);
            if (found is not null)
            {
                await RecordSubscriptionClaimAsync(shopper.Id, plan.Handle, found.Subscription?.Id, cancellationToken);
                return ToSubscriptionResponse(found, plan);
            }

            throw new SubscriptionBillingException(409,
                "A subscription request for this plan is already in progress or awaits Maxio reconciliation. Retry shortly.");
        }

        try
        {
            var response = await client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = CollectionMethod.Invoice,
                            Reference = reference
                        }
                    }
                },
                new MaxioAdvancedBilling.Core.RequestOptions { MaxRetries = 0 },
                cancellationToken);

            if (response.Subscription?.Id is int subscriptionId)
            {
                await RecordSubscriptionClaimAsync(shopper.Id, plan.Handle, subscriptionId, cancellationToken);
                return ToSubscriptionResponse(response, plan);
            }

            return await ReconcileSubscriptionOrUnknownAsync(
                shopper.Id, plan, reference, cancellationToken, "Maxio returned an incomplete subscription response.");
        }
        catch (ApiException<CreateSubscriptionError> exception)
        {
            LogProviderFailure("CreateSubscription", exception, exception.StatusCode);
            if (exception.Error.TryGetErrorListResponseModel(out var validationErrors))
            {
                logger.LogWarning("Maxio subscription validation categories: {Categories}.",
                    string.Join(",", validationErrors.Errors.Select(ClassifyProviderValidationError)));
            }

            if (IsDefiniteRejection(exception.StatusCode))
            {
                await ReleaseSubscriptionClaimAsync(shopper.Id, plan.Handle, cancellationToken);
                throw new SubscriptionBillingException(502, "Maxio rejected the subscription request.");
            }

            return await ReconcileSubscriptionOrUnknownAsync(
                shopper.Id, plan, reference, cancellationToken, "Maxio could not confirm the subscription result.");
        }
        catch (ResponseDeserializationException exception)
        {
            LogProviderFailure("CreateSubscription", exception, exception.StatusCode);
            if (IsDefiniteRejection(exception.StatusCode))
            {
                await ReleaseSubscriptionClaimAsync(shopper.Id, plan.Handle, cancellationToken);
                throw new SubscriptionBillingException(502, "Maxio rejected the subscription request.");
            }

            return await ReconcileSubscriptionOrUnknownAsync(
                shopper.Id, plan, reference, cancellationToken, "Maxio could not confirm the subscription result.");
        }
        catch (SdkConnectionException exception)
        {
            LogProviderFailure("CreateSubscription", exception, null);
            return await ReconcileSubscriptionOrUnknownAsync(
                shopper.Id, plan, reference, cancellationToken, "Maxio could not confirm the subscription result.");
        }
    }

    private async Task<MySubscriptionsResponse> GetMySubscriptionsCoreAsync(
        ApplicationUser shopper,
        CancellationToken cancellationToken)
    {
        var customer = await TryReadCustomerAsync(CustomerReference(shopper.Id), cancellationToken);
        if (customer?.Id is not int customerId)
        {
            return new MySubscriptionsResponse([]);
        }

        var providerSubscriptions = await client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: cancellationToken);

        var claimedHandles = await identityDb.MaxioSubscriptionClaims
            .AsNoTracking()
            .Where(claim => claim.UserId == shopper.Id && claim.MaxioSubscriptionId != null)
            .ToDictionaryAsync(claim => claim.MaxioSubscriptionId!.Value, claim => claim.PlanHandle, cancellationToken);

        var subscriptions = providerSubscriptions
            .Where(item => item.Subscription is not null)
            .Select(item => ToSubscriptionResponse(
                item,
                claimedHandles.TryGetValue(item.Subscription!.Id ?? -1, out var handle)
                    ? handle
                    : null))
            .OrderBy(item => item.NextBillingDate)
            .ToArray();

        return new MySubscriptionsResponse(subscriptions);
    }

    private async Task<Customer> EnsureCustomerAsync(ApplicationUser shopper, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(shopper.Id);
        var existing = await TryReadCustomerAsync(reference, cancellationToken);
        if (existing is not null)
        {
            if (existing.Id is int existingId)
            {
                await RecordCustomerLinkAsync(shopper.Id, existingId, cancellationToken);
                return existing;
            }

            throw new SubscriptionBillingException(502, "Maxio returned a customer without an identifier.");
        }

        if (string.IsNullOrWhiteSpace(shopper.Email))
        {
            throw new SubscriptionBillingException(422, "Add an email address to your account before subscribing.");
        }

        var claim = new MaxioCustomerLink
        {
            UserId = shopper.Id,
            CreatedAtUtc = DateTime.UtcNow
        };

        if (!await TryInsertCustomerClaimAsync(claim, cancellationToken))
        {
            existing = await TryReadCustomerAsync(reference, cancellationToken);
            if (existing?.Id is int reconciledId)
            {
                await RecordCustomerLinkAsync(shopper.Id, reconciledId, cancellationToken);
                return existing;
            }

            throw new SubscriptionBillingException(409,
                "Maxio customer setup is already in progress or awaits reconciliation. Retry shortly.");
        }

        try
        {
            var created = await client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = "eShop",
                            LastName = "Shopper",
                            Email = shopper.Email!,
                            Reference = reference
                        }
                    }
                },
                new MaxioAdvancedBilling.Core.RequestOptions { MaxRetries = 0 },
                cancellationToken);

            if (created.Customer.Id is int customerId)
            {
                await RecordCustomerLinkAsync(shopper.Id, customerId, cancellationToken);
                return created.Customer;
            }

            return await ReconcileCustomerOrUnknownAsync(
                shopper.Id, reference, cancellationToken, "Maxio returned an incomplete customer response.");
        }
        catch (ApiException<CreateCustomerError> exception)
        {
            LogProviderFailure("CreateCustomer", exception, exception.StatusCode);
            if (IsDefiniteRejection(exception.StatusCode))
            {
                await ReleaseCustomerClaimAsync(shopper.Id, cancellationToken);
                throw new SubscriptionBillingException(502, "Maxio rejected the customer request.");
            }

            return await ReconcileCustomerOrUnknownAsync(
                shopper.Id, reference, cancellationToken, "Maxio could not confirm the customer result.");
        }
        catch (ResponseDeserializationException exception)
        {
            LogProviderFailure("CreateCustomer", exception, exception.StatusCode);
            if (IsDefiniteRejection(exception.StatusCode))
            {
                await ReleaseCustomerClaimAsync(shopper.Id, cancellationToken);
                throw new SubscriptionBillingException(502, "Maxio rejected the customer request.");
            }

            return await ReconcileCustomerOrUnknownAsync(
                shopper.Id, reference, cancellationToken, "Maxio could not confirm the customer result.");
        }
        catch (SdkConnectionException exception)
        {
            LogProviderFailure("CreateCustomer", exception, null);
            return await ReconcileCustomerOrUnknownAsync(
                shopper.Id, reference, cancellationToken, "Maxio could not confirm the customer result.");
        }
    }

    private async Task<Customer?> TryReadCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response.Customer;
        }
        catch (ApiException<RawError> exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<MaxioSubscriptionResponse?> TryFindSubscriptionAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            return await client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
        }
        catch (ApiException<FindSubscriptionError> exception)
        {
            if (exception.Error.TryGetNoContent(out _))
            {
                return null;
            }

            throw;
        }
    }

    private async Task<Customer> ReconcileCustomerOrUnknownAsync(
        string userId,
        string reference,
        CancellationToken cancellationToken,
        string failureMessage)
    {
        Customer? customer;
        try
        {
            customer = await TryReadCustomerAsync(reference, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            LogProviderFailure("ReadCustomerByReference reconciliation", exception, GetStatusCode(exception));
            customer = null;
        }

        if (customer?.Id is int customerId)
        {
            await RecordCustomerLinkAsync(userId, customerId, cancellationToken);
            return customer;
        }

        throw new SubscriptionBillingException(503, failureMessage);
    }

    private async Task<SubscriptionResponse> ReconcileSubscriptionOrUnknownAsync(
        string userId,
        SubscriptionPlanResponse plan,
        string reference,
        CancellationToken cancellationToken,
        string failureMessage)
    {
        MaxioSubscriptionResponse? subscription;
        try
        {
            subscription = await TryFindSubscriptionAsync(reference, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            LogProviderFailure("FindSubscription reconciliation", exception, GetStatusCode(exception));
            subscription = null;
        }

        if (subscription?.Subscription?.Id is int subscriptionId)
        {
            await RecordSubscriptionClaimAsync(userId, plan.Handle, subscriptionId, cancellationToken);
            return ToSubscriptionResponse(subscription, plan);
        }

        throw new SubscriptionBillingException(503, failureMessage);
    }

    private async Task<bool> TryInsertCustomerClaimAsync(
        MaxioCustomerLink claim,
        CancellationToken cancellationToken)
    {
        identityDb.MaxioCustomerLinks.Add(claim);
        try
        {
            await identityDb.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            identityDb.ChangeTracker.Clear();
            if (await identityDb.MaxioCustomerLinks.AsNoTracking()
                    .AnyAsync(link => link.UserId == claim.UserId, cancellationToken))
            {
                return false;
            }

            throw;
        }
    }

    private async Task RecordCustomerLinkAsync(
        string userId,
        int customerId,
        CancellationToken cancellationToken)
    {
        var link = await identityDb.MaxioCustomerLinks
            .SingleOrDefaultAsync(candidate => candidate.UserId == userId, cancellationToken);

        if (link is not null)
        {
            link.MaxioCustomerId = customerId;
            await identityDb.SaveChangesAsync(cancellationToken);
            return;
        }

        identityDb.MaxioCustomerLinks.Add(new MaxioCustomerLink
        {
            UserId = userId,
            MaxioCustomerId = customerId,
            CreatedAtUtc = DateTime.UtcNow
        });

        try
        {
            await identityDb.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            identityDb.ChangeTracker.Clear();
            var concurrentLink = await identityDb.MaxioCustomerLinks
                .SingleOrDefaultAsync(candidate => candidate.UserId == userId, cancellationToken);
            if (concurrentLink is null)
            {
                throw;
            }

            concurrentLink.MaxioCustomerId = customerId;
            await identityDb.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task ReleaseCustomerClaimAsync(string userId, CancellationToken cancellationToken)
    {
        var claim = await identityDb.MaxioCustomerLinks
            .SingleOrDefaultAsync(candidate => candidate.UserId == userId, cancellationToken);
        if (claim is { MaxioCustomerId: null })
        {
            identityDb.MaxioCustomerLinks.Remove(claim);
            await identityDb.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task<bool> TryInsertSubscriptionClaimAsync(
        MaxioSubscriptionClaim claim,
        CancellationToken cancellationToken)
    {
        identityDb.MaxioSubscriptionClaims.Add(claim);
        try
        {
            await identityDb.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            identityDb.ChangeTracker.Clear();
            if (await identityDb.MaxioSubscriptionClaims.AsNoTracking()
                    .AnyAsync(existing => existing.UserId == claim.UserId && existing.PlanHandle == claim.PlanHandle,
                        cancellationToken))
            {
                return false;
            }

            throw;
        }
    }

    private async Task RecordSubscriptionClaimAsync(
        string userId,
        string planHandle,
        int? subscriptionId,
        CancellationToken cancellationToken)
    {
        if (subscriptionId is null)
        {
            return;
        }

        var claim = await identityDb.MaxioSubscriptionClaims.SingleOrDefaultAsync(
            candidate => candidate.UserId == userId && candidate.PlanHandle == planHandle,
            cancellationToken);

        if (claim is not null)
        {
            claim.MaxioSubscriptionId = subscriptionId;
            await identityDb.SaveChangesAsync(cancellationToken);
            return;
        }

        identityDb.MaxioSubscriptionClaims.Add(new MaxioSubscriptionClaim
        {
            UserId = userId,
            PlanHandle = planHandle,
            MaxioSubscriptionId = subscriptionId,
            CreatedAtUtc = DateTime.UtcNow
        });

        try
        {
            await identityDb.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            identityDb.ChangeTracker.Clear();
            var concurrentClaim = await identityDb.MaxioSubscriptionClaims.SingleOrDefaultAsync(
                candidate => candidate.UserId == userId && candidate.PlanHandle == planHandle,
                cancellationToken);
            if (concurrentClaim is null)
            {
                throw;
            }

            concurrentClaim.MaxioSubscriptionId = subscriptionId;
            await identityDb.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task ReleaseSubscriptionClaimAsync(
        string userId,
        string planHandle,
        CancellationToken cancellationToken)
    {
        var claim = await identityDb.MaxioSubscriptionClaims.SingleOrDefaultAsync(
            candidate => candidate.UserId == userId && candidate.PlanHandle == planHandle,
            cancellationToken);
        if (claim is { MaxioSubscriptionId: null })
        {
            identityDb.MaxioSubscriptionClaims.Remove(claim);
            await identityDb.SaveChangesAsync(cancellationToken);
        }
    }

    private static SubscriptionResponse ToSubscriptionResponse(
        MaxioAdvancedBilling.Models.SubscriptionResponse response,
        SubscriptionPlanResponse plan)
    {
        var subscription = response.Subscription
            ?? throw new SubscriptionBillingException(502, "Maxio returned an incomplete subscription response.");

        return new SubscriptionResponse(
            subscription.Id ?? throw new SubscriptionBillingException(502, "Maxio returned a subscription without an identifier."),
            subscription.Product?.Handle ?? plan.Handle,
            subscription.Product?.Name ?? plan.Name,
            subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? plan.PriceInCents,
            subscription.Currency,
            subscription.State?.Value,
            subscription.CurrentPeriodEndsAt);
    }

    private static SubscriptionResponse ToSubscriptionResponse(
        MaxioAdvancedBilling.Models.SubscriptionResponse response,
        string? claimedHandle)
    {
        var subscription = response.Subscription
            ?? throw new SubscriptionBillingException(502, "Maxio returned an incomplete subscription response.");
        var planHandle = subscription.Product?.Handle ?? claimedHandle;
        var planName = subscription.Product?.Name ?? planHandle ?? "Subscription";

        return new SubscriptionResponse(
            subscription.Id ?? throw new SubscriptionBillingException(502, "Maxio returned a subscription without an identifier."),
            planHandle ?? "",
            planName,
            subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
            subscription.Currency,
            subscription.State?.Value,
            subscription.CurrentPeriodEndsAt);
    }

    private async Task<T> RunBoundedAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken requestCancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(requestCancellation);
        deadline.CancelAfter(RequestDeadline);

        try
        {
            return await operation(deadline.Token);
        }
        catch (OperationCanceledException) when (!requestCancellation.IsCancellationRequested)
        {
            throw new SubscriptionBillingException(504, "Maxio did not complete the subscription request in time.");
        }
        catch (ResponseDeserializationException exception)
        {
            LogProviderFailure("Maxio response deserialization", exception, exception.StatusCode);
            throw new SubscriptionBillingException(502, "Maxio returned a response the billing service could not read.");
        }
        catch (SdkConnectionException exception)
        {
            LogProviderFailure("Maxio connection", exception, null);
            throw new SubscriptionBillingException(503, "The billing service is temporarily unavailable.");
        }
        catch (ApiException exception)
        {
            LogProviderFailure("Maxio API request", exception, exception.StatusCode);
            throw new SubscriptionBillingException(502, "The billing service could not complete the request.");
        }
        catch (SdkException exception)
        {
            LogProviderFailure("Maxio SDK request", exception, null);
            throw new SubscriptionBillingException(503, "The billing service is temporarily unavailable.");
        }
    }

    private void LogProviderFailure(string operation, Exception exception, HttpStatusCode? statusCode)
    {
        logger.LogWarning(
            "Maxio {Operation} failed. Status {StatusCode}; exception {ExceptionType}; trace {TraceId}.",
            operation,
            statusCode is null ? null : (int)statusCode,
            exception.GetType().Name,
            System.Diagnostics.Activity.Current?.TraceId.ToString());
    }

    private static HttpStatusCode? GetStatusCode(Exception exception) =>
        exception is ApiException apiException ? apiException.StatusCode : null;

    private static string ClassifyProviderValidationError(string error) =>
        error.Contains("payment profile", StringComparison.OrdinalIgnoreCase) ? "payment-profile"
            : error.Contains("payment method", StringComparison.OrdinalIgnoreCase) ? "payment-method"
            : error.Contains("collection method", StringComparison.OrdinalIgnoreCase) ? "collection-method"
            : error.Contains("payment", StringComparison.OrdinalIgnoreCase)
                || error.Contains("card", StringComparison.OrdinalIgnoreCase) ? "payment"
            : error.Contains("address", StringComparison.OrdinalIgnoreCase) ? "address"
            : error.Contains("customer", StringComparison.OrdinalIgnoreCase) ? "customer"
            : error.Contains("product", StringComparison.OrdinalIgnoreCase)
                || error.Contains("price", StringComparison.OrdinalIgnoreCase)
                || error.Contains("plan", StringComparison.OrdinalIgnoreCase) ? "plan"
            : error.Contains("reference", StringComparison.OrdinalIgnoreCase) ? "reference"
            : "other";

    private static bool IsDefiniteRejection(HttpStatusCode statusCode) =>
        (int)statusCode is >= 400 and < 500;

    private static string CustomerReference(string userId) =>
        $"eshop-user:{HashReference("customer\0" + userId)}";

    private static string SubscriptionReference(string userId, string planHandle) =>
        $"eshop-subscription:{HashReference($"subscription\0{userId}\0{planHandle}")}";

    private static string HashReference(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
