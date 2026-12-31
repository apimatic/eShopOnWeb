using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Keeps no state of its own: the billing system is the system of record, and users are linked to their
/// records there through <see cref="BillingReferences"/>.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int MAX_CREATE_ATTEMPTS = 3;

    // How long to wait for a record another request is still creating. Creating a subscription takes the
    // provider a couple of seconds, during which its reference is taken but it cannot be read yet.
    private static readonly TimeSpan[] _reconcileDelays =
    {
        TimeSpan.Zero,
        TimeSpan.FromMilliseconds(250),
        TimeSpan.FromMilliseconds(500),
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2)
    };

    private readonly ISubscriptionBillingGateway _billing;
    private readonly IUserEmailLookup _userEmails;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(ISubscriptionBillingGateway billing, IUserEmailLookup userEmails, IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _userEmails = userEmails;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        _billing.ListPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<PlanSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));

        var customer = await _billing.FindCustomerAsync(BillingReferences.ForCustomer(userName), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<PlanSubscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .OrderByDescending(s => s.IsCurrent)
            .ThenByDescending(s => s.CreatedAt)
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        var customer = await _billing.FindCustomerAsync(BillingReferences.ForCustomer(userName), cancellationToken);
        var subscriptions = customer is null
            ? Array.Empty<PlanSubscription>()
            : await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);

        var current = subscriptions.FirstOrDefault(s => s.IsCurrent && s.IsForPlan(plan.Handle));
        if (current is { IsPending: true, Reference: not null })
        {
            current = await WaitForSubscriptionAsync(current.Reference, cancellationToken);
        }

        if (current is { IsCurrent: true })
        {
            return new SubscribeResult(current, AlreadyExisted: true);
        }

        if (plan.RequiresPaymentMethod)
        {
            // There is no card capture here, and the provider does not enforce this for invoiced signups.
            throw new BillingRequestRejectedException($"The plan '{plan.Handle}' requires a payment method, which is not supported yet.");
        }

        customer ??= await CreateCustomerAsync(userName, cancellationToken);
        return await CreateSubscriptionAsync(userName, customer, plan, subscriptions, cancellationToken);
    }

    private async Task<BillingCustomer> CreateCustomerAsync(string userName, CancellationToken cancellationToken)
    {
        var reference = BillingReferences.ForCustomer(userName);
        var email = await _userEmails.FindEmailAsync(userName) ?? userName;

        // The billing system insists on a name, but eShopOnWeb accounts only have an email address.
        var newCustomer = new NewBillingCustomer(reference, email.Split('@')[0], "Shopper", email);

        try
        {
            return await _billing.CreateCustomerAsync(newCustomer, cancellationToken);
        }
        catch (Exception ex) when (MayAlreadyExist(ex))
        {
            _logger.LogWarning("Customer creation did not complete cleanly ({0}); checking for an existing customer", ex.GetType().Name);
            var existing = await WaitForAsync(() => _billing.FindCustomerAsync(reference, cancellationToken), isReady: _ => true, cancellationToken);
            if (existing is null)
            {
                throw;
            }
            return existing;
        }
    }

    private async Task<SubscribeResult> CreateSubscriptionAsync(string userName, BillingCustomer customer, SubscriptionPlan plan,
        IEnumerable<PlanSubscription> existingSubscriptions, CancellationToken cancellationToken)
    {
        // References stay taken after a subscription ends, so replacing one needs the next in sequence.
        // Concurrent requests see the same history, hence pick the same reference, and only one can win.
        var usedReferences = existingSubscriptions
            .Select(s => s.Reference)
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sequence = 1;

        for (var attempt = 1; ; attempt++)
        {
            string reference;
            while (usedReferences.Contains(reference = BillingReferences.ForSubscription(userName, plan.Handle, sequence)))
            {
                sequence++;
            }

            try
            {
                var created = await _billing.CreateSubscriptionAsync(customer.Id, plan.Handle, reference, cancellationToken);
                _logger.LogInformation("Created subscription {0} to plan {1}", created.Id, plan.Handle);
                return new SubscribeResult(created, AlreadyExisted: false);
            }
            catch (Exception ex) when (MayAlreadyExist(ex))
            {
                _logger.LogWarning("Subscription creation did not complete cleanly ({0}, attempt {1}); checking for an existing subscription",
                    ex.GetType().Name, attempt);

                var existing = await WaitForSubscriptionAsync(reference, cancellationToken);
                if (existing is not null)
                {
                    if (existing.IsCurrent && existing.IsForPlan(plan.Handle) && existing.CustomerId == customer.Id)
                    {
                        return new SubscribeResult(existing, AlreadyExisted: true);
                    }

                    // An ended or since-changed subscription holds this reference: move on to the next one.
                    usedReferences.Add(reference);
                }

                if (attempt == MAX_CREATE_ATTEMPTS)
                {
                    throw;
                }
            }
        }
    }

    private static bool MayAlreadyExist(Exception exception) =>
        exception is BillingReferenceTakenException or BillingProviderException { IsTransient: true };

    private Task<PlanSubscription?> WaitForSubscriptionAsync(string reference, CancellationToken cancellationToken) =>
        WaitForAsync(() => _billing.FindSubscriptionAsync(reference, cancellationToken), isReady: s => !s.IsPending, cancellationToken);

    /// <summary>
    /// Polls until a record is found and ready. When time runs out, returns whatever was seen last.
    /// </summary>
    private static async Task<T?> WaitForAsync<T>(Func<Task<T?>> find, Func<T, bool> isReady, CancellationToken cancellationToken) where T : class
    {
        T? found = null;
        foreach (var delay in _reconcileDelays)
        {
            await Task.Delay(delay, cancellationToken);
            found = await find();
            if (found is not null && isReady(found))
            {
                break;
            }
        }

        return found;
    }
}
