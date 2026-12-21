using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Maxio.WireModels;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>Supervises the subscribe flow using Maxio as the system of record.
/// Deterministic references let repeated requests find the same Maxio customer
/// and subscription instead of creating duplicates.</summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private readonly IMaxioClient _client;
    private readonly IOptions<MaxioSettings> _settings;
    private readonly ILogger<SubscriptionService> _logger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _subscribeLocks = new(StringComparer.Ordinal);

    public SubscriptionService(IMaxioClient client, IOptions<MaxioSettings> settings, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var products = await _client.ListProductsForFamilyAsync(_settings.Value.ProductFamilyHandle, cancellationToken);

        return products
            .Where(product => product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle))
            .Select(product => new SubscriptionPlan(
                product.Id,
                product.Handle!,
                product.Name,
                product.Description,
                product.DefaultProductPricePointId != 0 ? product.DefaultProductPricePointId : product.ProductPricePointId,
                product.PriceInCents,
                FormatInterval(product.Interval, product.IntervalUnit),
                product.RequireCreditCard))
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(string userId, string email, string? planHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new ArgumentException("A user identity is required.", nameof(userId));
        }

        var plans = await ListPlansAsync(cancellationToken);
        // A catalog-neutral default: the flagship (highest-priced) plan that can
        // actually be enrolled without capturing a payment method. No plan
        // handle or id is hard-coded, so another site's catalog works unchanged.
        var plan = string.IsNullOrWhiteSpace(planHandle)
            ? plans.Where(p => !p.RequiresPaymentMethod)
                   .OrderByDescending(p => p.PriceInCents)
                   .FirstOrDefault()
            : plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));

        if (plan is null)
        {
            throw new KeyNotFoundException("The requested subscription plan is not available.");
        }

        if (plan.RequiresPaymentMethod)
        {
            throw new InvalidOperationException("This plan requires a payment method and cannot be enrolled from this endpoint.");
        }

        var subscriptionReference = BuildSubscriptionReference(userId, plan.Handle);
        var gate = _subscribeLocks.GetOrAdd(subscriptionReference, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            // Serialize duplicate clicks in this process, and use the Maxio
            // subscription reference as the cross-request source of truth.
            var existing = await _client.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
            if (existing is not null)
            {
                _logger.LogInformation("Returning existing subscription {SubscriptionId} for reference {Reference}", existing.Id, subscriptionReference);
                return new SubscribeResult(ToView(existing, plan), Created: false);
            }

            var customer = await EnsureCustomerAsync(userId, email, cancellationToken);
            var created = await _client.CreateSubscriptionAsync(new CreateSubscriptionBody
            {
                ProductHandle = plan.Handle,
                CustomerId = customer.Id,
                PaymentCollectionMethod = "remittance",
                Reference = subscriptionReference
            }, cancellationToken);

            _logger.LogInformation("Created subscription {SubscriptionId} for Maxio customer {CustomerId}", created.Id, customer.Id);
            return new SubscribeResult(ToView(created, plan), Created: true);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionView>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new ArgumentException("A user identity is required.", nameof(userId));
        }

        var customer = await _client.FindCustomerByReferenceAsync(BuildCustomerReference(userId), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionView>();
        }

        var plans = await ListPlansAsync(cancellationToken);
        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);

        return subscriptions
            .Where(subscription => subscription.Customer?.Id == customer.Id
                || subscription.Customer is null
                || subscription.Customer.Reference == BuildCustomerReference(userId))
            .Select(subscription => ToView(subscription, FindPlan(plans, subscription.Product)))
            .OrderByDescending(subscription => subscription.CreatedAt)
            .ToList();
    }

    private async Task<Customer> EnsureCustomerAsync(string userId, string email, CancellationToken cancellationToken)
    {
        var reference = BuildCustomerReference(userId);
        var existing = await _client.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            return await _client.CreateCustomerAsync(new CreateCustomerBody
            {
                FirstName = FirstNameFrom(email),
                LastName = "eShopOnWeb",
                Email = email,
                Reference = reference
            }, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // Maxio enforces uniqueness on customer reference; a concurrent
            // request from another process may have won the race.
            var raced = await _client.FindCustomerByReferenceAsync(reference, cancellationToken);
            if (raced is not null)
            {
                return raced;
            }

            throw;
        }
    }

    private static SubscriptionView ToView(Subscription subscription, SubscriptionPlan? fallback)
    {
        var product = subscription.Product;
        var priceInCents = subscription.ProductPriceInCents != 0
            ? subscription.ProductPriceInCents
            : product?.PriceInCents ?? fallback?.PriceInCents ?? 0;
        var interval = product is not null
            ? FormatInterval(product.Interval, product.IntervalUnit)
            : fallback?.BillingInterval ?? string.Empty;

        return new SubscriptionView(
            subscription.Id,
            subscription.Customer?.Id ?? 0,
            subscription.State,
            product?.Id ?? fallback?.ProductId ?? 0,
            product?.Handle ?? fallback?.Handle ?? string.Empty,
            product?.Name ?? fallback?.Name ?? string.Empty,
            priceInCents,
            subscription.Currency ?? string.Empty,
            interval,
            ParseDate(subscription.CurrentPeriodEndsAt) ?? ParseDate(subscription.NextAssessmentAt),
            ParseDate(subscription.CreatedAt),
            subscription.Reference);
    }

    private static SubscriptionPlan? FindPlan(IReadOnlyList<SubscriptionPlan> plans, Product? product)
    {
        if (product is null)
        {
            return null;
        }

        return plans.FirstOrDefault(plan => plan.ProductId == product.Id)
            ?? plans.FirstOrDefault(plan => string.Equals(plan.Handle, product.Handle, StringComparison.OrdinalIgnoreCase));
    }

    private static string FormatInterval(int interval, string? unit)
    {
        if (interval <= 0 || string.IsNullOrWhiteSpace(unit))
        {
            return string.Empty;
        }

        return $"{interval} {unit}";
    }

    private static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;
    }

    private static string FirstNameFrom(string? email)
    {
        var localPart = email?.Split('@')[0];
        return string.IsNullOrWhiteSpace(localPart) || localPart.Length > 50
            ? "eShopOnWeb"
            : localPart;
    }

    private static string BuildCustomerReference(string userId) => $"eshop-user:{userId}";

    private static string BuildSubscriptionReference(string userId, string planHandle) => $"eshop-user:{userId}:{planHandle}";
}
