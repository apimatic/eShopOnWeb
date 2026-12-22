using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public enum MaxioSubscribeStatus
{
    /// <summary>The subscription was created, or an existing live one was returned.</summary>
    Success = 0,

    /// <summary>No eShopOnWeb identity user exists for the authenticated username.</summary>
    UserNotFound = 1,

    /// <summary>The requested plan (product handle) is not offered by the configured product family.</summary>
    PlanNotFound = 2
}

/// <summary>Outcome of a subscribe operation.</summary>
public class MaxioSubscribeResult
{
    public MaxioSubscribeStatus Status { get; init; }

    /// <summary>The customer's subscription — present when <see cref="Status"/> is <see cref="MaxioSubscribeStatus.Success"/>.</summary>
    public MaxioSubscription? Subscription { get; init; }

    /// <summary>
    /// <c>true</c> when the caller already had a live subscription to the plan and no new
    /// subscription was created (idempotent re-subscribe / double click).
    /// </summary>
    public bool AlreadyExisted { get; init; }
}

/// <summary>
/// Application service orchestrating the eShopOnWeb ↔ Maxio subscription flow:
/// resolves the caller's identity, ensures an idempotent Maxio customer exists, and
/// subscribes (or returns the existing live subscription) for a plan.
/// </summary>
public interface IMaxioSubscriptionService
{
    /// <summary>Lists the subscribable plans offered by the configured product family.</summary>
    Task<IReadOnlyList<MaxioProduct>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for the eShopOnWeb user and subscribes them to the
    /// plan with the given handle. Repeated calls for a user who already has a live
    /// subscription to that plan return the existing subscription instead of creating
    /// another one.
    /// </summary>
    Task<MaxioSubscribeResult> SubscribeAsync(string username, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all subscriptions of the Maxio customer for the eShopOnWeb user.
    /// </summary>
    /// <returns>The subscriptions (possibly empty), or <c>null</c> when no identity user exists for the username.</returns>
    Task<IReadOnlyList<MaxioSubscription>?> ListSubscriptionsAsync(string username, CancellationToken cancellationToken = default);
}

public class MaxioSubscriptionService : IMaxioSubscriptionService
{
    /// <summary>
    /// Subscription states in which a subscription still entitles the customer to the plan —
    /// a re-subscribe request for such a subscription returns it instead of duplicating it.
    /// </summary>
    private static readonly HashSet<string> LiveStateNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "pending",
        "assessing",
        "trialing",
        "active",
        "past_due"
    };

    /// <summary>
    /// Serializes the ensure-customer → pre-check → subscribe sequence per identity user
    /// within this process, so concurrent double-clicks cannot interleave into duplicate
    /// customers or subscriptions. Combined with the reference lookup and the
    /// existing-subscription pre-check this makes the hero flow idempotent for a single
    /// instance. For multi-instance deployments, also send Maxio's documented top-level
    /// <c>uniqueness_token</c> on create POSTs (see Billing API "Duplicate Prevention")
    /// and/or reconcile via webhooks.
    /// </summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> CustomerLocks = new();

    private readonly IMaxioBillingClient _maxio;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        IMaxioBillingClient maxio,
        UserManager<ApplicationUser> userManager,
        IOptions<MaxioOptions> options,
        ILogger<MaxioSubscriptionService> logger)
    {
        _maxio = maxio;
        _userManager = userManager;
        _options = options.Value;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<MaxioProduct>> ListPlansAsync(CancellationToken cancellationToken = default)
        => _maxio.ListProductFamilyPlansAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<MaxioSubscribeResult> SubscribeAsync(string username, string planHandle, CancellationToken cancellationToken = default)
    {
        var user = await _userManager.FindByNameAsync(username);
        if (user is null)
        {
            _logger.LogWarning("Subscribe requested for unknown eShopOnWeb user '{Username}'.", username);
            return new MaxioSubscribeResult { Status = MaxioSubscribeStatus.UserNotFound };
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            return new MaxioSubscribeResult { Status = MaxioSubscribeStatus.PlanNotFound };
        }

        var gate = CustomerLocks.GetOrAdd(user.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var plans = await _maxio.ListProductFamilyPlansAsync(cancellationToken);
            var plan = plans.FirstOrDefault(candidate =>
                string.Equals(candidate.Handle, planHandle, StringComparison.OrdinalIgnoreCase));

            if (plan?.Handle is null)
            {
                _logger.LogWarning(
                    "Plan '{PlanHandle}' was not found in Maxio product family '{ProductFamilyHandle}'.",
                    planHandle, _options.ProductFamilyHandle);
                return new MaxioSubscribeResult { Status = MaxioSubscribeStatus.PlanNotFound };
            }

            // The eShopOnWeb identity user id is the Maxio customer reference: stable,
            // unique per site, and never changes when the user renames or re-seeds
            // display attributes. (With the in-memory demo database a restart issues new
            // user ids, so a fresh Maxio customer is created per run — expected.)
            var customerDetails = BuildCustomerDetails(user);
            var customer = await EnsureCustomerAsync(customerDetails, cancellationToken);

            var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
            var existing = subscriptions.FirstOrDefault(subscription =>
                subscription.State is not null &&
                LiveStateNames.Contains(subscription.State) &&
                string.Equals(subscription.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase));

            if (existing is not null)
            {
                _logger.LogInformation(
                    "User '{Username}' already has live subscription {SubscriptionId} to plan '{PlanHandle}'; returning it.",
                    username, existing.Id, plan.Handle);
                return new MaxioSubscribeResult
                {
                    Status = MaxioSubscribeStatus.Success,
                    Subscription = existing,
                    AlreadyExisted = true
                };
            }

            var subscription = await _maxio.CreateSubscriptionAsync(plan.Handle, customer.Id, cancellationToken);
            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} (state: {State}) for user '{Username}' on plan '{PlanHandle}'.",
                subscription.Id, subscription.State, username, plan.Handle);

            return new MaxioSubscribeResult
            {
                Status = MaxioSubscribeStatus.Success,
                Subscription = subscription,
                AlreadyExisted = false
            };
        }
        finally
        {
            gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MaxioSubscription>?> ListSubscriptionsAsync(string username, CancellationToken cancellationToken = default)
    {
        var user = await _userManager.FindByNameAsync(username);
        if (user is null)
        {
            return null;
        }

        var customer = await _maxio.FindCustomerByReferenceAsync(user.Id, cancellationToken);
        if (customer is null)
        {
            // The user has never subscribed — not an error.
            return Array.Empty<MaxioSubscription>();
        }

        var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .OrderByDescending(subscription => subscription.CreatedAt ?? DateTimeOffset.MinValue)
            .ToList();
    }

    /// <summary>
    /// Looks the customer up by reference and creates it when missing. A 422 on create
    /// (reference must be unique) means another request won the race — the customer is
    /// then fetched instead.
    /// </summary>
    private async Task<MaxioCustomer> EnsureCustomerAsync(MaxioCustomerDetails details, CancellationToken cancellationToken)
    {
        var customer = await _maxio.FindCustomerByReferenceAsync(details.Reference, cancellationToken);
        if (customer is not null)
        {
            await SyncCustomerAsync(customer, details, cancellationToken);
            return customer;
        }

        try
        {
            var created = await _maxio.CreateCustomerAsync(details, cancellationToken);
            _logger.LogInformation("Created Maxio customer {CustomerId} for reference '{Reference}'.", created.Id, details.Reference);
            return created;
        }
        catch (MaxioApiException exception) when (exception.StatusCode == Status422)
        {
            _logger.LogInformation(
                "Maxio customer for reference '{Reference}' already exists (concurrent create); re-fetching.",
                details.Reference);

            var existing = await _maxio.FindCustomerByReferenceAsync(details.Reference, cancellationToken);
            if (existing is not null)
            {
                return existing;
            }

            throw;
        }
    }

    /// <summary>Best-effort sync of contact details so billing emails reach the current address.</summary>
    private async Task SyncCustomerAsync(MaxioCustomer customer, MaxioCustomerDetails details, CancellationToken cancellationToken)
    {
        var upToDate =
            string.Equals(customer.Email, details.Email, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(customer.FirstName, details.FirstName, StringComparison.Ordinal) &&
            string.Equals(customer.LastName, details.LastName, StringComparison.Ordinal);

        if (upToDate)
        {
            return;
        }

        try
        {
            await _maxio.UpdateCustomerAsync(customer.Id, details, cancellationToken);
        }
        catch (MaxioApiException exception)
        {
            _logger.LogWarning(exception,
                "Failed to sync eShopOnWeb contact details to Maxio customer {CustomerId}; continuing.", customer.Id);
        }
    }

    private static MaxioCustomerDetails BuildCustomerDetails(ApplicationUser user)
    {
        var email = user.Email ?? user.UserName ?? $"user_{user.Id}@eshoponweb.local";
        var (firstName, lastName) = SplitName(user.UserName ?? email);

        return new MaxioCustomerDetails
        {
            FirstName = firstName,
            LastName = lastName,
            Email = email,
            Reference = user.Id
        };
    }

    /// <summary>
    /// eShopOnWeb usernames are e-mail addresses; use the local part (splitting on
    /// separators when present) as the Maxio customer first/last name.
    /// </summary>
    private static (string FirstName, string LastName) SplitName(string usernameOrEmail)
    {
        var localPart = usernameOrEmail.Split('@')[0];
        var separators = new[] { '.', '_', '-' };

        foreach (var separator in separators)
        {
            var parts = localPart.Split(separator, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                return (Capitalize(parts[0]), Capitalize(parts[1]));
            }
        }

        return (Capitalize(localPart), "User");
    }

    private static string Capitalize(string value)
        => string.IsNullOrEmpty(value)
            ? value
            : char.ToUpperInvariant(value[0]) + value.Substring(1);

    private const int Status422 = 422;
}