using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Default <see cref="ISubscriptionProvisioningService"/> implementation.
/// </summary>
/// <remarks>
/// Idempotency strategy (no local database state required, so it survives restarts and works with the
/// in-memory EF Core provider):
/// <list type="bullet">
/// <item>Customer: looked up by a deterministic reference ("eshop-{userId}") before creation; Maxio
/// enforces reference uniqueness, so a racing duplicate creation is resolved by re-reading.</item>
/// <item>Subscription: created with a deterministic reference ("eshop-{userId}-{planHandle}") and looked
/// up by that reference before creation; an in-flight or previously created live subscription is returned
/// as-is. A subscription in an end-of-life state (canceled/expired/...) allows a fresh subscription under
/// a unique suffixed reference.</item>
/// </list>
/// Maxio is therefore the single source of truth for the userId &lt;-&gt; subscription mapping.
/// </remarks>
public class MaxioSubscriptionProvisioningService : ISubscriptionProvisioningService
{
    /// <summary>
    /// Subscription states that represent an enrollment that is (or is becoming) effective.
    /// Subscriptions in any other state are treated as ended, allowing the user to subscribe again.
    /// </summary>
    private static readonly HashSet<string> LiveStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "active",
        "trialing",
        "pending",
        "assessing",
        "past_due",
        "paused"
    };

    private const string ReferencePrefix = "eshop";

    /// <summary>
    /// The eShopOnWeb subscribe flow captures no payment method (no card form / Billing.js), so plans
    /// that do not require a payment method are enrolled with remittance (invoice) collection: Maxio
    /// activates the subscription immediately and bills via invoice instead of attempting an automatic
    /// charge that could never succeed. Plans that DO require a payment method are left to Maxio's
    /// own enforcement (site default collection method applies).
    /// </summary>
    private const string CardlessCollectionMethod = "remittance";

    private readonly IMaxioBillingClient _billingClient;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionProvisioningService> _logger;

    public MaxioSubscriptionProvisioningService(
        IMaxioBillingClient billingClient,
        UserManager<ApplicationUser> userManager,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionProvisioningService> logger)
    {
        _billingClient = billingClient;
        _userManager = userManager;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MaxioPlan>> GetAvailablePlansAsync(CancellationToken cancellationToken = default)
    {
        EnsureProductFamilyConfigured();

        var plans = await _billingClient.ListPlansAsync(_settings.ProductFamilyHandle!, cancellationToken);
        _logger.LogInformation("Listed {Count} subscription plan(s) from product family '{ProductFamilyHandle}'.",
            plans.Count, _settings.ProductFamilyHandle);
        return plans;
    }

    public async Task<MaxioSubscription> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default)
    {
        EnsureProductFamilyConfigured();

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(planHandle));
        }

        var user = await _userManager.FindByNameAsync(userName)
                   ?? throw new UserNotFoundException(userName);

        var plans = await _billingClient.ListPlansAsync(_settings.ProductFamilyHandle!, cancellationToken);
        var plan = plans.FirstOrDefault(p =>
            string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new MaxioPlanNotFoundException(planHandle);

        var customer = await EnsureCustomerAsync(user, cancellationToken);
        var subscription = await EnsureSubscriptionAsync(customer, plan, cancellationToken);

        _logger.LogInformation(
            "User '{UserName}' is subscribed to plan '{PlanHandle}' (Maxio subscription {SubscriptionId}, state {State}, next billing {NextBilling}).",
            userName, plan.Handle, subscription.Id, subscription.State, subscription.NextBillingDate);

        return subscription;
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        var user = await _userManager.FindByNameAsync(userName)
                   ?? throw new UserNotFoundException(userName);

        var customer = await _billingClient.FindCustomerByReferenceAsync(BuildCustomerReference(user.Id), cancellationToken);
        if (customer is null)
        {
            // The user has never subscribed; Maxio has no customer (and therefore no subscriptions) for them yet.
            return Array.Empty<MaxioSubscription>();
        }

        return await _billingClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
    }

    /// <summary>
    /// Returns the Maxio customer for the eShopOnWeb user, creating it (once) when it does not exist yet.
    /// </summary>
    private async Task<MaxioCustomer> EnsureCustomerAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var reference = BuildCustomerReference(user.Id);

        var customer = await _billingClient.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        var (firstName, lastName) = DeriveName(user);
        try
        {
            customer = await _billingClient.CreateCustomerAsync(new MaxioCustomerRequest
            {
                FirstName = firstName,
                LastName = lastName,
                Email = user.Email ?? user.UserName ?? $"{reference}@eshoponweb.local",
                Reference = reference
            }, cancellationToken);

            _logger.LogInformation("Created Maxio customer {CustomerId} for eShopOnWeb user {UserId} (reference '{Reference}').",
                customer.Id, user.Id, reference);
            return customer;
        }
        catch (MaxioApiException ex) when (ex.IsDuplicate)
        {
            // Lost a race with a concurrent request: the customer exists now, read it back.
            _logger.LogWarning("Maxio customer creation for reference '{Reference}' was rejected as a duplicate; re-reading.", reference);
            customer = await _billingClient.FindCustomerByReferenceAsync(reference, cancellationToken);
            if (customer is not null)
            {
                return customer;
            }

            throw;
        }
    }

    /// <summary>
    /// Returns the user's live subscription to the plan, creating it when it does not exist yet.
    /// </summary>
    private async Task<MaxioSubscription> EnsureSubscriptionAsync(MaxioCustomer customer, MaxioPlan plan, CancellationToken cancellationToken)
    {
        var reference = BuildSubscriptionReference(customer.Reference!, plan.Handle!);

        var existing = await _billingClient.FindSubscriptionByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            if (IsLiveState(existing.State))
            {
                return existing;
            }

            // A previous subscription of this user to this plan has ended (canceled/expired/...).
            // Allow a fresh subscription under a reference that cannot collide with the dead one.
            _logger.LogInformation(
                "Existing Maxio subscription {SubscriptionId} for reference '{Reference}' is in state '{State}'; a new subscription will be created.",
                existing.Id, reference, existing.State);
            reference = $"{reference}-{existing.Id}";
        }

        try
        {
            var subscription = await _billingClient.CreateSubscriptionAsync(new MaxioSubscriptionRequest
            {
                CustomerId = customer.Id,
                ProductId = plan.Id,
                Reference = reference,
                PaymentCollectionMethod = plan.RequireCreditCard ? null : CardlessCollectionMethod
            }, cancellationToken);

            // The creation response does not always echo customer_id; enrich it so callers get a complete record.
            subscription.CustomerId ??= customer.Id;

            _logger.LogInformation("Created Maxio subscription {SubscriptionId} (state {State}) for customer {CustomerId}, plan '{PlanHandle}'.",
                subscription.Id, subscription.State, customer.Id, plan.Handle);
            return subscription;
        }
        catch (MaxioApiException ex) when (ex.IsDuplicate)
        {
            // Lost a race with a concurrent request (or Maxio's duplicate prevention kicked in):
            // the subscription exists now, read it back by the same deterministic reference.
            _logger.LogWarning("Maxio subscription creation for reference '{Reference}' was rejected as a duplicate; re-reading.", reference);
            var found = await _billingClient.FindSubscriptionByReferenceAsync(reference, cancellationToken);
            if (found is not null)
            {
                return found;
            }

            throw;
        }
    }

    private void EnsureProductFamilyConfigured()
    {
        if (string.IsNullOrWhiteSpace(_settings.ProductFamilyHandle))
        {
            throw new InvalidOperationException(
                $"Maxio integration is not configured: set '{MaxioSettings.SectionName}:ProductFamilyHandle'.");
        }
    }

    private static string BuildCustomerReference(string userId) => $"{ReferencePrefix}-{userId}";

    private static string BuildSubscriptionReference(string customerReference, string planHandle) =>
        $"{customerReference}-{planHandle}";

    private static bool IsLiveState(string? state) => state is not null && LiveStates.Contains(state);

    /// <summary>
    /// eShopOnWeb identities carry no separate first/last name, so derive plausible names from the
    /// e-mail local part ("jane.doe@..." -&gt; Jane Doe).
    /// </summary>
    private static (string FirstName, string LastName) DeriveName(ApplicationUser user)
    {
        var identifier = user.Email ?? user.UserName ?? "eshop customer";
        var localPart = identifier.Split('@')[0];

        var separatorIndex = localPart.IndexOfAny(new[] { '.', '_', '-', '+' });
        if (separatorIndex > 0 && separatorIndex < localPart.Length - 1)
        {
            var first = localPart.Substring(0, separatorIndex);
            var last = localPart.Substring(separatorIndex + 1).Replace('.', ' ').Replace('_', ' ').Replace('-', ' ').Replace('+', ' ');
            return (Capitalize(first), Capitalize(last));
        }

        return (Capitalize(localPart), "Subscriber");
    }

    private static string Capitalize(string value) =>
        string.IsNullOrEmpty(value) ? value : char.ToUpperInvariant(value[0]) + value.Substring(1);
}