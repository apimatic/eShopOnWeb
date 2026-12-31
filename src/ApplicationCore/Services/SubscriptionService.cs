using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Keeps no state of its own: the billing system is the system of record, and users are matched to their
/// customer and subscriptions through references derived from the user name. Because the billing system
/// enforces that references are unique, concurrent requests (even on different servers) cannot create duplicates.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int MAX_ATTEMPTS = 3;

    private readonly ISubscriptionBillingGateway _billingGateway;
    private readonly IUserEmailProvider _userEmailProvider;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(ISubscriptionBillingGateway billingGateway,
        IUserEmailProvider userEmailProvider,
        IAppLogger<SubscriptionService> logger)
    {
        _billingGateway = billingGateway;
        _userEmailProvider = userEmailProvider;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        return _billingGateway.ListPlansAsync(cancellationToken);
    }

    public async Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        var plans = await _billingGateway.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => p.Handle == planHandle)
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        if (plan.RequiresPaymentMethod)
        {
            // The billing system does not enforce this for invoiced subscriptions, so it has to be checked here.
            throw new BillingRequestRejectedException($"Plan '{plan.Handle}' requires a payment method, which cannot be collected here.");
        }

        var customer = await EnsureCustomerAsync(userName, cancellationToken);

        var sequence = 0;
        for (var attempt = 0; attempt < MAX_ATTEMPTS; attempt++)
        {
            var subscriptions = await _billingGateway.ListSubscriptionsAsync(customer.Id, cancellationToken);
            var current = subscriptions.FirstOrDefault(s => s.PlanHandle == plan.Handle && !s.HasEnded);
            if (current is not null)
            {
                return new SubscribeResult(current, AlreadySubscribed: true);
            }

            // Ended subscriptions keep their reference, so each new enrollment in a plan takes the next number.
            var referencePrefix = $"{customer.Reference}-{plan.Handle}-";
            sequence = Math.Max(sequence, LastSequence(subscriptions, referencePrefix)) + 1;
            var reference = $"{referencePrefix}{sequence}";

            try
            {
                var created = await _billingGateway.CreateSubscriptionAsync(customer.Id, plan.Handle, reference, cancellationToken);
                _logger.LogInformation("Created subscription {SubscriptionId} to plan {PlanHandle} for billing customer {CustomerId}",
                    created.Id, plan.Handle, customer.Id);
                return new SubscribeResult(created, AlreadySubscribed: false);
            }
            catch (BillingRequestRejectedException)
            {
                // Either a concurrent request won the race for this reference, or the rejection is genuine.
                var winner = await _billingGateway.FindSubscriptionAsync(reference, cancellationToken);
                if (winner is null)
                {
                    throw;
                }

                if (!winner.HasEnded)
                {
                    return new SubscribeResult(winner, AlreadySubscribed: true);
                }
            }
        }

        throw new BillingUnavailableException("The subscription could not be completed. Please try again.");
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));

        var customer = await _billingGateway.FindCustomerAsync(CustomerReference(userName), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billingGateway.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .OrderBy(s => s.HasEnded)
            .ThenByDescending(s => s.CreatedAt)
            .ToList();
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(string userName, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(userName);
        var existing = await _billingGateway.FindCustomerAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        // The billing system requires a full name, which eShopOnWeb does not collect.
        var email = await _userEmailProvider.GetEmailAsync(userName) ?? userName;
        var newCustomer = new NewBillingCustomer(reference, FirstName: userName.Split('@')[0], LastName: "eShopOnWeb", email);

        try
        {
            var created = await _billingGateway.CreateCustomerAsync(newCustomer, cancellationToken);
            _logger.LogInformation("Created billing customer {CustomerId}", created.Id);
            return created;
        }
        catch (BillingRequestRejectedException)
        {
            // Either a concurrent request created the customer first, or the rejection is genuine.
            var winner = await _billingGateway.FindCustomerAsync(reference, cancellationToken);
            if (winner is null)
            {
                throw;
            }

            return winner;
        }
    }

    /// <summary>
    /// Derived from the user name rather than the user's id, because ids do not survive a restart when the
    /// in-memory database is used. User names are case-insensitive, and are hashed to give a short, URL-safe value.
    /// </summary>
    private static string CustomerReference(string userName)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(userName.Trim().ToUpperInvariant()));
        return $"eshopweb-{Convert.ToHexString(hash, 0, 16).ToLowerInvariant()}";
    }

    private static int LastSequence(IEnumerable<CustomerSubscription> subscriptions, string referencePrefix)
    {
        return subscriptions
            .Where(s => s.Reference?.StartsWith(referencePrefix, StringComparison.Ordinal) == true)
            .Select(s => int.TryParse(s.Reference!.AsSpan(referencePrefix.Length), out var sequence) ? sequence : 0)
            .DefaultIfEmpty(0)
            .Max();
    }
}
