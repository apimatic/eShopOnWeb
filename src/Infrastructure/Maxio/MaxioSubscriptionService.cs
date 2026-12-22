using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <inheritdoc />
public class MaxioSubscriptionService : IMaxioSubscriptionService
{
    /// <summary>
    /// Payment collection method used when <see cref="MaxioOptions.PaymentCollectionMethod"/>
    /// is not configured. The subscribe flow collects no payment method (no card capture),
    /// so subscriptions are invoiced ("remittance") instead of auto-charged — on sites whose
    /// default is "automatic", creating a subscription with a balance due and no payment
    /// method on file is rejected by Maxio.
    /// </summary>
    private const string DefaultPaymentCollectionMethod = "remittance";

    /// <summary>
    /// Subscription states in which a subscription still represents an ongoing entitlement
    /// (per components/schemas/Subscription-State.yaml of the specification). Subscriptions
    /// in end-of-life states (canceled, expired, trial_ended, ...) are excluded so a shopper
    /// can subscribe again after canceling.
    /// </summary>
    private static readonly HashSet<string> LiveSubscriptionStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "active",
        "trialing",
        "past_due",
        "assessing",
        "pending",
        "paused",
        "unpaid",
        "soft_failure"
    };

    private readonly IMaxioBillingClient _client;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(IMaxioBillingClient client, IOptions<MaxioOptions> options,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanInfo>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = _options.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(familyHandle))
        {
            throw new MaxioConfigurationException(
                "Maxio:ProductFamilyHandle is not configured, so the subscription plans cannot be listed. " +
                "Set it in configuration, user-secrets, or via the MAXIO_DEFAULT_PRODUCT_FAMILY environment variable.");
        }

        var products = await _client.ListProductsAsync(cancellationToken).ConfigureAwait(false);

        var familyProducts = products
            .Where(p => p.ArchivedAt is null &&
                        p.ProductFamily is not null &&
                        string.Equals(p.ProductFamily.Handle, familyHandle, StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p.Id)
            .ToList();

        var pricePointTasks = familyProducts
            .Select(p => _client.ListProductPricePointsAsync(p.Id, cancellationToken))
            .ToList();
        var pricePointsPerProduct = await Task.WhenAll(pricePointTasks).ConfigureAwait(false);

        var plans = new List<SubscriptionPlanInfo>(familyProducts.Count);
        for (var i = 0; i < familyProducts.Count; i++)
        {
            var product = familyProducts[i];
            var pricePoints = pricePointsPerProduct[i]
                .Where(pp => pp.ArchivedAt is null)
                .OrderBy(pp => pp.Id)
                .ToList();
            plans.Add(new SubscriptionPlanInfo(product, pricePoints));
        }

        _logger.LogDebug("Found {PlanCount} subscription plan(s) in Maxio product family '{FamilyHandle}'.",
            plans.Count, familyHandle);

        return plans;
    }

    public async Task<SubscriptionOutcome> SubscribeAsync(SubscribeCommand command, CancellationToken cancellationToken = default)
    {
        if (command is null)
        {
            throw new ArgumentNullException(nameof(command));
        }

        // 1. Resolve the plan (product) the shopper wants to subscribe to.
        var product = !string.IsNullOrWhiteSpace(command.ProductHandle)
            ? await _client.GetProductByHandleAsync(command.ProductHandle!, cancellationToken).ConfigureAwait(false)
            : command.ProductId is long productId
                ? await _client.GetProductAsync(productId, cancellationToken).ConfigureAwait(false)
                : null;

        if (product is null || product.ArchivedAt is not null)
        {
            var identifier = !string.IsNullOrWhiteSpace(command.ProductHandle)
                ? command.ProductHandle!
                : command.ProductId?.ToString() ?? "(none)";
            throw new MaxioPlanNotFoundException(identifier);
        }

        // 2. Resolve an explicit price point, when requested.
        MaxioPricePoint? pricePoint = null;
        if (!string.IsNullOrWhiteSpace(command.PricePointHandle))
        {
            var pricePoints = await _client.ListProductPricePointsAsync(product.Id, cancellationToken).ConfigureAwait(false);
            pricePoint = pricePoints.FirstOrDefault(pp =>
                pp.ArchivedAt is null &&
                string.Equals(pp.Handle, command.PricePointHandle, StringComparison.OrdinalIgnoreCase));

            if (pricePoint is null)
            {
                throw new MaxioPlanNotFoundException(
                    $"price point '{command.PricePointHandle}' of plan '{product.Handle ?? product.Id.ToString()}'");
            }
        }

        // 3. Ensure the Maxio customer exists for this shopper (idempotent).
        var customer = await _client.EnsureCustomerAsync(
            command.CustomerReference, command.Email, command.FirstName, command.LastName, cancellationToken)
            .ConfigureAwait(false);

        // 4. If the shopper already has a live subscription for this plan (and price point),
        //    return it instead of creating a duplicate — this is what makes a double-click safe.
        var existingSubscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken).ConfigureAwait(false);
        var duplicate = existingSubscriptions.FirstOrDefault(s =>
            s.State is not null &&
            LiveSubscriptionStates.Contains(s.State) &&
            s.Product is not null &&
            s.Product.Id == product.Id &&
            (pricePoint is null || s.ProductPricePointId == pricePoint.Id));

        if (duplicate is not null)
        {
            _logger.LogInformation(
                "Shopper '{CustomerReference}' already has subscription {SubscriptionId} (state {State}) for plan {PlanHandle}; not creating a duplicate.",
                command.CustomerReference, duplicate.Id, duplicate.State, product.Handle ?? product.Id.ToString());
            return new SubscriptionOutcome(duplicate, Created: false);
        }

        // 5. Create the subscription. No payment profile is sent (the flow collects no
        //    payment method); the subscription is invoiced per the configured collection
        //    method, which defaults to "remittance".
        var input = new MaxioSubscriptionInput
        {
            CustomerId = customer.Id,
            ProductHandle = string.IsNullOrWhiteSpace(product.Handle) ? null : product.Handle,
            ProductId = string.IsNullOrWhiteSpace(product.Handle) ? product.Id : null,
            ProductPricePointHandle = pricePoint?.Handle,
            PaymentCollectionMethod = string.IsNullOrWhiteSpace(_options.PaymentCollectionMethod)
                ? DefaultPaymentCollectionMethod
                : _options.PaymentCollectionMethod.Trim()
        };

        var subscription = await _client.CreateSubscriptionAsync(input, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Created Maxio subscription {SubscriptionId} (state {State}) for customer {CustomerId} on plan {PlanHandle}.",
            subscription.Id, subscription.State, customer.Id, product.Handle ?? product.Id.ToString());

        return new SubscriptionOutcome(subscription, Created: true);
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(string customerReference,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(customerReference))
        {
            throw new ArgumentException("A customer reference is required.", nameof(customerReference));
        }

        var customer = await _client.FindCustomerByReferenceAsync(customerReference, cancellationToken).ConfigureAwait(false);
        if (customer is null)
        {
            // The shopper has never subscribed; that is not an error.
            return Array.Empty<MaxioSubscription>();
        }

        return await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken).ConfigureAwait(false);
    }
}