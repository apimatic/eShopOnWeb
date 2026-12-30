using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class BillingService(
    MaxioAdvancedBillingClient client,
    MaxioSettings settings,
    BillingWriteClaims claims,
    IHostEnvironment environment,
    ILogger<BillingService> logger)
{
    private static readonly RequestOptions CreateOptions = new() { MaxRetries = 0 };

    public async Task<SubscriptionPlansResponse> ListPlansAsync(CancellationToken cancellationToken)
    {
        var site = await ReadSiteAsync(cancellationToken);
        var plans = await ListPlansAsync(site.Currency!, cancellationToken);
        return new SubscriptionPlansResponse(plans);
    }

    public async Task<SubscriptionDetails> SubscribeAsync(
        ApplicationUser user, string planHandle, CancellationToken cancellationToken)
    {
        var site = await ReadSiteAsync(cancellationToken);
        if (environment.IsDevelopment() && site.Test != true)
        {
            throw new BillingException(StatusCodes.Status503ServiceUnavailable, "Development enrollment requires a Maxio test site.");
        }

        var plans = await ListPlansAsync(site.Currency!, cancellationToken);
        var plan = plans.FirstOrDefault(plan => plan.Handle == planHandle)
            ?? throw new BillingException(StatusCodes.Status400BadRequest, "Choose a plan from the available subscription plans.");

        var customerReference = CustomerReference(user);
        var customer = await RunCreateAsync(
            site.Id!.Value,
            customerReference,
            ct => FindCustomerAsync(customerReference, ct),
            ct => CreateCustomerAsync(user, customerReference, ct),
            customer => customer.Id!.Value,
            cancellationToken);

        var subscriptionReference = "eshop-s-" + Hash(JsonSerializer.Serialize(new[] { customerReference, plan.Handle }));
        var subscription = await RunCreateAsync(
            site.Id.Value,
            subscriptionReference,
            ct => FindSubscriptionAsync(subscriptionReference, customer, ct),
            ct => CreateSubscriptionAsync(plan.Handle, customer, subscriptionReference, site, ct),
            subscription => subscription.Id!.Value,
            cancellationToken);

        // Maxio may accept the write before it assigns the initial billing period.
        for (var attempt = 0; attempt < 4 &&
             (subscription.State == SubscriptionState.Pending || subscription.State == SubscriptionState.Assessing); attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(350), cancellationToken);
            subscription = await FindSubscriptionAsync(subscriptionReference, customer, cancellationToken) ?? subscription;
        }

        return ToDetails(subscription);
    }

    public async Task<MySubscriptionsResponse> ListSubscriptionsAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(CustomerReference(user), cancellationToken);
        if (customer is null)
        {
            return new MySubscriptionsResponse([]);
        }

        var subscriptions = await client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customer.Id!.Value },
            cancellationToken: cancellationToken);

        return new MySubscriptionsResponse(subscriptions.Select(response =>
            ToDetails(VerifySubscription(response.Subscription, customer.Id.Value))).ToArray());
    }

    private async Task<Site> ReadSiteAsync(CancellationToken cancellationToken)
    {
        var site = (await client.Sites.ReadSite(cancellationToken: cancellationToken)).Site;
        if (site is not { Id: > 0 } || string.IsNullOrWhiteSpace(site.Currency))
        {
            throw InvalidProviderResponse();
        }

        return site;
    }

    private async Task<List<SubscriptionPlan>> ListPlansAsync(string currency, CancellationToken cancellationToken)
    {
        const int pageSize = 200;
        const int maxPages = 10;
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; page <= maxPages; page++)
        {
            var products = await client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = $"handle:{settings.ProductFamilyHandle}",
                    Page = page,
                    PerPage = pageSize,
                    IncludeArchived = false
                },
                cancellationToken: cancellationToken);

            foreach (var response in products)
            {
                if (response.Product is
                    {
                        ArchivedAt: null, RequireCreditCard: not true, Handle: { Length: > 0 and <= 255 } handle,
                        Name: { Length: > 0 } name, PriceInCents: >= 0 and var price,
                        Interval: > 0 and var interval, IntervalUnit: { } unit
                    })
                {
                    plans.Add(new SubscriptionPlan(handle, name, response.Product.Description, price, currency, interval, unit.Value));
                }
            }

            if (products.Count < pageSize)
            {
                return plans;
            }
        }

        throw new BillingException(StatusCodes.Status502BadGateway, "The Maxio product catalog exceeded the supported page limit.");
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: cancellationToken);
            return VerifyCustomer(response.Customer, reference);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> CreateCustomerAsync(ApplicationUser user, string reference, CancellationToken cancellationToken)
    {
        // Identity stores email and username, while Maxio's customer request requires both name fields.
        var response = await client.Customers.CreateCustomer(
            new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = "eShopOnWeb",
                        LastName = "Shopper",
                        Email = user.Email!,
                        Reference = reference
                    }
                }
            },
            CreateOptions, cancellationToken);
        return VerifyCustomer(response.Customer, reference);
    }

    private async Task<Subscription?> FindSubscriptionAsync(
        string reference, Customer customer, CancellationToken cancellationToken)
    {
        try
        {
            var response = await client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: cancellationToken);
            return VerifySubscription(response.Subscription, customer.Id!.Value, reference);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Subscription> CreateSubscriptionAsync(
        string planHandle, Customer customer, string reference, Site site, CancellationToken cancellationToken)
    {
        var response = await client.Subscriptions.CreateSubscription(
            new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = planHandle,
                        CustomerId = customer.Id,
                        Reference = reference,
                        // Invoice collection supports a signup without a payment profile.
                        PaymentCollectionMethod = site.RelationshipInvoicingEnabled == true
                            ? CollectionMethod.Remittance
                            : CollectionMethod.Invoice
                    }
                }
            },
            CreateOptions, cancellationToken);
        return VerifySubscription(response.Subscription, customer.Id!.Value, reference);
    }

    private async Task<T> RunCreateAsync<T>(
        int siteId,
        string reference,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> create,
        Func<T, int> getId,
        CancellationToken cancellationToken) where T : class
    {
        var claimId = siteId.ToString(CultureInfo.InvariantCulture) + ":" + reference;
        var existing = await find(cancellationToken);
        if (existing is not null)
        {
            await claims.ReconcileAsync(claimId, getId(existing), cancellationToken);
            return existing;
        }

        var claim = await claims.TryAcquireAsync(claimId, cancellationToken);
        if (claim is null)
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken);
                existing = await find(cancellationToken);
                if (existing is not null)
                {
                    return existing;
                }
            }

            throw new BillingException(StatusCodes.Status409Conflict,
                "Enrollment is awaiting confirmation. Retry the same plan to check its status.");
        }

        T resource;
        try
        {
            resource = await create(cancellationToken);
        }
        catch (Exception ex) when (ex is SdkException or BillingException)
        {
            logger.LogWarning("Maxio write needs reconciliation. Failure type {FailureType}, upstream status {UpstreamStatus}.",
                ex.GetType().Name, (ex as ApiException)?.StatusCode);
            var recovered = await find(cancellationToken);
            if (recovered is not null)
            {
                await claims.CompleteAsync(claim, getId(recovered), cancellationToken);
                return recovered;
            }

            if (ex is ApiException refused and not ResponseDeserializationException &&
                refused.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized
                    or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity)
            {
                await claims.ReleaseAsync(claim, cancellationToken);
                throw;
            }

            // A missing lookup immediately after a failed write does not establish that it was rejected.
            throw new BillingException(StatusCodes.Status503ServiceUnavailable,
                "Maxio has yet to confirm enrollment. Retry the same plan to check its status.");
        }

        await claims.CompleteAsync(claim, getId(resource), cancellationToken);
        return resource;
    }

    private static string CustomerReference(ApplicationUser user) => "eshop-c-" + Hash(user.Id);

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static Customer VerifyCustomer(Customer? customer, string reference)
    {
        return customer is { Id: > 0 } && customer.Reference == reference
            ? customer
            : throw InvalidProviderResponse();
    }

    private static Subscription VerifySubscription(Subscription? subscription, int customerId, string? reference = null)
    {
        return subscription is { Id: > 0 } && subscription.Customer?.Id == customerId &&
               (reference is null || subscription.Reference == reference)
            ? subscription
            : throw InvalidProviderResponse();
    }

    private static SubscriptionDetails ToDetails(Subscription subscription) => new(
        subscription.Id!.Value,
        subscription.Product?.Handle,
        subscription.Product?.Name,
        subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
        subscription.Currency,
        subscription.State?.Value,
        subscription.NextAssessmentAt);

    private static BillingException InvalidProviderResponse() =>
        new(StatusCodes.Status502BadGateway, "Maxio returned incomplete or inconsistent billing information.");
}

internal sealed class BillingException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}
