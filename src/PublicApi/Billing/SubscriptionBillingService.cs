using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Hosting;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class SubscriptionBillingService
{
    private readonly MaxioClient _maxio;
    private readonly SubscriptionEnrollmentReservations _reservations;
    private readonly IHostEnvironment _environment;

    public SubscriptionBillingService(MaxioClient maxio, SubscriptionEnrollmentReservations reservations, IHostEnvironment environment)
    {
        _maxio = maxio;
        _reservations = reservations;
        _environment = environment;
    }

    internal async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var site = await _maxio.GetSiteAsync(cancellationToken);
        var plans = await AvailablePlansAsync(cancellationToken);
        return plans.Select(product => new SubscriptionPlanDto(product.Handle!, product.Name, product.PriceInCents,
            site.Currency, product.Interval, product.IntervalUnit)).ToArray();
    }

    internal async Task<IReadOnlyList<SubscriptionDto>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await _maxio.FindCustomerAsync(CustomerReference(userId), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _maxio.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.Select(item => ToDto(item.Subscription)).ToArray();
    }

    internal async Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(
        ApplicationUser user, string planHandle, CancellationToken cancellationToken)
    {
        var customerReference = CustomerReference(user.Id);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{customerReference.Length}:{customerReference}{planHandle}"));
        var reference = $"eshop-sub-{Convert.ToHexString(hash).ToLowerInvariant()}";
        var existing = await _maxio.FindSubscriptionAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return (ConfirmOwnership(existing, customerReference), false);
        }

        var plans = await AvailablePlansAsync(cancellationToken);
        if (!plans.Any(product => product.Handle == planHandle))
        {
            throw new SubscriptionBillingException(StatusCodes.Status404NotFound, "The subscription plan is unavailable.");
        }

        var site = await _maxio.GetSiteAsync(cancellationToken);
        if (_environment.IsDevelopment() && !site.Test)
        {
            throw new SubscriptionBillingException(StatusCodes.Status503ServiceUnavailable, "Development billing requires a Maxio test site.");
        }

        var customer = await EnsureCustomerAsync(user, customerReference, cancellationToken);
        var reservation = new SubscriptionEnrollmentReservation { SiteId = site.Id, Reference = reference };
        if (!await _reservations.TryReserveAsync(reservation, cancellationToken))
        {
            existing = await _maxio.FindSubscriptionAsync(reference, cancellationToken);
            return existing is not null
                ? (ConfirmOwnership(existing, customerReference), false)
                : throw new SubscriptionBillingException(StatusCodes.Status409Conflict,
                    "Enrollment is awaiting confirmation. Retry to check its status.");
        }

        // Keep the reservation when the outcome is unknown so a retry cannot send a second create.
        var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
        var subscription = await _maxio.TryCreateSubscriptionAsync(customer.Id, planHandle, reference, collectionMethod, cancellationToken);
        if (subscription is not null)
        {
            return (ConfirmOwnership(subscription, customerReference), true);
        }

        existing = await _maxio.FindSubscriptionAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return (ConfirmOwnership(existing, customerReference), false);
        }

        // A validation rejection with no matching subscription is safe to retry.
        await _reservations.ReleaseAsync(reservation, cancellationToken);
        throw new SubscriptionBillingException(StatusCodes.Status422UnprocessableEntity, "Maxio declined the subscription enrollment.");
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(ApplicationUser user, string reference, CancellationToken cancellationToken)
    {
        var customer = await _maxio.FindCustomerAsync(reference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new SubscriptionBillingException(StatusCodes.Status422UnprocessableEntity, "Add an email address to your account to subscribe.");
        }

        return await _maxio.TryCreateCustomerAsync(reference, user.Email, cancellationToken)
            ?? await _maxio.FindCustomerAsync(reference, cancellationToken)
            ?? throw new SubscriptionBillingException(StatusCodes.Status422UnprocessableEntity, "Maxio declined the billing customer details.");
    }

    private async Task<IEnumerable<MaxioProduct>> AvailablePlansAsync(CancellationToken cancellationToken) =>
        (await _maxio.GetProductsAsync(cancellationToken))
            .Where(product => product.ArchivedAt is null && !product.RequireCreditCard && !string.IsNullOrWhiteSpace(product.Handle));

    private static string CustomerReference(string userId) => $"eshop-user-{userId}";

    private static SubscriptionDto ConfirmOwnership(MaxioSubscription subscription, string customerReference)
    {
        if (subscription.Customer?.Reference != customerReference)
        {
            throw new SubscriptionBillingException(StatusCodes.Status502BadGateway, "Maxio could not confirm the subscription owner.");
        }

        return ToDto(subscription);
    }

    private static SubscriptionDto ToDto(MaxioSubscription subscription) =>
        new(subscription.Id, subscription.Product?.Handle, subscription.Product?.Name, subscription.ProductPriceInCents,
            subscription.Currency, subscription.Product?.Interval, subscription.Product?.IntervalUnit,
            subscription.State, subscription.NextAssessmentAt);
}
