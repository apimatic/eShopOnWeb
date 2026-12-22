using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Default <see cref="IMaxioSubscriptionService"/>: turns "a shopper wants plan X" into a Maxio
/// customer plus subscription, without ever creating a duplicate.
/// </summary>
public class MaxioSubscriptionService : IMaxioSubscriptionService
{
    private const string CustomerReferencePrefix = "eshop-cust";
    private const string SubscriptionReferencePrefix = "eshop-sub";

    /// <summary>
    /// eShopOnWeb's subscribe flow never captures a payment method, so subscriptions are created on
    /// remittance (invoiced) terms. Under Maxio's default "automatic" collection it would try to
    /// charge a card at signup and reject the subscription with "No payment method was on file".
    /// </summary>
    private const string PaymentCollectionMethod = "remittance";

    private readonly IMaxioClient _client;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(IMaxioClient client, IOptions<MaxioOptions> options, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IReadOnlyList<MaxioPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        EnsureConfigured();

        var plans = await _client.GetPlansAsync(_options.ProductFamilyReference, cancellationToken).ConfigureAwait(false);

        // A plan without a handle cannot be subscribed to, so it is not offerable.
        return plans
            .Where(plan => !string.IsNullOrWhiteSpace(plan.Handle))
            .ToList();
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        ArgumentNullException.ThrowIfNull(subscriber);

        var customer = await _client
            .FindCustomerByReferenceAsync(CustomerReference(subscriber.Key), cancellationToken)
            .ConfigureAwait(false);

        if (customer is null)
        {
            // The shopper has never subscribed, so there is nothing to list.
            return Array.Empty<MaxioSubscription>();
        }

        return await _client.ListSubscriptionsAsync(customer.Id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<MaxioSubscription> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        ArgumentNullException.ThrowIfNull(subscriber);

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(planHandle));
        }

        // The plan has to belong to the configured family: Maxio resolves product handles
        // site-wide, so without this check a caller could subscribe to a plan from another family.
        var plans = await _client.GetPlansAsync(_options.ProductFamilyReference, cancellationToken).ConfigureAwait(false);
        var plan = plans.FirstOrDefault(candidate =>
                       string.Equals(candidate.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
                   ?? throw new MaxioPlanNotFoundException(planHandle);

        var customer = await EnsureCustomerAsync(subscriber, cancellationToken).ConfigureAwait(false);

        // Already subscribed to this plan? Return what exists rather than enrolling twice.
        var existing = await FindLiveSubscriptionAsync(customer.Id, plan.Handle!, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            _logger.LogInformation(
                "Shopper {SubscriberKey} already has subscription {SubscriptionId} for plan {PlanHandle}; returning it.",
                subscriber.Key, existing.Id, plan.Handle);
            return existing;
        }

        return await CreateSubscriptionAsync(subscriber, customer, plan.Handle!, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates the Maxio customer for the shopper, reusing an existing one when the deterministic
    /// reference already resolves. Maxio enforces uniqueness on <c>reference</c>, so a lost race
    /// surfaces as an error rather than a second customer; the lookup below recovers from it.
    /// </summary>
    private async Task<MaxioCustomer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(subscriber.Key);

        var existing = await _client.FindCustomerByReferenceAsync(reference, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            var created = await _client.CreateCustomerAsync(
                new CustomerDraft
                {
                    Reference = reference,
                    Email = subscriber.Email,
                    FirstName = subscriber.FirstName,
                    LastName = subscriber.LastName,
                },
                uniquenessToken: reference,
                cancellationToken).ConfigureAwait(false);

            _logger.LogInformation("Created Maxio customer {CustomerId} for shopper {SubscriberKey}.", created.Id, subscriber.Key);
            return created;
        }
        catch (MaxioApiException ex) when (ex.IsDuplicateSubmission || ex.IsValidationFailure)
        {
            // Either the uniqueness token was already spent or the reference is taken — both mean
            // a customer for this shopper exists somewhere. Read it back instead of failing.
            // Anything else (credentials, server error) is left to propagate unchanged.
            _logger.LogWarning(ex, "Creating Maxio customer for {SubscriberKey} was rejected; looking the customer up instead.", subscriber.Key);

            var recovered = await _client.FindCustomerByReferenceAsync(reference, cancellationToken).ConfigureAwait(false);
            if (recovered is not null)
            {
                return recovered;
            }

            throw;
        }
    }

    /// <summary>
    /// Subscribes the customer to the plan. The uniqueness token is derived from the shopper and
    /// the plan, so a double-click's second request is rejected as a duplicate and the subscription
    /// created by the first is read back.
    /// </summary>
    private async Task<MaxioSubscription> CreateSubscriptionAsync(Subscriber subscriber, MaxioCustomer customer, string planHandle, CancellationToken cancellationToken)
    {
        var reference = SubscriptionReference(subscriber.Key, planHandle);

        try
        {
            var created = await _client.CreateSubscriptionAsync(
                new SubscriptionDraft
                {
                    ProductHandle = planHandle,
                    CustomerReference = customer.Reference!,
                    Reference = reference,
                    PaymentCollectionMethod = PaymentCollectionMethod,
                },
                uniquenessToken: reference,
                cancellationToken).ConfigureAwait(false);

            _logger.LogInformation("Created Maxio subscription {SubscriptionId} for customer {CustomerId} on plan {PlanHandle}.",
                created.Id, customer.Id, planHandle);
            return created;
        }
        catch (MaxioApiException ex) when (ex.IsDuplicateSubmission)
        {
            _logger.LogWarning(ex, "Subscription creation for customer {CustomerId} on plan {PlanHandle} was a duplicate; reading it back.",
                customer.Id, planHandle);

            var recovered = await FindLiveSubscriptionAsync(customer.Id, planHandle, cancellationToken).ConfigureAwait(false);
            if (recovered is not null)
            {
                return recovered;
            }

            // The token was spent but no subscription came of it (for example an earlier attempt
            // was rejected by validation). A fresh token lets this attempt proceed.
            _logger.LogInformation("No live subscription recovered for {PlanHandle}; retrying with a fresh uniqueness token.", planHandle);

            return await _client.CreateSubscriptionAsync(
                new SubscriptionDraft
                {
                    ProductHandle = planHandle,
                    CustomerReference = customer.Reference!,
                    Reference = reference,
                    PaymentCollectionMethod = PaymentCollectionMethod,
                },
                uniquenessToken: Guid.NewGuid().ToString(),
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<MaxioSubscription?> FindLiveSubscriptionAsync(long customerId, string planHandle, CancellationToken cancellationToken)
    {
        var subscriptions = await _client.ListSubscriptionsAsync(customerId, cancellationToken).ConfigureAwait(false);

        return subscriptions.FirstOrDefault(subscription =>
            !subscription.IsTerminated &&
            string.Equals(subscription.Product?.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
    }

    private void EnsureConfigured()
    {
        if (!_options.IsConfigured)
        {
            throw new MaxioNotConfiguredException();
        }

        // Touches ProductFamilyReference so a missing family handle fails here with a clear
        // message rather than deep inside a request.
        _ = _options.ProductFamilyReference;
    }

    private static string CustomerReference(string subscriberKey) => $"{CustomerReferencePrefix}-{Slug(subscriberKey)}";

    private static string SubscriptionReference(string customerReference, string planHandle) =>
        $"{SubscriptionReferencePrefix}-{Slug(customerReference)}-{Slug(planHandle)}";

    /// <summary>Reduces an identifier to something safe and readable inside a Maxio reference.</summary>
    private static string Slug(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value.Trim())
        {
            if (char.IsLetterOrDigit(character))
            {
                builder.Append(char.ToLowerInvariant(character));
            }
            else if (builder.Length > 0 && builder[builder.Length - 1] != '-')
            {
                builder.Append('-');
            }
        }

        return builder.ToString().Trim('-');
    }
}