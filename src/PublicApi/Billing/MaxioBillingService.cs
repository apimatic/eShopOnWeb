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
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class MaxioBillingService(
    AppIdentityDbContext db,
    UserManager<ApplicationUser> userManager,
    ILogger<MaxioBillingService> logger,
    MaxioAdvancedBillingClient? client = null,
    MaxioBillingSite? site = null)
{
    private const int PageSize = 200;
    private const int MaxPages = 10;
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };
    private readonly MaxioBillingWriteClaims _claims = new(db);

    private MaxioAdvancedBillingClient Client => client ??
        throw new BillingException(StatusCodes.Status503ServiceUnavailable, "Subscription billing is unavailable.");

    public async Task<ApplicationUser> GetAccountAsync(ClaimsPrincipal principal) =>
        await userManager.GetUserAsync(principal)
            ?? throw new BillingException(StatusCodes.Status401Unauthorized, "Sign in again to access subscription billing.");

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var api = Client;
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var products = await api.ProductFamilies.ListProductsForProductFamily(new()
            {
                ProductFamilyId = $"handle:{site!.ProductFamilyHandle}",
                Page = page,
                PerPage = PageSize,
                IncludeArchived = false
            }, cancellationToken: cancellationToken);

            foreach (var entry in products)
            {
                if (entry.Product is { ArchivedAt: null, RequireCreditCard: not true } product
                    && product.Handle is { Length: > 0 } handle
                    && product.Name is { Length: > 0 } name
                    && product.PriceInCents is >= 0 and var price
                    && product.Interval is > 0 and var interval
                    && product.IntervalUnit is { } unit)
                {
                    plans.Add(new SubscriptionPlan(handle, name, price, interval, unit.Value));
                }
            }

            if (products.Count < PageSize)
            {
                return plans;
            }
        }

        throw new BillingException(StatusCodes.Status502BadGateway, "The billing provider returned too many plans.");
    }

    public async Task<(SubscriptionDetails Subscription, bool Created)> SubscribeAsync(
        ApplicationUser user, string planHandle, CancellationToken cancellationToken)
    {
        var plans = await ListPlansAsync(cancellationToken);
        var plan = plans.SingleOrDefault(plan => string.Equals(plan.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            throw new BillingException(StatusCodes.Status404NotFound, "That subscription plan is unavailable.");
        }

        var customerReference = CustomerReference(user.Id);
        var (customer, _) = await WriteOnceAsync(customerReference,
            ct => FindCustomerAsync(customerReference, ct),
            ct => CreateCustomerAsync(user, customerReference, ct),
            value => value.Id!.Value, cancellationToken);

        var customerId = customer.Id!.Value;
        var reference = $"eshop-subscription-{Digest($"{customerReference}/{plan.Handle}")[..32]}";
        var (subscription, created) = await WriteOnceAsync(reference,
            ct => FindSubscriptionAsync(reference, customerId, ct),
            ct => CreateSubscriptionAsync(reference, customerId, plan.Handle, ct),
            value => value.Id!.Value, cancellationToken);
        return (ToDetails(subscription), created);
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(
        string userId, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(CustomerReference(userId), cancellationToken);
        if (customer is null)
        {
            return [];
        }

        var customerId = customer.Id!.Value;
        var subscriptions = await Client.Customers.ListCustomerSubscriptions(new()
        {
            CustomerId = customerId
        }, cancellationToken: cancellationToken);

        return subscriptions.Select(entry => ToDetails(RequireSubscription(entry.Subscription, customerId)))
            .ToArray();
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await Client.Customers.ReadCustomerByReference(new()
            {
                Reference = reference
            }, cancellationToken: cancellationToken);
            return RequireCustomer(response.Customer, reference);
        }
        catch (ApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> CreateCustomerAsync(
        ApplicationUser user, string reference, CancellationToken cancellationToken)
    {
        var response = await Client.Customers.CreateCustomer(new()
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = "eShop",
                    LastName = "Shopper",
                    Email = user.Email!,
                    Reference = reference
                }
            }
        }, WriteOptions, cancellationToken);
        return RequireCustomer(response.Customer, reference);
    }

    private async Task<Subscription?> FindSubscriptionAsync(
        string reference, int customerId, CancellationToken cancellationToken)
    {
        try
        {
            var response = await Client.Subscriptions.FindSubscription(new()
            {
                Reference = reference
            }, cancellationToken: cancellationToken);
            return RequireSubscription(response.Subscription, customerId, reference);
        }
        catch (ApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Subscription> CreateSubscriptionAsync(
        string reference, int customerId, string productHandle, CancellationToken cancellationToken)
    {
        var response = await Client.Subscriptions.CreateSubscription(new()
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    CustomerId = customerId,
                    ProductHandle = productHandle,
                    PaymentCollectionMethod = CollectionMethod.Remittance,
                    Reference = reference
                }
            }
        }, WriteOptions, cancellationToken);
        return RequireSubscription(response.Subscription, customerId, reference);
    }

    private async Task<(T Value, bool Created)> WriteOnceAsync<T>(
        string reference,
        Func<CancellationToken, Task<T?>> lookup,
        Func<CancellationToken, Task<T>> create,
        Func<T, int> id,
        CancellationToken cancellationToken) where T : class
    {
        if (await lookup(cancellationToken) is { } existing)
        {
            return (existing, false);
        }

        var claim = await _claims.TryAcquireAsync(Digest($"{site!.ClaimScope}/{reference}"), cancellationToken);
        if (claim is null)
        {
            if (await lookup(cancellationToken) is { } confirmed)
            {
                return (confirmed, false);
            }

            throw PendingWrite();
        }

        T value;
        try
        {
            value = await create(cancellationToken);
        }
        catch (Exception exception) when (exception is SdkException or BillingException)
        {
            BillingEndpointFilter.LogProviderFailure(logger, exception);
            if (await lookup(cancellationToken) is { } recovered)
            {
                await _claims.CompleteAsync(claim, id(recovered), cancellationToken);
                return (recovered, false);
            }

            // Release claims only for explicit provider rejections. A timeout or bad
            // success response leaves the write claimed for later reconciliation.
            if (exception is ApiException
                {
                    StatusCode: HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized
                        or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity
                } rejection)
            {
                await _claims.ReleaseAsync(claim, cancellationToken);
                if (rejection.StatusCode == HttpStatusCode.UnprocessableEntity)
                {
                    throw new BillingException(StatusCodes.Status422UnprocessableEntity,
                        "The billing provider could not accept this enrollment.");
                }

                throw;
            }

            throw PendingWrite();
        }

        await _claims.CompleteAsync(claim, id(value), cancellationToken);
        return (value, true);
    }

    private static Customer RequireCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference
            ? customer
            : throw InvalidProviderResponse();

    private static Subscription RequireSubscription(Subscription? subscription, int customerId, string? reference = null) =>
        subscription is { Id: > 0 } && subscription.Customer?.Id == customerId
            && (reference is null || subscription.Reference == reference)
            ? subscription
            : throw InvalidProviderResponse();

    private static SubscriptionDetails ToDetails(Subscription subscription) => new(
        subscription.Id!.Value,
        subscription.Product?.Handle,
        subscription.Product?.Name,
        subscription.ProductPriceInCents,
        subscription.Currency,
        subscription.State?.Value,
        subscription.NextAssessmentAt);

    private static BillingException InvalidProviderResponse() =>
        new(StatusCodes.Status502BadGateway, "The billing provider returned an unexpected response.");

    private static BillingException PendingWrite() =>
        new(StatusCodes.Status503ServiceUnavailable, "Enrollment is pending confirmation from the billing provider.");

    private static string CustomerReference(string userId) => $"eshop-customer-{Digest(userId)[..32]}";

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
