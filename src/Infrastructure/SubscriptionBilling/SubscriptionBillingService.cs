using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.SubscriptionBilling;

internal sealed class SubscriptionBillingService : ISubscriptionBillingService
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> UserLocks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> TerminalStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "trial_ended"
    };

    private readonly IMaxioApiClient _client;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(
        IMaxioApiClient client,
        IOptions<MaxioOptions> options,
        ILogger<SubscriptionBillingService> logger)
    {
        _client = client;
        _options = options;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();

        var familyHandle = _options.Value.ProductFamilyHandle.Trim();
        var products = await _client.GetProductsForFamilyAsync(familyHandle, cancellationToken);

        return products
            .Where(product => product.ArchivedAt is null)
            .Select(MapPlan)
            .OrderBy(plan => plan.PriceInCents)
            .ThenBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<SubscriptionEnrollmentResult> SubscribeAsync(
        string userName,
        string planHandle,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();

        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new SubscriptionBillingException(
                SubscriptionBillingErrorKind.Validation,
                "The authenticated user identity is missing from the token.");
        }

        planHandle = planHandle?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionBillingException(
                SubscriptionBillingErrorKind.Validation,
                "A plan handle is required.");
        }

        var customerReference = BuildCustomerReference(userName);
        using var userLock = await AcquireUserLockAsync(customerReference, cancellationToken);

        var product = await _client.GetProductByHandleAsync(planHandle, cancellationToken);
        if (product is null || product.ArchivedAt is not null)
        {
            throw new SubscriptionBillingException(
                SubscriptionBillingErrorKind.NotFound,
                $"Subscription plan '{planHandle}' was not found.");
        }

        var configuredFamilyHandle = _options.Value.ProductFamilyHandle.Trim();
        if (!string.Equals(product.ProductFamily?.Handle, configuredFamilyHandle, StringComparison.OrdinalIgnoreCase))
        {
            throw new SubscriptionBillingException(
                SubscriptionBillingErrorKind.NotFound,
                $"Subscription plan '{planHandle}' is not available in the configured product family.");
        }

        var customer = await EnsureCustomerAsync(userName, customerReference, cancellationToken);

        var existingSubscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var existing = existingSubscriptions.FirstOrDefault(subscription =>
            IsSamePlan(subscription, planHandle) && !IsTerminal(subscription.State));

        if (existing is not null)
        {
            _logger.LogInformation(
                "Returning existing Maxio subscription {SubscriptionId} for customer {CustomerId} on plan {PlanHandle}.",
                existing.Id,
                customer.Id,
                planHandle);

            return new SubscriptionEnrollmentResult(MapSubscription(existing), created: false);
        }

        var token = string.IsNullOrWhiteSpace(idempotencyKey)
            ? Guid.NewGuid().ToString("N")
            : idempotencyKey.Trim();

        var payload = new MaxioCreateSubscriptionPayload
        {
            Subscription = new MaxioSubscriptionPayload
            {
                ProductHandle = planHandle,
                CustomerId = customer.Id,
                PaymentCollectionMethod = "remittance",
                Reference = BuildSubscriptionReference(userName, planHandle, idempotencyKey)
            },
            UniquenessToken = token
        };

        try
        {
            var created = await _client.CreateSubscriptionAsync(payload, cancellationToken);
            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} for customer {CustomerId} on plan {PlanHandle}.",
                created.Id,
                customer.Id,
                planHandle);

            return new SubscriptionEnrollmentResult(MapSubscription(created), created: true);
        }
        catch (SubscriptionBillingException ex) when (ex.UpstreamStatusCode == 409)
        {
            var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
            var winner = subscriptions.FirstOrDefault(subscription =>
                IsSamePlan(subscription, planHandle) && !IsTerminal(subscription.State))
                ?? subscriptions.FirstOrDefault(subscription => IsSamePlan(subscription, planHandle));

            if (winner is not null)
            {
                _logger.LogInformation(
                    "Maxio reported a duplicate submission; returning existing subscription {SubscriptionId}.",
                    winner.Id);

                return new SubscriptionEnrollmentResult(MapSubscription(winner), created: false);
            }

            throw;
        }
    }

    public async Task<IReadOnlyList<SubscriptionInfo>> GetSubscriptionsAsync(
        string userName,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();

        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new SubscriptionBillingException(
                SubscriptionBillingErrorKind.Validation,
                "The authenticated user identity is missing from the token.");
        }

        var customerReference = BuildCustomerReference(userName);
        var customer = await _client.FindCustomerByReferenceAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionInfo>();
        }

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);

        return subscriptions
            .Select(MapSubscription)
            .OrderByDescending(subscription => subscription.CreatedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(subscription => subscription.Id)
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(
        string userName,
        string customerReference,
        CancellationToken cancellationToken)
    {
        var existing = await _client.FindCustomerByReferenceAsync(customerReference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var profile = BuildCustomerProfile(userName);
        var payload = new MaxioCreateCustomerPayload
        {
            Customer = new MaxioCustomerPayload
            {
                FirstName = profile.FirstName,
                LastName = profile.LastName,
                Email = profile.Email,
                Reference = customerReference
            },
            UniquenessToken = Guid.NewGuid().ToString("N")
        };

        try
        {
            var created = await _client.CreateCustomerAsync(payload, cancellationToken);
            _logger.LogInformation(
                "Created Maxio customer {CustomerId} for reference {CustomerReference}.",
                created.Id,
                customerReference);

            return created;
        }
        catch (SubscriptionBillingException ex) when (ex.UpstreamStatusCode is 409 or 422)
        {
            var raced = await _client.FindCustomerByReferenceAsync(customerReference, cancellationToken);
            if (raced is not null)
            {
                _logger.LogInformation(
                    "Maxio customer already existed for reference {CustomerReference}; using customer {CustomerId}.",
                    customerReference,
                    raced.Id);

                return raced;
            }

            throw;
        }
    }

    private void EnsureConfigured()
    {
        var options = _options.Value;

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new SubscriptionBillingException(
                SubscriptionBillingErrorKind.Configuration,
                "Maxio billing is not configured. Set the Maxio:ApiKey configuration value.");
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            throw new SubscriptionBillingException(
                SubscriptionBillingErrorKind.Configuration,
                "Maxio billing is not configured. Set the Maxio:ProductFamilyHandle configuration value.");
        }

        if (!options.TryGetBaseUri(out _))
        {
            throw new SubscriptionBillingException(
                SubscriptionBillingErrorKind.Configuration,
                "Maxio billing is not configured. Set Maxio:BaseUrl or Maxio:Subdomain to a valid address.");
        }
    }

    private static string BuildCustomerReference(string userName)
    {
        return $"eshop-web:{userName.Trim().ToLowerInvariant()}";
    }

    private static string BuildSubscriptionReference(string userName, string planHandle, string? idempotencyKey)
    {
        var reference = string.IsNullOrWhiteSpace(idempotencyKey)
            ? $"eshop-web:{userName.Trim().ToLowerInvariant()}:{planHandle.ToLowerInvariant()}:{Guid.NewGuid():N}"
            : $"eshop-web:{userName.Trim().ToLowerInvariant()}:{planHandle.ToLowerInvariant()}:{idempotencyKey.Trim()}";

        return reference.Length > 255 ? reference[..255] : reference;
    }

    private static (string FirstName, string LastName, string Email) BuildCustomerProfile(string userName)
    {
        var trimmed = userName.Trim();
        var email = trimmed.Contains('@') ? trimmed : $"{trimmed}@eshop.local";
        var localPart = email.Split('@')[0];
        var parts = localPart.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);

        var firstName = parts.Length > 0 ? parts[0] : "eShop";
        var lastName = parts.Length > 1 ? parts[1] : "Customer";

        return (Truncate(firstName, 255), Truncate(lastName, 255), Truncate(email, 255));
    }

    private static string Truncate(string value, int maxLength)
    {
        return value.Length <= maxLength ? value : value[..maxLength];
    }

    private static bool IsSamePlan(MaxioSubscription subscription, string planHandle)
    {
        return string.Equals(subscription.Product?.Handle, planHandle, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTerminal(string? state)
    {
        return !string.IsNullOrWhiteSpace(state) && TerminalStates.Contains(state);
    }

    private static SubscriptionPlan MapPlan(MaxioProduct product)
    {
        return new SubscriptionPlan
        {
            Id = product.Id,
            Handle = product.Handle,
            Name = product.Name,
            Description = product.Description,
            PriceInCents = product.PriceInCents,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit,
            TrialPriceInCents = product.TrialPriceInCents,
            TrialInterval = product.TrialInterval,
            TrialIntervalUnit = product.TrialIntervalUnit,
            InitialChargeInCents = product.InitialChargeInCents,
            ExpirationInterval = product.ExpirationInterval,
            ExpirationIntervalUnit = product.ExpirationIntervalUnit,
            RequestCreditCard = product.RequestCreditCard,
            RequireCreditCard = product.RequireCreditCard,
            Taxable = product.Taxable,
            ProductPricePointId = product.ProductPricePointId ?? product.DefaultProductPricePointId,
            ProductPricePointName = product.ProductPricePointName,
            ProductPricePointHandle = product.ProductPricePointHandle,
            ProductFamilyHandle = product.ProductFamily?.Handle
        };
    }

    private static SubscriptionInfo MapSubscription(MaxioSubscription subscription)
    {
        return new SubscriptionInfo
        {
            Id = subscription.Id,
            CustomerId = subscription.Customer?.Id ?? 0,
            CustomerReference = subscription.Customer?.Reference,
            PlanId = subscription.Product?.Id,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            PriceInCents = subscription.Product?.PriceInCents ?? subscription.ProductPriceInCents,
            Interval = subscription.Product?.Interval,
            IntervalUnit = subscription.Product?.IntervalUnit,
            State = subscription.State ?? string.Empty,
            NextBillingDate = subscription.NextAssessmentAt,
            CurrentPeriodStartsAt = subscription.CurrentPeriodStartedAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CreatedAt = subscription.CreatedAt,
            Reference = subscription.Reference,
            Currency = subscription.Currency,
            BalanceInCents = subscription.BalanceInCents,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod
        };
    }

    private static async Task<IDisposable> AcquireUserLockAsync(string key, CancellationToken cancellationToken)
    {
        var semaphore = UserLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync(cancellationToken);
        return new SemaphoreReleaser(semaphore);
    }

    private sealed class SemaphoreReleaser : IDisposable
    {
        private SemaphoreSlim? _semaphore;

        public SemaphoreReleaser(SemaphoreSlim semaphore)
        {
            _semaphore = semaphore;
        }

        public void Dispose()
        {
            var semaphore = Interlocked.Exchange(ref _semaphore, null);
            semaphore?.Release();
        }
    }
}
