using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Maxio is the system of record: nothing is stored locally. Customers and subscriptions are found again through
/// "reference" values derived from the user, and Maxio rejects a second record with the same reference. That
/// makes subscribing idempotent across double-clicks, retries, restarts and multiple app instances.
/// </summary>
public class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    // Invoices the customer instead of charging a stored card. With "automatic", Maxio refuses a paid signup without a card.
    private const string PaymentCollectionMethod = "remittance";

    // https://developers.maxio.com/http/advanced-billing-api/models/enumerations/subscription-state
    // "on_hold" and "suspended" can resume, so they still count as current.
    private static readonly HashSet<string> _endedStates = new() { "canceled", "expired", "failed_to_create", "trial_ended" };

    // Transient state of a subscription that another request is still creating. It has no billing date yet.
    private const string PendingState = "pending";

    private static readonly TimeSpan[] _pendingDelays = { TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2) };

    // The loser of a race can be rejected before the winner's record is readable.
    private static readonly TimeSpan[] _readBackDelays = { TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2) };

    private readonly MaxioClient _client;
    private readonly MaxioSettings _settings;
    private readonly IAppLogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(MaxioClient client, IOptions<MaxioSettings> settings,
        IAppLogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync()
    {
        var products = await _client.ListProductsAsync(_settings.ProductFamilyHandle!);

        return products
            .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
            .Select(ToPlan)
            .OrderBy(p => p.Price)
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle)
    {
        var plan = (await ListPlansAsync()).FirstOrDefault(p => p.Handle == planHandle)
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        if (plan.RequiresPaymentMethod)
        {
            throw new PaymentMethodRequiredException(planHandle);
        }

        var customer = await EnsureCustomerAsync(subscriber);
        var planSubscriptions = (await _client.ListCustomerSubscriptionsAsync(customer.Id))
            .Where(s => s.Product?.Handle == plan.Handle)
            .ToList();

        var current = planSubscriptions.FirstOrDefault(IsCurrent);
        if (current is not null)
        {
            return new SubscribeResult(ToSubscription(await WaitWhilePendingAsync(current)), Created: false);
        }

        // An ended subscription keeps its reference forever, so each re-subscribe needs a new one. Deriving it from the
        // last ended subscription gives concurrent requests the same value.
        var lastEndedId = planSubscriptions.Select(s => s.Id).DefaultIfEmpty(0).Max();
        var reference = CreateReference("sub", subscriber.UserName.ToLowerInvariant(), plan.Handle, lastEndedId.ToString());

        var (subscription, created) = await CreateOrReadBackAsync(
            () => _client.CreateSubscriptionAsync(new(plan.Handle, customer.Id, reference, PaymentCollectionMethod)),
            () => _client.FindSubscriptionAsync(reference));

        subscription = await WaitWhilePendingAsync(subscription);
        if (!IsCurrent(subscription))
        {
            throw new BillingProviderException($"Maxio subscription {subscription.Id} ended while subscribing", isTransient: true);
        }

        if (created)
        {
            _logger.LogInformation("Created Maxio subscription {SubscriptionId} to {PlanHandle} for customer {CustomerId}",
                subscription.Id, plan.Handle, customer.Id);
        }

        return new SubscribeResult(ToSubscription(subscription), created);
    }

    public async Task<IReadOnlyList<PlanSubscription>> ListSubscriptionsAsync(Subscriber subscriber)
    {
        var customer = await _client.FindCustomerAsync(CreateCustomerReference(subscriber));
        if (customer is null)
        {
            return Array.Empty<PlanSubscription>();
        }

        return (await _client.ListCustomerSubscriptionsAsync(customer.Id))
            .Select(ToSubscription)
            .OrderByDescending(s => s.IsCurrent)
            .ThenByDescending(s => s.CreatedAt)
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(Subscriber subscriber)
    {
        var reference = CreateCustomerReference(subscriber);
        var existing = await _client.FindCustomerAsync(reference);
        if (existing is not null)
        {
            return existing;
        }

        // Maxio requires a first and last name, but eShopOnWeb accounts don't have either.
        var firstName = subscriber.Email.Split('@')[0];
        var (customer, created) = await CreateOrReadBackAsync(
            () => _client.CreateCustomerAsync(new(firstName, "(eShopOnWeb)", subscriber.Email, reference)),
            () => _client.FindCustomerAsync(reference));

        if (created)
        {
            _logger.LogInformation("Created Maxio customer {CustomerId}", customer.Id);
        }

        return customer;
    }

    /// <summary>
    /// Runs a create and, if it was rejected (possibly as a duplicate) or its outcome is unknown, looks for the record
    /// by its unique reference before giving up.
    /// </summary>
    private async Task<(T Record, bool Created)> CreateOrReadBackAsync<T>(Func<Task<T>> create, Func<Task<T?>> find) where T : class
    {
        try
        {
            return (await create(), true);
        }
        catch (BillingProviderException ex) when (MayExistAfter(ex))
        {
            _logger.LogWarning("Reading back after a failed create: {Reason}", ex.Message);

            foreach (var delay in _readBackDelays)
            {
                await Task.Delay(delay);
                if (await find() is { } record)
                {
                    return (record, false);
                }
            }

            throw;
        }
    }

    /// <summary>
    /// Gives a subscription that is still being created a moment to finish, so the user gets its real state and billing
    /// date. If it takes longer, the pending subscription is returned as is.
    /// </summary>
    private async Task<MaxioSubscription> WaitWhilePendingAsync(MaxioSubscription subscription)
    {
        foreach (var delay in _pendingDelays)
        {
            if (subscription.State != PendingState)
            {
                break;
            }

            await Task.Delay(delay);
            subscription = await _client.ReadSubscriptionAsync(subscription.Id);
        }

        return subscription;
    }

    private static bool MayExistAfter(BillingProviderException exception) => exception switch
    {
        MaxioApiException { StatusCode: HttpStatusCode.TooManyRequests } => false,
        MaxioApiException { StatusCode: HttpStatusCode.UnprocessableEntity } => true,
        _ => exception.IsTransient
    };

    private static bool IsCurrent(MaxioSubscription subscription) => !_endedStates.Contains(subscription.State);

    private static string CreateCustomerReference(Subscriber subscriber) =>
        CreateReference("user", subscriber.UserName.ToLowerInvariant());

    // Hashed to keep the length fixed and personal data out of URLs and request logs.
    private static string CreateReference(string kind, params string[] parts)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts)));
        return $"eshoponweb-{kind}-{Convert.ToHexString(hash, 0, 16).ToLowerInvariant()}";
    }

    private static SubscriptionPlan ToPlan(MaxioProduct product) => new()
    {
        Handle = product.Handle!,
        Name = product.Name ?? product.Handle!,
        Description = product.Description,
        Price = ToAmount(product.PriceInCents),
        BillingInterval = product.Interval ?? 1,
        BillingIntervalUnit = product.IntervalUnit,
        SetupFee = ToAmount(product.InitialChargeInCents),
        TrialInterval = product.TrialInterval,
        TrialIntervalUnit = product.TrialIntervalUnit,
        RequiresPaymentMethod = product.RequireCreditCard ?? false
    };

    private static PlanSubscription ToSubscription(MaxioSubscription subscription)
    {
        var isCurrent = IsCurrent(subscription);
        var cancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false;

        return new PlanSubscription
        {
            Id = subscription.Id,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            Price = ToAmount(subscription.ProductPriceInCents),
            Currency = subscription.Currency,
            BillingInterval = subscription.Product?.Interval,
            BillingIntervalUnit = subscription.Product?.IntervalUnit,
            State = subscription.State,
            IsCurrent = isCurrent,
            CancelAtEndOfPeriod = cancelAtEndOfPeriod,
            NextBillingDate = isCurrent && !cancelAtEndOfPeriod
                ? subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt
                : null,
            CreatedAt = subscription.CreatedAt
        };
    }

    private static decimal ToAmount(long? cents) => (cents ?? 0) / 100m;
}
