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
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

internal sealed class SubscriptionBillingService(
    MaxioAdvancedBillingClient client,
    IOptions<MaxioSettings> options,
    BillingWriteClaims claims,
    ILogger<SubscriptionBillingService> logger) : ISubscriptionBillingService
{
    private const int PageSize = 200;
    private const int MaxCatalogPages = 20;
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };
    private readonly MaxioSettings _settings = options.Value;

    public Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken) =>
        WithinBillingDeadlineAsync<IReadOnlyList<SubscriptionPlanDto>>(async ct =>
        {
            var catalog = ReadAvailableProductsAsync(ct);
            var site = client.Sites.ReadSite(cancellationToken: ct);
            await Task.WhenAll(catalog, site);
            var currency = (await site).Site.Currency;
            if (string.IsNullOrWhiteSpace(currency))
            {
                throw new BillingException(502, "Billing did not supply a catalog currency.");
            }

            return (await catalog).Select(product => new SubscriptionPlanDto(
                product.Handle!, product.Name!, product.Description, product.PriceInCents!.Value,
                currency, product.Interval!.Value, product.IntervalUnit!.Value)).ToArray();
        }, cancellationToken);

    public Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(
        ApplicationUser user, string planHandle, CancellationToken cancellationToken) =>
        WithinBillingDeadlineAsync(async ct =>
        {
            var products = await ReadAvailableProductsAsync(ct);
            if (!products.Any(product => string.Equals(product.Handle, planHandle, StringComparison.Ordinal)))
            {
                throw new BillingException(404, "That subscription plan is not available.");
            }

            var site = await client.Sites.ReadSite(cancellationToken: ct);
            var collectionMethod = site.Site.RelationshipInvoicingEnabled is true
                ? CollectionMethod.Remittance
                : CollectionMethod.Invoice;
            var customerId = await EnsureCustomerAsync(user, ct);
            var reference = "eshop-s-" + Hash($"{CustomerReference(user.Id)}\n{planHandle}");
            return await FindOrWriteAsync(reference, "subscription",
                token => FindSubscriptionAsync(reference, customerId, token),
                async token =>
                {
                    var response = await client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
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
                    }, WriteOptions, cancellationToken: token);
                    return MapEnrollment(response.Subscription, customerId, reference);
                }, subscription => subscription.Id, ct);
        }, cancellationToken);

    public Task<IReadOnlyList<SubscriptionDto>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken) =>
        WithinBillingDeadlineAsync<IReadOnlyList<SubscriptionDto>>(async ct =>
        {
            var customer = await FindCustomerAsync(CustomerReference(userId), ct);
            if (customer is null)
            {
                return Array.Empty<SubscriptionDto>();
            }

            var subscriptions = await client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customer.Id!.Value }, cancellationToken: ct);
            return subscriptions.Select(item => MapSubscription(item.Subscription, customer.Id.Value)).ToArray();
        }, cancellationToken);

    private async Task<List<Product>> ReadAvailableProductsAsync(CancellationToken ct)
    {
        var products = new List<Product>();
        for (var page = 1; page <= MaxCatalogPages; page++)
        {
            var results = await client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                Page = page,
                PerPage = PageSize,
                IncludeArchived = false
            }, cancellationToken: ct);

            if (results.Count == 0)
            {
                return products;
            }

            foreach (var result in results)
            {
                var product = result.Product;
                if (product.ArchivedAt is not null || product.RequireCreditCard is true)
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name)
                    || product.PriceInCents is null or < 0 || product.Interval is null or <= 0 || product.IntervalUnit is null)
                {
                    throw new BillingException(502, "Billing returned incomplete plan information.");
                }

                products.Add(product);
            }
        }

        throw new BillingException(502, "The billing catalog exceeded the supported page limit.");
    }

    private async Task<int> EnsureCustomerAsync(ApplicationUser user, CancellationToken ct)
    {
        var reference = CustomerReference(user.Id);
        var (customer, _) = await FindOrWriteAsync(reference, "customer",
            token => FindCustomerAsync(reference, token),
            async token =>
            {
                if (string.IsNullOrWhiteSpace(user.Email))
                {
                    throw new BillingException(422, "Add an email address to your account before subscribing.");
                }

                var response = await client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = user.UserName?.Split('@', 2)[0] ?? "eShop",
                            LastName = "Shopper",
                            Email = user.Email,
                            Reference = reference
                        }
                    }
                }, WriteOptions, cancellationToken: token);
                return ValidateCustomer(response.Customer, reference);
            }, customer => customer.Id!.Value, ct);
        return customer.Id!.Value;
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return ValidateCustomer(response.Customer, reference);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<SubscriptionDto?> FindSubscriptionAsync(string reference, int customerId, CancellationToken ct)
    {
        try
        {
            var response = await client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
            return MapEnrollment(response.Subscription, customerId, reference);
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<(T Resource, bool Created)> FindOrWriteAsync<T>(
        string reference, string resourceName, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> create, Func<T, int> getId, CancellationToken ct) where T : class
    {
        var key = Hash($"{_settings.SiteScope}\n{reference}");
        if (await find(ct) is { } existing)
        {
            await claims.RecordReconciledAsync(key, getId(existing), ct);
            return (existing, false);
        }

        var claim = await claims.TryClaimAsync(key, reference, ct);
        if (claim is null)
        {
            // The caller that owns the claim may still be waiting for Maxio.
            for (var delay = 150; delay <= 2400; delay *= 2)
            {
                await Task.Delay(delay, ct);
                if (await find(ct) is { } found)
                {
                    await claims.RecordReconciledAsync(key, getId(found), ct);
                    return (found, false);
                }
            }

            throw PendingWrite();
        }

        T resource;
        try
        {
            resource = await create(ct);
        }
        catch (Exception ex) when (ex is BillingException { StatusCode: 422 } or AuthSchemeException
            or ApiException { StatusCode: HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized
                or HttpStatusCode.Forbidden or HttpStatusCode.NotFound })
        {
            await claims.ReleaseAsync(claim, ct);
            throw;
        }
        catch (Exception ex) when (ex is SdkException or BillingException)
        {
            var upstreamStatus = (ex as ApiException)?.StatusCode;
            logger.LogWarning("Maxio {Resource} write returned {FailureType} with upstream status {Status}. Checking its outcome.",
                resourceName, ex.GetType().Name, upstreamStatus);

            if (await find(ct) is { } recovered)
            {
                await claims.CompleteAsync(claim, getId(recovered), ct);
                return (recovered, false);
            }

            if (ex is ApiException<CreateSubscriptionError> { StatusCode: HttpStatusCode.UnprocessableEntity }
                or ApiException<CreateCustomerError> { StatusCode: HttpStatusCode.UnprocessableEntity })
            {
                await claims.ReleaseAsync(claim, ct);
                throw new BillingException(422, "Billing could not accept this enrollment.");
            }

            throw PendingWrite();
        }

        await claims.CompleteAsync(claim, getId(resource), ct);
        return (resource, true);
    }

    private async Task<T> WithinBillingDeadlineAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_settings.ApiKey))
        {
            throw new BillingException(503, "Subscription billing is unavailable.");
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            return await operation(deadline.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new BillingException(504, "Billing did not respond in time.");
        }
    }

    private static BillingException PendingWrite() =>
        new(503, "Billing is still confirming this request. Retry to check its status.");

    private static Customer ValidateCustomer(Customer customer, string reference)
    {
        if (customer.Id is null or <= 0 || customer.Reference != reference)
        {
            throw new BillingException(502, "Billing returned an unexpected customer.");
        }

        return customer;
    }

    private static SubscriptionDto MapEnrollment(Subscription? subscription, int customerId, string reference)
    {
        if (subscription?.Reference != reference || subscription.Customer?.Id != customerId || subscription.Product?.Handle is null)
        {
            throw new BillingException(502, "Billing returned an unexpected enrollment.");
        }

        if (subscription.State == SubscriptionState.FailedToCreate)
        {
            throw new BillingException(422, "Billing could not accept this enrollment.");
        }

        if (string.IsNullOrWhiteSpace(subscription.Product.Name) || subscription.ProductPriceInCents is null or < 0
            || string.IsNullOrWhiteSpace(subscription.Currency))
        {
            throw new BillingException(502, "Billing returned incomplete enrollment pricing.");
        }

        return MapSubscription(subscription, customerId);
    }

    private static SubscriptionDto MapSubscription(Subscription? subscription, int customerId)
    {
        if (subscription?.Id is null or <= 0 || subscription.State is null
            || (subscription.Customer?.Id is { } ownerId && customerId != ownerId))
        {
            throw new BillingException(502, "Billing returned an unexpected subscription.");
        }

        return new SubscriptionDto(subscription.Id.Value, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.ProductPriceInCents, subscription.Currency, subscription.Product?.Interval,
            subscription.Product?.IntervalUnit?.Value, subscription.State.Value, subscription.NextAssessmentAt);
    }

    private static string CustomerReference(string userId) => "eshop-c-" + Hash(userId);

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
