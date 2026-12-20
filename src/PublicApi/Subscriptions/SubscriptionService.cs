using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Orchestrates subscriptions with Maxio as the billing system of record.
/// The eShop user id is mapped to a Maxio customer by a deterministic customer
/// reference, so the mapping survives application restarts without a second store.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private static readonly string[] TerminalStates = { "canceled", "expired" };

    private readonly IMaxioClient _maxio;
    private readonly ILogger<SubscriptionService> _logger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    public SubscriptionService(IMaxioClient maxio, ILogger<SubscriptionService> logger)
    {
        _maxio = maxio;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await _maxio.ListPlansAsync(cancellationToken);
        return products.Select(ToPlanDto).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(SubscriptionShopper shopper, string planHandle,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(planHandle));
        }

        var plans = await _maxio.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(product =>
            string.Equals(product.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase));

        if (plan is null)
        {
            throw new PlanNotFoundException(planHandle);
        }

        // Serialize concurrent subscribe attempts for the same shopper and plan
        // inside this process; Maxio's uniqueness token covers other instances.
        var gate = _locks.GetOrAdd($"{shopper.UserId}:{plan.Handle}", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);

        try
        {
            var customer = await EnsureCustomerAsync(shopper, cancellationToken);
            var existing = FindSubscription((await _maxio.ListSubscriptionsAsync(customer.Id, cancellationToken)), plan);
            if (existing is not null)
            {
                _logger.LogInformation("Shopper {UserId} already subscribes to {PlanHandle}; returning existing subscription {SubscriptionId}.",
                    shopper.UserId, plan.Handle, existing.Id);
                return new SubscribeResult(ToSubscriptionDto(existing), Created: false);
            }

            var reference = SubscriptionReference(shopper.UserId, plan.Handle);
            var uniquenessToken = UniquenessToken(CustomerReference(shopper.UserId), plan.Handle);

            MaxioSubscription created;
            try
            {
                created = await _maxio.CreateSubscriptionAsync(customer.Id, plan.Handle, reference,
                    uniquenessToken, cancellationToken);
            }
            catch (MaxioDuplicateSubmissionException)
            {
                // The token was already used. The first attempt may still be in
                // flight on another instance, so reconcile for a short period
                // before deciding that the earlier attempt really failed.
                var reconciled = await FindSubscriptionWithRetryAsync(customer.Id, plan, cancellationToken);
                if (reconciled is not null)
                {
                    return new SubscribeResult(ToSubscriptionDto(reconciled), Created: false);
                }

                try
                {
                    created = await _maxio.CreateSubscriptionAsync(customer.Id, plan.Handle, reference,
                        Guid.NewGuid().ToString("N"), cancellationToken);
                }
                catch (MaxioDuplicateSubmissionException ex)
                {
                    throw new SubscriptionConflictException(
                        "The subscription could not be confirmed after duplicate submission protection. " +
                        "Please retry from the account page.", ex);
                }
            }

            _logger.LogInformation("Created subscription {SubscriptionId} for shopper {UserId} on {PlanHandle}.",
                created.Id, shopper.UserId, plan.Handle);
            return new SubscribeResult(ToSubscriptionDto(created), Created: true);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(SubscriptionShopper shopper,
        CancellationToken cancellationToken)
    {
        var customer = await _maxio.FindCustomerByReferenceAsync(CustomerReference(shopper.UserId), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _maxio.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.Select(ToSubscriptionDto)
            .OrderByDescending(subscription => subscription.Id)
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(SubscriptionShopper shopper,
        CancellationToken cancellationToken)
    {
        var reference = CustomerReference(shopper.UserId);
        var customer = await _maxio.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        var firstName = FirstName(shopper);
        try
        {
            // Maxio requires a non-empty last name; the Identity store has no
            // name fields, so use a neutral placeholder.
            return await _maxio.CreateCustomerAsync(reference, shopper.Email, firstName, "Shopper",
                Guid.NewGuid().ToString("N"), cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
        {
            // Another request may have created the customer concurrently; Maxio
            // enforces uniqueness of the customer reference.
            var raced = await _maxio.FindCustomerByReferenceAsync(reference, cancellationToken);
            if (raced is not null)
            {
                return raced;
            }

            throw;
        }
    }

    private async Task<MaxioSubscription?> FindSubscriptionWithRetryAsync(long customerId, MaxioProduct plan,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var subscriptions = await _maxio.ListSubscriptionsAsync(customerId, cancellationToken);
            var existing = FindSubscription(subscriptions, plan);
            if (existing is not null)
            {
                return existing;
            }

            if (attempt < 3)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200 * (attempt + 1)), cancellationToken);
            }
        }

        return null;
    }

    private static MaxioSubscription? FindSubscription(IReadOnlyList<MaxioSubscription> subscriptions,
        MaxioProduct plan)
    {
        return subscriptions.FirstOrDefault(subscription =>
            subscription.Product is not null &&
            string.Equals(subscription.Product.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase) &&
            !TerminalStates.Contains(subscription.State, StringComparer.OrdinalIgnoreCase));
    }

    private static string CustomerReference(string userId) => $"eshop:{userId}";

    private static string SubscriptionReference(string userId, string planHandle) => $"eshop:{userId}:{planHandle}";

    private static string FirstName(SubscriptionShopper shopper)
    {
        var localPart = shopper.DisplayName.Split('@')[0];
        var cleaned = new string(localPart.Where(char.IsLetterOrDigit).Take(50).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "eShop" : cleaned;
    }

    /// <summary>
    /// Maxio uniqueness tokens are recorded for at least 60 minutes. A stable
    /// token per user/plan/time window makes simultaneous double clicks collide
    /// server-side; a window change allows a legitimate later re-subscription.
    /// </summary>
    private static string UniquenessToken(string customerReference, string planHandle)
    {
        var window = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 300;
        var material = $"eshop-subscription-token|{customerReference}|{planHandle}|{window}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        return $"eshop-{Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    private static SubscriptionPlanDto ToPlanDto(MaxioProduct product) => new(
        product.Handle,
        product.Name,
        product.Description,
        product.PriceInCents,
        product.Interval,
        product.IntervalUnit,
        product.DefaultProductPricePointId,
        product.ProductPricePointHandle);

    private static SubscriptionDto ToSubscriptionDto(MaxioSubscription subscription) => new(
        subscription.Id,
        subscription.State,
        subscription.Product?.Handle ?? string.Empty,
        subscription.Product?.Name ?? string.Empty,
        subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0,
        subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
        subscription.ActivatedAt,
        subscription.Customer?.Id ?? 0,
        subscription.Reference,
        subscription.PaymentCollectionMethod);
}
