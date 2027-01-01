using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class SubscriptionService
{
    private readonly MaxioClient _maxio;

    public SubscriptionService(MaxioClient maxio) => _maxio = maxio;

    public async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await _maxio.ListProductsAsync(cancellationToken);
        var site = await _maxio.GetSiteAsync(cancellationToken);
        return products.Where(CanEnroll)
            .Select(product => new SubscriptionPlanDto(product.Handle!, product.Name, product.Description,
                product.PriceInCents, site.Currency, product.Interval, product.IntervalUnit))
            .ToArray();
    }

    public async Task<(SubscriptionDto Subscription, bool Created)?> SubscribeAsync(ApplicationUser user,
        SubscribeRequest request, CancellationToken cancellationToken)
    {
        var handle = request.ProductHandle.Trim();
        var customerReference = CustomerReference(user.Id);
        var subscriptionReference = Reference("subscription", $"{user.Id}\n{handle}");
        var existing = await _maxio.FindSubscriptionAsync(subscriptionReference, cancellationToken);
        if (existing is not null)
        {
            var existingSite = await _maxio.GetSiteAsync(cancellationToken);
            return (ToSubscription(existing, customerReference, existingSite.Currency), false);
        }

        var products = await _maxio.ListProductsAsync(cancellationToken);
        if (!products.Any(product => CanEnroll(product) && StringComparer.Ordinal.Equals(product.Handle, handle)))
        {
            return null;
        }

        var site = await _maxio.GetSiteAsync(cancellationToken);
        var customer = await EnsureCustomerAsync(user, customerReference, request, cancellationToken);
        var paymentCollectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
        try
        {
            var subscription = await _maxio.CreateSubscriptionAsync(customer.Id, handle, subscriptionReference,
                Reference("enroll", subscriptionReference), paymentCollectionMethod, cancellationToken);
            return (ToSubscription(subscription, customerReference, site.Currency), true);
        }
        catch (MaxioException exception) when (exception.UpstreamStatus == HttpStatusCode.Conflict)
        {
            // A duplicate response confirms receipt of the first request. Read its result before reporting success.
            var subscription = await WaitForReferenceAsync(
                ct => _maxio.FindSubscriptionAsync(subscriptionReference, ct), cancellationToken);
            if (subscription is null)
            {
                throw;
            }

            return (ToSubscription(subscription, customerReference, site.Currency), false);
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(userId);
        var customer = await _maxio.FindCustomerAsync(reference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        VerifyCustomer(customer, reference);
        var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        if (subscriptions.Length == 0)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var site = await _maxio.GetSiteAsync(cancellationToken);
        return subscriptions.Select(item => item?.Subscription ?? throw MaxioException.InvalidResponse())
            .Where(subscription => subscription.Product is not null)
            .Select(subscription => ToSubscription(subscription, reference, site.Currency))
            .OrderByDescending(subscription => subscription.Id)
            .ToArray();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(ApplicationUser user, string reference, SubscribeRequest request,
        CancellationToken cancellationToken)
    {
        var customer = await _maxio.FindCustomerAsync(reference, cancellationToken);
        if (customer is null)
        {
            if (string.IsNullOrWhiteSpace(user.Email))
            {
                throw new MaxioException(StatusCodes.Status422UnprocessableEntity, "Add an email address to your account to subscribe.");
            }

            // The reference app stores a username and email, with no structured account name.
            var firstName = string.IsNullOrWhiteSpace(request.FirstName) ? user.UserName ?? user.Email : request.FirstName.Trim();
            var lastName = string.IsNullOrWhiteSpace(request.LastName) ? "eShopOnWeb" : request.LastName.Trim();
            try
            {
                customer = await _maxio.CreateCustomerAsync(reference, user.Email, firstName, lastName,
                    Reference("create-customer", reference), cancellationToken);
            }
            catch (MaxioException exception) when (exception.UpstreamStatus is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
            {
                // Maxio enforces unique customer references, including across concurrent requests.
                customer = await WaitForReferenceAsync(ct => _maxio.FindCustomerAsync(reference, ct), cancellationToken);
                if (customer is null)
                {
                    throw;
                }
            }
        }

        VerifyCustomer(customer, reference);
        return customer;
    }

    private static async Task<T?> WaitForReferenceAsync<T>(Func<CancellationToken, Task<T?>> lookup,
        CancellationToken cancellationToken) where T : class
    {
        var value = await lookup(cancellationToken);
        for (int attempt = 1; value is null && attempt <= 3; attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt), cancellationToken);
            value = await lookup(cancellationToken);
        }

        return value;
    }

    private static bool CanEnroll(MaxioProduct product) =>
        !string.IsNullOrWhiteSpace(product.Handle) && product.ArchivedAt is null && product.RequireCreditCard == false;

    private static string CustomerReference(string userId) => Reference("customer", userId);

    private static string Reference(string purpose, string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"eShopOnWeb\n{purpose}\n{value}")));

    private static void VerifyCustomer(MaxioCustomer? customer, string reference)
    {
        if (customer is null || customer.Id <= 0 || !StringComparer.Ordinal.Equals(customer.Reference, reference))
        {
            throw MaxioException.InvalidResponse();
        }
    }

    private static SubscriptionDto ToSubscription(MaxioSubscription subscription, string customerReference, string currency)
    {
        VerifyCustomer(subscription.Customer, customerReference);
        var product = subscription.Product ?? throw MaxioException.InvalidResponse();
        var price = subscription.ProductPriceInCents ?? throw MaxioException.InvalidResponse();
        return new SubscriptionDto(subscription.Id, product.Handle, product.Name, price, currency,
            subscription.State, subscription.NextAssessmentAt);
    }
}
