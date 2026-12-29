using System;
using System.Collections.Generic;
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
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionBilling(
    MaxioAdvancedBillingClient maxio,
    MaxioSettings settings,
    BillingWriteClaims claims,
    UserManager<ApplicationUser> users,
    ILogger<SubscriptionBilling> logger)
{
    private const int PageSize = 200;
    private const int MaxCatalogPages = 20;
    private static readonly RequestOptions WriteOnce = new() { MaxRetries = 0 };

    public async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken)
    {
        EnsureConfigured();
        using var budget = StartBudget(cancellationToken);
        var plans = await LoadPlansAsync(budget.Token);
        var site = await ReadSiteAsync(budget.Token);
        return plans.Select(plan => plan with { Currency = site.Currency }).ToArray();
    }

    public async Task<EnrollmentResult> SubscribeAsync(
        ClaimsPrincipal principal, string handle, CancellationToken cancellationToken)
    {
        EnsureConfigured();
        if (string.IsNullOrWhiteSpace(handle) || handle.Length > 255)
        {
            throw new BillingException(StatusCodes.Status400BadRequest, "A valid plan handle is required.");
        }

        using var budget = StartBudget(cancellationToken);
        var ct = budget.Token;
        var shopper = await FindShopperAsync(principal);
        var plan = (await LoadPlansAsync(ct)).SingleOrDefault(p => p.Handle == handle);
        if (plan is null)
        {
            throw new BillingException(StatusCodes.Status404NotFound, "This subscription plan is unavailable.");
        }

        // These plans enroll without a payment profile, so the first invoice also needs manual collection.
        var site = await ReadSiteAsync(ct);
        var collectionMethod = site.RelationshipInvoicingEnabled == true
            ? CollectionMethod.Remittance
            : CollectionMethod.Invoice;
        var customerReference = CustomerReference(shopper.Id);
        var (customer, _) = await ResolveOrCreateAsync(
            "customer", customerReference,
            token => FindCustomerAsync(customerReference, token),
            token => CreateCustomerAsync(shopper, customerReference, token),
            result => result.Id,
            ct);

        var subscriptionReference = $"eshop-s-{Digest($"{shopper.Id}\n{plan.Handle}")}";
        var (subscription, created) = await ResolveOrCreateAsync(
            "subscription", subscriptionReference,
            token => FindSubscriptionAsync(customer.Id, subscriptionReference, token),
            token => CreateSubscriptionAsync(customer.Id, plan.Handle, subscriptionReference, collectionMethod, token),
            result => result.Id,
            ct);
        if (subscription.State == SubscriptionState.Pending.Value)
        {
            // A reference lookup can see the subscription before Maxio finishes signup.
            for (var attempt = 0; attempt < 4; attempt++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(300), ct);
                if (await FindSubscriptionAsync(customer.Id, subscriptionReference, ct) is { } updated &&
                    updated.State != SubscriptionState.Pending.Value)
                {
                    return new EnrollmentResult(updated, created);
                }
            }

            throw EnrollmentPending();
        }

        return new EnrollmentResult(subscription, created);
    }

    public async Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(
        ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        EnsureConfigured();
        using var budget = StartBudget(cancellationToken);
        var shopper = await FindShopperAsync(principal);
        var customer = await FindCustomerAsync(CustomerReference(shopper.Id), budget.Token);
        if (customer is null)
        {
            return [];
        }

        var subscriptions = await maxio.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customer.Id }, cancellationToken: budget.Token);
        return subscriptions.Select(response => MapSubscription(response?.Subscription, customer.Id)).ToArray();
    }

    private async Task<IReadOnlyList<SubscriptionPlanDto>> LoadPlansAsync(CancellationToken cancellationToken)
    {
        var plans = new Dictionary<string, SubscriptionPlanDto>(StringComparer.Ordinal);
        for (var page = 1; page <= MaxCatalogPages; page++)
        {
            var products = await maxio.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PageSize, IncludeArchived = false },
                cancellationToken: cancellationToken);

            foreach (var response in products)
            {
                if (response?.Product is not
                    {
                        ProductFamily: { ArchivedAt: null } family,
                        ArchivedAt: null,
                        Handle: { Length: > 0 } handle,
                        RequireCreditCard: not true
                    } product || family.Handle != settings.ProductFamilyHandle)
                {
                    continue;
                }

                if (product.Name is not { Length: > 0 } name || product.PriceInCents is not >= 0 ||
                    product.Interval is not > 0 || product.IntervalUnit is null)
                {
                    throw InvalidProviderResponse();
                }

                plans[handle] = new SubscriptionPlanDto(handle, name, product.Description,
                    product.PriceInCents.Value, product.Interval.Value, product.IntervalUnit.Value);
            }

            if (products.Count < PageSize)
            {
                return plans.Values.OrderBy(plan => plan.Handle, StringComparer.Ordinal).ToArray();
            }
        }

        throw new BillingException(StatusCodes.Status503ServiceUnavailable, "The subscription plan catalog could not be loaded in full.");
    }

    private async Task<Site> ReadSiteAsync(CancellationToken cancellationToken) =>
        (await maxio.Sites.ReadSite(cancellationToken: cancellationToken)).Site;

    private async Task<ApplicationUser> FindShopperAsync(ClaimsPrincipal principal)
    {
        var shopper = users.GetUserId(principal) is { } id
            ? await users.FindByIdAsync(id)
            : principal.Identity?.Name is { } name ? await users.FindByNameAsync(name) : null;
        return shopper ?? throw new BillingException(StatusCodes.Status401Unauthorized, "The signed-in account could not be found.");
    }

    private async Task<ProviderCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var result = await maxio.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: cancellationToken);
            return MapCustomer(result.Customer, reference);
        }
        catch (ApiException<RawError> exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<ProviderCustomer> CreateCustomerAsync(
        ApplicationUser shopper, string reference, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(shopper.Email))
        {
            throw new BillingException(StatusCodes.Status422UnprocessableEntity, "Add an email address to your account before subscribing.");
        }

        var result = await maxio.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = "eShopOnWeb",
                    LastName = "Shopper",
                    Email = shopper.Email,
                    Reference = reference
                }
            }
        }, WriteOnce, cancellationToken);
        return MapCustomer(result.Customer, reference);
    }

    private async Task<SubscriptionDto?> FindSubscriptionAsync(
        int customerId, string reference, CancellationToken cancellationToken)
    {
        try
        {
            var result = await maxio.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: cancellationToken);
            if (result.Subscription?.State == SubscriptionState.FailedToCreate)
            {
                return null;
            }

            return MapSubscription(result.Subscription, customerId, reference);
        }
        catch (ApiException<FindSubscriptionError> exception) when (
            exception.StatusCode == HttpStatusCode.NotFound && exception.Error.TryGetNoContent(out _))
        {
            return null;
        }
    }

    private async Task<SubscriptionDto> CreateSubscriptionAsync(
        int customerId, string planHandle, string reference, CollectionMethod collectionMethod,
        CancellationToken cancellationToken)
    {
        var result = await maxio.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    CustomerId = customerId,
                    ProductHandle = planHandle,
                    Reference = reference,
                    PaymentCollectionMethod = collectionMethod
                }
            }
        }, WriteOnce, cancellationToken);
        if (result.Subscription?.State == SubscriptionState.FailedToCreate)
        {
            throw new BillingException(StatusCodes.Status422UnprocessableEntity, "The billing provider could not accept the enrollment.");
        }

        return MapSubscription(result.Subscription, customerId, reference);
    }

    private async Task<(T Value, bool Created)> ResolveOrCreateAsync<T>(
        string operation, string reference, Func<CancellationToken, Task<T?>> lookup,
        Func<CancellationToken, Task<T>> create, Func<T, int> getProviderId, CancellationToken cancellationToken)
        where T : class
    {
        if (await lookup(cancellationToken) is { } existing)
        {
            return (existing, false);
        }

        var claim = await claims.TryClaimAsync(Digest($"{settings.Target}\n{reference}"), cancellationToken);
        if (claim is null)
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken);
                if (await lookup(cancellationToken) is { } concurrentResult)
                {
                    return (concurrentResult, false);
                }
            }

            throw EnrollmentPending();
        }

        T value;
        var created = true;
        try
        {
            value = await create(cancellationToken);
        }
        catch (Exception exception) when (exception is SdkException or BillingException or OperationCanceledException)
        {
            using var recoveryBudget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            T? recovered = null;
            try
            {
                recovered = await lookup(recoveryBudget.Token);
            }
            catch (Exception readError) when (readError is SdkException or BillingException or OperationCanceledException)
            {
                logger.LogWarning("Maxio {Operation} reconciliation failed with {ErrorType}.", operation, readError.GetType().Name);
            }

            if (recovered is null)
            {
                if (WasRejected(exception))
                {
                    using var releaseBudget = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await claims.ReleaseAsync(claim, releaseBudget.Token);
                    throw;
                }

                logger.LogWarning("Maxio {Operation} outcome is pending for billing claim {ClaimKey}.", operation, claim.Key);
                throw new BillingException(StatusCodes.Status503ServiceUnavailable,
                    "Billing has not confirmed the request yet. Check your subscriptions before trying again.");
            }

            value = recovered;
            created = false;
        }

        using var completionBudget = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await claims.CompleteAsync(claim, getProviderId(value), completionBudget.Token);
        return (value, created);
    }

    private static bool WasRejected(Exception exception) => exception is AuthSchemeException ||
        exception is BillingException { StatusCode: StatusCodes.Status422UnprocessableEntity } ||
        exception is ApiException
        {
            StatusCode: HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity
        };

    private static ProviderCustomer MapCustomer(Customer? customer, string reference) =>
        customer?.Id is > 0 and var id && (customer.Reference is null || customer.Reference == reference)
            ? new ProviderCustomer(id)
            : throw InvalidProviderResponse();

    private static SubscriptionDto MapSubscription(Subscription? subscription, int customerId, string? reference = null)
    {
        if (subscription?.Id is not (> 0 and var id) ||
            (subscription.Customer?.Id is { } ownerId && ownerId != customerId) ||
            (reference is not null && subscription.Reference is { } actualReference && actualReference != reference))
        {
            throw InvalidProviderResponse();
        }

        return new SubscriptionDto(id, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.ProductPriceInCents, subscription.Currency, subscription.State?.Value, subscription.NextAssessmentAt);
    }

    private static string CustomerReference(string shopperId) => $"eshop-c-{Digest(shopperId)}";
    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private void EnsureConfigured()
    {
        if (!settings.Enabled)
        {
            throw new BillingException(StatusCodes.Status503ServiceUnavailable, "Subscription billing is unavailable.");
        }
    }

    private static BillingException InvalidProviderResponse() =>
        new(StatusCodes.Status502BadGateway, "The billing provider returned incomplete or inconsistent data.");

    private static BillingException EnrollmentPending() =>
        new(StatusCodes.Status409Conflict, "An enrollment request is awaiting confirmation. Check your subscriptions before trying again.");

    private static CancellationTokenSource StartBudget(CancellationToken cancellationToken)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(25));
        return budget;
    }

    private sealed record ProviderCustomer(int Id);
}
