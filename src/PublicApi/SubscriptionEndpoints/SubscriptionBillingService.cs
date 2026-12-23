using System;
using System.Collections.Generic;
using System.Globalization;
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
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class SubscriptionBillingService(
    MaxioAdvancedBillingClient client,
    MaxioSettings settings,
    BillingWriteClaims claims,
    ILogger<SubscriptionBillingService> logger)
{
    private const int PageSize = 200;
    private const int MaxPages = 20;
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };

    public async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await ListOfferedProductsAsync(cancellationToken);
        var site = await client.Sites.ReadSite(cancellationToken: cancellationToken);
        var currency = RequiredText(site.Site.Currency);

        return products.Select(product => new SubscriptionPlanDto(
            RequiredText(product.Handle), RequiredText(product.Name), product.Description,
            product.PriceInCents!.Value, currency, product.Interval!.Value, product.IntervalUnit!.Value))
            .ToArray();
    }

    public async Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(
        ApplicationUser user, string handle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new BillingFailure(StatusCodes.Status422UnprocessableEntity, "Add an email address to your account before subscribing.");
        }

        var products = await ListOfferedProductsAsync(cancellationToken);
        if (!products.Any(product => product.Handle == handle))
        {
            throw new BillingFailure(StatusCodes.Status404NotFound, "The requested subscription plan is unavailable.");
        }

        var customerReference = CustomerReference(user.Id);
        var customer = await EnsureWriteAsync(customerReference, FindCustomerAsync,
            ct => CreateCustomerAsync(user, customerReference, ct), value => RequiredId(value.Id), cancellationToken);
        var customerId = RequiredId(customer.Value.Id);
        var subscriptionReference = SubscriptionPrefix(customerReference) + Digest(handle)[..24];
        var enrollment = await EnsureWriteAsync(subscriptionReference,
            (reference, ct) => FindSubscriptionAsync(reference, customerId, ct),
            ct => CreateSubscriptionAsync(handle, customerId, subscriptionReference, ct),
            value => RequiredId(value.Id), cancellationToken);

        return (ToDto(enrollment.Value), enrollment.Created);
    }

    public async Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userId, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(userId);
        var customer = await FindCustomerAsync(reference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var customerId = RequiredId(customer.Id);
        var subscriptions = await client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: cancellationToken);
        var prefix = SubscriptionPrefix(reference);

        return subscriptions.Select(item => item.Subscription ?? throw InvalidProviderResponse())
            .Where(subscription => subscription.Reference?.StartsWith(prefix, StringComparison.Ordinal) == true)
            .Select(subscription => ToDto(OwnedSubscription(subscription, RequiredText(subscription.Reference), customerId)))
            .ToArray();
    }

    private async Task<IReadOnlyList<Product>> ListOfferedProductsAsync(CancellationToken cancellationToken)
    {
        var families = await client.ProductFamilies.ListProductFamilies(
            new ListProductFamiliesRequest(), cancellationToken: cancellationToken);
        var family = families.Select(item => item.ProductFamily ?? throw InvalidProviderResponse())
            .FirstOrDefault(item => item.ArchivedAt is null && item.Handle == settings.ProductFamilyHandle);
        if (family is null)
        {
            throw new BillingFailure(StatusCodes.Status502BadGateway, "The configured subscription catalog is unavailable.");
        }

        var id = RequiredId(family.Id).ToString(CultureInfo.InvariantCulture);
        var products = new List<Product>();
        for (int page = 1; page <= MaxPages; page++)
        {
            var result = await client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = id,
                    Page = page,
                    PerPage = PageSize,
                    IncludeArchived = false
                }, cancellationToken: cancellationToken);
            products.AddRange(result.Select(item => item.Product).Where(IsOffered));
            if (result.Count < PageSize)
            {
                return products;
            }
        }

        throw new BillingFailure(StatusCodes.Status502BadGateway, "The subscription catalog could not be read completely.");
    }

    private static bool IsOffered(Product product) =>
        product.ArchivedAt is null && product.RequireCreditCard != true &&
        product.RequireBillingAddress != true && product.RequireShippingAddress != true &&
        !string.IsNullOrWhiteSpace(product.Handle) && !string.IsNullOrWhiteSpace(product.Name) &&
        product.PriceInCents is >= 0 && product.Interval is > 0 && product.IntervalUnit is not null;

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: cancellationToken);
            return OwnedCustomer(response.Customer, reference);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> CreateCustomerAsync(ApplicationUser user, string reference, CancellationToken cancellationToken)
    {
        var email = user.Email!;
        var response = await client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = email.Split('@', 2)[0],
                    LastName = "Shopper",
                    Email = email,
                    Reference = reference
                }
            }
        }, WriteOptions, cancellationToken);
        return OwnedCustomer(response.Customer, reference);
    }

    private async Task<Subscription?> FindSubscriptionAsync(
        string reference, int customerId, CancellationToken cancellationToken)
    {
        try
        {
            var response = await client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: cancellationToken);
            return OwnedSubscription(response.Subscription, reference, customerId);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Subscription> CreateSubscriptionAsync(
        string handle, int customerId, string reference, CancellationToken cancellationToken)
    {
        var response = await client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = handle,
                    CustomerId = customerId,
                    Reference = reference,
                    PaymentCollectionMethod = CollectionMethod.Remittance
                }
            }
        }, WriteOptions, cancellationToken);
        return OwnedSubscription(response.Subscription, reference, customerId);
    }

    private async Task<(T Value, bool Created)> EnsureWriteAsync<T>(
        string reference, Func<string, CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> create, Func<T, int> providerId, CancellationToken cancellationToken)
        where T : class
    {
        var site = string.IsNullOrEmpty(settings.BaseUrl) ? settings.Subdomain.ToLowerInvariant() : settings.BaseUrl.TrimEnd('/');
        var key = Digest($"{site}\n{reference}");
        var existing = await find(reference, cancellationToken);
        if (existing is not null)
        {
            await claims.RecordExistingAsync(key, providerId(existing), cancellationToken);
            return (existing, false);
        }

        var claim = await claims.TryAddAsync(key, cancellationToken);
        if (claim is null)
        {
            existing = await find(reference, cancellationToken);
            if (existing is null)
            {
                throw Pending();
            }

            await claims.RecordExistingAsync(key, providerId(existing), cancellationToken);
            return (existing, false);
        }

        T value;
        try
        {
            value = await create(cancellationToken);
        }
        catch (Exception ex) when (ex is SdkException or BillingFailure)
        {
            var status = (ex as ApiException)?.StatusCode;
            logger.LogWarning("Maxio {ResourceType} creation requires reconciliation. Status {Status}. Provider request {ProviderRequestId}.",
                typeof(T).Name, status, ProviderRequestId(ex));
            try
            {
                existing = await find(reference, cancellationToken);
            }
            catch (Exception lookupError) when (lookupError is SdkException or BillingFailure)
            {
                logger.LogWarning("Maxio {ResourceType} reconciliation failed. Status {Status}. Provider request {ProviderRequestId}.",
                    typeof(T).Name, (lookupError as ApiException)?.StatusCode, ProviderRequestId(lookupError));
                throw Pending();
            }

            if (existing is not null)
            {
                await claims.CompleteAsync(claim, providerId(existing), cancellationToken);
                return (existing, false);
            }

            if (ex is AuthSchemeException ||
                status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity or HttpStatusCode.TooManyRequests)
            {
                await claims.ReleaseAsync(claim, cancellationToken);
                throw;
            }

            throw Pending();
        }

        await claims.CompleteAsync(claim, providerId(value), cancellationToken);
        return (value, true);
    }

    internal static string? ProviderRequestId(Exception exception) =>
        exception is ApiException api && api.Headers.TryGetValues("X-Request-Id", out var ids)
            ? ids.FirstOrDefault()
            : null;

    private static Customer OwnedCustomer(Customer customer, string reference) =>
        customer.Id is > 0 && customer.Reference == reference ? customer : throw InvalidProviderResponse();

    private static Subscription OwnedSubscription(Subscription? subscription, string reference, int customerId) =>
        subscription is { Id: > 0 } && subscription.Reference == reference && subscription.Customer?.Id == customerId
            ? subscription
            : throw InvalidProviderResponse();

    private static SubscriptionDto ToDto(Subscription subscription) =>
        new(RequiredId(subscription.Id), subscription.Product?.Handle, subscription.Product?.Name,
            subscription.ProductPriceInCents, subscription.Currency,
            RequiredText(subscription.State?.Value), subscription.NextAssessmentAt);

    private static string CustomerReference(string userId) => $"eshop-{Digest(userId)[..32]}";
    private static string SubscriptionPrefix(string customerReference) => customerReference + "-";

    private static string Digest(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string RequiredText(string? value) =>
        string.IsNullOrWhiteSpace(value) ? throw InvalidProviderResponse() : value;

    private static int RequiredId(int? value) => value is > 0 ? value.Value : throw InvalidProviderResponse();

    private static BillingFailure InvalidProviderResponse() =>
        new(StatusCodes.Status502BadGateway, "The billing service returned an incomplete response.");

    private static BillingFailure Pending() =>
        new(StatusCodes.Status409Conflict, "The billing request is still being confirmed. Check your subscriptions or retry the same plan.");
}
