using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionService : ISubscriptionService
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> UserLocks = new(StringComparer.OrdinalIgnoreCase);

    private readonly IMaxioClient _maxioClient;
    private readonly IOptions<MaxioOptions> _options;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        IMaxioClient maxioClient,
        IOptions<MaxioOptions> options,
        UserManager<ApplicationUser> userManager,
        ILogger<SubscriptionService> logger)
    {
        _maxioClient = maxioClient;
        _options = options;
        _userManager = userManager;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = _options.Value.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(familyHandle))
        {
            throw new MaxioConfigurationException(
                "Maxio:ProductFamilyHandle is not configured. Provide it via user-secrets or the MAXIO_DEFAULT_PRODUCT_FAMILY environment variable.");
        }

        var products = await _maxioClient.ListProductsForFamilyAsync(familyHandle.Trim(), cancellationToken);
        return products
            .Where(product => product.ArchivedAt == null)
            .OrderBy(product => product.Name, StringComparer.OrdinalIgnoreCase)
            .Select(MapPlan)
            .ToList();
    }

    public async Task<SubscriptionOperationResult> SubscribeAsync(string username, string planHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new ArgumentException("A caller identity is required.", nameof(username));
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(planHandle));
        }

        var userKey = NormalizeIdentity(username);
        var gate = UserLocks.GetOrAdd(userKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var plans = await GetPlansAsync(cancellationToken);
            var plan = plans.FirstOrDefault(candidate =>
                string.Equals(candidate.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase));
            if (plan == null || string.IsNullOrWhiteSpace(plan.Handle))
            {
                throw new SubscriptionPlanNotFoundException(planHandle.Trim());
            }

            var customer = await EnsureCustomerAsync(username, userKey, cancellationToken);
            var subscriptionReference = BuildSubscriptionReference(userKey, plan.Handle);

            var existingSubscription = await _maxioClient.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
            if (existingSubscription != null)
            {
                _logger.LogInformation(
                    "Returning existing subscription {SubscriptionId} for user {UserKey} and plan {PlanHandle}",
                    existingSubscription.Id,
                    userKey,
                    plan.Handle);
                return new SubscriptionOperationResult(MapSubscription(existingSubscription), false);
            }

            var request = new MaxioCreateSubscriptionInput
            {
                CustomerId = customer.Id,
                ProductHandle = plan.Handle,
                Reference = subscriptionReference,
                PaymentCollectionMethod = plan.RequireCreditCard ? null : "remittance"
            };

            try
            {
                var createdSubscription = await _maxioClient.CreateSubscriptionAsync(request, cancellationToken);
                _logger.LogInformation(
                    "Created subscription {SubscriptionId} for user {UserKey} and plan {PlanHandle}",
                    createdSubscription.Id,
                    userKey,
                    plan.Handle);
                return new SubscriptionOperationResult(MapSubscription(createdSubscription), true);
            }
            catch (MaxioApiException exception) when (exception.StatusCode == 422)
            {
                var racedSubscription = await _maxioClient.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
                if (racedSubscription != null)
                {
                    return new SubscriptionOperationResult(MapSubscription(racedSubscription), false);
                }

                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string username, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new ArgumentException("A caller identity is required.", nameof(username));
        }

        var userKey = NormalizeIdentity(username);
        var customer = await _maxioClient.FindCustomerByReferenceAsync(BuildCustomerReference(userKey), cancellationToken);
        if (customer == null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _maxioClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .Select(MapSubscription)
            .OrderByDescending(subscription => subscription.CreatedAt)
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(string username, string userKey, CancellationToken cancellationToken)
    {
        var customerReference = BuildCustomerReference(userKey);
        var existingCustomer = await _maxioClient.FindCustomerByReferenceAsync(customerReference, cancellationToken);
        if (existingCustomer != null)
        {
            return existingCustomer;
        }

        var customerInput = await BuildCustomerInputAsync(username, customerReference);
        try
        {
            var createdCustomer = await _maxioClient.CreateCustomerAsync(customerInput, cancellationToken);
            _logger.LogInformation("Created Maxio customer {CustomerId} for user {UserKey}", createdCustomer.Id, userKey);
            return createdCustomer;
        }
        catch (MaxioApiException exception) when (exception.StatusCode == 422)
        {
            var racedCustomer = await _maxioClient.FindCustomerByReferenceAsync(customerReference, cancellationToken);
            if (racedCustomer != null)
            {
                return racedCustomer;
            }

            throw;
        }
    }

    private async Task<MaxioCustomerInput> BuildCustomerInputAsync(string username, string customerReference)
    {
        var user = await _userManager.FindByNameAsync(username);
        var email = !string.IsNullOrWhiteSpace(user?.Email)
            ? user!.Email!
            : !string.IsNullOrWhiteSpace(user?.UserName) ? user!.UserName! : username.Trim();

        if (!email.Contains('@'))
        {
            email = $"{email}@eshop.local";
        }

        var localPart = email.Split('@')[0];
        var nameParts = localPart.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
        var firstName = nameParts.Length > 0 ? nameParts[0] : "eShopOnWeb";
        var lastName = nameParts.Length > 1 ? string.Join(" ", nameParts.Skip(1)) : "Customer";

        return new MaxioCustomerInput
        {
            FirstName = firstName,
            LastName = lastName,
            Email = email,
            Reference = customerReference,
            Organization = "eShopOnWeb"
        };
    }

    private static SubscriptionPlanDto MapPlan(MaxioProduct product)
    {
        return new SubscriptionPlanDto
        {
            ProductId = product.Id,
            Handle = product.Handle ?? string.Empty,
            Name = product.Name ?? string.Empty,
            Description = product.Description,
            PriceInCents = product.PriceInCents,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit ?? string.Empty,
            InitialChargeInCents = product.InitialChargeInCents,
            TrialPriceInCents = product.TrialPriceInCents,
            TrialInterval = product.TrialInterval,
            TrialIntervalUnit = product.TrialIntervalUnit,
            RequireCreditCard = product.RequireCreditCard,
            Taxable = product.Taxable,
            PricePointId = product.ProductPricePointId ?? product.DefaultProductPricePointId,
            PricePointHandle = product.ProductPricePointHandle,
            PricePointName = product.ProductPricePointName
        };
    }

    private static SubscriptionDto MapSubscription(MaxioSubscription subscription)
    {
        var priceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0;

        return new SubscriptionDto
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            CustomerId = subscription.Customer?.Id ?? 0,
            State = subscription.State ?? string.Empty,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            PriceInCents = priceInCents,
            Currency = subscription.Currency,
            NextBillingDate = subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
            CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            NextAssessmentAt = subscription.NextAssessmentAt,
            ActivatedAt = subscription.ActivatedAt,
            CreatedAt = subscription.CreatedAt,
            CanceledAt = subscription.CanceledAt,
            ExpiresAt = subscription.ExpiresAt,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod,
            PricePointId = subscription.ProductPricePointId
        };
    }

    private static string NormalizeIdentity(string username)
    {
        return username.Trim().ToLowerInvariant();
    }

    private static string BuildCustomerReference(string normalizedUserKey)
    {
        return $"eshop-user:{normalizedUserKey}";
    }

    private static string BuildSubscriptionReference(string normalizedUserKey, string planHandle)
    {
        return $"eshop-sub:{normalizedUserKey}:{planHandle.Trim().ToLowerInvariant()}";
    }
}
