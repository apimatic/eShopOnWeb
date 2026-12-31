using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Subscribes shoppers to plans. The billing provider is the only store: users are tied to their customer and
/// subscriptions through deterministic references, which the provider keeps unique. That makes subscribing idempotent
/// across retries, restarts and application instances without a local mapping that could drift.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const string REFERENCE_PREFIX = "eshopweb:";

    // How long to wait for a create that is still in flight elsewhere; signups take a few seconds.
    private static readonly TimeSpan[] _confirmationDelays =
    {
        TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(4)
    };

    // Lets a double click wait for the first one rather than race it to the provider.
    private static readonly KeyedAsyncLock _subscribeLock = new();

    private readonly IBillingGateway _billingGateway;
    private readonly IUserEmailProvider _userEmailProvider;
    private readonly IAppLogger<SubscriptionService> _logger;
    private readonly TimeProvider _timeProvider;

    public SubscriptionService(IBillingGateway billingGateway,
        IUserEmailProvider userEmailProvider,
        IAppLogger<SubscriptionService> logger,
        TimeProvider timeProvider)
    {
        _billingGateway = billingGateway;
        _userEmailProvider = userEmailProvider;
        _logger = logger;
        _timeProvider = timeProvider;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        return _billingGateway.ListPlansAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string userName,
        CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));

        var customer = await _billingGateway.FindCustomerAsync(GetCustomerReference(userName), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billingGateway.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ToList();
    }

    public Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        return _subscribeLock.RunAsync(GetCustomerReference(userName),
            () => SubscribeCoreAsync(userName, planHandle, cancellationToken),
            cancellationToken);
    }

    private async Task<SubscribeResult> SubscribeCoreAsync(string userName, string planHandle, CancellationToken cancellationToken)
    {
        var plan = await _billingGateway.FindPlanAsync(planHandle, cancellationToken)
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        if (plan.RequiresPaymentMethod)
        {
            throw new PaymentMethodRequiredException(planHandle);
        }

        var customer = await EnsureCustomerAsync(userName, cancellationToken);

        var subscriptions = await _billingGateway.ListSubscriptionsAsync(customer.Id, cancellationToken);
        var current = subscriptions
            .Where(s => s.PlanHandle == plan.Handle && !s.HasEnded)
            .MaxBy(s => s.CreatedAt);
        if (current is { IsPending: true, Reference: not null })
        {
            current = await WaitForSubscriptionAsync(current.Reference, cancellationToken)
                ?? throw new BillingWriteUnconfirmedException();
        }
        if (current is not null)
        {
            return new SubscribeResult(current, Created: false);
        }

        var reference = GetNextSubscriptionReference(customer, plan, subscriptions);
        try
        {
            var created = await _billingGateway.CreateSubscriptionAsync(customer.Id, plan.Handle, reference, cancellationToken);
            _logger.LogInformation("Created subscription {SubscriptionId} to plan {PlanHandle}", created.Id, plan.Handle);
            return new SubscribeResult(created, Created: true);
        }
        catch (BillingWriteUnconfirmedException)
        {
            _logger.LogWarning("Creation of subscription {Reference} is unconfirmed, looking it up", reference);
            var existing = await WaitForSubscriptionAsync(reference, cancellationToken);
            if (existing is null)
            {
                throw;
            }
            return new SubscribeResult(existing, Created: false);
        }
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(string userName, CancellationToken cancellationToken)
    {
        var reference = GetCustomerReference(userName);
        var customer = await _billingGateway.FindCustomerAsync(reference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        // The store knows its users by email only, while the provider insists on a full name.
        var email = await _userEmailProvider.GetEmailAsync(userName) ?? userName;
        var newCustomer = new NewBillingCustomer(reference, email.Split('@')[0], "(eShopOnWeb)", email);
        try
        {
            customer = await _billingGateway.CreateCustomerAsync(newCustomer, cancellationToken);
            _logger.LogInformation("Created billing customer {CustomerId}", customer.Id);
            return customer;
        }
        catch (BillingWriteUnconfirmedException)
        {
            _logger.LogWarning("Creation of a billing customer is unconfirmed, looking it up");
            customer = await WaitForAsync(() => _billingGateway.FindCustomerAsync(reference, cancellationToken), cancellationToken);
            if (customer is null)
            {
                throw;
            }
            return customer;
        }
    }

    // Returns the subscription once its creation has completed, or null if it does not or if it failed.
    private async Task<CustomerSubscription?> WaitForSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var subscription = await WaitForAsync(async () =>
        {
            var found = await _billingGateway.FindSubscriptionAsync(reference, cancellationToken);
            return found is { IsPending: true } ? null : found;
        }, cancellationToken);
        return subscription is { HasEnded: true } ? null : subscription;
    }

    private async Task<T?> WaitForAsync<T>(Func<Task<T?>> find, CancellationToken cancellationToken) where T : class
    {
        foreach (var delay in _confirmationDelays)
        {
            await Task.Delay(delay, _timeProvider, cancellationToken);
            if (await find() is { } found)
            {
                return found;
            }
        }
        return null;
    }

    // User names are case-insensitive, and tokens carry them as typed at login. The name is used rather than the user's
    // id to match how baskets and orders identify their buyer.
    private static string GetCustomerReference(string userName) => REFERENCE_PREFIX + userName.Trim().ToLowerInvariant();

    // Ended subscriptions hold on to their reference, so subscribing again takes the next number. Concurrent requests see
    // the same history and thus compete for the same reference, which only one of them can get.
    private static string GetNextSubscriptionReference(BillingCustomer customer, SubscriptionPlan plan,
        IEnumerable<CustomerSubscription> subscriptions)
    {
        var prefix = $"{REFERENCE_PREFIX}{customer.Id}:{plan.Handle}:";
        var lastNumber = subscriptions
            .Where(s => s.Reference?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true)
            .Select(s => int.TryParse(s.Reference![prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)
            .DefaultIfEmpty(0)
            .Max();
        return prefix + (lastNumber + 1).ToString(CultureInfo.InvariantCulture);
    }
}
