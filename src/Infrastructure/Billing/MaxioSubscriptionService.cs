using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed record SubscriptionPlan(string Handle, string Name, string? Description,
    long PriceInCents, string Currency, int Interval, string IntervalUnit);

public sealed record SubscriptionSummary(long Id, string? PlanHandle, string? PlanName,
    long? PriceInCents, string Currency, int? Interval, string? IntervalUnit, string State,
    DateTimeOffset? NextBillingDate);

public sealed record SubscriptionEnrollment(SubscriptionSummary Subscription, bool Created);

public sealed class MaxioSubscriptionService(MaxioClient client)
{
    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();
        await foreach (var product in client.GetProductsAsync(cancellationToken))
        {
            if (IsAvailable(product))
            {
                products.Add(product);
            }
        }

        if (products.Count == 0)
        {
            return Array.Empty<SubscriptionPlan>();
        }

        var currency = await client.GetCurrencyAsync(cancellationToken);
        return products.Select(product => new SubscriptionPlan(product.Handle!, product.Name,
            product.Description, product.PriceInCents, currency, product.Interval, product.IntervalUnit)).ToArray();
    }

    public async Task<SubscriptionEnrollment?> SubscribeAsync(
        string userId, string email, string planHandle, CancellationToken cancellationToken)
    {
        var customerReference = CustomerReference(userId);
        // The same account and plan always use the same reference and Maxio uniqueness token.
        var reference = "eshop-sub-" + Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes($"{customerReference}\n{planHandle}")));

        var customer = await client.FindCustomerAsync(customerReference, cancellationToken);
        if (customer is not null)
        {
            var existing = await client.FindSubscriptionAsync(customer.Id, reference, cancellationToken);
            if (existing is not null)
            {
                return new SubscriptionEnrollment(
                    await ConfirmEnrollmentAsync(existing, reference, cancellationToken), Created: false);
            }
        }

        if (!await IsAvailableAsync(planHandle, cancellationToken))
        {
            return null;
        }

        if (customer is null)
        {
            (customer, _) = await CreateOrRecoverAsync(
                () => client.CreateCustomerAsync(customerReference, email, cancellationToken),
                () => client.FindCustomerAsync(customerReference, cancellationToken),
                cancellationToken);
        }

        var (subscription, created) = await CreateOrRecoverAsync(
            () => client.CreateSubscriptionAsync(customer.Id, planHandle, reference, cancellationToken),
            () => client.FindSubscriptionAsync(customer.Id, reference, cancellationToken),
            cancellationToken);
        return new SubscriptionEnrollment(
            await ConfirmEnrollmentAsync(subscription, reference, cancellationToken), created);
    }

    public async Task<IReadOnlyList<SubscriptionSummary>> ListSubscriptionsAsync(
        string userId, CancellationToken cancellationToken)
    {
        var customer = await client.FindCustomerAsync(CustomerReference(userId), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionSummary>();
        }

        var subscriptions = await client.GetSubscriptionsAsync(customer.Id, cancellationToken);
        return Array.ConvertAll(subscriptions, ToSummary);
    }

    private async Task<bool> IsAvailableAsync(string planHandle, CancellationToken cancellationToken)
    {
        await foreach (var product in client.GetProductsAsync(cancellationToken))
        {
            if (product.Handle == planHandle && IsAvailable(product))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAvailable(MaxioProduct product) =>
        !string.IsNullOrWhiteSpace(product.Handle) && product.ArchivedAt is null && !product.RequireCreditCard;

    private static string CustomerReference(string userId) => $"eshop-user-{userId}";

    private static SubscriptionSummary ToSummary(MaxioSubscription subscription) =>
        new(subscription.Id, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.ProductPriceInCents, subscription.Currency, subscription.Product?.Interval,
            subscription.Product?.IntervalUnit, subscription.State, subscription.NextAssessmentAt);

    private async Task<SubscriptionSummary> ConfirmEnrollmentAsync(
        MaxioSubscription subscription, string reference, CancellationToken cancellationToken)
    {
        if (subscription.State == "pending")
        {
            // A lookup can see the record before Maxio finishes signup and assigns a billing date.
            var customerId = subscription.Customer.Id;
            subscription = await FindAfterWriteAsync(async () =>
            {
                var result = await client.FindSubscriptionAsync(customerId, reference, cancellationToken);
                return result is { State: not "pending" } ? result : null;
            }, cancellationToken) ?? throw new MaxioRequestException(HttpStatusCode.Conflict);
        }

        if (subscription.State == "failed_to_create")
        {
            throw new MaxioRequestException(HttpStatusCode.UnprocessableEntity);
        }

        return ToSummary(subscription);
    }

    private static async Task<(T Value, bool Created)> CreateOrRecoverAsync<T>(
        Func<Task<T>> create, Func<Task<T?>> find, CancellationToken cancellationToken) where T : class
    {
        try
        {
            return (await create(), true);
        }
        catch (MaxioRequestException exception) when (exception.IsTransient ||
            exception.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
        {
            var existing = await FindAfterWriteAsync(find, cancellationToken);
            if (existing is not null)
            {
                return (existing, false);
            }

            throw;
        }
    }

    private static async Task<T?> FindAfterWriteAsync<T>(Func<Task<T?>> find, CancellationToken cancellationToken)
        where T : class
    {
        // A competing request or a timed-out write can still be finishing at Maxio.
        foreach (var delay in new[] { 0, 200, 400, 800, 1600 })
        {
            if (delay > 0)
            {
                await Task.Delay(delay, cancellationToken);
            }

            var existing = await find();
            if (existing is not null)
            {
                return existing;
            }
        }

        return null;
    }
}
