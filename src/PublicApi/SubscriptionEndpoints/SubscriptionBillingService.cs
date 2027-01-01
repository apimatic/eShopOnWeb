using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionBillingService
{
    private readonly MaxioBillingClient _maxio;
    private readonly MaxioOptions _options;

    public SubscriptionBillingService(MaxioBillingClient maxio, IOptions<MaxioOptions> options)
    {
        _maxio = maxio;
        _options = options.Value;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var plansTask = _maxio.GetProductsAsync(cancellationToken);
        var currencyTask = _maxio.GetCurrencyAsync(cancellationToken);
        await Task.WhenAll(plansTask, currencyTask);

        return plansTask.Result
            .Where(product => !string.IsNullOrWhiteSpace(product.Handle) &&
                              !string.IsNullOrWhiteSpace(product.Name) &&
                              product.RequireCreditCard == false &&
                              product.ArchivedAt is null)
            .OrderBy(product => product.Name, StringComparer.OrdinalIgnoreCase)
            .Select(product => new SubscriptionPlanDto(
                product.Handle!,
                product.Name!,
                product.Description,
                product.PriceInCents,
                currencyTask.Result,
                product.Interval,
                product.IntervalUnit ?? string.Empty))
            .ToList();
    }

    public async Task<SubscriptionDto?> SubscribeAsync(
        ApplicationUser user,
        string planHandle,
        CancellationToken cancellationToken)
    {
        var plans = await GetPlansAsync(cancellationToken);
        var plan = plans.SingleOrDefault(item => string.Equals(item.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            return null;
        }

        var customerReference = $"eshop-user-{user.Id}";
        var customer = await EnsureCustomerAsync(user.Email!, customerReference, cancellationToken);
        var existingSubscriptions = await _maxio.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var subscriptionReference = GetSubscriptionReference(user.Id, plan.Handle);
        var existing = FindSubscription(existingSubscriptions, plan.Handle, subscriptionReference);
        if (existing is not null)
        {
            return ToSubscriptionDto(existing, plan, await _maxio.GetCurrencyAsync(cancellationToken));
        }

        MaxioSubscription subscription;
        try
        {
            subscription = await _maxio.CreateSubscriptionAsync(customer.Id, plan.Handle, subscriptionReference, cancellationToken);
        }
        catch (MaxioApiException exception) when (exception.StatusCode == HttpStatusCode.Conflict)
        {
            // Maxio uses the stable uniqueness token to reject a concurrent or timed-out duplicate POST.
            // A follow-up read turns a successful first request into the same response for this caller.
            var afterConflict = await _maxio.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);
            var recovered = FindSubscription(afterConflict, plan.Handle, subscriptionReference);
            if (recovered is null)
            {
                throw;
            }

            subscription = recovered;
        }

        return ToSubscriptionDto(subscription, plan, await _maxio.GetCurrencyAsync(cancellationToken));
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(
        ApplicationUser user,
        CancellationToken cancellationToken)
    {
        var customer = await _maxio.FindCustomerByReferenceAsync($"eshop-user-{user.Id}", cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _maxio.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var currency = await _maxio.GetCurrencyAsync(cancellationToken);
        return subscriptions
            .Where(subscription => string.Equals(
                subscription.Product?.ProductFamily?.Handle,
                _options.ProductFamilyHandle,
                StringComparison.Ordinal))
            .Select(subscription => ToSubscriptionDto(subscription, null, currency))
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(
        string email,
        string customerReference,
        CancellationToken cancellationToken)
    {
        var customer = await _maxio.FindCustomerByReferenceAsync(customerReference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        try
        {
            return await _maxio.CreateCustomerAsync(email, customerReference, cancellationToken);
        }
        catch (MaxioApiException exception) when (
            exception.StatusCode == HttpStatusCode.Conflict ||
            exception.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // Customer reference is unique in Maxio. A parallel signup can win between lookup and create.
            customer = await _maxio.FindCustomerByReferenceAsync(customerReference, cancellationToken);
            if (customer is null)
            {
                throw;
            }

            return customer;
        }
    }

    private MaxioSubscription? FindSubscription(
        IEnumerable<MaxioSubscription> subscriptions,
        string planHandle,
        string subscriptionReference)
    {
        return subscriptions.FirstOrDefault(subscription =>
            string.Equals(subscription.Reference, subscriptionReference, StringComparison.Ordinal) ||
            string.Equals(subscription.Product?.Handle, planHandle, StringComparison.Ordinal) &&
            string.Equals(subscription.Product?.ProductFamily?.Handle, _options.ProductFamilyHandle, StringComparison.Ordinal));
    }

    private static SubscriptionDto ToSubscriptionDto(
        MaxioSubscription subscription,
        SubscriptionPlanDto? plan,
        string currency)
    {
        return new SubscriptionDto(
            subscription.Id,
            subscription.Product?.Handle ?? plan?.Handle ?? string.Empty,
            subscription.Product?.Name ?? plan?.Name ?? string.Empty,
            subscription.State ?? string.Empty,
            subscription.ProductPriceInCents != 0 ? subscription.ProductPriceInCents : plan?.PriceInCents ?? 0,
            currency,
            subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt);
    }

    private string GetSubscriptionReference(string userId, string planHandle)
    {
        var tokenSeed = $"subscription:{_options.Subdomain}:{_options.ProductFamilyHandle}:{userId}:{planHandle}";
        return MaxioBillingClient.CreateDeterministicToken(tokenSeed);
    }
}
