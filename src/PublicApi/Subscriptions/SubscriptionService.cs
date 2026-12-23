using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionService
{
    private static readonly HashSet<string> EndedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "trial_ended",
        "failed_to_create"
    };

    private readonly MaxioBillingClient _maxio;
    private readonly SubscriptionRequestLock _requestLock;
    private readonly UserManager<ApplicationUser> _userManager;

    public SubscriptionService(
        MaxioBillingClient maxio,
        SubscriptionRequestLock requestLock,
        UserManager<ApplicationUser> userManager)
    {
        _maxio = maxio;
        _requestLock = requestLock;
        _userManager = userManager;
    }

    public async Task<SubscriptionPlansResponse> GetPlansAsync(CancellationToken cancellationToken)
    {
        var products = await _maxio.GetSubscriptionPlansAsync(cancellationToken);
        var currency = await _maxio.GetCurrencyAsync(cancellationToken);
        var plans = products
            .Where(product => !string.IsNullOrWhiteSpace(product.Handle))
            .OrderBy(product => product.Name, StringComparer.OrdinalIgnoreCase)
            .Select(product => new SubscriptionPlanDto(
                product.Handle!,
                product.Name,
                product.Description,
                product.PriceInCents,
                currency,
                product.Interval,
                product.IntervalUnit))
            .ToList();

        return new SubscriptionPlansResponse(plans);
    }

    public async Task<MySubscriptionsResponse> GetMySubscriptionsAsync(
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        var user = await ResolveUserAsync(principal);
        var customerReference = CreateReference("eshop-user", user.Id);
        var customer = await _maxio.GetCustomerByReferenceAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            return new MySubscriptionsResponse(Array.Empty<MySubscriptionDto>());
        }

        var subscriptions = await _maxio.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        if (subscriptions.Count == 0)
        {
            return new MySubscriptionsResponse(Array.Empty<MySubscriptionDto>());
        }

        var currency = await _maxio.GetCurrencyAsync(cancellationToken);
        return new MySubscriptionsResponse(subscriptions.Select(subscription => ToDto(subscription, currency)).ToList());
    }

    public async Task<MySubscriptionDto> SubscribeAsync(
        ClaimsPrincipal principal,
        string productHandle,
        CancellationToken cancellationToken)
    {
        var user = await ResolveUserAsync(principal);
        var lockKey = $"{user.Id}\0{productHandle}";
        using (await _requestLock.AcquireAsync(lockKey, cancellationToken))
        {
            var plan = (await _maxio.GetSubscriptionPlansAsync(cancellationToken))
                .FirstOrDefault(item => string.Equals(item.Handle, productHandle, StringComparison.Ordinal));
            if (plan is null)
            {
                throw new SubscriptionPlanNotFoundException();
            }

            var customerReference = CreateReference("eshop-user", user.Id);
            var customer = await EnsureCustomerAsync(user, principal, customerReference, cancellationToken);

            var currentSubscriptions = await _maxio.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);
            var existing = FindCurrentPlan(currentSubscriptions, productHandle);
            if (existing is not null)
            {
                var existingCurrency = await _maxio.GetCurrencyAsync(cancellationToken);
                return ToDto(existing, existingCurrency);
            }

            var subscriptionReference = CreateReference("eshop-sub", user.Id, productHandle);
            var paymentCollectionMethod = await _maxio.GetNonAutomaticCollectionMethodAsync(cancellationToken);
            try
            {
                var subscription = await _maxio.CreateSubscriptionAsync(
                    customer.Id,
                    productHandle,
                    subscriptionReference,
                    paymentCollectionMethod,
                    cancellationToken);
                var currency = await _maxio.GetCurrencyAsync(cancellationToken);
                return ToDto(subscription, currency);
            }
            catch (Exception exception) when (IsAmbiguousCreateFailure(exception, cancellationToken))
            {
                // A timed-out create can still have succeeded at Maxio. Reconcile before
                // surfacing the error so a retry returns the existing enrollment.
                try
                {
                    var refreshed = await _maxio.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);
                    var created = FindCurrentPlan(refreshed, productHandle);
                    if (created is not null)
                    {
                        var currency = await _maxio.GetCurrencyAsync(cancellationToken);
                        return ToDto(created, currency);
                    }
                }
                catch (Exception lookupException) when (IsAmbiguousCreateFailure(lookupException, cancellationToken))
                {
                    // Keep the original create error; the next caller will reconcile again.
                }

                throw;
            }
        }
    }

    private async Task<ApplicationUser> ResolveUserAsync(ClaimsPrincipal principal)
    {
        var username = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new SubscriberNotFoundException();
        }

        var user = await _userManager.FindByNameAsync(username);
        return user ?? throw new SubscriberNotFoundException();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(
        ApplicationUser user,
        ClaimsPrincipal principal,
        string reference,
        CancellationToken cancellationToken)
    {
        var customer = await _maxio.GetCustomerByReferenceAsync(reference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        var email = user.Email ?? user.UserName;
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new SubscriberProfileException();
        }

        var firstName = principal.FindFirstValue(ClaimTypes.GivenName);
        var lastName = principal.FindFirstValue(ClaimTypes.Surname);
        if (string.IsNullOrWhiteSpace(firstName) || string.IsNullOrWhiteSpace(lastName))
        {
            var nameParts = email.Split('@', 2)[0]
                .Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
            firstName = string.IsNullOrWhiteSpace(firstName) ? nameParts.FirstOrDefault() ?? "Shopper" : firstName;
            lastName = string.IsNullOrWhiteSpace(lastName)
                ? nameParts.Length > 1 ? string.Join(" ", nameParts.Skip(1)) : "Shopper"
                : lastName;
        }

        try
        {
            return await _maxio.CreateCustomerAsync(firstName, lastName, email, reference, cancellationToken);
        }
        catch (Exception exception) when (IsAmbiguousCreateFailure(exception, cancellationToken))
        {
            // The reference is unique in Maxio. A competing request may have created
            // the customer, or the create response may have been lost.
            try
            {
                var created = await _maxio.GetCustomerByReferenceAsync(reference, cancellationToken);
                if (created is not null)
                {
                    return created;
                }
            }
            catch (Exception lookupException) when (IsAmbiguousCreateFailure(lookupException, cancellationToken))
            {
                // Preserve the original create failure for the endpoint's safe error mapping.
            }

            throw;
        }
    }

    private static MaxioSubscription? FindCurrentPlan(IEnumerable<MaxioSubscription> subscriptions, string productHandle)
    {
        return subscriptions.FirstOrDefault(subscription =>
            string.Equals(subscription.Product?.Handle, productHandle, StringComparison.Ordinal) &&
            !EndedStates.Contains(subscription.State));
    }

    private static MySubscriptionDto ToDto(MaxioSubscription subscription, string currency)
    {
        var product = subscription.Product;
        return new MySubscriptionDto(
            subscription.Id,
            product?.Handle ?? string.Empty,
            product?.Name ?? "Subscription",
            subscription.State,
            subscription.ProductPriceInCents ?? product?.PriceInCents ?? 0,
            currency,
            product?.Interval ?? 0,
            product?.IntervalUnit ?? string.Empty,
            subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt);
    }

    private static bool IsAmbiguousCreateFailure(Exception exception, CancellationToken cancellationToken) =>
        exception is MaxioApiException or HttpRequestException ||
        exception is TaskCanceledException && !cancellationToken.IsCancellationRequested;

    private static string CreateReference(string prefix, params string[] parts)
    {
        var value = string.Join("\0", parts);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return $"{prefix}-{Convert.ToHexString(digest).ToLowerInvariant()}";
    }
}

public sealed class SubscriptionPlanNotFoundException : Exception { }
public sealed class SubscriberNotFoundException : Exception { }
public sealed class SubscriberProfileException : Exception { }
