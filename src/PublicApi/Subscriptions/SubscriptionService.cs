using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionService
{
    private readonly MaxioClient _maxio;
    private readonly MaxioOptions _options;

    public SubscriptionService(MaxioClient maxio, IOptions<MaxioOptions> options)
    {
        _maxio = maxio;
        _options = options.Value;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await _maxio.ListProductsAsync(cancellationToken);
        return products
            .Where(product => product.ArchivedAt is null && product.RequireCreditCard is not true)
            .Select(product => new SubscriptionPlan(
                product.Handle ?? throw MaxioException.InvalidResponse(),
                product.Name ?? throw MaxioException.InvalidResponse(),
                product.Description,
                product.PriceInCents ?? throw MaxioException.InvalidResponse(),
                product.Interval ?? throw MaxioException.InvalidResponse(),
                product.IntervalUnit ?? throw MaxioException.InvalidResponse()))
            .ToArray();
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customerReference = CustomerReference(userId);
        var customer = await _maxio.FindCustomerAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        var results = await _maxio.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return results.Select(result => ToDetails(result?.Subscription, customerReference)).ToArray();
    }

    public async Task<(SubscriptionDetails Subscription, bool Created)?> SubscribeAsync(
        ApplicationUser user, string productHandle, CancellationToken cancellationToken)
    {
        var customerReference = CustomerReference(user.Id);
        // Use the same site-wide reference on every retry, including after a lost POST response.
        var referenceInput = JsonSerializer.SerializeToUtf8Bytes(new[] { customerReference, _options.ProductFamilyHandle, productHandle });
        var subscriptionReference = $"eshoponweb-subscription-{Convert.ToHexString(SHA256.HashData(referenceInput))}";
        var existing = await _maxio.FindSubscriptionAsync(subscriptionReference, cancellationToken);
        if (existing is not null)
        {
            return (await ConfirmEnrollmentAsync(existing, customerReference, subscriptionReference, cancellationToken), false);
        }

        var plans = await ListPlansAsync(cancellationToken);
        if (!plans.Any(plan => plan.ProductHandle == productHandle))
        {
            return null;
        }

        var customer = await _maxio.FindCustomerAsync(customerReference, cancellationToken)
            ?? await CreateCustomerAsync(user, customerReference, cancellationToken);
        MaxioSubscription subscription;
        var created = true;
        try
        {
            subscription = await _maxio.CreateSubscriptionAsync(customer.Id, productHandle, subscriptionReference, cancellationToken);
        }
        catch (MaxioException ex) when (ex.UpstreamStatus == HttpStatusCode.UnprocessableEntity)
        {
            subscription = await _maxio.FindSubscriptionAsync(subscriptionReference, cancellationToken)
                ?? throw new MaxioException(StatusCodes.Status422UnprocessableEntity,
                    "The billing provider did not accept enrollment for this plan.", ex.UpstreamStatus);
            created = false;
        }

        return (await ConfirmEnrollmentAsync(subscription, customerReference, subscriptionReference, cancellationToken), created);
    }

    private async Task<SubscriptionDetails> ConfirmEnrollmentAsync(MaxioSubscription subscription, string customerReference,
        string subscriptionReference, CancellationToken cancellationToken)
    {
        // Maxio can expose the reference before signup and its billing schedule are fully recorded.
        var details = ToDetails(subscription, customerReference);
        for (var delay = 200; delay <= 1600 && EnrollmentStillSettling(details); delay *= 2)
        {
            await Task.Delay(delay, cancellationToken);
            var latest = await _maxio.FindSubscriptionAsync(subscriptionReference, cancellationToken);
            if (latest is not null)
            {
                details = ToDetails(latest, customerReference);
            }
        }

        return details;
    }

    private static bool EnrollmentStillSettling(SubscriptionDetails details) =>
        details.State == "pending" || (details.State is "active" or "trialing" && details.NextBillingDate is null);

    private async Task<MaxioCustomer> CreateCustomerAsync(ApplicationUser user, string reference, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new MaxioException(StatusCodes.Status422UnprocessableEntity, "The account needs an email address before subscribing.");
        }

        try
        {
            return await _maxio.CreateCustomerAsync(reference, user.Email, cancellationToken);
        }
        catch (MaxioException ex) when (ex.UpstreamStatus == HttpStatusCode.UnprocessableEntity)
        {
            var existing = await _maxio.FindCustomerAsync(reference, cancellationToken);
            if (existing is not null)
            {
                return existing;
            }

            throw;
        }
    }

    private static string CustomerReference(string userId) => $"eshoponweb-user-{userId}";

    private static SubscriptionDetails ToDetails(MaxioSubscription? subscription, string customerReference)
    {
        if (subscription is not { Id: > 0, State: not null } || subscription.Customer?.Reference != customerReference)
        {
            throw MaxioException.InvalidResponse();
        }

        var nextBillingDate = subscription.NextAssessmentAt;
        if (nextBillingDate is null && subscription.State is "active" or "trialing")
        {
            nextBillingDate = subscription.CurrentPeriodEndsAt;
        }

        return new SubscriptionDetails(subscription.Id, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.ProductPriceInCents, subscription.Currency, subscription.State, nextBillingDate);
    }
}
