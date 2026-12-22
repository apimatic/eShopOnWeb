using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Maxio;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Idempotent subscription billing against Maxio (Advanced Billing).
/// </summary>
/// <remarks>
/// <para>
/// Idempotency strategy for "double-click never creates two customers/subscriptions":
/// </para>
/// <list type="number">
/// <item>Customers are keyed by a stable <c>reference</c> (derived from the eShopOnWeb user);
/// an existing customer is found via the lookup endpoint before creating, and a creation that
/// loses a race (409 duplicate-submission or 422 reference-taken) is reconciled by looking the
/// customer up again.</item>
/// <item>Subscriptions are de-duplicated by checking the customer's existing subscriptions for
/// an open one on the same plan before creating, plus Maxio's uniqueness-token duplicate
/// prevention (60-minute window) on the create call. A 409 on create is reconciled by reading
/// the customer's subscriptions back, never by retrying blindly.</item>
/// <item>Concurrent requests for the same customer are serialised in-process by
/// <see cref="MaxioSubscribeLockRegistry"/>.</item>
/// </list>
/// </remarks>
public sealed class MaxioSubscriptionService : IMaxioSubscriptionService
{
    /// <summary>
    /// States in which a subscription is considered open (live, transiently mid-creation, or
    /// temporarily in payment trouble). A customer holding an open subscription to a plan is
    /// not subscribed to it again. All other states (canceled, expired, failed_to_create,
    /// on_hold, unpaid, trial_ended, suspended, soft_failure, paused) allow a fresh signup.
    /// </summary>
    private static readonly HashSet<string> OpenSubscriptionStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "active",
        "trialing",
        "pending",
        "assessing",
        "past_due",
    };

    private readonly IMaxioBillingClient _client;
    private readonly MaxioOptions _options;
    private readonly IAppLogger<MaxioSubscriptionService> _logger;
    private readonly MaxioSubscribeLockRegistry _subscribeLocks;

    public MaxioSubscriptionService(
        IMaxioBillingClient client,
        IOptions<MaxioOptions> options,
        IAppLogger<MaxioSubscriptionService> logger,
        MaxioSubscribeLockRegistry subscribeLocks)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _subscribeLocks = subscribeLocks ?? throw new ArgumentNullException(nameof(subscribeLocks));

        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new InvalidOperationException(
                "Maxio billing is not configured: 'Maxio:ProductFamilyHandle' is missing. " +
                "Provide it via .NET user-secrets, appsettings, or the MAXIO_DEFAULT_PRODUCT_FAMILY environment variable.");
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MaxioSubscriptionPlan>> GetSubscriptionPlansAsync(CancellationToken cancellationToken = default)
    {
        var plans = await _client.GetSubscriptionPlansAsync(_options.ProductFamilyHandle!, cancellationToken);
        _logger.LogInformation("Listed {PlanCount} subscription plans from Maxio product family {ProductFamilyHandle}.",
            plans.Count, _options.ProductFamilyHandle);
        return plans;
    }

    /// <inheritdoc />
    public async Task<MaxioSubscription> SubscribeAsync(MaxioCustomerInfo customer, string planHandle, CancellationToken cancellationToken = default)
    {
        if (customer is null)
        {
            throw new ArgumentNullException(nameof(customer));
        }

        if (string.IsNullOrWhiteSpace(customer.Reference))
        {
            throw new ArgumentException("Customer reference is required.", nameof(customer));
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("Plan handle is required.", nameof(planHandle));
        }

        // Serialise concurrent subscribe attempts for the same customer within this process.
        await using var lease = await _subscribeLocks.AcquireAsync(customer.Reference, cancellationToken);

        var plans = await _client.GetSubscriptionPlansAsync(_options.ProductFamilyHandle!, cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            throw new MaxioPlanNotFoundException(planHandle);
        }

        var customerRecord = await EnsureCustomerAsync(customer, cancellationToken);

        var existing = await FindOpenSubscriptionAsync(customerRecord.Id, plan.Handle, cancellationToken);
        if (existing is not null)
        {
            _logger.LogInformation(
                "Customer {Reference} already has open subscription {SubscriptionId} (state {State}) for plan {PlanHandle}; returning it instead of creating a duplicate.",
                customerRecord.Reference, existing.Id, existing.State, plan.Handle);
            return existing;
        }

        try
        {
            var created = await _client.CreateSubscriptionAsync(plan.Handle, customerRecord.Id, Guid.NewGuid().ToString(), cancellationToken);
            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} (state {State}) for customer {Reference} on plan {PlanHandle}.",
                created.Id, created.State, customerRecord.Reference, plan.Handle);
            return created;
        }
        catch (MaxioDuplicateSubmissionException)
        {
            // Maxio's 60-minute duplicate-prevention window means an earlier attempt carrying
            // the same uniqueness token may already have created the subscription. Reconcile
            // by reading the customer's subscriptions back instead of retrying blindly.
            _logger.LogWarning(
                "Duplicate submission reported by Maxio while subscribing customer {Reference} to plan {PlanHandle}; reconciling by reading existing subscriptions.",
                customer.Reference, plan.Handle);

            var reconciled = await FindOpenSubscriptionAsync(customerRecord.Id, plan.Handle, cancellationToken);
            if (reconciled is not null)
            {
                return reconciled;
            }

            throw;
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MaxioSubscription>> GetSubscriptionsAsync(string customerReference, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(customerReference))
        {
            return Array.Empty<MaxioSubscription>();
        }

        var customer = await _client.FindCustomerByReferenceAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            _logger.LogInformation("No Maxio customer found for reference {Reference}; returning no subscriptions.", customerReference);
            return Array.Empty<MaxioSubscription>();
        }

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);

        return subscriptions
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(s => s.Id)
            .ToList();
    }

    /// <summary>
    /// Finds the Maxio customer for the given identity, creating it when it does not exist.
    /// Concurrent creations of the same reference are reconciled rather than failed.
    /// </summary>
    private async Task<MaxioCustomer> EnsureCustomerAsync(MaxioCustomerInfo info, CancellationToken cancellationToken)
    {
        var existing = await _client.FindCustomerByReferenceAsync(info.Reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            return await _client.CreateCustomerAsync(info, cancellationToken);
        }
        catch (MaxioDuplicateSubmissionException)
        {
            // Another in-flight request already created this customer (same uniqueness token
            // within the deduplication window). Look it up rather than retrying the create.
            return await _client.FindCustomerByReferenceAsync(info.Reference, cancellationToken)
                ?? throw new MaxioApiException(
                    409,
                    new[] { $"Customer reference '{info.Reference}' was reported as a duplicate but could not be found in Maxio." },
                    "ensure customer");
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 422 && ex.Errors.Any(e => e.Contains("reference", StringComparison.OrdinalIgnoreCase)))
        {
            // Reference uniqueness violation: a concurrent request won the race to create this
            // customer. Reconcile by looking it up.
            var reconciled = await _client.FindCustomerByReferenceAsync(info.Reference, cancellationToken);
            if (reconciled is not null)
            {
                return reconciled;
            }

            throw;
        }
    }

    private async Task<MaxioSubscription?> FindOpenSubscriptionAsync(long customerId, string productHandle, CancellationToken cancellationToken)
    {
        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customerId, cancellationToken);

        return subscriptions
            .Where(s => OpenSubscriptionStates.Contains(s.State)
                        && string.Equals(s.ProductHandle, productHandle, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(s => s.Id)
            .FirstOrDefault();
    }
}