using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public class MaxioBillingService : IMaxioBillingService
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> UserLocks = new(StringComparer.Ordinal);
    private static readonly HashSet<string> TerminalStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create",
        "trial_ended"
    };

    private readonly IMaxioBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly CatalogContext _dbContext;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(
        IMaxioBillingClient client,
        IOptions<MaxioSettings> options,
        CatalogContext dbContext,
        UserManager<ApplicationUser> userManager,
        ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _settings = options.Value;
        _dbContext = dbContext;
        _userManager = userManager;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        _settings.Validate();
        var products = await GetAvailableProductsAsync(cancellationToken);
        return products
            .Where(IsPlanAvailable)
            .Select(MapPlan)
            .OrderBy(plan => plan.PriceInCents)
            .ThenBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(
        string username,
        SubscribeCommand command,
        CancellationToken cancellationToken = default)
    {
        _settings.Validate();

        var planHandle = !string.IsNullOrWhiteSpace(command.ProductHandle)
            ? command.ProductHandle
            : command.PlanHandle;

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingRequestException(400, "A subscription plan handle is required (productHandle or planHandle).");
        }

        var user = await ResolveUserAsync(username);
        var userLock = UserLocks.GetOrAdd(user.UserId, _ => new SemaphoreSlim(1, 1));
        await userLock.WaitAsync(cancellationToken);

        try
        {
            var products = await GetAvailableProductsAsync(cancellationToken);
            var plan = products
                .Where(IsPlanAvailable)
                .FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));

            if (plan is null || string.IsNullOrWhiteSpace(plan.Handle))
            {
                throw new BillingRequestException(404, $"Subscription plan '{planHandle}' was not found.");
            }

            var customerId = await EnsureCustomerAsync(user, cancellationToken);

            var existing = await FindExistingSubscriptionAsync(customerId, plan.Handle, cancellationToken);
            if (existing is not null)
            {
                await SaveSubscriptionLinkAsync(user, customerId, existing, cancellationToken);
                _logger.LogInformation(
                    "Returning existing Maxio subscription {SubscriptionId} for plan {PlanHandle}.",
                    existing.Id,
                    plan.Handle);
                return new SubscribeResult
                {
                    Subscription = MapSubscription(existing, plan, customerId),
                    AlreadySubscribed = true
                };
            }

            var subscriptionReference = $"eshop-{user.UserId}:{plan.Handle}:{Guid.NewGuid():N}";
            var deterministicToken = CreateDeterministicToken($"eshop-subscription:{user.UserId}:{plan.Handle}");
            var paymentCollectionMethod = await ResolvePaymentCollectionMethodAsync(cancellationToken);
            var createPayload = new MaxioCreateSubscription
            {
                ProductHandle = plan.Handle,
                CustomerId = customerId,
                ProductPricePointHandle = string.IsNullOrWhiteSpace(command.PricePointHandle)
                    ? null
                    : command.PricePointHandle,
                PaymentCollectionMethod = paymentCollectionMethod,
                Reference = subscriptionReference
            };

            MaxioSubscription created;
            try
            {
                created = await _client.CreateSubscriptionAsync(createPayload, deterministicToken, cancellationToken);
            }
            catch (MaxioApiException ex) when (ex.StatusCode == 409)
            {
                var refreshed = await FindExistingSubscriptionAsync(customerId, plan.Handle, cancellationToken);
                if (refreshed is not null)
                {
                    await SaveSubscriptionLinkAsync(user, customerId, refreshed, cancellationToken);
                    return new SubscribeResult
                    {
                        Subscription = MapSubscription(refreshed, plan, customerId),
                        AlreadySubscribed = true
                    };
                }

                created = await _client.CreateSubscriptionAsync(
                    createPayload,
                    Guid.NewGuid().ToString("D"),
                    cancellationToken);
            }

            await SaveSubscriptionLinkAsync(user, customerId, created, cancellationToken);
            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} for plan {PlanHandle}.",
                created.Id,
                plan.Handle);

            return new SubscribeResult
            {
                Subscription = MapSubscription(created, plan, customerId),
                AlreadySubscribed = false
            };
        }
        finally
        {
            userLock.Release();
        }
    }

    public async Task<IReadOnlyList<BillingSubscriptionDto>> GetMySubscriptionsAsync(
        string username,
        CancellationToken cancellationToken = default)
    {
        _settings.Validate();
        var user = await ResolveUserAsync(username);
        var customerId = await FindCustomerIdAsync(user, cancellationToken);

        if (customerId is null)
        {
            return Array.Empty<BillingSubscriptionDto>();
        }

        var subscriptions = await _client.GetCustomerSubscriptionsAsync(customerId.Value, cancellationToken);
        foreach (var subscription in subscriptions)
        {
            await SaveSubscriptionLinkAsync(user, customerId.Value, subscription, cancellationToken);
        }

        return subscriptions
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .Select(s => MapSubscription(s, null, customerId.Value))
            .ToList();
    }

    private async Task<IReadOnlyList<MaxioProduct>> GetAvailableProductsAsync(CancellationToken cancellationToken)
    {
        var products = await _client.GetProductsForFamilyAsync(_settings.ProductFamilyHandle, cancellationToken);
        return products
            .Where(p => p.ProductFamily is null
                || string.IsNullOrWhiteSpace(p.ProductFamily.Handle)
                || string.Equals(p.ProductFamily.Handle, _settings.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private static bool IsPlanAvailable(MaxioProduct product)
    {
        return product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle);
    }

    private async Task<BillingUserContext> ResolveUserAsync(string username)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new BillingRequestException(401, "Authenticated user identity is missing.");
        }

        var appUser = await _userManager.FindByNameAsync(username);
        var userId = appUser?.Id ?? username;
        var email = !string.IsNullOrWhiteSpace(appUser?.Email) ? appUser!.Email! : username;
        var localPart = email.Split('@', 2)[0];
        var firstName = string.IsNullOrWhiteSpace(localPart) ? "eShop" : localPart;
        if (firstName.Length > 50)
        {
            firstName = firstName[..50];
        }

        return new BillingUserContext
        {
            UserId = userId,
            Username = username,
            Email = email,
            FirstName = firstName,
            LastName = "Customer",
            Reference = $"eshop-{userId}"
        };
    }

    private async Task<long> EnsureCustomerAsync(BillingUserContext user, CancellationToken cancellationToken)
    {
        var localLink = await _dbContext.MaxioCustomerLinks
            .AsNoTracking()
            .FirstOrDefaultAsync(l => l.UserId == user.UserId, cancellationToken);

        if (localLink is not null)
        {
            return localLink.MaxioCustomerId;
        }

        var existing = await _client.GetCustomerByReferenceAsync(user.Reference, cancellationToken);
        if (existing is not null)
        {
            return await SaveCustomerLinkAsync(user, existing.Id, cancellationToken);
        }

        var deterministicToken = CreateDeterministicToken($"eshop-customer:{user.UserId}");
        try
        {
            var created = await _client.CreateCustomerAsync(
                new MaxioCustomerAttributes
                {
                    FirstName = user.FirstName,
                    LastName = user.LastName,
                    Email = user.Email,
                    Reference = user.Reference
                },
                deterministicToken,
                cancellationToken);

            _logger.LogInformation("Created Maxio customer {CustomerId} for eShop user.", created.Id);
            return await SaveCustomerLinkAsync(user, created.Id, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode is 409 or 422)
        {
            var racedCustomer = await _client.GetCustomerByReferenceAsync(user.Reference, cancellationToken);
            if (racedCustomer is not null)
            {
                return await SaveCustomerLinkAsync(user, racedCustomer.Id, cancellationToken);
            }

            throw;
        }
    }

    private async Task<long?> FindCustomerIdAsync(BillingUserContext user, CancellationToken cancellationToken)
    {
        var localLink = await _dbContext.MaxioCustomerLinks
            .AsNoTracking()
            .FirstOrDefaultAsync(l => l.UserId == user.UserId, cancellationToken);

        if (localLink is not null)
        {
            return localLink.MaxioCustomerId;
        }

        var existing = await _client.GetCustomerByReferenceAsync(user.Reference, cancellationToken);
        if (existing is null)
        {
            return null;
        }

        return await SaveCustomerLinkAsync(user, existing.Id, cancellationToken);
    }

    private async Task<long> SaveCustomerLinkAsync(
        BillingUserContext user,
        long customerId,
        CancellationToken cancellationToken)
    {
        var existing = await _dbContext.MaxioCustomerLinks
            .FirstOrDefaultAsync(l => l.UserId == user.UserId, cancellationToken);

        if (existing is not null)
        {
            if (existing.MaxioCustomerId != customerId)
            {
                existing.UpdateCustomerId(customerId);
            }
            else
            {
                existing.Touch();
            }

            await _dbContext.SaveChangesAsync(cancellationToken);
            return existing.MaxioCustomerId;
        }

        var link = new MaxioCustomerLink(user.UserId, user.Reference, customerId);
        _dbContext.MaxioCustomerLinks.Add(link);

        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
            return customerId;
        }
        catch (DbUpdateException)
        {
            _dbContext.Entry(link).State = EntityState.Detached;
            var reloaded = await _dbContext.MaxioCustomerLinks
                .AsNoTracking()
                .FirstOrDefaultAsync(l => l.UserId == user.UserId, cancellationToken);

            if (reloaded is not null)
            {
                return reloaded.MaxioCustomerId;
            }

            throw;
        }
    }

    private async Task SaveSubscriptionLinkAsync(
        BillingUserContext user,
        long customerId,
        MaxioSubscription subscription,
        CancellationToken cancellationToken)
    {
        var existing = await _dbContext.MaxioSubscriptionLinks
            .FirstOrDefaultAsync(l => l.MaxioSubscriptionId == subscription.Id, cancellationToken);

        if (existing is not null)
        {
            existing.Touch();
            await _dbContext.SaveChangesAsync(cancellationToken);
            return;
        }

        var link = new MaxioSubscriptionLink(
            user.UserId,
            customerId,
            subscription.Id,
            subscription.Product?.Handle ?? string.Empty,
            subscription.Reference);

        _dbContext.MaxioSubscriptionLinks.Add(link);
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            _dbContext.Entry(link).State = EntityState.Detached;
        }
    }

    private async Task<MaxioSubscription?> FindExistingSubscriptionAsync(
        long customerId,
        string planHandle,
        CancellationToken cancellationToken)
    {
        var subscriptions = await _client.GetCustomerSubscriptionsAsync(customerId, cancellationToken);
        return subscriptions
            .Where(s => !TerminalStates.Contains(s.State ?? string.Empty))
            .Where(s => string.Equals(s.Product?.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .FirstOrDefault();
    }

    private static SubscriptionPlanDto MapPlan(MaxioProduct product)
    {
        return new SubscriptionPlanDto
        {
            ProductId = product.Id,
            Handle = product.Handle ?? string.Empty,
            Name = product.Name,
            Description = product.Description,
            PriceInCents = product.PriceInCents,
            Price = FormatPrice(product.PriceInCents),
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit ?? string.Empty,
            RequireCreditCard = product.RequireCreditCard,
            DefaultPricePointHandle = product.ProductPricePointHandle,
            TrialInterval = product.TrialInterval,
            TrialIntervalUnit = product.TrialIntervalUnit,
            TrialPriceInCents = product.TrialPriceInCents
        };
    }

    private static BillingSubscriptionDto MapSubscription(
        MaxioSubscription subscription,
        MaxioProduct? plan,
        long customerId)
    {
        var product = subscription.Product ?? plan;
        var priceInCents = subscription.ProductPriceInCents.GetValueOrDefault();
        if (priceInCents == 0 && product is not null)
        {
            priceInCents = product.PriceInCents;
        }

        return new BillingSubscriptionDto
        {
            SubscriptionId = subscription.Id,
            CustomerId = subscription.Customer?.Id ?? customerId,
            PlanHandle = product?.Handle ?? string.Empty,
            PlanName = product?.Name ?? product?.Handle ?? string.Empty,
            PlanDescription = product?.Description,
            PriceInCents = priceInCents,
            Price = FormatPrice(priceInCents),
            Currency = subscription.Currency,
            State = subscription.State ?? "unknown",
            NextBillingDate = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CreatedAt = subscription.CreatedAt,
            ActivatedAt = subscription.ActivatedAt,
            CanceledAt = subscription.CanceledAt,
            Reference = subscription.Reference
        };
    }

    private async Task<string> ResolvePaymentCollectionMethodAsync(CancellationToken cancellationToken)
    {
        var site = await _client.GetSiteAsync(cancellationToken);
        return site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
    }

    private static string FormatPrice(long priceInCents)
    {
        return (priceInCents / 100m).ToString("0.00", CultureInfo.InvariantCulture);
    }

    private static string CreateDeterministicToken(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private sealed class BillingUserContext
    {
        public string UserId { get; init; } = string.Empty;
        public string Username { get; init; } = string.Empty;
        public string Email { get; init; } = string.Empty;
        public string FirstName { get; init; } = string.Empty;
        public string LastName { get; init; } = string.Empty;
        public string Reference { get; init; } = string.Empty;
    }
}
