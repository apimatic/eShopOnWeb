using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioBillingService : IMaxioBillingService
{
    private const string PreferredDefaultProductHandle = "eshop-pro";
    private const string DefaultPaymentCollectionMethod = "remittance";
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> CustomerGates = new(StringComparer.Ordinal);
    private static readonly HashSet<string> TerminalStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create",
        "trial_ended"
    };

    private readonly MaxioApiClient _apiClient;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(
        MaxioApiClient apiClient,
        IOptions<MaxioOptions> options,
        ILogger<MaxioBillingService> logger)
    {
        _apiClient = apiClient;
        _options = options;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        return await LoadPlansAsync(cancellationToken);
    }

    public async Task<SubscriptionDetails> SubscribeAsync(SubscribeCommand command, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(command.CustomerReference))
        {
            throw new BillingValidationException("A customer reference is required.");
        }

        if (string.IsNullOrWhiteSpace(command.Email))
        {
            throw new BillingValidationException("A customer email is required.");
        }

        var gate = CustomerGates.GetOrAdd(command.CustomerReference, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var plans = await LoadPlansAsync(cancellationToken);
            if (plans.Count == 0)
            {
                throw new BillingValidationException("No subscription plans are currently available.");
            }

            var plan = ResolvePlan(plans, command.ProductHandle);
            var customer = await EnsureCustomerAsync(command, cancellationToken);
            var baseReference = BuildSubscriptionReference(command.CustomerReference, plan.Handle);

            var existingByReference = await _apiClient.FindSubscriptionByReferenceAsync(baseReference, cancellationToken);
            if (existingByReference != null && IsLive(existingByReference))
            {
                _logger.LogInformation("Returning existing Maxio subscription {SubscriptionId} for customer reference {CustomerReference}", existingByReference.Id, command.CustomerReference);
                return MapSubscription(existingByReference, true, plan);
            }

            var customerSubscriptions = await _apiClient.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);
            var existingForPlan = customerSubscriptions.FirstOrDefault(subscription =>
                IsLive(subscription) && MatchesProduct(subscription, plan));
            if (existingForPlan != null)
            {
                _logger.LogInformation("Returning existing Maxio subscription {SubscriptionId} for plan {PlanHandle}", existingForPlan.Id, plan.Handle);
                return MapSubscription(existingForPlan, true, plan);
            }

            var reference = existingByReference == null
                ? baseReference
                : $"{baseReference}-{Guid.NewGuid():N}";
            var uniquenessToken = ComputeUniquenessToken(reference);

            try
            {
                var created = await _apiClient.CreateSubscriptionAsync(
                    plan.Handle,
                    customer.Id,
                    reference,
                    DefaultPaymentCollectionMethod,
                    uniquenessToken,
                    cancellationToken);
                _logger.LogInformation("Created Maxio subscription {SubscriptionId} for customer {CustomerId} on plan {PlanHandle}", created.Id, customer.Id, plan.Handle);
                return MapSubscription(created, false, plan);
            }
            catch (MaxioApiException exception) when (exception.StatusCode == 409
                || IsDuplicateReferenceError(exception)
                || exception.StatusCode >= 500)
            {
                var recovered = await _apiClient.FindSubscriptionByReferenceAsync(reference, cancellationToken);
                if (recovered == null)
                {
                    var subscriptions = await _apiClient.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);
                    recovered = subscriptions.FirstOrDefault(subscription =>
                        IsLive(subscription) && MatchesProduct(subscription, plan));
                }

                if (recovered != null)
                {
                    _logger.LogInformation("Recovered existing Maxio subscription {SubscriptionId} after ambiguous create response", recovered.Id);
                    return MapSubscription(recovered, true, plan);
                }

                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsAsync(string customerReference, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(customerReference))
        {
            return Array.Empty<SubscriptionDetails>();
        }

        var customer = await _apiClient.FindCustomerByReferenceAsync(customerReference, cancellationToken);
        if (customer == null)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        var subscriptions = await _apiClient.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .OrderByDescending(subscription => subscription.CreatedAt ?? DateTimeOffset.MinValue)
            .Select(subscription => MapSubscription(subscription, false, null))
            .ToList();
    }

    private async Task<IReadOnlyList<SubscriptionPlan>> LoadPlansAsync(CancellationToken cancellationToken)
    {
        var familyHandle = _options.Value.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(familyHandle))
        {
            throw new BillingConfigurationException("Maxio:ProductFamilyHandle is not configured.");
        }

        var products = await _apiClient.GetFamilyProductsAsync(familyHandle, cancellationToken);
        var activeProducts = products
            .Where(product => product.ArchivedAt == null && !string.IsNullOrWhiteSpace(product.Handle))
            .ToList();

        var defaultHandle = activeProducts
            .FirstOrDefault(product => string.Equals(product.Handle, PreferredDefaultProductHandle, StringComparison.OrdinalIgnoreCase))?.Handle
            ?? activeProducts
                .OrderByDescending(product => product.PriceInCents)
                .ThenBy(product => product.Name, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault()?.Handle;

        return activeProducts
            .Select(product => MapPlan(product, string.Equals(product.Handle, defaultHandle, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(SubscribeCommand command, CancellationToken cancellationToken)
    {
        var existing = await _apiClient.FindCustomerByReferenceAsync(command.CustomerReference, cancellationToken);
        if (existing != null)
        {
            return existing;
        }

        var (firstName, lastName) = SplitDisplayName(command.DisplayName, command.Email, command.CustomerReference);
        try
        {
            var created = await _apiClient.CreateCustomerAsync(
                command.CustomerReference,
                firstName,
                lastName,
                command.Email,
                cancellationToken);
            _logger.LogInformation("Created Maxio customer {CustomerId} for customer reference {CustomerReference}", created.Id, command.CustomerReference);
            return created;
        }
        catch (MaxioApiException exception) when (exception.StatusCode == 409
            || exception.StatusCode == 422
            || exception.StatusCode >= 500)
        {
            var raced = await _apiClient.FindCustomerByReferenceAsync(command.CustomerReference, cancellationToken);
            if (raced != null)
            {
                return raced;
            }

            throw;
        }
    }

    private static SubscriptionPlan ResolvePlan(IReadOnlyList<SubscriptionPlan> plans, string? requestedHandle)
    {
        if (string.IsNullOrWhiteSpace(requestedHandle))
        {
            return plans.FirstOrDefault(plan => plan.IsDefault) ?? plans[0];
        }

        var normalizedHandle = requestedHandle.Trim();
        return plans.FirstOrDefault(plan => string.Equals(plan.Handle, normalizedHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new BillingValidationException($"Subscription plan '{normalizedHandle}' is not available.");
    }

    private static bool MatchesProduct(MaxioSubscription subscription, SubscriptionPlan plan)
    {
        if (subscription.Product != null)
        {
            if (!string.IsNullOrWhiteSpace(subscription.Product.Handle)
                && string.Equals(subscription.Product.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (subscription.Product.Id != 0 && subscription.Product.Id == plan.Id)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsLive(MaxioSubscription subscription)
    {
        return string.IsNullOrWhiteSpace(subscription.State) || !TerminalStates.Contains(subscription.State);
    }

    private static bool IsDuplicateReferenceError(MaxioApiException exception)
    {
        return exception.StatusCode == 422 && exception.Errors.Any(error =>
            error.Contains("reference", StringComparison.OrdinalIgnoreCase)
            && (error.Contains("unique", StringComparison.OrdinalIgnoreCase)
                || error.Contains("taken", StringComparison.OrdinalIgnoreCase)));
    }

    private static string BuildSubscriptionReference(string customerReference, string productHandle)
    {
        return $"eshop-{customerReference}-{productHandle}";
    }

    private static string ComputeUniquenessToken(string reference)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(reference));
        return Convert.ToHexString(hash);
    }

    private static (string FirstName, string LastName) SplitDisplayName(string? displayName, string email, string fallbackReference)
    {
        var source = !string.IsNullOrWhiteSpace(displayName) ? displayName : email;
        if (string.IsNullOrWhiteSpace(source))
        {
            source = fallbackReference;
        }

        var localPart = source.Split('@', 2)[0];
        var parts = localPart.Split(new[] { '.', '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        var firstName = parts.Length > 0 ? parts[0] : "eShop";
        var lastName = parts.Length > 1 ? parts[^1] : "Customer";

        if (string.Equals(firstName, lastName, StringComparison.OrdinalIgnoreCase))
        {
            lastName = "Customer";
        }

        return (Capitalize(firstName), Capitalize(lastName));
    }

    private static string Capitalize(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "Customer";
        }

        return char.ToUpperInvariant(value[0]) + value[1..];
    }

    private static SubscriptionPlan MapPlan(MaxioProduct product, bool isDefault)
    {
        return new SubscriptionPlan
        {
            Id = product.Id,
            Handle = product.Handle ?? string.Empty,
            Name = product.Name ?? product.Handle ?? string.Empty,
            Description = product.Description,
            PriceInCents = product.PriceInCents,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit ?? string.Empty,
            TrialPriceInCents = product.TrialPriceInCents,
            TrialInterval = product.TrialInterval,
            TrialIntervalUnit = product.TrialIntervalUnit,
            RequireCreditCard = product.RequireCreditCard,
            Taxable = product.Taxable,
            IsDefault = isDefault,
            ProductPricePointName = product.ProductPricePointName
        };
    }

    private static SubscriptionDetails MapSubscription(MaxioSubscription subscription, bool alreadySubscribed, SubscriptionPlan? fallbackPlan)
    {
        var planHandle = !string.IsNullOrWhiteSpace(subscription.Product?.Handle)
            ? subscription.Product!.Handle!
            : fallbackPlan?.Handle ?? string.Empty;
        var planName = !string.IsNullOrWhiteSpace(subscription.Product?.Name)
            ? subscription.Product!.Name!
            : fallbackPlan?.Name ?? planHandle;
        var priceInCents = subscription.ProductPriceInCents > 0
            ? subscription.ProductPriceInCents
            : fallbackPlan?.PriceInCents ?? subscription.ProductPriceInCents;

        return new SubscriptionDetails
        {
            Id = subscription.Id,
            CustomerId = subscription.Customer?.Id ?? 0,
            Reference = subscription.Reference ?? string.Empty,
            PlanHandle = planHandle,
            PlanName = planName,
            PriceInCents = priceInCents,
            State = subscription.State ?? string.Empty,
            NextBillingDate = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            ActivatedAt = subscription.ActivatedAt,
            CreatedAt = subscription.CreatedAt,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod,
            AlreadySubscribed = alreadySubscribed
        };
    }
}
