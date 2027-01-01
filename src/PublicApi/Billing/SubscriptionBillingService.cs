using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class SubscriptionBillingService
{
    private readonly MaxioClient _maxio;

    internal SubscriptionBillingService(MaxioClient maxio) => _maxio = maxio;

    internal async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await _maxio.ListProductsAsync(cancellationToken);
        var available = products.Where(IsAvailable).ToArray();
        if (available.Length == 0)
        {
            return Array.Empty<SubscriptionPlanDto>();
        }

        var site = await _maxio.ReadSiteAsync(cancellationToken);
        return available.Select(product => new SubscriptionPlanDto(product.Handle!, product.Name, product.Description,
            product.PriceInCents, site.Currency, product.Interval, product.IntervalUnit)).ToArray();
    }

    internal async Task<(SubscriptionDto Subscription, bool Created)?> SubscribeAsync(ApplicationUser user,
        string planHandle, CancellationToken cancellationToken)
    {
        var customerReference = CustomerReference(user);
        var customer = await FindCustomerAsync(customerReference, cancellationToken);

        // References persist in Maxio. The token protects concurrent writes before a reference can be read.
        var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new[] { customerReference, planHandle })));
        var subscriptionReference = $"eshoponweb:subscription:{fingerprint}";

        if (customer is not null &&
            await _maxio.FindSubscriptionAsync(subscriptionReference, cancellationToken) is { } existing)
        {
            return (ConfirmEnrollment(existing, customer.Id), false);
        }

        var products = await _maxio.ListProductsAsync(cancellationToken);
        if (!products.Any(product => IsAvailable(product) && string.Equals(product.Handle, planHandle, StringComparison.Ordinal)))
        {
            return null;
        }

        var site = await _maxio.ReadSiteAsync(cancellationToken);
        var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
        customer ??= await CreateCustomerAsync(user, customerReference, cancellationToken);
        MaxioSubscription subscription;
        try
        {
            subscription = await _maxio.CreateSubscriptionAsync(customer.Id, planHandle, subscriptionReference,
                fingerprint, collectionMethod, cancellationToken);
        }
        catch (MaxioException ex) when (ex.Status is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
        {
            if (await _maxio.FindSubscriptionAsync(subscriptionReference, cancellationToken) is { } completed)
            {
                return (ConfirmEnrollment(completed, customer.Id), false);
            }

            throw;
        }

        return (ConfirmEnrollment(subscription, customer.Id), true);
    }

    internal async Task<IReadOnlyList<SubscriptionDto>> ListSubscriptionsAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(CustomerReference(user), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _maxio.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.Select(item => ToDto(item?.Subscription, customer.Id)).ToArray();
    }

    private async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var customer = await _maxio.FindCustomerAsync(reference, cancellationToken);
        return customer is null ? null : VerifyCustomer(customer, reference);
    }

    private async Task<MaxioCustomer> CreateCustomerAsync(ApplicationUser user, string reference, CancellationToken cancellationToken)
    {
        var email = user.Email;
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new MaxioException(HttpStatusCode.UnprocessableEntity, "Add an email address to your account to subscribe.");
        }

        // Identity has no name fields. Use the account name for Maxio's required customer name.
        var firstName = (user.UserName ?? email).Split('@', 2)[0];
        if (string.IsNullOrWhiteSpace(firstName))
        {
            firstName = "eShopOnWeb";
        }

        try
        {
            var customer = await _maxio.CreateCustomerAsync(reference, firstName, "Customer", email, cancellationToken);
            return VerifyCustomer(customer, reference);
        }
        catch (MaxioException ex) when (ex.UpstreamStatus == HttpStatusCode.UnprocessableEntity)
        {
            // A simultaneous request can win the create. Maxio enforces unique customer references.
            if (await FindCustomerAsync(reference, cancellationToken) is { } existing)
            {
                return existing;
            }

            throw;
        }
    }

    private static string CustomerReference(ApplicationUser user) => $"eshoponweb:user:{user.Id}";

    private static MaxioCustomer VerifyCustomer(MaxioCustomer customer, string reference) =>
        customer.Id > 0 && string.Equals(customer.Reference, reference, StringComparison.Ordinal)
            ? customer : throw MaxioException.InvalidResponse();

    private static bool IsAvailable(MaxioProduct product) =>
        !string.IsNullOrWhiteSpace(product.Handle) && product.ArchivedAt is null &&
        !product.RequireCreditCard && !product.RequireShippingAddress;

    private static SubscriptionDto ConfirmEnrollment(MaxioSubscription subscription, long customerId)
    {
        var result = ToDto(subscription, customerId);
        return result.State switch
        {
            "pending" or "assessing" => throw new MaxioException(HttpStatusCode.Conflict,
                "Maxio is still processing the enrollment. Retry to check its result."),
            "failed_to_create" => throw new MaxioException(HttpStatusCode.UnprocessableEntity,
                "Maxio declined the enrollment request."),
            _ => result
        };
    }

    private static SubscriptionDto ToDto(MaxioSubscription? subscription, long customerId)
    {
        if (subscription is null || subscription.Id <= 0 || subscription.Customer?.Id != customerId ||
            string.IsNullOrWhiteSpace(subscription.State))
        {
            throw MaxioException.InvalidResponse();
        }

        return new SubscriptionDto(subscription.Id, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.ProductPriceInCents, subscription.State, subscription.NextAssessmentAt);
    }
}
