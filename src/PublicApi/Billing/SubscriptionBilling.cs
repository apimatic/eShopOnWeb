using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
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
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class SubscriptionBilling(
    BillingWriteClaims claims,
    ILogger<SubscriptionBilling> logger,
    MaxioConnection connection) : ISubscriptionBilling
{
    private static readonly RequestOptions WriteOnce = new() { MaxRetries = 0 };
    private MaxioAdvancedBillingClient Client => connection.Client ?? throw new BillingProblem(
        StatusCodes.Status503ServiceUnavailable, "Subscription billing is unavailable.");

    public async Task<SubscriptionPlansResponse> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await ReadAvailableProductsAsync(cancellationToken);
        if (products.Count == 0)
        {
            return new SubscriptionPlansResponse([]);
        }

        var site = await Client.Sites.ReadSite(cancellationToken: cancellationToken);
        var currency = Needed(site.Site.Currency);
        return new SubscriptionPlansResponse(products.Select(product => ToPlan(product, currency)).ToArray());
    }

    public async Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(
        ApplicationUser shopper, string planHandle, CancellationToken cancellationToken)
    {
        var products = await ReadAvailableProductsAsync(cancellationToken);
        var product = products.FirstOrDefault(candidate => candidate.Handle == planHandle);
        if (product is null)
        {
            throw new BillingProblem(StatusCodes.Status404NotFound, "The requested subscription plan is unavailable.");
        }

        var email = shopper.Email;
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new BillingProblem(StatusCodes.Status422UnprocessableEntity, "Add an email address to your account before subscribing.");
        }

        var site = await Client.Sites.ReadSite(cancellationToken: cancellationToken);
        var siteId = site.Site.Id is > 0
            ? site.Site.Id.Value.ToString(CultureInfo.InvariantCulture)
            : throw BillingProblem.InvalidUpstreamResponse();
        var collectionMethod = site.Site.RelationshipInvoicingEnabled switch
        {
            true => CollectionMethod.Remittance,
            false => CollectionMethod.Invoice,
            null => throw BillingProblem.InvalidUpstreamResponse()
        };

        var customerReference = CustomerReference(shopper);
        var (customer, _) = await GetOrCreateAsync(siteId, customerReference,
            token => FindCustomerAsync(customerReference, token),
            async token =>
            {
                var response = await Client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = "eShop",
                            LastName = "Shopper",
                            Email = email,
                            Reference = customerReference
                        }
                    }
                }, WriteOnce, token);
                return CheckCustomer(response.Customer, customerReference);
            }, value => value.Id!.Value, cancellationToken);

        var customerId = customer.Id!.Value;
        var reference = "eshop-s-" + Hash(shopper.Id, connection.Settings.ProductFamilyHandle!, product.Handle!);
        var (subscription, created) = await GetOrCreateAsync(siteId, reference,
            token => FindSubscriptionAsync(reference, customerId, token),
            async token =>
            {
                var response = await Client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            CustomerId = customerId,
                            ProductHandle = product.Handle,
                            PaymentCollectionMethod = collectionMethod,
                            Reference = reference
                        }
                    }
                }, WriteOnce, token);
                return CheckSubscription(response.Subscription, reference, customerId);
            }, value => value.Id!.Value, cancellationToken);

        if (IsProcessing(subscription))
        {
            var confirmed = await WaitForResultAsync(async token =>
            {
                var current = await FindSubscriptionAsync(reference, customerId, token);
                return current is not null && !IsProcessing(current) ? current : null;
            }, cancellationToken);
            subscription = confirmed ?? subscription;
        }

        if (subscription.State == SubscriptionState.FailedToCreate)
        {
            throw new BillingProblem(StatusCodes.Status422UnprocessableEntity, "The billing provider declined the enrollment request.");
        }

        return (ToSubscription(subscription), created);
    }

    public async Task<MySubscriptionsResponse> ListMineAsync(ApplicationUser shopper, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(CustomerReference(shopper), cancellationToken);
        if (customer is null)
        {
            return new MySubscriptionsResponse([]);
        }

        var response = await Client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customer.Id!.Value }, cancellationToken: cancellationToken);
        var results = new List<SubscriptionDto>();
        foreach (var envelope in response)
        {
            var subscription = envelope?.Subscription ?? throw BillingProblem.InvalidUpstreamResponse();
            if (subscription.Product is not null)
            {
                results.Add(ToSubscription(subscription));
            }
        }

        return new MySubscriptionsResponse(results);
    }

    private async Task<IReadOnlyList<Product>> ReadAvailableProductsAsync(CancellationToken cancellationToken)
    {
        var maxio = Client;
        const int pageSize = 200;
        const int maxPages = 50;
        var products = new List<Product>();
        for (var page = 1; page <= maxPages; page++)
        {
            var batch = await maxio.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = $"handle:{connection.Settings.ProductFamilyHandle}",
                Page = page,
                PerPage = pageSize,
                IncludeArchived = false
            }, cancellationToken: cancellationToken);

            foreach (var envelope in batch)
            {
                var product = envelope?.Product ?? throw BillingProblem.InvalidUpstreamResponse();
                if (product.ArchivedAt is null && product.RequireCreditCard == false)
                {
                    products.Add(product);
                }
            }

            if (batch.Count < pageSize)
            {
                return products;
            }
        }

        throw new BillingProblem(StatusCodes.Status502BadGateway, "The billing catalog exceeds the supported page limit.");
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await Client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: cancellationToken);
            return CheckCustomer(response.Customer, reference);
        }
        catch (ApiException<RawError> exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Subscription?> FindSubscriptionAsync(string reference, int customerId, CancellationToken cancellationToken)
    {
        try
        {
            var response = await Client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: cancellationToken);
            return CheckSubscription(response.Subscription, reference, customerId);
        }
        catch (ApiException<FindSubscriptionError> exception) when (exception.Error.TryGetNoContent(out _))
        {
            return null;
        }
    }

    private async Task<(T Value, bool Created)> GetOrCreateAsync<T>(
        string siteId, string reference, Func<CancellationToken, Task<T?>> find, Func<CancellationToken, Task<T>> create,
        Func<T, int> getId, CancellationToken cancellationToken) where T : class
    {
        var existing = await find(cancellationToken);
        if (existing is not null)
        {
            return (existing, false);
        }

        var claim = await claims.TryClaimAsync(Hash(siteId, reference), reference, cancellationToken);
        if (claim is null)
        {
            var concurrentResult = await WaitForResultAsync(find, cancellationToken);
            return (concurrentResult ?? throw BillingProblem.ConfirmationPending(), false);
        }

        T value;
        try
        {
            value = await create(cancellationToken);
        }
        catch (Exception exception) when (exception is SdkException or BillingProblem or OperationCanceledException)
        {
            var status = (exception as ApiException)?.StatusCode;
            if (exception is AuthSchemeException ||
                status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            {
                await claims.ReleaseAsync(claim, cancellationToken);
                throw;
            }

            logger.LogWarning("Billing write {Reference} returned {ErrorType} with HTTP status {UpstreamStatus}. Checking provider state.",
                reference, exception.GetType().Name, (int?)status);

            T? recovered;
            try
            {
                recovered = await WaitForResultAsync(find, cancellationToken);
            }
            catch (Exception lookupError) when (lookupError is SdkException or BillingProblem or OperationCanceledException)
            {
                logger.LogWarning("Billing write {Reference} reconciliation returned {ErrorType}.",
                    reference, lookupError.GetType().Name);
                throw BillingProblem.ConfirmationPending();
            }

            if (recovered is not null)
            {
                await claims.CompleteAsync(claim, getId(recovered), cancellationToken);
                return (recovered, false);
            }

            if (status is HttpStatusCode.UnprocessableEntity)
            {
                await claims.ReleaseAsync(claim, cancellationToken);
                throw new BillingProblem(StatusCodes.Status422UnprocessableEntity, "The billing provider declined the enrollment request.");
            }

            throw BillingProblem.ConfirmationPending();
        }

        await claims.CompleteAsync(claim, getId(value), cancellationToken);
        return (value, true);
    }

    private static async Task<T?> WaitForResultAsync<T>(Func<CancellationToken, Task<T?>> find, CancellationToken cancellationToken)
        where T : class
    {
        foreach (var delay in new[] { 0, 250, 750 })
        {
            await Task.Delay(delay, cancellationToken);
            var value = await find(cancellationToken);
            if (value is not null)
            {
                return value;
            }
        }

        return null;
    }

    private static Customer CheckCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference
            ? customer
            : throw BillingProblem.InvalidUpstreamResponse();

    private static Subscription CheckSubscription(Subscription? subscription, string reference, int customerId) =>
        subscription is { Id: > 0 } && subscription.Reference == reference && subscription.Customer?.Id == customerId
            ? subscription
            : throw BillingProblem.InvalidUpstreamResponse();

    private static bool IsProcessing(Subscription subscription) =>
        subscription.State == SubscriptionState.Pending || subscription.State == SubscriptionState.Assessing;

    private static SubscriptionPlanDto ToPlan(Product product, string currency) =>
        new(Needed(product.Handle), Needed(product.Name), product.Description,
            product.PriceInCents ?? throw BillingProblem.InvalidUpstreamResponse(), currency,
            product.Interval ?? throw BillingProblem.InvalidUpstreamResponse(), Needed(product.IntervalUnit?.Value));

    private static SubscriptionDto ToSubscription(Subscription subscription) =>
        new(subscription.Id ?? throw BillingProblem.InvalidUpstreamResponse(),
            Needed(subscription.Product?.Handle), Needed(subscription.Product?.Name),
            subscription.ProductPriceInCents ?? throw BillingProblem.InvalidUpstreamResponse(),
            Needed(subscription.Currency), Needed(subscription.State?.Value),
            subscription.NextAssessmentAt ?? (subscription.State == SubscriptionState.Active || subscription.State == SubscriptionState.Trialing
                ? subscription.CurrentPeriodEndsAt : null));

    private static string Needed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? throw BillingProblem.InvalidUpstreamResponse() : value;

    private static string CustomerReference(ApplicationUser shopper) => "eshop-c-" + Hash(shopper.Id);

    private static string Hash(params string[] parts) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts))).ToLowerInvariant();
}
