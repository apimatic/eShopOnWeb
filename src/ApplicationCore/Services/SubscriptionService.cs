using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

public class SubscriptionService : ISubscriptionService
{
    private static readonly HashSet<string> TerminalStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create"
    };

    private static readonly HashSet<string> TransientStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "pending",
        "assessing"
    };

    private readonly IMaxioBillingService _maxioBillingService;

    public SubscriptionService(IMaxioBillingService maxioBillingService)
    {
        _maxioBillingService = maxioBillingService;
    }

    public async Task<IReadOnlyList<MaxioPlan>> GetAvailablePlansAsync(CancellationToken cancellationToken = default)
    {
        var plans = await _maxioBillingService.GetPlansAsync(cancellationToken);
        return plans
            .Where(plan => plan.ArchivedAt is null)
            .OrderBy(plan => plan.PriceInCents)
            .ThenBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(
        SubscriptionUser user,
        string planHandle,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(planHandle));
        }

        var plans = await GetAvailablePlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p =>
            string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            throw new SubscriptionPlanNotFoundException(planHandle);
        }

        var customer = await EnsureCustomerAsync(user, cancellationToken);
        var baseReference = BuildSubscriptionBaseReference(user.Id, plan.Handle);

        var existingByReference = await _maxioBillingService
            .FindSubscriptionByReferenceAsync(baseReference, cancellationToken);
        if (existingByReference is not null && !IsTerminal(existingByReference.State))
        {
            var settled = await WaitForSettledSubscriptionAsync(existingByReference, cancellationToken);
            return new SubscribeResult(customer, settled, false);
        }

        var customerSubscriptions = await _maxioBillingService
            .GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var existingForPlan = customerSubscriptions.FirstOrDefault(s =>
            IsSamePlan(s, plan.Handle) && !IsTerminal(s.State));
        if (existingForPlan is not null)
        {
            var settled = await WaitForSettledSubscriptionAsync(existingForPlan, cancellationToken);
            return new SubscribeResult(customer, settled, false);
        }

        var reference = NextSubscriptionReference(baseReference, existingByReference, customerSubscriptions);

        try
        {
            var created = await _maxioBillingService.CreateSubscriptionAsync(
                new MaxioCreateSubscriptionRequest(customer.Id, plan.Handle, reference),
                cancellationToken);
            var settled = await WaitForSettledSubscriptionAsync(created, cancellationToken);
            return new SubscribeResult(customer, settled, true);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 422 && IsDuplicateReferenceError(ex))
        {
            var raced = await WaitForSubscriptionByReferenceAsync(reference, cancellationToken);
            if (raced is not null)
            {
                var settled = await WaitForSettledSubscriptionAsync(raced, cancellationToken);
                return new SubscribeResult(customer, settled, false);
            }

            throw;
        }
    }

    public async Task<CustomerSubscriptionsResult> GetMySubscriptionsAsync(
        SubscriptionUser user,
        CancellationToken cancellationToken = default)
    {
        var reference = BuildCustomerReference(user.Id);
        var customer = await _maxioBillingService
            .GetCustomerByReferenceAsync(reference, cancellationToken);
        if (customer is null)
        {
            return new CustomerSubscriptionsResult(null, Array.Empty<MaxioSubscription>());
        }

        var subscriptions = await _maxioBillingService
            .GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var ordered = subscriptions
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(s => s.Id)
            .ToList();

        return new CustomerSubscriptionsResult(customer, ordered);
    }

    public static string BuildCustomerReference(string userId) => $"eshop:{userId}";

    public static string BuildSubscriptionBaseReference(string userId, string planHandle) =>
        $"eshop:{userId}:{planHandle}";

    private async Task<MaxioCustomer> EnsureCustomerAsync(
        SubscriptionUser user,
        CancellationToken cancellationToken)
    {
        var reference = BuildCustomerReference(user.Id);
        var existing = await _maxioBillingService
            .GetCustomerByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var (firstName, lastName) = DeriveCustomerName(user.Email);
        var request = new MaxioCreateCustomerRequest(
            firstName,
            lastName,
            user.Email,
            reference,
            "eShopOnWeb");

        try
        {
            return await _maxioBillingService.CreateCustomerAsync(request, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 422 && IsDuplicateReferenceError(ex))
        {
            var raced = await WaitForCustomerByReferenceAsync(reference, cancellationToken);
            if (raced is not null)
            {
                return raced;
            }

            throw;
        }
    }

    private static bool IsDuplicateReferenceError(MaxioApiException exception)
    {
        return exception.Errors.Any(error =>
            error.Contains("reference", StringComparison.OrdinalIgnoreCase) &&
            error.Contains("unique", StringComparison.OrdinalIgnoreCase));
    }

    private async Task<MaxioSubscription?> WaitForSubscriptionByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var found = await _maxioBillingService
                .FindSubscriptionByReferenceAsync(reference, cancellationToken);
            if (found is not null)
            {
                return found;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
        }

        return null;
    }

    private async Task<MaxioCustomer?> WaitForCustomerByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var found = await _maxioBillingService
                .GetCustomerByReferenceAsync(reference, cancellationToken);
            if (found is not null)
            {
                return found;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
        }

        return null;
    }

    private static bool IsTerminal(string? state) =>
        !string.IsNullOrWhiteSpace(state) && TerminalStates.Contains(state);

    private async Task<MaxioSubscription> WaitForSettledSubscriptionAsync(
        MaxioSubscription subscription,
        CancellationToken cancellationToken)
    {
        const int maxAttempts = 10;
        var attempts = 0;

        while (NeedsSettling(subscription) &&
               attempts < maxAttempts &&
               !string.IsNullOrWhiteSpace(subscription.Reference))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
            var refreshed = await _maxioBillingService
                .FindSubscriptionByReferenceAsync(subscription.Reference!, cancellationToken);
            if (refreshed is null)
            {
                break;
            }

            subscription = refreshed;
            attempts++;
        }

        return subscription;
    }

    private static bool NeedsSettling(MaxioSubscription subscription)
    {
        if (!string.IsNullOrWhiteSpace(subscription.State) && TransientStates.Contains(subscription.State))
        {
            return true;
        }

        return string.Equals(subscription.State, "active", StringComparison.OrdinalIgnoreCase) &&
               subscription.NextBillingDate is null;
    }

    private static bool IsSamePlan(MaxioSubscription subscription, string planHandle)
    {
        if (!string.IsNullOrWhiteSpace(subscription.ProductHandle))
        {
            return string.Equals(subscription.ProductHandle, planHandle, StringComparison.OrdinalIgnoreCase);
        }

        return subscription.Reference is not null &&
               subscription.Reference.Contains($":{planHandle}", StringComparison.OrdinalIgnoreCase);
    }

    private static string NextSubscriptionReference(
        string baseReference,
        MaxioSubscription? existingByBaseReference,
        IReadOnlyList<MaxioSubscription> customerSubscriptions)
    {
        var references = customerSubscriptions
            .Select(s => s.Reference)
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Cast<string>()
            .ToList();

        if (!string.IsNullOrWhiteSpace(existingByBaseReference?.Reference))
        {
            references.Add(existingByBaseReference!.Reference!);
        }

        if (!references.Any(r => string.Equals(r, baseReference, StringComparison.Ordinal)))
        {
            return baseReference;
        }

        var prefix = baseReference + ":";
        var maxGeneration = 0;
        foreach (var reference in references)
        {
            if (!reference.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var suffix = reference[prefix.Length..];
            if (int.TryParse(suffix, out var generation) && generation > maxGeneration)
            {
                maxGeneration = generation;
            }
        }

        return $"{prefix}{maxGeneration + 1}";
    }

    private static (string FirstName, string LastName) DeriveCustomerName(string? email)
    {
        var localPart = string.Empty;
        if (!string.IsNullOrWhiteSpace(email))
        {
            var atIndex = email.IndexOf('@');
            localPart = atIndex > 0 ? email[..atIndex] : email;
        }

        localPart = localPart.Trim();
        var firstName = string.IsNullOrWhiteSpace(localPart) ? "eShop" : localPart;
        return (firstName, "Customer");
    }
}
