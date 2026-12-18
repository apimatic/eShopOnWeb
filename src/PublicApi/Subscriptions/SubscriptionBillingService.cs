using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string message) : base(message)
    {
    }
}

public sealed record SubscribeResult(SubscriptionDto Subscription, SubscriptionCustomerDto Customer, bool Created);
public sealed record MySubscriptionsResult(SubscriptionCustomerDto? Customer, IReadOnlyList<SubscriptionDto> Subscriptions);

public sealed class SubscriptionBillingService
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> SubscriberLocks =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ReusableStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "active",
        "trialing",
        "assessing",
        "pending",
        "past_due",
        "soft_failure",
        "unpaid",
        "on_hold",
        "awaiting_signup",
        "paused"
    };

    private readonly IMaxioBillingClient _maxioClient;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(
        IMaxioBillingClient maxioClient,
        UserManager<ApplicationUser> userManager,
        IOptions<MaxioSettings> settings,
        ILogger<SubscriptionBillingService> logger)
    {
        _maxioClient = maxioClient;
        _userManager = userManager;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_settings.ProductFamilyHandle))
        {
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is not configured.");
        }

        var products = await _maxioClient.ListProductsForFamilyAsync(_settings.ProductFamilyHandle, cancellationToken);
        return products
            .Where(product => product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle))
            .OrderBy(product => product.PriceInCents)
            .ThenBy(product => product.Name)
            .Select(MapPlan)
            .ToList();
    }

    public async Task<MySubscriptionsResult> GetMySubscriptionsAsync(string username, CancellationToken cancellationToken = default)
    {
        var identity = await ResolveIdentityAsync(username, cancellationToken);
        var customer = await _maxioClient.GetCustomerByReferenceAsync(identity.Reference, cancellationToken);
        if (customer is null)
        {
            return new MySubscriptionsResult(null, Array.Empty<SubscriptionDto>());
        }

        var subscriptions = await _maxioClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var dtos = subscriptions
            .OrderByDescending(subscription => subscription.CreatedAt ?? DateTimeOffset.MinValue)
            .Select(subscription => MapSubscription(subscription, null))
            .ToList();

        return new MySubscriptionsResult(MapCustomer(customer), dtos);
    }

    public async Task<SubscribeResult> SubscribeAsync(
        string username,
        string? requestedPlanHandle,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_settings.ProductFamilyHandle))
        {
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is not configured.");
        }

        var products = await _maxioClient.ListProductsForFamilyAsync(_settings.ProductFamilyHandle, cancellationToken);
        var plan = SelectPlan(products, requestedPlanHandle);
        if (plan is null)
        {
            var message = string.IsNullOrWhiteSpace(requestedPlanHandle)
                ? "No active subscription plans are available in the configured Maxio product family."
                : $"Subscription plan '{requestedPlanHandle}' was not found in the configured Maxio product family.";
            throw new SubscriptionPlanNotFoundException(message);
        }

        var identity = await ResolveIdentityAsync(username, cancellationToken);
        var gate = SubscriberLocks.GetOrAdd(identity.Reference, _ => new SemaphoreSlim(1, 1));

        await gate.WaitAsync(cancellationToken);
        try
        {
            var customer = await EnsureCustomerAsync(identity, cancellationToken);
            var existingSubscriptions = await _maxioClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
            var existing = existingSubscriptions.FirstOrDefault(subscription =>
                IsReusableState(subscription.State) && MatchesPlan(subscription, plan));

            if (existing is not null)
            {
                _logger.LogInformation(
                    "Reusing existing Maxio subscription {SubscriptionId} for customer {CustomerReference} and plan {PlanHandle}.",
                    existing.Id, identity.Reference, plan.Handle);
                return new SubscribeResult(MapSubscription(existing, plan), MapCustomer(customer), false);
            }

            var created = await _maxioClient.CreateSubscriptionAsync(new MaxioCreateSubscriptionRequest
            {
                Subscription = new MaxioCreateSubscriptionAttributes
                {
                    ProductHandle = plan.Handle!,
                    CustomerId = customer.Id,
                    PaymentCollectionMethod = "remittance"
                }
            }, cancellationToken);

            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} for customer {CustomerReference} and plan {PlanHandle}.",
                created.Id, identity.Reference, plan.Handle);
            return new SubscribeResult(MapSubscription(created, plan), MapCustomer(customer), true);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(SubscriberIdentity identity, CancellationToken cancellationToken)
    {
        var existing = await _maxioClient.GetCustomerByReferenceAsync(identity.Reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            var created = await _maxioClient.CreateCustomerAsync(new MaxioCreateCustomerRequest
            {
                Customer = new MaxioCreateCustomerAttributes
                {
                    FirstName = identity.FirstName,
                    LastName = identity.LastName,
                    Email = identity.Email,
                    Reference = identity.Reference
                }
            }, cancellationToken);
            _logger.LogInformation("Created Maxio customer {CustomerId} with reference {CustomerReference}.",
                created.Id, identity.Reference);
            return created;
        }
        catch (MaxioApiException ex) when (ex.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict)
        {
            var raced = await _maxioClient.GetCustomerByReferenceAsync(identity.Reference, cancellationToken);
            if (raced is not null)
            {
                return raced;
            }

            throw;
        }
    }

    private async Task<SubscriberIdentity> ResolveIdentityAsync(string username, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new InvalidOperationException("Authenticated user name is missing from the token.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var user = await _userManager.FindByNameAsync(username);
        var canonicalUserName = string.IsNullOrWhiteSpace(user?.UserName) ? username.Trim() : user!.UserName!;
        var email = string.IsNullOrWhiteSpace(user?.Email) ? canonicalUserName : user!.Email!;
        var reference = canonicalUserName.ToLowerInvariant();
        var localPart = email.Split('@')[0];
        var firstName = string.IsNullOrWhiteSpace(localPart) ? "eShop" : localPart;

        return new SubscriberIdentity(reference, email, firstName, "Customer");
    }

    private static MaxioProduct? SelectPlan(IReadOnlyList<MaxioProduct> products, string? requestedPlanHandle)
    {
        var activePlans = products
            .Where(product => product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle))
            .ToList();

        if (!string.IsNullOrWhiteSpace(requestedPlanHandle))
        {
            var requested = requestedPlanHandle.Trim();
            return activePlans.FirstOrDefault(product =>
                string.Equals(product.Handle, requested, StringComparison.OrdinalIgnoreCase));
        }

        var exactProPlan = activePlans.FirstOrDefault(product =>
            string.Equals(product.Name, "Pro Plan", StringComparison.OrdinalIgnoreCase));
        if (exactProPlan is not null)
        {
            return exactProPlan;
        }

        var wordProPlan = activePlans.FirstOrDefault(product =>
            (product.Name ?? string.Empty)
            .Split(new[] { ' ', '-', '_' }, StringSplitOptions.RemoveEmptyEntries)
            .Any(word => string.Equals(word, "pro", StringComparison.OrdinalIgnoreCase)));
        if (wordProPlan is not null)
        {
            return wordProPlan;
        }

        return activePlans.OrderBy(product => product.PriceInCents).FirstOrDefault();
    }

    private static bool IsReusableState(string? state) =>
        string.IsNullOrWhiteSpace(state) || ReusableStates.Contains(state);

    private static bool MatchesPlan(MaxioSubscription subscription, MaxioProduct plan)
    {
        if (!string.IsNullOrWhiteSpace(subscription.Product?.Handle) &&
            string.Equals(subscription.Product.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return subscription.Product is not null &&
               subscription.Product.Id != 0 &&
               subscription.Product.Id == plan.Id;
    }

    private static SubscriptionPlanDto MapPlan(MaxioProduct product)
    {
        var intervalUnit = product.IntervalUnit ?? string.Empty;
        return new SubscriptionPlanDto
        {
            Id = product.Id,
            Handle = product.Handle ?? string.Empty,
            Name = product.Name ?? product.Handle ?? string.Empty,
            Description = product.Description,
            PriceInCents = product.PriceInCents,
            Price = product.PriceInCents / 100m,
            Currency = string.IsNullOrWhiteSpace(product.Currency) ? "USD" : product.Currency!,
            Interval = product.Interval,
            IntervalUnit = intervalUnit,
            BillingInterval = FormatInterval(product.Interval, intervalUnit),
            RequireCreditCard = product.RequireCreditCard,
            Taxable = product.Taxable,
            TrialInterval = product.TrialInterval,
            TrialIntervalUnit = product.TrialIntervalUnit,
            ExpirationInterval = product.ExpirationInterval,
            ExpirationIntervalUnit = product.ExpirationIntervalUnit
        };
    }

    private static SubscriptionDto MapSubscription(MaxioSubscription subscription, MaxioProduct? fallbackProduct)
    {
        var product = subscription.Product ?? fallbackProduct;
        var priceInCents = subscription.ProductPriceInCents
                           ?? product?.PriceInCents
                           ?? 0;

        return new SubscriptionDto
        {
            Id = subscription.Id,
            State = subscription.State ?? string.Empty,
            ProductId = product?.Id,
            PlanHandle = product?.Handle,
            PlanName = product?.Name,
            PriceInCents = priceInCents,
            Price = priceInCents / 100m,
            Currency = subscription.Currency ?? product?.Currency ?? "USD",
            Interval = product?.Interval,
            IntervalUnit = product?.IntervalUnit,
            NextBillingDate = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            NextAssessmentAt = subscription.NextAssessmentAt,
            CurrentPeriodStartsAt = subscription.CurrentPeriodStartedAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CreatedAt = subscription.CreatedAt,
            ActivatedAt = subscription.ActivatedAt,
            CustomerId = subscription.Customer?.Id,
            CustomerReference = subscription.Customer?.Reference
        };
    }

    private static SubscriptionCustomerDto MapCustomer(MaxioCustomer customer) => new()
    {
        Id = customer.Id,
        Reference = customer.Reference,
        Email = customer.Email,
        FirstName = customer.FirstName,
        LastName = customer.LastName
    };

    private static string FormatInterval(int interval, string intervalUnit)
    {
        if (string.IsNullOrWhiteSpace(intervalUnit))
        {
            return interval.ToString();
        }

        return interval == 1 ? $"1 {intervalUnit}" : $"{interval} {intervalUnit}s";
    }

    private sealed record SubscriberIdentity(string Reference, string Email, string FirstName, string LastName);
}
