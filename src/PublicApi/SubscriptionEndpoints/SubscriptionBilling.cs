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
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionBilling(
    MaxioAdvancedBillingClient client,
    IOptions<MaxioSettings> options,
    AppIdentityDbContext database,
    ILogger<SubscriptionBilling> logger)
{
    private const int PageSize = 200;
    private const int PageLimit = 20;
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };

    public async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var site = await client.Sites.ReadSite(cancellationToken: cancellationToken);
        var currency = site.Site.Currency;
        if (string.IsNullOrWhiteSpace(currency))
        {
            throw new BillingException(StatusCodes.Status502BadGateway, "Billing did not return a plan currency.");
        }

        var products = await ListProductsAsync(cancellationToken);
        return products.Select(product => new SubscriptionPlanDto(product.Handle!, product.Name ?? product.Handle!,
            product.Description, product.PriceInCents!.Value, currency, product.Interval!.Value,
            product.IntervalUnit!.Value)).ToArray();
    }

    public async Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(
        ApplicationUser shopper, string planHandle, CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var products = await ListProductsAsync(cancellationToken);
        if (!products.Any(product => string.Equals(product.Handle, planHandle, StringComparison.Ordinal)))
        {
            throw new BillingException(StatusCodes.Status404NotFound, "That subscription plan is unavailable.");
        }

        var customerReference = CustomerReference(shopper.Id);
        var (customer, _) = await EnsureWriteAsync(
            customerReference,
            () => FindCustomerAsync(customerReference, cancellationToken),
            () => CreateCustomerAsync(shopper, customerReference, cancellationToken),
            customer => CustomerId(customer, customerReference),
            cancellationToken);

        var customerId = CustomerId(customer, customerReference);
        var reference = "eshop-subscription-" + Hash(customerReference + "\n" + planHandle);
        var (subscription, created) = await EnsureWriteAsync(
            reference,
            () => FindSubscriptionAsync(reference, cancellationToken),
            async () =>
            {
                var response = await client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            CustomerId = customerId,
                            ProductHandle = planHandle,
                            PaymentCollectionMethod = CollectionMethod.Remittance,
                            Reference = reference
                        }
                    }
                }, WriteOptions, cancellationToken);
                return RequireSubscription(response);
            },
            subscription => CheckEnrollment(subscription, reference, customerId),
            cancellationToken);

        return (ToDto(subscription), created);
    }

    public async Task<IReadOnlyList<SubscriptionDto>> ListSubscriptionsAsync(
        string userId, CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var reference = CustomerReference(userId);
        var customer = await FindCustomerAsync(reference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var customerId = CustomerId(customer, reference);
        var subscriptions = await client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: cancellationToken);

        return subscriptions.Select(response =>
        {
            var subscription = RequireSubscription(response);
            if (subscription.Customer?.Id is int ownerId && ownerId != customerId)
            {
                throw InvalidBillingResponse();
            }

            return ToDto(subscription);
        }).ToArray();
    }

    private async Task<IReadOnlyList<Product>> ListProductsAsync(CancellationToken cancellationToken)
    {
        var products = new List<Product>();
        for (var page = 1; page <= PageLimit; page++)
        {
            var response = await client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + options.Value.ProductFamilyHandle,
                    IncludeArchived = false,
                    Page = page,
                    PerPage = PageSize
                }, cancellationToken: cancellationToken);

            products.AddRange(response.Select(item => item.Product).Where(product =>
                product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle)));
            if (response.Count < PageSize)
            {
                if (products.Any(product => product.PriceInCents is null || product.Interval is not > 0 ||
                    product.IntervalUnit is null))
                {
                    throw new BillingException(StatusCodes.Status502BadGateway, "Billing returned incomplete plan pricing.");
                }

                return products;
            }
        }

        throw new BillingException(StatusCodes.Status502BadGateway, "Billing returned an incomplete plan listing.");
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: cancellationToken);
            return response.Customer;
        }
        catch (ApiException error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> CreateCustomerAsync(
        ApplicationUser shopper, string reference, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(shopper.Email))
        {
            throw new BillingException(StatusCodes.Status422UnprocessableEntity, "Add an email address to subscribe.");
        }

        var email = shopper.Email;
        var name = shopper.UserName?.Split('@', 2)[0];
        var response = await client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = string.IsNullOrWhiteSpace(name) ? "eShop" : name,
                    LastName = "Shopper",
                    Email = email,
                    Reference = reference
                }
            }
        }, WriteOptions, cancellationToken);
        return response.Customer;
    }

    private async Task<Subscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: cancellationToken);
            return RequireSubscription(response);
        }
        catch (ApiException error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<(T Value, bool Created)> EnsureWriteAsync<T>(
        string reference, Func<Task<T?>> lookup, Func<Task<T>> write, Func<T, int> remoteId,
        CancellationToken cancellationToken) where T : class
    {
        var existing = await lookup();
        if (existing is not null)
        {
            remoteId(existing);
            return (existing, false);
        }

        var claim = new MaxioWriteClaim
        {
            Key = Hash(options.Value.SiteKey + "\n" + reference),
            StartedAt = DateTimeOffset.UtcNow
        };
        if (!await TryClaimAsync(claim, cancellationToken))
        {
            existing = await lookup();
            if (existing is null)
            {
                throw PendingEnrollment();
            }

            remoteId(existing);
            return (existing, false);
        }

        T value;
        try
        {
            value = await write();
            claim.MaxioId = remoteId(value);
        }
        catch (Exception error) when (error is SdkException or BillingException)
        {
            logger.LogWarning("Reconciling Maxio write {Reference} after {ErrorType} (HTTP {Status})",
                reference, error.GetType().Name, (error as ApiException)?.StatusCode);
            existing = await lookup();
            if (existing is not null)
            {
                claim.MaxioId = remoteId(existing);
                await database.SaveChangesAsync(cancellationToken);
                return (existing, false);
            }

            // Only a definitive refusal releases the claim. A missing lookup can also mean
            // that Maxio is still processing a request whose response we could not read.
            if (error is ApiException { StatusCode: HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized
                    or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity }
                || error is BillingException { StatusCode: StatusCodes.Status422UnprocessableEntity }
                || error is AuthSchemeException)
            {
                database.MaxioWriteClaims.Remove(claim);
                await database.SaveChangesAsync(cancellationToken);
                throw;
            }

            throw PendingEnrollment();
        }

        await database.SaveChangesAsync(cancellationToken);
        return (value, true);
    }

    private async Task<bool> TryClaimAsync(MaxioWriteClaim claim, CancellationToken cancellationToken)
    {
        database.MaxioWriteClaims.Add(claim);
        try
        {
            await database.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception error) when (error is DbUpdateException ||
            (database.Database.IsInMemory() && error is ArgumentException))
        {
            database.Entry(claim).State = EntityState.Detached;
            if (await database.MaxioWriteClaims.AnyAsync(existing => existing.Key == claim.Key, cancellationToken))
            {
                return false;
            }

            throw;
        }
    }

    private void EnsureConfigured()
    {
        if (!options.Value.IsConfigured)
        {
            throw new BillingException(StatusCodes.Status503ServiceUnavailable, "Subscription billing is unavailable.");
        }
    }

    private static string CustomerReference(string userId) => "eshop-customer-" + Hash(userId);

    private static string Hash(string input) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();

    private static int CustomerId(Customer customer, string reference) =>
        customer.Id is > 0 && customer.Reference == reference ? customer.Id.Value : throw InvalidBillingResponse();

    private static int CheckEnrollment(Subscription subscription, string reference, int customerId) =>
        subscription.Id is > 0 && subscription.Reference == reference && subscription.Customer?.Id == customerId
            ? subscription.Id.Value
            : throw InvalidBillingResponse();

    private static Subscription RequireSubscription(SubscriptionResponse response) =>
        response.Subscription ?? throw InvalidBillingResponse();

    private static SubscriptionDto ToDto(Subscription subscription) =>
        new(subscription.Id ?? throw InvalidBillingResponse(), subscription.Product?.Handle,
            subscription.Product?.Name, subscription.ProductPriceInCents, subscription.Currency,
            subscription.State?.Value ?? throw InvalidBillingResponse(), subscription.NextAssessmentAt);

    private static BillingException InvalidBillingResponse() =>
        new(StatusCodes.Status502BadGateway, "Billing returned an incomplete or inconsistent record.");

    private static BillingException PendingEnrollment() =>
        new(StatusCodes.Status409Conflict, "Billing has not confirmed this signup yet. Check your subscriptions and try again.");
}
