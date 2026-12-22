using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// The authenticated eShopOnWeb user as seen by the subscription service.
/// <see cref="Id"/> is the ASP.NET Identity user id; <see cref="UserName"/> is
/// the stable login name used to derive the Maxio customer reference.
/// </summary>
public sealed record EshopUser(string Id, string UserName, string? Email);

/// <summary>
/// Orchestrates the Maxio subscription flows for eShopOnWeb:
/// listing plans, idempotently ensuring a Maxio customer exists for a user,
/// and idempotently subscribing that user to a plan.
///
/// Idempotency strategy:
/// - The Maxio customer reference is deterministically derived from the user's
///   login name ("eshop-user-{userName}"), so a customer is looked up before it
///   is created and a double-click never creates two customers.
/// - Before creating a subscription, the customer's existing subscriptions are
///   checked; an in-flight subscription (any state other than canceled/expired)
///   for the same plan is returned as-is instead of creating a duplicate.
/// </summary>
public class MaxioSubscriptionService
{
    public const string CustomerReferencePrefix = "eshop-user-";

    /// <summary>
    /// Maxio subscription states after which a new subscription for the same
    /// plan is allowed again.
    /// </summary>
    private static readonly string[] TerminalStates = { "canceled", "expired" };

    /// <summary>
    /// Serializes subscription flows per customer reference within the process so
    /// that truly concurrent requests (e.g. a rapid double-click racing two
    /// in-flight HTTP calls) cannot both observe "no customer/subscription" and
    /// create duplicates.
    /// </summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> CustomerLocks = new();

    private readonly IMaxioClient _maxioClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(IMaxioClient maxioClient, IOptions<MaxioOptions> options, ILogger<MaxioSubscriptionService> logger)
    {
        _maxioClient = maxioClient ?? throw new ArgumentNullException(nameof(maxioClient));
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Lists the subscribable plans (products) in the configured product family.
    /// </summary>
    public async Task<IReadOnlyList<MaxioProduct>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = _options.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(familyHandle))
        {
            throw new InvalidOperationException(
                $"{MaxioOptions.SectionName}:{nameof(MaxioOptions.ProductFamilyHandle)} is not configured.");
        }

        var family = await _maxioClient
            .FindProductFamilyByHandleAsync(familyHandle, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new MaxioApiException(
                (int)System.Net.HttpStatusCode.NotFound,
                new[] { $"Product family with handle '{familyHandle}' was not found on the configured Maxio site." });

        return await _maxioClient.ListPlansAsync(family.Id, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Ensures a Maxio customer exists for the given eShop user (creating it on
    /// first use) and subscribes them to the requested plan. Returns the
    /// pre-existing subscription when the user already has an in-flight
    /// subscription to that plan, so repeated calls are safe.
    /// </summary>
    public async Task<MaxioSubscription> SubscribeAsync(EshopUser user, string productHandle, CancellationToken cancellationToken = default)
    {
        if (user is null) throw new ArgumentNullException(nameof(user));
        if (string.IsNullOrWhiteSpace(productHandle))
        {
            throw new ArgumentException("A product (plan) handle is required.", nameof(productHandle));
        }

        var customerLock = CustomerLocks.GetOrAdd(BuildCustomerReference(user), _ => new SemaphoreSlim(1, 1));
        await customerLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var customer = await EnsureCustomerAsync(user, cancellationToken).ConfigureAwait(false);

            var existingSubscriptions = await _maxioClient
                .ListCustomerSubscriptionsAsync(customer.Id, cancellationToken)
                .ConfigureAwait(false);

            var existing = existingSubscriptions.FirstOrDefault(s =>
                string.Equals(s.Product?.Handle, productHandle, StringComparison.OrdinalIgnoreCase) &&
                !TerminalStates.Contains(s.State ?? string.Empty, StringComparer.OrdinalIgnoreCase));

            if (existing is not null)
            {
                _logger.LogInformation(
                    "User {UserName} already has Maxio subscription {SubscriptionId} (state {State}) for plan '{ProductHandle}'; not creating a duplicate.",
                    user.UserName, existing.Id, existing.State, productHandle);
                return existing;
            }

            var created = await _maxioClient.CreateSubscriptionAsync(new MaxioSubscriptionRequest
            {
                CustomerId = customer.Id,
                ProductHandle = productHandle,
                Reference = BuildSubscriptionReference(user, productHandle),
                PaymentCollectionMethod = _options.PaymentCollectionMethod,
                Metafields = new Dictionary<string, string>
                {
                    ["eshop_user_id"] = user.Id,
                    ["eshop_user_name"] = user.UserName
                }
            }, cancellationToken).ConfigureAwait(false);

            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} (state {State}) for user {UserName} on plan '{ProductHandle}'.",
                created.Id, created.State, user.UserName, productHandle);

            return created;
        }
        finally
        {
            customerLock.Release();
        }
    }

    /// <summary>
    /// Lists all Maxio subscriptions belonging to the given eShop user.
    /// Returns an empty list when the user has never subscribed (no Maxio
    /// customer exists yet).
    /// </summary>
    public async Task<IReadOnlyList<MaxioSubscription>> GetSubscriptionsAsync(EshopUser user, CancellationToken cancellationToken = default)
    {
        if (user is null) throw new ArgumentNullException(nameof(user));

        var customer = await _maxioClient
            .FindCustomerByReferenceAsync(BuildCustomerReference(user), cancellationToken)
            .ConfigureAwait(false);

        if (customer is null)
        {
            return Array.Empty<MaxioSubscription>();
        }

        return await _maxioClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken).ConfigureAwait(false);
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(EshopUser user, CancellationToken cancellationToken)
    {
        var reference = BuildCustomerReference(user);

        var existing = await _maxioClient.FindCustomerByReferenceAsync(reference, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            return existing;
        }

        var created = await _maxioClient.CreateCustomerAsync(new MaxioCustomerRequest
        {
            Reference = reference,
            Email = user.Email ?? user.UserName,
            // Maxio requires non-blank first/last names on customers. eShopOnWeb
            // identities carry no display name, so derive a deterministic pair.
            FirstName = LocalPartOf(user.Email ?? user.UserName),
            LastName = "eShopOnWeb",
            Organization = "eShopOnWeb"
        }, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Created Maxio customer {CustomerId} (reference {Reference}) for eShop user {UserName}.",
            created.Id, reference, user.UserName);

        return created;
    }

    public static string BuildCustomerReference(EshopUser user) => $"{CustomerReferencePrefix}{user.UserName}";

    private static string LocalPartOf(string value)
    {
        var at = value.IndexOf('@');
        return at > 0 ? value[..at] : value;
    }

    private static string BuildSubscriptionReference(EshopUser user, string productHandle)
        => $"{BuildCustomerReference(user)}-{productHandle}";
}