using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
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
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class SubscriptionBilling(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> options,
    BillingWriteStore writes, ILogger<SubscriptionBilling> logger)
{
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(12) };
    private static readonly int[] ReconciliationDelays = [200, 500, 1000, 1750, 2500, 3500];
    private readonly MaxioSettings _settings = options.Value;

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken ct)
    {
        var products = await ListOfferedProductsAsync(ct);
        if (products.Count == 0)
        {
            return [];
        }

        var site = await client.Sites.ReadSite(cancellationToken: ct);
        var currency = site.Site.Currency;
        if (string.IsNullOrWhiteSpace(currency))
        {
            throw InvalidResponse();
        }

        return products.Select(p => new SubscriptionPlan(p.Handle!, p.Name!, p.Description,
            p.PriceInCents!.Value, currency, p.Interval!.Value, p.IntervalUnit!.Value)).ToArray();
    }

    public async Task<(SubscriptionSummary Subscription, bool Created)> SubscribeAsync(ApplicationUser user,
        string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingRequestException(StatusCodes.Status400BadRequest, "A plan handle is required.");
        }

        var products = await ListOfferedProductsAsync(ct);
        if (!products.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal)))
        {
            throw new BillingRequestException(StatusCodes.Status400BadRequest, "This subscription plan is unavailable.");
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new BillingRequestException(StatusCodes.Status422UnprocessableEntity, "Your account needs an email address to subscribe.");
        }

        var site = await client.Sites.ReadSite(cancellationToken: ct);
        var collectionMethod = site.Site.RelationshipInvoicingEnabled == false
            ? CollectionMethod.Invoice
            : CollectionMethod.Remittance;
        var customerReference = CustomerReference(user.Id);
        var (customer, _) = await EnsureAsync(customerReference, token => FindCustomerAsync(customerReference, token),
            async token =>
            {
                var response = await client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = "eShopOnWeb",
                            LastName = "Shopper",
                            Email = user.Email,
                            Reference = customerReference
                        }
                    }
                }, WriteOptions, token);
                return VerifyCustomer(response, customerReference);
            }, c => c.Id!.Value, ct);

        var customerId = customer.Id!.Value;
        var subscriptionReference = "eshop-s-" + BillingWriteStore.Hash($"{user.Id}\n{_settings.ProductFamilyHandle}\n{planHandle}");
        var (subscription, created) = await EnsureAsync(subscriptionReference,
            token => FindSubscriptionAsync(subscriptionReference, customerId, token), async token =>
            {
                var response = await client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            CustomerId = customerId,
                            ProductHandle = planHandle,
                            Reference = subscriptionReference,
                            PaymentCollectionMethod = collectionMethod
                        }
                    }
                }, WriteOptions, token);
                return VerifySubscription(response, subscriptionReference, customerId);
            }, s => s.Id!.Value, ct);

        if (subscription.State == SubscriptionState.Pending)
        {
            subscription = await WaitForWriteAsync(async token =>
            {
                var current = await FindSubscriptionAsync(subscriptionReference, customerId, token);
                return current?.State == SubscriptionState.Pending ? null : current;
            }, ct) ?? throw Pending();
        }

        if (subscription.State == SubscriptionState.FailedToCreate)
        {
            throw new BillingRequestException(StatusCodes.Status422UnprocessableEntity, "The billing provider could not activate the subscription.");
        }

        return (ToSummary(subscription), created);
    }

    public async Task<IReadOnlyList<SubscriptionSummary>> ListMySubscriptionsAsync(ApplicationUser user, CancellationToken ct)
    {
        var reference = CustomerReference(user.Id);
        var customer = await FindCustomerAsync(reference, ct);
        if (customer is null)
        {
            return [];
        }

        var response = await client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest
        {
            CustomerId = customer.Id!.Value
        }, cancellationToken: ct);

        return response.Select(item =>
        {
            var subscription = item.Subscription;
            if (subscription?.Id is not > 0 ||
                (subscription.Customer?.Id is int ownerId && ownerId != customer.Id))
            {
                throw InvalidResponse();
            }

            return ToSummary(subscription);
        }).ToArray();
    }

    private async Task<List<Product>> ListOfferedProductsAsync(CancellationToken ct)
    {
        var products = new List<Product>();
        for (var page = 1; page <= 20; page++)
        {
            var response = await client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                Page = page,
                PerPage = 200,
                IncludeArchived = false
            }, cancellationToken: ct);

            if (response.Count == 0)
            {
                return products;
            }

            products.AddRange(response.Select(item => item.Product).Where(IsOffered));
            if (response.Count < 200)
            {
                return products;
            }
        }

        throw new BillingRequestException(StatusCodes.Status502BadGateway, "The billing provider's plan catalog exceeded the page limit.");
    }

    private static bool IsOffered(Product product) => product.ArchivedAt is null &&
        product.RequireCreditCard != true && product.RequireBillingAddress != true && product.RequireShippingAddress != true &&
        !string.IsNullOrWhiteSpace(product.Handle) && !string.IsNullOrWhiteSpace(product.Name) &&
        product.PriceInCents is >= 0 && product.Interval is > 0 && product.IntervalUnit is not null;

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest
            {
                Reference = reference
            }, cancellationToken: ct);
            return VerifyCustomer(response, reference);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Subscription?> FindSubscriptionAsync(string reference, int customerId, CancellationToken ct)
    {
        try
        {
            var response = await client.Subscriptions.FindSubscription(new FindSubscriptionRequest
            {
                Reference = reference
            }, cancellationToken: ct);
            return VerifySubscription(response, reference, customerId);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<(T Resource, bool Created)> EnsureAsync<T>(string reference, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> create, Func<T, int> getId, CancellationToken ct) where T : class
    {
        var resource = await find(ct);
        if (resource is not null)
        {
            await writes.RecordObservedAsync(_settings.Destination, reference, getId(resource), ct);
            return (resource, false);
        }

        var claim = await writes.TryAcquireAsync(_settings.Destination, reference, ct);
        if (claim is null)
        {
            resource = await WaitForWriteAsync(find, ct);
            if (resource is not null)
            {
                await writes.RecordObservedAsync(_settings.Destination, reference, getId(resource), ct);
                return (resource, false);
            }

            throw Pending();
        }

        try
        {
            resource = await create(ct);
        }
        catch (Exception ex) when (ex is SdkException or BillingRequestException)
        {
            var status = (ex as ApiException)?.StatusCode;
            var rejected = status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or
                HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity;
            logger.LogWarning("Maxio billing write {Reference} returned {Failure} with status {Status}.",
                reference, ex.GetType().Name, status);

            try
            {
                resource = await find(ct);
                if (resource is null && !rejected)
                {
                    resource = await WaitForWriteAsync(find, ct);
                }
            }
            catch (Exception lookupFailure) when (lookupFailure is SdkException or BillingRequestException)
            {
                logger.LogWarning("Could not reconcile Maxio billing write {Reference}. Failure {Failure}.",
                    reference, lookupFailure.GetType().Name);
                throw Pending();
            }

            if (resource is not null)
            {
                await writes.CompleteAsync(claim, getId(resource), ct);
                return (resource, false);
            }

            if (rejected)
            {
                await writes.ReleaseAsync(claim, ct);
                if (status == HttpStatusCode.UnprocessableEntity)
                {
                    throw new BillingRequestException(StatusCodes.Status422UnprocessableEntity, "The billing provider rejected the enrollment details.");
                }

                throw;
            }

            throw Pending();
        }

        await writes.CompleteAsync(claim, getId(resource), ct);
        return (resource, true);
    }

    private static async Task<T?> WaitForWriteAsync<T>(Func<CancellationToken, Task<T?>> find, CancellationToken ct)
        where T : class
    {
        foreach (var delay in ReconciliationDelays)
        {
            await Task.Delay(delay, ct);
            var resource = await find(ct);
            if (resource is not null)
            {
                return resource;
            }
        }

        return null;
    }

    private static string CustomerReference(string userId) => "eshop-c-" + BillingWriteStore.Hash(userId);

    private static Customer VerifyCustomer(CustomerResponse response, string reference) =>
        response.Customer.Id is > 0 && response.Customer.Reference == reference ? response.Customer : throw InvalidResponse();

    private static Subscription VerifySubscription(SubscriptionResponse response, string reference, int customerId) =>
        response.Subscription is { Id: > 0 } subscription && subscription.Reference == reference &&
        subscription.Customer?.Id == customerId ? subscription : throw InvalidResponse();

    private static SubscriptionSummary ToSummary(Subscription subscription) => new(subscription.Id!.Value,
        subscription.Product?.Handle, subscription.Product?.Name, subscription.ProductPriceInCents,
        subscription.Currency, subscription.State?.Value, subscription.NextAssessmentAt);

    private static BillingRequestException InvalidResponse() =>
        new(StatusCodes.Status502BadGateway, "The billing provider returned an incomplete or unexpected response.");

    private static BillingRequestException Pending() =>
        new(StatusCodes.Status503ServiceUnavailable, "The enrollment is awaiting confirmation. Retry the same plan to check its outcome.");
}
