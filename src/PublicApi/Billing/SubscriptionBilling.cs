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
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class SubscriptionBilling(
    BillingWriteClaims claims,
    BillingSignupLock signupLock,
    ILogger<SubscriptionBilling> logger,
    MaxioSettings settings,
    MaxioAdvancedBillingClient client)
{
    private const int PageSize = 200;
    private const int CatalogPageLimit = 20;
    private static readonly RequestOptions SingleAttempt = new() { MaxRetries = 0 };

    private MaxioAdvancedBillingClient Client => settings.ApiKey is not null ? client
        : throw new BillingFailure(StatusCodes.Status503ServiceUnavailable, "Subscription billing is unavailable.");

    public async Task<SubscriptionPlansResponse> ListPlansAsync(CancellationToken cancellationToken)
    {
        var site = await Client.Sites.ReadSite(cancellationToken: cancellationToken);
        var offeredProducts = await ReadCatalogAsync(cancellationToken);
        var plans = offeredProducts.Select(product => new SubscriptionPlan(product.Handle!, product.Name,
            product.Description, product.PriceInCents, site.Site.Currency, product.Interval,
            product.IntervalUnit?.Value)).ToArray();
        return new SubscriptionPlansResponse(plans);
    }

    public async Task<(SubscriptionDetails Subscription, bool Created)> SubscribeAsync(ApplicationUser user,
        string? planHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingFailure(StatusCodes.Status400BadRequest, "A plan handle is required.");
        }

        var products = await ReadCatalogAsync(cancellationToken);
        var product = products.FirstOrDefault(candidate => candidate.Handle == planHandle)
            ?? throw new BillingFailure(StatusCodes.Status404NotFound, "This subscription plan is unavailable.");
        var site = await Client.Sites.ReadSite(cancellationToken: cancellationToken);
        var collectionMethod = site.Site.RelationshipInvoicingEnabled == true
            ? CollectionMethod.Remittance
            : CollectionMethod.Invoice;

        var customerReference = CustomerReference(user.Id);
        var signupReference = "eshoponweb-" + Digest($"{customerReference}:{settings.ProductFamilyHandle}:{product.Handle}");
        var customerLock = signupLock.ForCustomer(customerReference);
        await customerLock.WaitAsync(cancellationToken);
        try
        {
            var (customer, _) = await GetOrCreateAsync(customerReference,
                token => FindCustomerAsync(customerReference, token),
                token => CreateCustomerAsync(user, customerReference, token),
                id => id, cancellationToken);

            var customerId = customer!.Value;
            var (subscription, created) = await GetOrCreateAsync(signupReference,
                token => FindSubscriptionAsync(signupReference, customerId, token),
                token => CreateSubscriptionAsync(signupReference, customerId, product.Handle!, collectionMethod, token),
                value => value?.Id, cancellationToken);

            return (ToDetails(subscription!), created);
        }
        finally
        {
            customerLock.Release();
        }
    }

    public async Task<MySubscriptionsResponse> ListForAccountAsync(string userId, CancellationToken cancellationToken)
    {
        var customerId = await FindCustomerAsync(CustomerReference(userId), cancellationToken);
        if (customerId is null)
        {
            return new MySubscriptionsResponse(Array.Empty<SubscriptionDetails>());
        }

        var response = await Client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value },
            cancellationToken: cancellationToken);
        var subscriptions = response.Select(item => ValidateSubscription(item.Subscription, customerId.Value))
            .Select(ToDetails).ToArray();
        return new MySubscriptionsResponse(subscriptions);
    }

    private async Task<IReadOnlyList<Product>> ReadCatalogAsync(CancellationToken cancellationToken)
    {
        var products = new List<Product>();
        for (var page = 1; page <= CatalogPageLimit; page++)
        {
            var response = await Client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = $"handle:{settings.ProductFamilyHandle}",
                Page = page,
                PerPage = PageSize,
                IncludeArchived = false
            }, cancellationToken: cancellationToken);

            products.AddRange(response.Select(item => item.Product).Where(product =>
                product.ProductFamily is { ArchivedAt: null } family
                && family.Handle == settings.ProductFamilyHandle && product.ArchivedAt is null
                && product.RequireCreditCard != true && !string.IsNullOrWhiteSpace(product.Handle)));

            if (response.Count < PageSize)
            {
                return products;
            }
        }

        throw new BillingFailure(StatusCodes.Status503ServiceUnavailable, "The full subscription catalog is unavailable.");
    }

    private async Task<int?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await Client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: cancellationToken);
            return ValidateCustomer(response.Customer, reference)
                ?? throw new BillingFailure(StatusCodes.Status502BadGateway, "Maxio returned an invalid customer.");
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<int?> CreateCustomerAsync(ApplicationUser user, string reference,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new BillingFailure(StatusCodes.Status422UnprocessableEntity, "Add an email to your account to subscribe.");
        }

        var response = await Client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = "eShopOnWeb",
                    LastName = "Shopper",
                    Email = user.Email,
                    Reference = reference
                }
            }
        }, SingleAttempt, cancellationToken);
        return ValidateCustomer(response.Customer, reference);
    }

    private async Task<Subscription?> FindSubscriptionAsync(string reference, int customerId,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await Client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return ValidateSubscription(response.Subscription, customerId, reference);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Subscription?> CreateSubscriptionAsync(string reference, int customerId, string planHandle,
        CollectionMethod collectionMethod, CancellationToken cancellationToken)
    {
        var response = await Client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    CustomerId = customerId,
                    ProductHandle = planHandle,
                    PaymentCollectionMethod = collectionMethod,
                    Reference = reference
                }
            }
        }, SingleAttempt, cancellationToken);
        return ValidateSubscription(response.Subscription, customerId, reference);
    }

    private async Task<(T Value, bool Created)> GetOrCreateAsync<T>(string reference,
        Func<CancellationToken, Task<T>> lookup, Func<CancellationToken, Task<T>> create, Func<T, int?> providerId,
        CancellationToken cancellationToken)
    {
        var site = settings.Subdomain?.ToLowerInvariant() ?? settings.BaseUrl;
        var key = Digest($"{site}:{reference}");
        var existing = await lookup(cancellationToken);
        if (providerId(existing) is int existingId)
        {
            await claims.ConfirmAsync(key, existingId, cancellationToken);
            return (existing, false);
        }

        var claim = await claims.TryAddAsync(key, cancellationToken);
        if (claim is null)
        {
            // The winning request may have finished after this request's first lookup.
            return await ReconcileAsync(key, lookup, providerId, cancellationToken);
        }

        T created;
        try
        {
            created = await create(cancellationToken);
        }
        catch (BillingFailure ex) when (ex.StatusCode == StatusCodes.Status422UnprocessableEntity)
        {
            await claims.ReleaseAsync(claim, cancellationToken);
            throw;
        }
        catch (BillingFailure ex) when (ex.StatusCode == StatusCodes.Status502BadGateway)
        {
            return await ReconcileAsync(key, lookup, providerId, cancellationToken);
        }
        catch (SdkException ex)
        {
            var status = (ex as ApiException)?.StatusCode;
            logger.LogWarning("Maxio write {BillingClaim} returned {ErrorKind}, HTTP {Status}. Reconciling by reference.",
                key, ex.GetType().Name, (int?)status);
            var reconciled = await lookup(cancellationToken);
            if (providerId(reconciled) is int reconciledId)
            {
                await claims.ConfirmAsync(key, reconciledId, cancellationToken);
                return (reconciled, false);
            }

            if (ex is not ResponseDeserializationException &&
                status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized
                    or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity)
            {
                await claims.ReleaseAsync(claim, cancellationToken);
                throw;
            }

            throw PendingSignup();
        }

        if (providerId(created) is not int createdId)
        {
            return await ReconcileAsync(key, lookup, providerId, cancellationToken);
        }

        await claims.ConfirmAsync(key, createdId, cancellationToken);
        return (created, true);
    }

    private async Task<(T Value, bool Created)> ReconcileAsync<T>(string key,
        Func<CancellationToken, Task<T>> lookup, Func<T, int?> providerId, CancellationToken cancellationToken)
    {
        var value = await lookup(cancellationToken);
        if (providerId(value) is not int id)
        {
            throw PendingSignup();
        }

        await claims.ConfirmAsync(key, id, cancellationToken);
        return (value, false);
    }

    private static BillingFailure PendingSignup() =>
        new(StatusCodes.Status503ServiceUnavailable, "Confirmation is pending. Check your subscriptions before retrying.");

    private static int? ValidateCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer.Id : null;

    private static Subscription ValidateSubscription(Subscription? subscription, int customerId,
        string? reference = null)
    {
        if (subscription is not { Id: > 0 } ||
            (subscription.Customer?.Id is int owner && owner != customerId) ||
            (reference is not null && (subscription.Reference != reference || subscription.Customer?.Id != customerId)))
        {
            throw new BillingFailure(StatusCodes.Status502BadGateway, "Maxio returned an invalid subscription.");
        }

        return subscription;
    }

    private static SubscriptionDetails ToDetails(Subscription subscription) =>
        new(subscription.Id!.Value, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.Product?.PriceInCents, subscription.Currency, subscription.Product?.Interval,
            subscription.Product?.IntervalUnit?.Value, subscription.State?.Value,
            subscription.NextAssessmentAt);

    private static string CustomerReference(string id) => "eshoponweb-" + Digest(id);

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
