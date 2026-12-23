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
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class SubscriptionBilling(
    MaxioAdvancedBillingClient client, MaxioSettings settings, AppIdentityDbContext identity,
    ILogger<SubscriptionBilling> logger)
{
    private const int PageSize = 200;
    private const int MaxPages = 50;
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };
    private readonly string _site = settings.BaseUrl ?? settings.Subdomain!;

    public async Task<SubscriptionPlansResponse> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await ListOfferedProductsAsync(cancellationToken);
        var site = await client.Sites.ReadSite(cancellationToken: cancellationToken);
        var currency = site?.Site?.Currency;
        if (string.IsNullOrWhiteSpace(currency))
        {
            throw InvalidProviderResponse();
        }

        return new SubscriptionPlansResponse(products.Select(product => new SubscriptionPlan(
            product.Handle!, product.Name!, product.Description, product.PriceInCents!.Value,
            currency, product.Interval!.Value, product.IntervalUnit!.Value)).ToArray());
    }

    public async Task<(SubscriptionDetails Subscription, bool Created)> SubscribeAsync(
        ApplicationUser user, string handle, CancellationToken cancellationToken)
    {
        var products = await ListOfferedProductsAsync(cancellationToken);
        if (!products.Any(product => string.Equals(product.Handle, handle, StringComparison.Ordinal)))
        {
            throw new BillingException(404, "The requested subscription plan is unavailable.");
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new BillingException(422, "Add an email address to your account before subscribing.");
        }

        var customerReference = CustomerReference(user.Id);
        var (customerId, _) = await ReadOrCreateAsync(
            customerReference,
            "create customer",
            ct => FindCustomerAsync(customerReference, ct),
            async ct => RequireCustomerId(await client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = "eShop",
                            LastName = "Shopper",
                            Email = user.Email,
                            Reference = customerReference
                        }
                    }
                }, NoRetry, ct), customerReference),
            id => id.Value,
            cancellationToken);

        var subscriptionReference = "eshop-sub-" + Hash($"{user.Id}\n{handle}");
        return await ReadOrCreateAsync(
            subscriptionReference,
            "create subscription",
            ct => FindSubscriptionAsync(subscriptionReference, customerId.Value, ct),
            async ct => MapOwnedSubscription(await client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            CustomerId = customerId.Value,
                            ProductHandle = handle,
                            PaymentCollectionMethod = CollectionMethod.Remittance,
                            Reference = subscriptionReference
                        }
                    }
                }, NoRetry, ct), subscriptionReference, customerId.Value),
            subscription => subscription.Id,
            cancellationToken);
    }

    public async Task<MySubscriptionsResponse> ListMineAsync(string userId, CancellationToken cancellationToken)
    {
        var customerId = await FindCustomerAsync(CustomerReference(userId), cancellationToken);
        if (customerId is null)
        {
            return new MySubscriptionsResponse(Array.Empty<SubscriptionDetails>());
        }

        var response = await client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value },
            cancellationToken: cancellationToken);
        return new MySubscriptionsResponse(response.Select(item =>
        {
            var subscription = item?.Subscription;
            if (subscription?.Customer?.Id is int reportedCustomerId && reportedCustomerId != customerId.Value)
            {
                throw InvalidProviderResponse();
            }

            return MapSubscription(subscription);
        }).ToArray());
    }

    private async Task<List<Product>> ListOfferedProductsAsync(CancellationToken cancellationToken)
    {
        var products = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var result = await client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = $"handle:{settings.ProductFamilyHandle}",
                    Page = page,
                    PerPage = PageSize,
                    IncludeArchived = false
                }, cancellationToken: cancellationToken);

            foreach (var item in result)
            {
                var product = item?.Product ?? throw InvalidProviderResponse();
                if (product.ArchivedAt is not null || product.RequireCreditCard == true)
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name)
                    || product.PriceInCents is null or < 0 || product.Interval is null or <= 0
                    || product.IntervalUnit is null)
                {
                    throw InvalidProviderResponse();
                }

                products.Add(product);
            }

            if (result.Count < PageSize)
            {
                return products;
            }
        }

        throw new BillingException(503, "The subscription plan catalog could not be read in full.");
    }

    private async Task<CustomerId?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            return RequireCustomerId(await client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken), reference);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound
            && ex is not ResponseDeserializationException)
        {
            return null;
        }
    }

    private async Task<SubscriptionDetails?> FindSubscriptionAsync(
        string reference, int customerId, CancellationToken cancellationToken)
    {
        try
        {
            return MapOwnedSubscription(await client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken), reference, customerId);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound
            && ex is not ResponseDeserializationException)
        {
            return null;
        }
    }

    private async Task<(T Value, bool Created)> ReadOrCreateAsync<T>(string reference, string operation,
        Func<CancellationToken, Task<T?>> find, Func<CancellationToken, Task<T>> create,
        Func<T, int> providerId, CancellationToken cancellationToken) where T : class
    {
        var existing = await find(cancellationToken);
        if (existing is not null)
        {
            await CompleteExistingClaimAsync(reference, providerId(existing), cancellationToken);
            return (existing, false);
        }

        var claim = new BillingWriteClaim { Key = Hash($"{_site}\n{reference}"), StartedAt = DateTimeOffset.UtcNow };
        identity.BillingWriteClaims.Add(claim);
        try
        {
            await identity.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is DbUpdateException
            || (identity.Database.IsInMemory() && ex is ArgumentException))
        {
            identity.Entry(claim).State = EntityState.Detached;
            var competing = await identity.BillingWriteClaims.FindAsync([claim.Key], cancellationToken);
            if (competing is null)
            {
                throw;
            }

            existing = await find(cancellationToken);
            if (existing is not null)
            {
                return (existing, false);
            }

            if (competing.ProviderId is null && DateTimeOffset.UtcNow - competing.StartedAt < TimeSpan.FromSeconds(15))
            {
                throw new BillingException(409, "A subscription request is already in progress.", retryAfter: 2);
            }

            throw PendingOutcome();
        }

        T created;
        try
        {
            created = await create(cancellationToken);
        }
        catch (Exception ex) when (ex is SdkException or BillingException or OperationCanceledException)
        {
            var status = (ex as ApiException)?.StatusCode;
            logger.LogWarning("Maxio {Operation} did not return a usable result ({Failure}, HTTP {Status}).",
                operation, ex.GetType().Name, (int?)status);

            using var reconciliation = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            try
            {
                existing = await find(reconciliation.Token);
            }
            catch (Exception readError) when (readError is SdkException or BillingException or OperationCanceledException)
            {
                logger.LogWarning("Maxio {Operation} reconciliation could not read the record ({Failure}).",
                    operation, readError.GetType().Name);
                throw PendingOutcome();
            }

            if (existing is not null)
            {
                await RecordResultAsync(claim, providerId(existing));
                return (existing, false);
            }

            if (ex is AuthSchemeException || status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized
                or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity
                or HttpStatusCode.TooManyRequests)
            {
                identity.BillingWriteClaims.Remove(claim);
                using var save = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await identity.SaveChangesAsync(save.Token);
                throw;
            }

            throw PendingOutcome();
        }

        await RecordResultAsync(claim, providerId(created));
        return (created, true);
    }

    private async Task CompleteExistingClaimAsync(string reference, int providerId, CancellationToken cancellationToken)
    {
        var claim = await identity.BillingWriteClaims.FindAsync([Hash($"{_site}\n{reference}")], cancellationToken);
        if (claim is { ProviderId: null })
        {
            await RecordResultAsync(claim, providerId);
        }
    }

    private async Task RecordResultAsync(BillingWriteClaim claim, int providerId)
    {
        claim.ProviderId = providerId;
        using var save = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await identity.SaveChangesAsync(save.Token);
    }

    private static CustomerId RequireCustomerId(CustomerResponse? response, string reference) =>
        response?.Customer is { Id: > 0 } customer && customer.Reference == reference
            ? new CustomerId(customer.Id.Value)
            : throw InvalidProviderResponse();

    private static SubscriptionDetails MapOwnedSubscription(SubscriptionResponse? response, string reference, int customerId)
    {
        var subscription = response?.Subscription;
        if (subscription?.Reference != reference || subscription.Customer?.Id != customerId)
        {
            throw InvalidProviderResponse();
        }

        return MapSubscription(subscription);
    }

    private static SubscriptionDetails MapSubscription(Subscription? subscription) =>
        subscription is { Id: > 0, State: not null }
            ? new SubscriptionDetails(subscription.Id.Value, subscription.Product?.Handle, subscription.Product?.Name,
                subscription.ProductPriceInCents, subscription.Currency, subscription.State.Value, subscription.NextAssessmentAt)
            : throw InvalidProviderResponse();

    private static string CustomerReference(string id) => "eshop-user-" + Hash(id);

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static BillingException InvalidProviderResponse() => new(502, "The billing provider returned incomplete data.");

    private static BillingException PendingOutcome() =>
        new(503, "Maxio is still confirming the subscription request. It is safe to check again.", retryAfter: 10);

    private sealed record CustomerId(int Value);
}
