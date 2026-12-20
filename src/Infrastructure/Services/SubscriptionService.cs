using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services;

/// <summary>
/// Subscription orchestration on top of Maxio Advanced Billing. Maxio is the system of
/// record: identity correlation uses the customer's unique <c>reference</c>, derived
/// from the JWT email, so no local user-to-customer table can drift out of sync.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> SubscribeGates = new();
    private static readonly HashSet<string> TerminalStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create"
    };
    private const int MaxConcurrentPricePointRequests = 4;

    private readonly MaxioApiClient _maxio;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioApiClient maxio, IOptions<MaxioSettings> options, ILogger<SubscriptionService> logger)
    {
        _maxio = maxio;
        _settings = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        EnsureProductFamilyConfigured();

        var products = await _maxio.ListProductsInFamilyAsync(_settings.ProductFamilyHandle, cancellationToken);
        var candidates = products
            .Where(p => !string.IsNullOrWhiteSpace(p.Handle) && p.ArchivedAt is null && !p.RequireCreditCard)
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        using var throttle = new SemaphoreSlim(MaxConcurrentPricePointRequests);
        var tasks = candidates.Select(async product =>
        {
            await throttle.WaitAsync(cancellationToken);
            try
            {
                var pricePoints = await _maxio.ListPricePointsAsync(product.Id, cancellationToken);
                var pricePoint = SelectPricePoint(product, pricePoints);
                if (pricePoint is null)
                {
                    _logger.LogWarning("Skipping product {ProductHandle}: no usable price point found.", product.Handle);
                    return null;
                }
                return ToPlan(product, pricePoint);
            }
            finally
            {
                throttle.Release();
            }
        });

        var plans = await Task.WhenAll(tasks);
        return plans.Where(p => p is not null).Select(p => p!).ToList();
    }

    public async Task<SubscriptionResult> SubscribeAsync(string userEmail, string? planHandle, CancellationToken cancellationToken = default)
    {
        var email = NormalizeEmail(userEmail);
        var requestedHandle = planHandle?.Trim();
        if (string.IsNullOrWhiteSpace(requestedHandle))
        {
            throw new SubscriptionPlanNotFoundException(string.Empty);
        }

        // Serializes double-clicks (and retry storms) for the same shopper. Maxio's unique
        // customer reference is the cross-process guard; there is no idempotency-key
        // operation in the spec, so a second call reuses whatever Maxio already has.
        var gate = SubscribeGates.GetOrAdd(email, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var plans = await GetPlansAsync(cancellationToken);
            var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, requestedHandle, StringComparison.OrdinalIgnoreCase))
                ?? throw new SubscriptionPlanNotFoundException(requestedHandle);

            var customer = await EnsureCustomerAsync(email, cancellationToken);
            var subscriptions = await _maxio.ListSubscriptionsAsync(customer.Id, cancellationToken);

            var existing = subscriptions.FirstOrDefault(s => IsActive(s.State) && MatchesPlan(s, plan));
            if (existing is null)
            {
                var subscriptionReference = SubscriptionReference(email, plan.Handle);
                var byReference = await _maxio.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
                if (byReference is not null && byReference.Customer?.Id == customer.Id &&
                    IsActive(byReference.State) && MatchesPlan(byReference, plan))
                {
                    existing = byReference;
                }
            }

            if (existing is not null)
            {
                _logger.LogInformation("Subscription already exists for {Email} on {PlanHandle}; returning it instead of creating another.",
                    email, plan.Handle);
                return new SubscriptionResult { Created = false, Subscription = ToDetails(existing, plans) };
            }

            var created = await _maxio.CreateSubscriptionAsync(
                customer.Id, plan.ProductId, plan.PricePointId, SubscriptionReference(email, plan.Handle),
                ComputeNextBillingDate(plan), cancellationToken);
            return new SubscriptionResult { Created = true, Subscription = ToDetails(created, plans) };
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> GetMySubscriptionsAsync(string userEmail, CancellationToken cancellationToken = default)
    {
        EnsureProductFamilyConfigured();
        var email = NormalizeEmail(userEmail);
        var customer = await _maxio.FindCustomerByReferenceAsync(CustomerReference(email), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        var subscriptions = await _maxio.ListSubscriptionsAsync(customer.Id, cancellationToken);
        var ownSubscriptions = subscriptions
            .Where(s => s.Customer is null || s.Customer.Id == customer.Id)
            .Where(s => IsActive(s.State))
            .ToList();
        if (ownSubscriptions.Count == 0)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        var plans = await GetPlansAsync(cancellationToken);
        return ownSubscriptions.Select(s => ToDetails(s, plans)).ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(string email, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(email);
        var customer = await _maxio.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        try
        {
            return await _maxio.CreateCustomerAsync(email, reference, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict)
        {
            // A concurrent request may have won the race on Maxio's unique reference.
            var raced = await _maxio.FindCustomerByReferenceAsync(reference, cancellationToken);
            if (raced is not null)
            {
                return raced;
            }
            throw;
        }
    }

    private void EnsureProductFamilyConfigured()
    {
        if (string.IsNullOrWhiteSpace(_settings.ProductFamilyHandle))
        {
            throw new MaxioApiException(HttpStatusCode.ServiceUnavailable,
                "Maxio is not configured: 'Maxio:ProductFamilyHandle' is missing.");
        }
    }

    private static string NormalizeEmail(string userEmail)
    {
        if (string.IsNullOrWhiteSpace(userEmail))
        {
            throw new ArgumentException("An authenticated user email is required.", nameof(userEmail));
        }
        return userEmail.Trim().ToLowerInvariant();
    }

    // Maxio guarantees uniqueness of customer references; the prefix keeps eShopOnWeb
    // identities separate from any other system using the same Maxio site.
    private static string CustomerReference(string normalizedEmail) => "eshop:" + normalizedEmail;

    private static string SubscriptionReference(string normalizedEmail, string planHandle) =>
        "eshop:" + normalizedEmail + ":" + planHandle.ToLowerInvariant();

    private static bool IsActive(string? state) =>
        !string.IsNullOrWhiteSpace(state) && !TerminalStates.Contains(state);

    private static bool MatchesPlan(MaxioSubscription subscription, SubscriptionPlan plan) =>
        subscription.Product?.Id == plan.ProductId;

    private static MaxioPricePoint? SelectPricePoint(MaxioProduct product, List<MaxioPricePoint> pricePoints)
    {
        var usable = pricePoints.Where(p => p.ArchivedAt is null).ToList();
        if (usable.Count == 0)
        {
            return null;
        }

        return usable.FirstOrDefault(p => p.Id == product.DefaultProductPricePointId)
            ?? usable.FirstOrDefault(p => p.Id == product.ProductPricePointId)
            ?? usable.FirstOrDefault(p => p.Type is "default" or "catalog")
            ?? usable.FirstOrDefault();
    }

    private static SubscriptionPlan ToPlan(MaxioProduct product, MaxioPricePoint pricePoint)
    {
        var price = pricePoint.PriceInCents ?? product.PriceInCents ?? 0;
        return new SubscriptionPlan
        {
            ProductId = product.Id,
            PricePointId = pricePoint.Id,
            Handle = product.Handle ?? string.Empty,
            Name = product.Name ?? product.Handle ?? string.Empty,
            Description = product.Description,
            PricePointHandle = pricePoint.Handle ?? string.Empty,
            Price = price / 100m,
            Currency = ResolveCurrency(pricePoint),
            Interval = (pricePoint.Interval ?? product.Interval ?? 0).ToString(),
            IntervalUnit = pricePoint.IntervalUnit ?? product.IntervalUnit ?? string.Empty
        };
    }

    private static DateTimeOffset ComputeNextBillingDate(SubscriptionPlan plan)
    {
        // One billing interval from now. The spec guarantees no payment capture when
        // next_billing_at is in the future, so no card/3-DS flow is required.
        var now = DateTimeOffset.UtcNow;
        return int.TryParse(plan.Interval, out var interval) && interval > 0
            ? plan.IntervalUnit switch
            {
                "day" => now.AddDays(interval),
                "month" => now.AddMonths(interval),
                _ => now.AddMonths(1)
            }
            : now.AddMonths(1);
    }

    private static string ResolveCurrency(MaxioPricePoint pricePoint) =>
        pricePoint.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Role, "baseline", StringComparison.OrdinalIgnoreCase))?.Currency
        ?? pricePoint.CurrencyPrices?.FirstOrDefault()?.Currency
        ?? "USD";

    private static SubscriptionDetails ToDetails(MaxioSubscription subscription, IReadOnlyList<SubscriptionPlan> plans)
    {
        var plan = plans.FirstOrDefault(p => p.ProductId == subscription.Product?.Id);
        var pricePointHandle = plans.FirstOrDefault(p => p.PricePointId == subscription.ProductPricePointId)?.PricePointHandle
            ?? string.Empty;
        return new SubscriptionDetails
        {
            Id = subscription.Id,
            State = subscription.State ?? string.Empty,
            PlanHandle = plan?.Handle ?? subscription.Product?.Handle ?? string.Empty,
            PlanName = plan?.Name ?? subscription.Product?.Name ?? string.Empty,
            PricePointHandle = pricePointHandle,
            Price = (subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0) / 100m,
            Currency = subscription.Currency ?? plan?.Currency ?? "USD",
            Interval = subscription.Product?.Interval?.ToString() ?? plan?.Interval ?? string.Empty,
            IntervalUnit = subscription.Product?.IntervalUnit ?? plan?.IntervalUnit ?? string.Empty,
            // The spec's response field current_period_ends_at is the next scheduled charge.
            NextBillingDate = subscription.CurrentPeriodEndsAt,
            CreatedAt = subscription.CreatedAt ?? DateTimeOffset.UtcNow
        };
    }
}
