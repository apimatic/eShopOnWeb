using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionBillingService : ISubscriptionBillingService
{
    private static readonly HashSet<string> TerminalStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create",
        "trial_ended"
    };

    private readonly IMaxioBillingClient _maxioClient;
    private readonly SubscriptionOperationLock _operationLock;
    private readonly IMemoryCache _memoryCache;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(
        IMaxioBillingClient maxioClient,
        SubscriptionOperationLock operationLock,
        IMemoryCache memoryCache,
        ILogger<SubscriptionBillingService> logger)
    {
        _maxioClient = maxioClient;
        _operationLock = operationLock;
        _memoryCache = memoryCache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var products = await _maxioClient.ListProductsForFamilyAsync(cancellationToken);
        return products
            .Where(p => p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Handle))
            .OrderBy(p => p.PriceInCents)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(MapPlan)
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(ClaimsPrincipal user, string planHandle, CancellationToken cancellationToken = default)
    {
        var normalizedHandle = planHandle?.Trim();
        if (string.IsNullOrWhiteSpace(normalizedHandle))
        {
            throw new SubscriptionValidationException("A plan handle is required.");
        }

        var reference = SubscriptionIdentity.GetReference(user);
        using var operationGate = await _operationLock.AcquireAsync(reference, cancellationToken);

        var products = await _maxioClient.ListProductsForFamilyAsync(cancellationToken);
        var product = products.FirstOrDefault(p =>
            p.ArchivedAt is null &&
            !string.IsNullOrWhiteSpace(p.Handle) &&
            string.Equals(p.Handle, normalizedHandle, StringComparison.OrdinalIgnoreCase));

        if (product is null)
        {
            throw new SubscriptionPlanNotFoundException(normalizedHandle);
        }

        var customer = await EnsureCustomerAsync(user, reference, cancellationToken);
        var subscriptions = await _maxioClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);

        var existing = FindCurrentSubscription(subscriptions, product.Handle!);
        if (existing is not null)
        {
            _logger.LogInformation(
                "User {CustomerReference} already has subscription {SubscriptionId} for plan {PlanHandle}; returning existing subscription.",
                reference, existing.Id, product.Handle);
            return new SubscribeResult(MapSubscription(existing, product), customer.Id, reference, true);
        }

        var uniquenessToken = CreateUniquenessToken(
            $"subscription|{reference}|{product.Handle}|{string.Join(",", subscriptions.Select(s => s.Id).OrderBy(id => id))}");
        var paymentCollectionMethod = await ResolvePaymentCollectionMethodAsync(cancellationToken);

        var createRequest = new MaxioCreateSubscriptionRequest
        {
            CustomerId = customer.Id,
            ProductHandle = product.Handle,
            PaymentCollectionMethod = paymentCollectionMethod
        };

        try
        {
            var created = await _maxioClient.CreateSubscriptionAsync(createRequest, uniquenessToken, cancellationToken);

            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} for user {CustomerReference} on plan {PlanHandle}.",
                created.Id, reference, product.Handle);

            return new SubscribeResult(MapSubscription(created, product), customer.Id, reference, false);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            // A duplicate uniqueness token means the same subscribe request already succeeded
            // (e.g. a concurrent instance won the race). Re-read Maxio and return that subscription.
            var refreshed = await _maxioClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
            var recovered = FindCurrentSubscription(refreshed, product.Handle!);
            if (recovered is not null)
            {
                return new SubscribeResult(MapSubscription(recovered, product), customer.Id, reference, true);
            }

            // The token can also be held by a previous failed attempt. No matching subscription
            // exists, so retry once with a fresh token.
            var retryToken = CreateUniquenessToken($"{uniquenessToken}|retry|{Guid.NewGuid():N}");
            var created = await _maxioClient.CreateSubscriptionAsync(createRequest, retryToken, cancellationToken);
            return new SubscribeResult(MapSubscription(created, product), customer.Id, reference, false);
        }
    }

    private async Task<string> ResolvePaymentCollectionMethodAsync(CancellationToken cancellationToken)
    {
        var site = await _memoryCache.GetOrCreateAsync("maxio:site", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
            return await _maxioClient.GetSiteAsync(cancellationToken);
        });

        // Plans in this flow do not capture a card. Use invoice-style collection so Maxio
        // does not require a payment method on file at signup.
        return site?.RelationshipInvoicingEnabled == true ? "remittance" : "invoice";
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(ClaimsPrincipal user, CancellationToken cancellationToken = default)
    {
        var reference = SubscriptionIdentity.GetReference(user);
        var customer = await _maxioClient.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _maxioClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(s => s.Id)
            .Select(s => MapSubscription(s))
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(ClaimsPrincipal user, string reference, CancellationToken cancellationToken)
    {
        var existing = await _maxioClient.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var (firstName, lastName) = SubscriptionIdentity.GetName(user, reference);
        var email = SubscriptionIdentity.GetEmail(user, reference);

        try
        {
            var customer = await _maxioClient.CreateCustomerAsync(
                new MaxioCreateCustomerRequest
                {
                    FirstName = firstName,
                    LastName = lastName,
                    Email = email,
                    Organization = "eShopOnWeb",
                    Reference = reference
                },
                CreateUniquenessToken($"customer|{reference}"),
                cancellationToken);

            _logger.LogInformation("Created Maxio customer {CustomerId} for user {CustomerReference}.", customer.Id, reference);
            return customer;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict || ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // Another request may have created the customer with the same unique reference.
            var recovered = await _maxioClient.FindCustomerByReferenceAsync(reference, cancellationToken);
            if (recovered is not null)
            {
                return recovered;
            }

            if (ex.StatusCode == HttpStatusCode.Conflict)
            {
                // The token may be held by a previous failed attempt; retry once with a fresh one.
                var retryToken = CreateUniquenessToken($"customer|{reference}|retry|{Guid.NewGuid():N}");
                return await _maxioClient.CreateCustomerAsync(
                    new MaxioCreateCustomerRequest
                    {
                        FirstName = firstName,
                        LastName = lastName,
                        Email = email,
                        Organization = "eShopOnWeb",
                        Reference = reference
                    },
                    retryToken,
                    cancellationToken);
            }

            throw;
        }
    }

    private static MaxioSubscription? FindCurrentSubscription(IEnumerable<MaxioSubscription> subscriptions, string productHandle)
    {
        return subscriptions.FirstOrDefault(s =>
            !IsTerminal(s.State) &&
            string.Equals(s.Product?.Handle, productHandle, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsTerminal(string? state)
    {
        return !string.IsNullOrWhiteSpace(state) && TerminalStates.Contains(state);
    }

    private static SubscriptionPlanDto MapPlan(MaxioProduct product)
    {
        return new SubscriptionPlanDto
        {
            Id = product.Id,
            Handle = product.Handle ?? string.Empty,
            Name = product.Name ?? product.Handle ?? string.Empty,
            Description = product.Description,
            PriceInCents = product.PriceInCents,
            Price = product.PriceInCents / 100m,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit ?? string.Empty,
            TrialInterval = product.TrialInterval,
            TrialIntervalUnit = product.TrialIntervalUnit,
            TrialPriceInCents = product.TrialPriceInCents,
            RequiresCreditCard = product.RequireCreditCard,
            Taxable = product.Taxable,
            PricePointHandle = product.ProductPricePointHandle
        };
    }

    private static SubscriptionDto MapSubscription(MaxioSubscription subscription, MaxioProduct? fallbackProduct = null)
    {
        var product = subscription.Product ?? fallbackProduct;
        var priceInCents = subscription.ProductPriceInCents > 0
            ? subscription.ProductPriceInCents
            : product?.PriceInCents ?? 0;

        return new SubscriptionDto
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            PlanHandle = product?.Handle ?? string.Empty,
            PlanName = product?.Name ?? product?.Handle ?? string.Empty,
            PlanDescription = product?.Description,
            PriceInCents = priceInCents,
            Price = priceInCents / 100m,
            Interval = product?.Interval ?? 0,
            IntervalUnit = product?.IntervalUnit ?? string.Empty,
            State = subscription.State ?? "unknown",
            NextBillingDate = subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
            CurrentPeriodStartsAt = subscription.CurrentPeriodStartedAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CreatedAt = subscription.CreatedAt,
            UpdatedAt = subscription.UpdatedAt,
            CanceledAt = subscription.CanceledAt,
            CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod,
            BalanceInCents = subscription.BalanceInCents
        };
    }

    private static string CreateUniquenessToken(string seed)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        var bytes = hash.AsSpan(0, 16).ToArray();
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x40);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes).ToString("D");
    }
}
