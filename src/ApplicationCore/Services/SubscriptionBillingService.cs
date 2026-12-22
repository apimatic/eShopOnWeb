using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Maxio;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Coordinates the subscribe flow against Maxio Advanced Billing:
///  1. resolve the plan (product) to subscribe to,
///  2. ensure a Maxio customer exists for the caller (idempotent, keyed on customer reference),
///  3. return the caller's existing subscription when they are already enrolled, otherwise create one.
/// </summary>
public class SubscriptionBillingService : ISubscriptionBillingService
{
    // Prefix used to namespace eShopOnWeb-owned entities inside the shared Maxio site.
    private const string ReferencePrefix = "eshop";

    // eShopOnWeb does not capture payment profiles, and the seeded plans do not require one.
    // Subscriptions are therefore created with remittance collection (invoice-based, no automatic
    // card capture) — the cardless signup pattern shown by the POST /subscriptions.json example
    // in the Maxio OpenAPI specification. Maxio remains the system of record for plan, state,
    // and renewal dates; balances are collected via remittance (billing portal / manual).
    private const string CardlessCollectionMethod = "remittance";

    // In-process gate per caller identity so concurrent requests (e.g. a double-clicked
    // subscribe button) cannot race past the "already enrolled" check. A distributed lock
    // would be required across multiple server instances; this is sufficient for the
    // reference application and for the single-instance sandbox verification.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> CallerGates = new(StringComparer.OrdinalIgnoreCase);

    private readonly IMaxioBillingClient _maxioClient;
    private readonly MaxioOptions _options;
    private readonly IAppLogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(IMaxioBillingClient maxioClient, IOptions<MaxioOptions> options, IAppLogger<SubscriptionBillingService> logger)
    {
        _maxioClient = maxioClient ?? throw new ArgumentNullException(nameof(maxioClient));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IReadOnlyList<MaxioProduct>> GetSubscriptionPlansAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = RequireProductFamilyHandle();

        var products = await _maxioClient.GetProductFamilyProductsAsync(familyHandle, cancellationToken);

        // Archived products are not offered as plans; order deterministically so the
        // default plan (when the caller does not pick one) is stable.
        return products
            .Where(p => p.ArchivedAt is null)
            .OrderBy(p => p.Id)
            .ToList();
    }

    public async Task<MaxioSubscription> SubscribeAsync(string callerIdentity, string? productHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(callerIdentity))
        {
            throw new ArgumentException("Caller identity is required.", nameof(callerIdentity));
        }

        var requestedHandle = productHandle?.Trim();

        string resolvedHandle;
        if (string.IsNullOrEmpty(requestedHandle))
        {
            // No plan requested: fall back to the first available plan in the configured family.
            var plans = await GetSubscriptionPlansAsync(cancellationToken);
            var defaultPlan = plans.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.Handle))
                ?? throw new MaxioConfigurationException(
                    $"Product family '{RequireProductFamilyHandle()}' does not contain any subscribable plans.");
            resolvedHandle = defaultPlan.Handle!;
            _logger.LogInformation("No product handle supplied; defaulting to plan '{Handle}'.", resolvedHandle);
        }
        else
        {
            resolvedHandle = requestedHandle;
        }

        var gate = CallerGates.GetOrAdd(callerIdentity, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var customer = await EnsureCustomerAsync(callerIdentity, cancellationToken);

            var existing = await _maxioClient.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);
            var alreadyEnrolled = existing.FirstOrDefault(s =>
                string.Equals(s.Product?.Handle, resolvedHandle, StringComparison.OrdinalIgnoreCase) &&
                !MaxioSubscriptionStates.IsTerminal(s.State));

            if (alreadyEnrolled is not null)
            {
                _logger.LogInformation(
                    "Caller '{Identity}' is already enrolled in plan '{Handle}' (subscription {SubscriptionId}, state {State}); returning existing subscription.",
                    callerIdentity, resolvedHandle, alreadyEnrolled.Id, alreadyEnrolled.State);
                return alreadyEnrolled;
            }

            var created = await _maxioClient.CreateSubscriptionAsync(new MaxioCreateSubscriptionRequest
            {
                Subscription = new MaxioCreateSubscription
                {
                    ProductHandle = resolvedHandle,
                    CustomerId = customer.Id,
                    PaymentCollectionMethod = CardlessCollectionMethod
                }
            }, cancellationToken);

            _logger.LogInformation(
                "Created subscription {SubscriptionId} (state {State}) for caller '{Identity}' on plan '{Handle}'.",
                created.Id, created.State, callerIdentity, resolvedHandle);

            return created;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetMySubscriptionsAsync(string callerIdentity, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(callerIdentity))
        {
            throw new ArgumentException("Caller identity is required.", nameof(callerIdentity));
        }

        var customer = await _maxioClient.GetCustomerByReferenceAsync(CustomerReferenceFor(callerIdentity), cancellationToken);
        if (customer is null)
        {
            // The caller has never subscribed; an empty list is a valid answer.
            return Array.Empty<MaxioSubscription>();
        }

        return await _maxioClient.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);
    }

    /// <summary>
    /// Looks the caller's Maxio customer up by reference and creates it when missing.
    /// Customer references are unique per site in Maxio, which is what makes this idempotent.
    /// </summary>
    private async Task<MaxioCustomer> EnsureCustomerAsync(string callerIdentity, CancellationToken cancellationToken)
    {
        var reference = CustomerReferenceFor(callerIdentity);

        var existing = await _maxioClient.GetCustomerByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            return await _maxioClient.CreateCustomerAsync(new MaxioCreateCustomerRequest
            {
                Customer = new MaxioCreateCustomer
                {
                    FirstName = callerIdentity,
                    LastName = callerIdentity,
                    Email = callerIdentity,
                    Organization = "eShopOnWeb",
                    Reference = reference
                }
            }, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 422)
        {
            // Lost a race: another request created the customer between our lookup and create.
            _logger.LogWarning("Customer creation for reference '{Reference}' was rejected (422); re-running lookup.", reference);
            return await _maxioClient.GetCustomerByReferenceAsync(reference, cancellationToken)
                ?? throw new MaxioApiException(ex.StatusCode, ex.Errors, ex.ResponseBody);
        }
    }

    private static string CustomerReferenceFor(string callerIdentity) => $"{ReferencePrefix}-{callerIdentity}";

    private string RequireProductFamilyHandle()
    {
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new MaxioConfigurationException(
                $"Maxio:{nameof(MaxioOptions.ProductFamilyHandle)} must be configured to list subscription plans.");
        }

        return _options.ProductFamilyHandle;
    }
}