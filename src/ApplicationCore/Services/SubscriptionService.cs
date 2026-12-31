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
/// Enrolls shoppers in recurring plans.
/// </summary>
/// <remarks>
/// No customer or subscription mapping is stored locally. Billing records carry references derived
/// from the user name (the same key baskets and orders use as BuyerId), and the billing system
/// refuses a second record with the same reference. That is what makes subscribing idempotent
/// across restarts and across several instances of this application.
/// </remarks>
public class SubscriptionService : ISubscriptionService
{
    // Serializes a shopper's subscribe calls within this process, so that a double-click normally
    // finds the first subscription instead of colliding with it. Shoppers may share a slot.
    private static readonly SemaphoreSlim[] _subscribeLocks =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private const int MaxLookups = 8;

    private readonly IBillingGateway _billingGateway;
    private readonly IUserEmailLookup _userEmailLookup;
    private readonly IAppLogger<SubscriptionService> _logger;
    private readonly TimeProvider _timeProvider;

    public SubscriptionService(IBillingGateway billingGateway,
        IUserEmailLookup userEmailLookup,
        IAppLogger<SubscriptionService> logger,
        TimeProvider timeProvider)
    {
        _billingGateway = billingGateway;
        _userEmailLookup = userEmailLookup;
        _logger = logger;
        _timeProvider = timeProvider;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
        => _billingGateway.ListPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));

        var customerId = await _billingGateway.FindCustomerIdAsync(ToCustomerReference(userName), cancellationToken);
        if (customerId is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billingGateway.ListSubscriptionsAsync(customerId.Value, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        var customerReference = ToCustomerReference(userName);
        var subscribeLock = _subscribeLocks[(uint)customerReference.GetHashCode() % _subscribeLocks.Length];

        await subscribeLock.WaitAsync(cancellationToken);
        try
        {
            var plans = _billingGateway.ListPlansAsync(cancellationToken);
            var existingCustomerId = _billingGateway.FindCustomerIdAsync(customerReference, cancellationToken);
            await Task.WhenAll(plans, existingCustomerId);

            var plan = (await plans).FirstOrDefault(p => p.Handle == planHandle)
                ?? throw new SubscriptionPlanNotFoundException(planHandle);

            var customerId = await existingCustomerId
                ?? await CreateCustomerAsync(userName, customerReference, cancellationToken);

            return await EnrollAsync(customerId, customerReference, plan, cancellationToken);
        }
        finally
        {
            subscribeLock.Release();
        }
    }

    private async Task<SubscribeResult> EnrollAsync(long customerId, string customerReference, SubscriptionPlan plan, CancellationToken cancellationToken)
    {
        var subscriptions = await _billingGateway.ListSubscriptionsAsync(customerId, cancellationToken);

        var current = subscriptions.FirstOrDefault(s => s.PlanHandle == plan.Handle && !s.HasEnded);
        if (current is not null)
        {
            if (current.IsPending && current.Reference is not null)
            {
                current = await WaitForSubscriptionAsync(current.Reference, cancellationToken);
            }

            return new SubscribeResult(current, Created: false);
        }

        var reference = NextSubscriptionReference(customerReference, plan.Handle, subscriptions);
        try
        {
            var created = await _billingGateway.CreateSubscriptionAsync(customerId, plan, reference, cancellationToken);
            _logger.LogInformation("Created subscription {SubscriptionId} to plan {PlanHandle} for billing customer {CustomerId}.",
                created.Id, plan.Handle, customerId);
            return new SubscribeResult(created, Created: true);
        }
        catch (BillingDuplicateException)
        {
            // Another instance, or an earlier attempt of ours whose response was lost, got there first.
            var existing = await WaitForSubscriptionAsync(reference, cancellationToken);
            return new SubscribeResult(existing, Created: false);
        }
    }

    private async Task<long> CreateCustomerAsync(string userName, string reference, CancellationToken cancellationToken)
    {
        var email = await _userEmailLookup.GetEmailAsync(userName) ?? userName;

        // The shop doesn't collect names, but the billing system requires them.
        var customer = new BillingCustomer(reference, FirstName: email.Split('@')[0], LastName: "Customer", email);
        try
        {
            var customerId = await _billingGateway.CreateCustomerAsync(customer, cancellationToken);
            _logger.LogInformation("Created billing customer {CustomerId}.", customerId);
            return customerId;
        }
        catch (BillingDuplicateException)
        {
            return await PollAsync(() => _billingGateway.FindCustomerIdAsync(reference, cancellationToken),
                    isReady: id => id is not null, cancellationToken)
                ?? throw DuplicateNotFound();
        }
    }

    private async Task<CustomerSubscription> WaitForSubscriptionAsync(string reference, CancellationToken cancellationToken)
        => await PollAsync(() => _billingGateway.FindSubscriptionAsync(reference, cancellationToken),
                isReady: subscription => subscription is { IsPending: false }, cancellationToken)
            ?? throw DuplicateNotFound();

    // A reference is reserved before its record is complete, or even readable, so give whoever is
    // creating it a moment to finish. Returns the last answer if it doesn't become ready in time.
    private async Task<T> PollAsync<T>(Func<Task<T>> find, Func<T, bool> isReady, CancellationToken cancellationToken)
    {
        for (var lookup = 1; ; lookup++)
        {
            var found = await find();
            if (isReady(found) || lookup == MaxLookups)
            {
                return found;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), _timeProvider, cancellationToken);
        }
    }

    private BillingUnavailableException DuplicateNotFound()
    {
        _logger.LogWarning("The billing system reported a duplicate, but the original record could not be found.");
        return new BillingUnavailableException();
    }

    // User names are case-insensitive, while billing references are not.
    private static string ToCustomerReference(string userName) => userName.Trim().ToLowerInvariant();

    // Ended subscriptions keep their reference forever, so subscribing again takes the next free number.
    // Concurrent requests see the same history and hence compete for the same reference.
    private static string NextSubscriptionReference(string customerReference, string planHandle, IEnumerable<CustomerSubscription> subscriptions)
    {
        var used = subscriptions.Select(s => s.Reference).ToHashSet();
        return Enumerable.Range(1, int.MaxValue)
            .Select(number => $"{customerReference}/{planHandle}/{number}")
            .First(reference => !used.Contains(reference));
    }
}
