using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Orchestrates the subscribe flow with Maxio as the system of record.
///
/// Idempotency uses three documented Maxio mechanisms:
/// 1. a stable customer reference (lookup via GET /customers/lookup.json);
/// 2. a stable subscription reference (lookup via GET /subscriptions/lookup.json
///    and the customer's subscription list);
/// 3. a fresh, random top-level uniqueness_token on each POST (Maxio spends a token
///    even when a request fails validation, so it must never be reused after an error;
///    a repeated token returns 409, which we resolve by re-reading state).
///
/// A process-wide per-user+plan lock closes the read-then-write race for concurrent
/// double-clicks within one API instance; Maxio's unique customer/subscription
/// references are the cross-instance safety net and the authoritative result.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private readonly IMaxioClient _client;
    private readonly SubscriptionIdempotencyLock _idempotencyLock;
    private readonly string _familyHandle;

    public SubscriptionService(
        IMaxioClient client,
        SubscriptionIdempotencyLock idempotencyLock,
        IOptions<MaxioSettings> options)
    {
        _client = client;
        _idempotencyLock = idempotencyLock;
        _familyHandle = options.Value.ProductFamilyHandle;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var products = await _client.ListFamilyProductsAsync(_familyHandle, cancellationToken);
        return products
            .Where(p => p.ArchivedAt is null)
            .Select(MapPlan)
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<SubscriptionResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new UnauthorizedAccessException("A signed-in user is required to subscribe.");
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionPlanNotFoundException(planHandle ?? string.Empty);
        }

        var normalizedUser = userName.Trim().ToLowerInvariant();
        var normalizedPlan = planHandle.Trim().ToLowerInvariant();
        var key = $"{normalizedUser}:{normalizedPlan}";
        var lease = await _idempotencyLock.AcquireAsync(key, cancellationToken);
        try
        {
            // Resolve the plan against the configured family on every subscribe: numeric
            // IDs are unstable, and only the handle is a durable contract.
            var plans = await GetPlansAsync(cancellationToken);
            var plan = plans.FirstOrDefault(p =>
                string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));

            if (plan is null)
            {
                throw new SubscriptionPlanNotFoundException(planHandle);
            }

            if (plan.RequiresPaymentMethod)
            {
                throw new PaymentMethodRequiredException(plan.Handle);
            }

            var customerReference = CustomerReferenceFor(normalizedUser);
            var subscriptionReference = SubscriptionReferenceFor(normalizedUser, plan.Handle);

            var customer = await FindOrCreateCustomerAsync(customerReference, normalizedUser, cancellationToken);

            var existing = await FindExistingSubscriptionAsync(customer.Id, subscriptionReference, cancellationToken);
            if (existing is not null)
            {
                return new SubscriptionResult(MapSubscription(existing), CreatedNow: false);
            }

            MaxioSubscription created;
            try
            {
                created = await _client.CreateSubscriptionAsync(
                    customer.Id,
                    plan.Handle,
                    subscriptionReference,
                    Guid.NewGuid().ToString("D"),
                    cancellationToken);
            }
            catch (MaxioDuplicateSubmissionException)
            {
                // The first request was delivered but its response was lost. Maxio's
                // uniqueness_token prevents a second subscription; re-read state.
                existing = await FindExistingSubscriptionAsync(customer.Id, subscriptionReference, cancellationToken);
                if (existing is null)
                {
                    throw;
                }

                return new SubscriptionResult(MapSubscription(existing), CreatedNow: false);
            }
            catch (MaxioApiException ex) when (IsDuplicateReferenceError(ex))
            {
                // Maxio enforces unique subscription references. Another request
                // (or another API instance) got there first — replay its result.
                existing = await FindExistingSubscriptionAsync(customer.Id, subscriptionReference, cancellationToken);
                if (existing is null)
                {
                    throw;
                }

                return new SubscriptionResult(MapSubscription(existing), CreatedNow: false);
            }

            return new SubscriptionResult(MapSubscription(created), CreatedNow: true);
        }
        finally
        {
            lease.Dispose();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string userName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new UnauthorizedAccessException("A signed-in user is required to view subscriptions.");
        }

        var reference = CustomerReferenceFor(userName.Trim().ToLowerInvariant());
        var customer = await _client.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.Select(MapSubscription).ToList();
    }

    private async Task<MaxioCustomer> FindOrCreateCustomerAsync(
        string reference,
        string userName,
        CancellationToken cancellationToken)
    {
        var customer = await _client.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        var (email, firstName, lastName) = DeriveCustomerIdentity(userName);

        try
        {
            return await _client.CreateCustomerAsync(
                reference,
                email,
                firstName,
                lastName,
                Guid.NewGuid().ToString("D"),
                cancellationToken);
        }
        catch (MaxioDuplicateSubmissionException)
        {
            var recovered = await _client.FindCustomerByReferenceAsync(reference, cancellationToken);
            if (recovered is null)
            {
                throw;
            }

            return recovered;
        }
        catch (MaxioApiException ex) when (IsDuplicateReferenceError(ex))
        {
            // Another request created the customer first; reuse it (Maxio enforces
            // unique customer references).
            var recovered = await _client.FindCustomerByReferenceAsync(reference, cancellationToken);
            if (recovered is null)
            {
                throw;
            }

            return recovered;
        }
    }

    private static bool IsDuplicateReferenceError(MaxioApiException exception) =>
        exception.StatusCode == 422 && exception.Errors.Any(error =>
            error.Contains("reference", StringComparison.OrdinalIgnoreCase) &&
            error.Contains("unique", StringComparison.OrdinalIgnoreCase));

    private async Task<MaxioSubscription?> FindExistingSubscriptionAsync(
        int customerId,
        string reference,
        CancellationToken cancellationToken)
    {
        // The lookup is the cheapest exact read. The customer-scoped list is the
        // fallback for sites where subscription lookup is not enabled.
        try
        {
            var found = await _client.FindSubscriptionByReferenceAsync(reference, cancellationToken);
            if (found is not null)
            {
                return found;
            }
        }
        catch (MaxioApiException)
        {
            // Lookup is an optimization: if it fails or is unavailable on this site,
            // fall back to the documented customer-scoped subscription list.
        }

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customerId, cancellationToken);
        return subscriptions.FirstOrDefault(s =>
            string.Equals(s.Reference, reference, StringComparison.Ordinal));
    }

    private static SubscriptionPlanDto MapPlan(MaxioProduct product) => new()
    {
        Id = product.Id,
        Handle = product.Handle,
        Name = product.Name,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Price = product.PriceInCents / 100m,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit,
        RequiresPaymentMethod = product.RequireCreditCard
    };

    private static SubscriptionDto MapSubscription(MaxioSubscription subscription) => new()
    {
        Id = subscription.Id,
        Reference = subscription.Reference ?? string.Empty,
        PlanHandle = subscription.Product?.Handle ?? string.Empty,
        PlanName = subscription.Product?.Name ?? string.Empty,
        PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0,
        Price = (subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0) / 100m,
        State = subscription.State,
        // current_period_ends_at is the next regularly scheduled charge; next_assessment_at
        // is only a retry date when a renewal fails.
        NextBillingAt = subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
        MaxioCustomerId = subscription.Customer?.Id ?? 0,
        MaxioSubscriptionId = subscription.Id
    };

    private static string CustomerReferenceFor(string normalizedUserName) => $"eshop-user:{normalizedUserName}";

    private static string SubscriptionReferenceFor(string normalizedUserName, string planHandle) =>
        $"eshop-subscription:{normalizedUserName}:{planHandle.ToLowerInvariant()}";

    private static (string Email, string FirstName, string LastName) DeriveCustomerIdentity(string userName)
    {
        var email = userName.Contains('@') ? userName : $"{userName}@users.eshop.local";
        var localPart = email[..email.IndexOf('@')];
        var parts = localPart.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);

        var firstName = parts.Length > 0 ? Truncate(parts[0], 40) : "eShop";
        var lastName = parts.Length > 1 ? Truncate(parts[1], 40) : "Shopper";

        return (email, firstName, lastName);
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
