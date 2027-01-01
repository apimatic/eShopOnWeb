using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class SubscriptionService(MaxioClient maxio)
{
    // Serialize overlapping signups for a shopper within this process. Maxio's uniqueness
    // token protects the same operation across processes and after a lost response.
    private static readonly SemaphoreSlim[] SignupLocks = Enumerable.Range(0, 64)
        .Select(_ => new SemaphoreSlim(1, 1))
        .ToArray();

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await maxio.ListProductsAsync(cancellationToken);
        var site = await maxio.GetSiteAsync(cancellationToken);
        return products.Where(CanEnroll).Select(product => new SubscriptionPlan(
            product.Handle!, product.Name, product.Description, product.PriceInCents, site.Currency,
            product.Interval, product.IntervalUnit)).ToArray();
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> ListForUserAsync(string userId, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(userId);
        var customer = await maxio.FindCustomerAsync(reference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        var subscriptions = await maxio.ListSubscriptionsAsync(ValidateCustomer(customer, reference).Id, cancellationToken);
        return subscriptions.Select(item => ToDetails(item.Subscription)).ToArray();
    }

    public async Task<SignupResult?> SubscribeAsync(ApplicationUser user, string planHandle, CancellationToken cancellationToken)
    {
        var customerReference = CustomerReference(user.Id);
        var reference = SubscriptionReference(user.Id, maxio.ProductFamilyHandle, planHandle);
        var signupLock = SignupLocks[(user.Id.GetHashCode(StringComparison.Ordinal) & int.MaxValue) % SignupLocks.Length];
        await signupLock.WaitAsync(cancellationToken);
        try
        {
            var existing = await maxio.FindSubscriptionAsync(reference, cancellationToken);
            if (existing is not null)
            {
                return new SignupResult(ToDetails(existing, customerReference), false);
            }

            var products = await maxio.ListProductsAsync(cancellationToken);
            if (!products.Any(product => CanEnroll(product) && product.Handle == planHandle))
            {
                return null;
            }

            var site = await maxio.GetSiteAsync(cancellationToken);
            var customer = await EnsureCustomerAsync(customerReference, user.Email!, cancellationToken);
            MaxioSubscription created;
            try
            {
                created = await maxio.CreateSubscriptionAsync(reference, customer.Id, planHandle, site, cancellationToken);
            }
            catch (MaxioException error) when (error.MightHaveCommitted)
            {
                existing = await maxio.FindSubscriptionAsync(reference, cancellationToken);
                if (existing is null)
                {
                    throw;
                }

                return new SignupResult(ToDetails(existing, customerReference), false);
            }

            if (created.Id <= 0)
            {
                throw new MaxioException(HttpStatusCode.BadGateway);
            }

            var subscription = await maxio.GetSubscriptionAsync(created.Id, cancellationToken);
            return new SignupResult(ToDetails(subscription, customerReference), true);
        }
        finally
        {
            signupLock.Release();
        }
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(string reference, string email, CancellationToken cancellationToken)
    {
        var customer = await maxio.FindCustomerAsync(reference, cancellationToken);
        if (customer is not null)
        {
            return ValidateCustomer(customer, reference);
        }

        try
        {
            customer = await maxio.CreateCustomerAsync(reference, email, cancellationToken);
        }
        catch (MaxioException error) when (error.MightHaveCommitted || error.Status == HttpStatusCode.UnprocessableEntity)
        {
            // A competing request may have created the same unique customer reference.
            customer = await maxio.FindCustomerAsync(reference, cancellationToken);
            if (customer is null)
            {
                throw;
            }
        }

        return ValidateCustomer(customer, reference);
    }

    private static MaxioCustomer ValidateCustomer(MaxioCustomer customer, string reference) =>
        customer.Id > 0 && customer.Reference == reference ? customer : throw new MaxioException(HttpStatusCode.BadGateway);

    private static bool CanEnroll(MaxioProduct product) =>
        product.ArchivedAt is null && !product.RequireCreditCard && !product.RequireShippingAddress &&
        !string.IsNullOrWhiteSpace(product.Handle);

    private static string CustomerReference(string userId) => $"eshop-user-{userId}";

    private static string SubscriptionReference(string userId, string familyHandle, string planHandle)
    {
        // Encode the tuple before hashing so handles containing separators remain distinct.
        var key = JsonSerializer.Serialize(new[] { userId, familyHandle, planHandle });
        return $"eshop-sub-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))}";
    }

    private static SubscriptionDetails ToDetails(MaxioSubscription subscription, string? customerReference = null)
    {
        if (subscription.Id <= 0 || string.IsNullOrEmpty(subscription.State) ||
            (customerReference is not null && subscription.Customer?.Reference != customerReference))
        {
            throw new MaxioException(HttpStatusCode.BadGateway);
        }

        return new SubscriptionDetails(subscription.Id, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.ProductPriceInCents, subscription.Currency, subscription.State, subscription.NextAssessmentAt);
    }
}

internal sealed record SubscriptionPlan(
    string Handle, string Name, string? Description, long PriceInCents, string Currency, int Interval, string IntervalUnit);

internal sealed record SubscriptionDetails(
    long Id, string? PlanHandle, string? PlanName, long? PriceInCents, string Currency, string State,
    DateTimeOffset? NextBillingDate);

internal sealed record SignupResult(SubscriptionDetails Subscription, bool Created);
