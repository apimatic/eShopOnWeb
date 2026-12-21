using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscribeResult(SubscriptionDto Subscription, bool AlreadySubscribed);

/// <summary>An expected failure that is mapped to an HTTP status by the endpoints.</summary>
public sealed class SubscriptionServiceException : Exception
{
    public SubscriptionServiceException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken);
    Task<SubscribeResult> SubscribeAsync(string identity, string planHandle, CancellationToken cancellationToken);
    Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string identity, CancellationToken cancellationToken);
}

public sealed class SubscriptionService : ISubscriptionService
{
    // Serializes subscribe attempts for one user inside this process. Maxio references are
    // deterministic, and a create that races another instance is resolved by re-lookup below.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> UserGates = new(StringComparer.Ordinal);

    private readonly IMaxioClient _maxio;
    private readonly MaxioOptions _options;

    public SubscriptionService(IMaxioClient maxio, IOptions<MaxioOptions> options)
    {
        _maxio = maxio;
        _options = options.Value;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken)
    {
        EnsureFamilyConfigured();

        var products = await _maxio.ListProductsForFamilyAsync(_options.ProductFamilyHandle.Trim(), cancellationToken);
        return products
            .Where(product => product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle))
            .Select(MapPlan)
            .OrderBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(string identity, string planHandle, CancellationToken cancellationToken)
    {
        EnsureFamilyConfigured();

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionServiceException(400, "Select a plan by providing its 'planHandle'.");
        }

        var requestedHandle = planHandle.Trim();
        var customerReference = SubscriptionReferences.ForCustomer(identity);
        var subscriptionReference = SubscriptionReferences.ForSubscription(identity);
        var gate = UserGates.GetOrAdd(customerReference, _ => new SemaphoreSlim(1, 1));

        await gate.WaitAsync(cancellationToken);
        try
        {
            // Idempotency: a repeat request (including a double-click) returns the existing
            // subscription instead of enrolling the user a second time.
            var existing = await _maxio.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
            if (existing is not null)
            {
                var currentHandle = existing.Product?.Handle;
                if (!string.IsNullOrWhiteSpace(currentHandle)
                    && !string.Equals(currentHandle, requestedHandle, StringComparison.OrdinalIgnoreCase))
                {
                    throw new SubscriptionServiceException(
                        409,
                        $"You already have a subscription to '{existing.Product?.Name ?? currentHandle}'. " +
                        "Cancel it before subscribing to a different plan.");
                }

                return new SubscribeResult(MapSubscription(existing), AlreadySubscribed: true);
            }

            var customer = await EnsureCustomerAsync(identity, customerReference, cancellationToken);

            var plan = (await _maxio.ListProductsForFamilyAsync(_options.ProductFamilyHandle.Trim(), cancellationToken))
                .FirstOrDefault(product => product.ArchivedAt is null
                    && string.Equals(product.Handle, requestedHandle, StringComparison.OrdinalIgnoreCase));

            if (plan?.Handle is null)
            {
                throw new SubscriptionServiceException(404, $"Plan '{requestedHandle}' is not available in the configured Maxio product family.");
            }

            if (plan.RequireCreditCard)
            {
                throw new SubscriptionServiceException(
                    400,
                    $"Plan '{requestedHandle}' requires payment details; collecting payment profiles is not part of this integration.");
            }

            MaxioSubscription created;
            try
            {
                created = await _maxio.CreateSubscriptionAsync(plan.Handle, customer.Id, subscriptionReference, cancellationToken);
            }
            catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                // Another instance may have created the subscription between lookup and create.
                var raced = await _maxio.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
                if (raced is null)
                {
                    throw;
                }

                return new SubscribeResult(MapSubscription(raced), AlreadySubscribed: true);
            }

            return new SubscribeResult(MapSubscription(created), AlreadySubscribed: false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string identity, CancellationToken cancellationToken)
    {
        var customer = await _maxio.FindCustomerByReferenceAsync(SubscriptionReferences.ForCustomer(identity), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .Select(MapSubscription)
            .OrderByDescending(subscription => subscription.CreatedAt)
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(string identity, string reference, CancellationToken cancellationToken)
    {
        var existing = await _maxio.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var (firstName, lastName) = SubscriptionReferences.DeriveName(identity);
        try
        {
            return await _maxio.CreateCustomerAsync(firstName, lastName, identity, reference, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict)
        {
            // The spec guarantees a single customer per reference; resolve a concurrent create.
            var raced = await _maxio.FindCustomerByReferenceAsync(reference, cancellationToken);
            if (raced is null)
            {
                throw;
            }

            return raced;
        }
    }

    private void EnsureFamilyConfigured()
    {
        if (!_options.HasProductFamily)
        {
            throw new MaxioConfigurationException("Maxio:ProductFamilyHandle is not configured.");
        }
    }

    private static SubscriptionPlanDto MapPlan(MaxioProduct product) => new()
    {
        Id = product.Id,
        Handle = product.Handle ?? string.Empty,
        Name = product.Name ?? product.Handle ?? string.Empty,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Price = product.PriceInCents / 100m,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit ?? string.Empty,
        RequiresCreditCard = product.RequireCreditCard
    };

    private static SubscriptionDto MapSubscription(MaxioSubscription subscription)
    {
        var priceInCents = subscription.ProductPriceInCents != 0
            ? subscription.ProductPriceInCents
            : subscription.Product?.PriceInCents ?? 0;

        return new SubscriptionDto
        {
            Id = subscription.Id,
            Reference = subscription.Reference ?? string.Empty,
            CustomerId = subscription.Customer?.Id ?? 0,
            PlanHandle = subscription.Product?.Handle ?? string.Empty,
            PlanName = subscription.Product?.Name ?? string.Empty,
            PriceInCents = priceInCents,
            Price = priceInCents / 100m,
            State = subscription.State ?? string.Empty,
            // Spec: current_period_ends_at is the next regularly scheduled charge;
            // next_assessment_at is the retry date when a renewal payment failed.
            NextBillingDate = subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            NextAssessmentAt = subscription.NextAssessmentAt,
            CreatedAt = subscription.CreatedAt,
            ActivatedAt = subscription.ActivatedAt
        };
    }
}
