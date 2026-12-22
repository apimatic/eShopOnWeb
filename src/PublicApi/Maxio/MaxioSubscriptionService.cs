using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Default <see cref="IMaxioSubscriptionService"/> implementation.
///
/// Idempotency guarantees:
///  - The Maxio customer is keyed by the authenticated user's name (their unique
///    eShopOnWeb identifier) stored as the customer "reference". Maxio enforces
///    reference uniqueness, and the customer is looked up before creation, so a
///    double-click can never create two customers.
///  - Before enrolling, the customer's existing subscriptions are checked for a live
///    (non-canceled/non-expired) subscription to the same plan; when found it is
///    returned as-is instead of creating a duplicate.
/// </summary>
public class MaxioSubscriptionService : IMaxioSubscriptionService
{
    private const string HandlePrefix = "handle:";

    private readonly IMaxioBillingClient _client;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        IMaxioBillingClient client,
        IOptions<MaxioOptions> options,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MaxioProduct>> GetAvailablePlansAsync(CancellationToken cancellationToken = default)
    {
        var family = GetConfiguredProductFamily();
        var products = await _client.GetProductsAsync(family, cancellationToken);

        return products
            .Where(p => !p.IsArchived)
            .ToList();
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetSubscriptionsAsync(string userReference, CancellationToken cancellationToken = default)
    {
        EnsureUserReference(userReference);

        var customer = await _client.FindCustomerByReferenceAsync(userReference, cancellationToken);
        if (customer is null)
        {
            // The user has never subscribed — no Maxio customer exists yet.
            return Array.Empty<MaxioSubscription>();
        }

        var subscriptions = await _client.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);

        return subscriptions
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(s => s.Id)
            .ToList();
    }

    public async Task<MaxioSubscribeResult> SubscribeAsync(MaxioSubscribeRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureUserReference(request.UserReference);
        GetConfiguredProductFamily();

        var plan = await ResolvePlanAsync(request, cancellationToken);
        var customer = await EnsureCustomerAsync(request, cancellationToken);

        // Idempotency: reuse a live subscription to the same plan instead of creating a duplicate.
        var existing = (await _client.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken))
            .FirstOrDefault(s => !MaxioSubscriptionStates.IsTerminal(s.State) && IsSamePlan(s.Product, plan));

        if (existing is not null)
        {
            _logger.LogInformation(
                "User {Reference} already has subscription {SubscriptionId} to plan {Plan}; returning it instead of creating a duplicate.",
                request.UserReference, existing.Id, plan.Handle ?? plan.Id.ToString());

            return new MaxioSubscribeResult(existing, customer, createdNew: false);
        }

        var subscription = await _client.CreateSubscriptionAsync(new MaxioSubscriptionCreate
        {
            ProductHandle = plan.Handle,
            ProductId = plan.Handle is null ? plan.Id : null,
            CustomerId = customer.Id,
            PaymentCollectionMethod = string.IsNullOrWhiteSpace(_options.PaymentCollectionMethod)
                ? null
                : _options.PaymentCollectionMethod.Trim()
        }, cancellationToken);

        _logger.LogInformation(
            "Created subscription {SubscriptionId} (state {State}) for user {Reference} on plan {Plan}.",
            subscription.Id, subscription.State, request.UserReference, plan.Handle ?? plan.Id.ToString());

        return new MaxioSubscribeResult(subscription, customer, createdNew: true);
    }

    private async Task<MaxioProduct> ResolvePlanAsync(MaxioSubscribeRequest request, CancellationToken cancellationToken)
    {
        var plans = await GetAvailablePlansAsync(cancellationToken);

        MaxioProduct? plan = null;
        if (!string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            plan = plans.FirstOrDefault(p =>
                !string.IsNullOrWhiteSpace(p.Handle) &&
                string.Equals(p.Handle, request.PlanHandle.Trim(), StringComparison.OrdinalIgnoreCase));
        }
        else if (request.PlanId is { } planId)
        {
            plan = plans.FirstOrDefault(p => p.Id == planId);
        }

        if (plan is null)
        {
            throw new SubscriptionPlanNotFoundException(request.PlanHandle ?? request.PlanId?.ToString() ?? "(none)");
        }

        return plan;
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(MaxioSubscribeRequest request, CancellationToken cancellationToken)
    {
        var reference = request.UserReference.Trim();

        var existing = await _client.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        // In eShopOnWeb the user name is the user's email address.
        var email = string.IsNullOrWhiteSpace(request.Email) ? reference : request.Email.Trim();
        var firstName = email.Contains('@') ? email.Split('@')[0] : email;

        try
        {
            return await _client.CreateCustomerAsync(new MaxioCustomerCreate
            {
                FirstName = firstName,
                LastName = "Subscriber",
                Email = email,
                Reference = reference
            }, cancellationToken);
        }
        catch (MaxioApiException ex) when (IsDuplicateReference(ex))
        {
            // Lost a race with a concurrent request: the customer now exists.
            _logger.LogInformation("Maxio customer with reference {Reference} already exists; reusing it.", reference);

            var raced = await _client.FindCustomerByReferenceAsync(reference, cancellationToken);
            if (raced is not null)
            {
                return raced;
            }

            var errors = new List<string>(ex.Errors)
            {
                $"The customer with reference '{reference}' could not be read back after a conflicting create."
            };
            throw new MaxioApiException(ex.StatusCode, errors, ex.ResponseBody);
        }
    }

    private static bool IsDuplicateReference(MaxioApiException ex)
    {
        return ex.StatusCode == HttpStatusCode.Conflict ||
               (ex.StatusCode == HttpStatusCode.UnprocessableEntity &&
                ex.Errors.Any(e => e.Contains("reference", StringComparison.OrdinalIgnoreCase)));
    }

    private static bool IsSamePlan(MaxioProduct? subscriptionProduct, MaxioProduct plan)
    {
        if (subscriptionProduct is null)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(subscriptionProduct.Handle) && !string.IsNullOrWhiteSpace(plan.Handle))
        {
            return string.Equals(subscriptionProduct.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase);
        }

        return subscriptionProduct.Id == plan.Id;
    }

    private string GetConfiguredProductFamily()
    {
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new InvalidOperationException(
                "Maxio configuration is incomplete: set Maxio:ProductFamilyHandle " +
                "(populated from the MAXIO_DEFAULT_PRODUCT_FAMILY environment variable via .NET user-secrets).");
        }

        return HandlePrefix + _options.ProductFamilyHandle.Trim();
    }

    private static void EnsureUserReference(string userReference)
    {
        if (string.IsNullOrWhiteSpace(userReference))
        {
            throw new InvalidOperationException("The authenticated user could not be determined from the request token.");
        }
    }
}