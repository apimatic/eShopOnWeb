using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Specifications;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.MaxioBilling.Models;

namespace Microsoft.eShopWeb.MaxioBilling;

/// <summary>
/// Default <see cref="ISubscriptionManager"/> implementation.
///
/// Idempotency strategy (verified against the Maxio API):
///  - Customers are keyed by a deterministic <c>reference</c> ("eshop-{userId}"). Maxio
///    enforces reference uniqueness, so a double-click can never create two customers:
///    the loser of the race gets HTTP 422 and re-resolves via lookup.
///  - Subscriptions are keyed by a deterministic reference per (user, plan, generation):
///    "eshopsub-{userId}-{planHandle}-g{n}". An existing subscription whose state is not
///    end-of-life is returned as-is (idempotent replay). When the found subscription is
///    end-of-life (canceled/expired/...), the next generation is used, which supports
///    re-subscribing after cancellation. The create request also carries a
///    uniqueness_token so a retried request is rejected with HTTP 409 instead of creating
///    a duplicate; both 409 and reference-conflict 422 are resolved by looking the
///    subscription up by reference.
/// </summary>
public class SubscriptionManager : ISubscriptionManager
{
    private const int MaxReferenceGenerations = 25;

    private static readonly HashSet<string> EndOfLifeStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create",
        "trial_ended",
    };

    private readonly IMaxioBillingClient _client;
    private readonly IRepository<UserSubscription> _repository;
    private readonly MaxioOptions _options;
    private readonly ILogger<SubscriptionManager> _logger;

    public SubscriptionManager(
        IMaxioBillingClient client,
        IRepository<UserSubscription> repository,
        IOptions<MaxioOptions> options,
        ILogger<SubscriptionManager> logger)
    {
        _client = client;
        _repository = repository;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanInfo>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var products = await _client.GetPlansAsync(cancellationToken);
        return products.Select(MapPlan).ToList();
    }

    public async Task<SubscribeOutcome> SubscribeAsync(SubscriptionUserInfo user, string planHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(planHandle));
        }

        var plan = await _client.GetPlanByHandleAsync(planHandle, cancellationToken)
            ?? throw new PlanNotFoundException(planHandle);

        if (plan.ArchivedAt is not null)
        {
            throw new PlanNotFoundException(planHandle);
        }

        // Guard against handles that exist on the site but in a different product family.
        if (!string.Equals(plan.ProductFamily?.Handle, _options.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase))
        {
            throw new PlanNotFoundException(planHandle);
        }

        var customer = await FindOrCreateCustomerAsync(user, cancellationToken);

        for (var generation = 1; generation <= MaxReferenceGenerations; generation++)
        {
            var reference = BuildSubscriptionReference(user.UserId, plan.Handle!, generation);

            var existing = await _client.FindSubscriptionByReferenceAsync(reference, cancellationToken);
            if (existing is not null)
            {
                if (!IsEndOfLife(existing.State))
                {
                    _logger.LogInformation(
                        "User {UserId} already has subscription {SubscriptionId} for plan {PlanHandle}; returning it without creating a new one.",
                        user.UserId, existing.Id, plan.Handle);

                    await TryRecordMappingAsync(user, customer, existing, cancellationToken);
                    return new SubscribeOutcome(MapSubscription(existing), customer.Id, Created: false);
                }

                _logger.LogInformation(
                    "User {UserId} has an end-of-life subscription {SubscriptionId} (state {State}) for plan {PlanHandle}; re-enrolling in generation {Generation}.",
                    user.UserId, existing.Id, existing.State, plan.Handle, generation + 1);

                continue;
            }

            try
            {
                var created = await _client.CreateSubscriptionAsync(
                    new MaxioSubscriptionToCreate
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customer.Id,
                        PaymentCollectionMethod = _options.PaymentCollectionMethod,
                        Reference = reference,
                    },
                    Guid.NewGuid().ToString(),
                    cancellationToken);

                _logger.LogInformation(
                    "Created Maxio subscription {SubscriptionId} (state {State}) for user {UserId} on plan {PlanHandle}.",
                    created.Id, created.State, user.UserId, plan.Handle);

                await TryRecordMappingAsync(user, customer, created, cancellationToken);
                return new SubscribeOutcome(MapSubscription(created), customer.Id, Created: true);
            }
            catch (MaxioApiException ex) when (ex.StatusCode == StatusCodes.Conflict)
            {
                // The uniqueness token was spent: an earlier request with the same token was
                // received. Maxio does not replay responses, so resolve the outcome by reference.
                _logger.LogWarning(
                    "Duplicate submission (HTTP 409) while creating subscription for user {UserId}; resolving by reference {Reference}.",
                    user.UserId, reference);

                var resolved = await ResolveOrCreateFallbackAsync(reference, user, customer, plan, generation, cancellationToken);
                if (resolved is not null)
                {
                    return resolved;
                }
            }
            catch (MaxioApiException ex) when (ex.StatusCode == StatusCodes.UnprocessableEntity && IsReferenceConflict(ex))
            {
                // Lost a race with a concurrent create that used the same reference.
                var resolved = await ResolveOrCreateFallbackAsync(reference, user, customer, plan, generation, cancellationToken);
                if (resolved is not null)
                {
                    return resolved;
                }
            }
            // Any other MaxioApiException propagates to the caller.
        }

        throw new InvalidOperationException(
            $"Could not allocate a subscription reference for user '{user.UserId}' and plan '{planHandle}' after {MaxReferenceGenerations} generations.");
    }

    public async Task<IReadOnlyList<SubscriptionInfo>> ListMySubscriptionsAsync(SubscriptionUserInfo user, CancellationToken cancellationToken = default)
    {
        var customer = await _client.FindCustomerByReferenceAsync(BuildCustomerReference(user.UserId), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionInfo>();
        }

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);

        foreach (var subscription in subscriptions)
        {
            await TryRecordMappingAsync(user, customer, subscription, cancellationToken);
        }

        return subscriptions.Select(MapSubscription).ToList();
    }

    private async Task<MaxioCustomer> FindOrCreateCustomerAsync(SubscriptionUserInfo user, CancellationToken cancellationToken)
    {
        var reference = BuildCustomerReference(user.UserId);

        var existing = await _client.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            var (firstName, lastName) = SplitNameFromEmail(user.Email);
            return await _client.CreateCustomerAsync(
                new MaxioCustomerToCreate
                {
                    Reference = reference,
                    Email = user.Email,
                    FirstName = firstName,
                    LastName = lastName,
                },
                cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == StatusCodes.UnprocessableEntity && IsReferenceConflict(ex))
        {
            // A concurrent request already created the customer; re-resolve by reference.
            var resolved = await _client.FindCustomerByReferenceAsync(reference, cancellationToken);
            if (resolved is not null)
            {
                return resolved;
            }

            throw;
        }
    }

    /// <summary>
    /// After a duplicate/conflict response, tries to resolve the subscription by reference.
    /// Returns null when the reference holds no usable subscription, so the caller can move
    /// on to the next generation.
    /// </summary>
    private async Task<SubscribeOutcome?> ResolveOrCreateFallbackAsync(
        string reference,
        SubscriptionUserInfo user,
        MaxioCustomer customer,
        MaxioProduct plan,
        int generation,
        CancellationToken cancellationToken)
    {
        var resolved = await _client.FindSubscriptionByReferenceAsync(reference, cancellationToken);
        if (resolved is null || IsEndOfLife(resolved.State))
        {
            return null;
        }

        await TryRecordMappingAsync(user, customer, resolved, cancellationToken);
        return new SubscribeOutcome(MapSubscription(resolved), customer.Id, Created: false);
    }

    /// <summary>
    /// Best-effort persistence of the userId ↔ subscription mapping. Maxio remains the
    /// system of record, so a local persistence failure must not fail the request.
    /// </summary>
    private async Task TryRecordMappingAsync(
        SubscriptionUserInfo user,
        MaxioCustomer customer,
        MaxioSubscription subscription,
        CancellationToken cancellationToken)
    {
        try
        {
            var existing = await _repository.ListAsync(
                new UserSubscriptionByMaxioSubscriptionIdSpecification(subscription.Id),
                cancellationToken);

            var row = existing.FirstOrDefault();
            if (row is null)
            {
                row = new UserSubscription(
                    user.UserId,
                    subscription.Product?.Handle ?? string.Empty,
                    customer.Id,
                    subscription.Id,
                    subscription.State ?? "unknown",
                    subscription.ProductPriceInCents,
                    subscription.NextAssessmentAt);

                await _repository.AddAsync(row, cancellationToken);
            }
            else
            {
                row.Update(
                    subscription.State ?? row.State,
                    subscription.ProductPriceInCents,
                    subscription.NextAssessmentAt);

                await _repository.UpdateAsync(row, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Failed to record the local user-subscription mapping for Maxio subscription {SubscriptionId}.",
                subscription.Id);
        }
    }

    private static string BuildCustomerReference(string userId) => $"eshop-{userId}";

    /// <summary>
    /// Maxio requires non-blank first/last names on customers. eShopOnWeb identity users
    /// only carry a user name/email, so derive names from the email's local part:
    /// "jane.doe@contoso.com" → ("jane", "doe"); "demouser" → ("demouser", "demouser").
    /// </summary>
    public static (string FirstName, string LastName) SplitNameFromEmail(string? email)
    {
        var localPart = string.IsNullOrWhiteSpace(email) ? "eshop user" : email!.Split('@')[0];
        var parts = localPart.Split(new[] { '.', '-', '_' }, StringSplitOptions.RemoveEmptyEntries);

        return parts.Length >= 2
            ? (parts[0], parts[parts.Length - 1])
            : (localPart, localPart);
    }

    private static string BuildSubscriptionReference(string userId, string planHandle, int generation) =>
        $"eshopsub-{userId}-{planHandle}-g{generation}";

    private static bool IsEndOfLife(string? state) =>
        state is not null && EndOfLifeStates.Contains(state);

    private static bool IsReferenceConflict(MaxioApiException ex) =>
        ex.Errors.Any(error => error.Contains("must be unique", StringComparison.OrdinalIgnoreCase));

    private static SubscriptionPlanInfo MapPlan(MaxioProduct product) =>
        new(
            product.Id,
            product.Handle ?? string.Empty,
            product.Name,
            product.Description,
            product.PriceInCents,
            product.Interval,
            product.IntervalUnit,
            product.RequireCreditCard);

    private static SubscriptionInfo MapSubscription(MaxioSubscription subscription) =>
        new(
            subscription.Id,
            subscription.State ?? "unknown",
            subscription.Product?.Handle,
            subscription.Product?.Name,
            subscription.ProductPriceInCents,
            subscription.Product?.Interval ?? 0,
            subscription.Product?.IntervalUnit,
            subscription.Currency,
            subscription.CurrentPeriodStartedAt,
            subscription.CurrentPeriodEndsAt,
            subscription.NextAssessmentAt,
            subscription.CreatedAt,
            subscription.CancelAtEndOfPeriod ?? false);

    private static class StatusCodes
    {
        public const int Conflict = 409;
        public const int UnprocessableEntity = 422;
    }
}