using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Maxio.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

internal class MaxioBillingService : IMaxioBillingService
{
    private readonly IMaxioClient _maxioClient;
    private readonly IOptions<MaxioSettings> _settings;
    private readonly CatalogContext _context;
    private readonly IKeyedLock _keyedLock;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(
        IMaxioClient maxioClient,
        IOptions<MaxioSettings> settings,
        CatalogContext context,
        IKeyedLock keyedLock,
        UserManager<ApplicationUser> userManager,
        ILogger<MaxioBillingService> logger)
    {
        _maxioClient = maxioClient;
        _settings = settings;
        _context = context;
        _keyedLock = keyedLock;
        _userManager = userManager;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var productFamilyHandle = GetRequiredProductFamilyHandle();
        var products = await _maxioClient.GetProductsForFamilyAsync(productFamilyHandle, cancellationToken);

        return products
            .Where(product => product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle))
            .Select(product => MapPlan(product, productFamilyHandle))
            .OrderBy(plan => plan.PriceInCents)
            .ThenBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<SubscriptionDetails> SubscribeAsync(SubscribeCommand command, CancellationToken cancellationToken = default)
    {
        if (command is null)
        {
            throw new ArgumentNullException(nameof(command));
        }

        if (string.IsNullOrWhiteSpace(command.PlanHandle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(command.PlanHandle));
        }

        if (string.IsNullOrWhiteSpace(command.UserName))
        {
            throw new ArgumentException("A user identity is required.", nameof(command.UserName));
        }

        var shopper = await ResolveShopperAsync(command.UserName, cancellationToken);
        var productFamilyHandle = GetRequiredProductFamilyHandle();
        var requestedPlanHandle = command.PlanHandle.Trim();

        var product = await _maxioClient.GetProductByHandleAsync(requestedPlanHandle, cancellationToken);
        if (product is null || product.ArchivedAt is not null)
        {
            throw new SubscriptionPlanNotFoundException(requestedPlanHandle);
        }

        if (!string.IsNullOrWhiteSpace(product.ProductFamily?.Handle) &&
            !string.Equals(product.ProductFamily.Handle, productFamilyHandle, StringComparison.OrdinalIgnoreCase))
        {
            throw new SubscriptionPlanNotFoundException(requestedPlanHandle);
        }

        var planHandle = string.IsNullOrWhiteSpace(product.Handle) ? requestedPlanHandle : product.Handle!;
        var customerReference = BuildCustomerReference(shopper.UserId);
        var subscriptionReference = BuildSubscriptionReference(shopper.UserId, planHandle, command);

        using (await _keyedLock.AcquireAsync(customerReference, cancellationToken))
        {
            var existingLink = await _context.MaxioSubscriptionLinks
                .FirstOrDefaultAsync(link => link.SubscriptionReference == subscriptionReference, cancellationToken);

            if (existingLink is not null)
            {
                var existingSubscription = await _maxioClient.GetSubscriptionAsync(existingLink.MaxioSubscriptionId, cancellationToken);
                if (existingSubscription is not null)
                {
                    return MapDetails(existingSubscription, planHandle);
                }

                _context.MaxioSubscriptionLinks.Remove(existingLink);
                await _context.SaveChangesAsync(cancellationToken);
            }

            var existingByReference = await _maxioClient.LookupSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
            if (existingByReference is not null)
            {
                await UpsertSubscriptionLinkAsync(
                    shopper.UserId,
                    subscriptionReference,
                    existingByReference.Customer?.Id ?? 0,
                    existingByReference.Id,
                    planHandle,
                    cancellationToken);

                return MapDetails(existingByReference, planHandle);
            }

            var customerId = await EnsureCustomerAsync(shopper, customerReference, cancellationToken);

            MaxioSubscription createdSubscription;
            try
            {
                createdSubscription = await _maxioClient.CreateSubscriptionAsync(
                    new MaxioCreateSubscription
                    {
                        ProductHandle = planHandle,
                        ProductPricePointHandle = string.IsNullOrWhiteSpace(command.PricePointHandle) ? null : command.PricePointHandle.Trim(),
                        ProductPricePointId = command.PricePointId,
                        CustomerId = customerId,
                        Reference = subscriptionReference,
                        PaymentCollectionMethod = "remittance"
                    },
                    cancellationToken);
            }
            catch (MaxioApiException ex) when (ex.UpstreamStatusCode == 422)
            {
                var racedSubscription = await _maxioClient.LookupSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
                if (racedSubscription is not null)
                {
                    await UpsertSubscriptionLinkAsync(
                        shopper.UserId,
                        subscriptionReference,
                        racedSubscription.Customer?.Id ?? customerId,
                        racedSubscription.Id,
                        planHandle,
                        cancellationToken);

                    return MapDetails(racedSubscription, planHandle);
                }

                throw;
            }

            await UpsertSubscriptionLinkAsync(
                shopper.UserId,
                subscriptionReference,
                createdSubscription.Customer?.Id ?? customerId,
                createdSubscription.Id,
                planHandle,
                cancellationToken);

            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} for user {UserId} on plan {PlanHandle}.",
                createdSubscription.Id,
                shopper.UserId,
                planHandle);

            return MapDetails(createdSubscription, planHandle);
        }
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("A user identity is required.", nameof(userName));
        }

        var shopper = await ResolveShopperAsync(userName, cancellationToken);
        var customerReference = BuildCustomerReference(shopper.UserId);
        var customer = await _maxioClient.LookupCustomerByReferenceAsync(customerReference, cancellationToken);

        int customerId;
        if (customer is not null)
        {
            customerId = customer.Id;
        }
        else
        {
            var link = await _context.MaxioCustomerLinks
                .FirstOrDefaultAsync(item => item.UserId == shopper.UserId, cancellationToken);
            if (link is null)
            {
                return Array.Empty<SubscriptionDetails>();
            }

            customerId = link.MaxioCustomerId;
        }

        IReadOnlyList<MaxioSubscription> subscriptions;
        try
        {
            subscriptions = await _maxioClient.GetCustomerSubscriptionsAsync(customerId, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.UpstreamStatusCode == 404)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        return subscriptions
            .OrderByDescending(subscription => subscription.CreatedAt ?? DateTimeOffset.MinValue)
            .Select(subscription => MapDetails(subscription, null))
            .ToList();
    }

    private async Task<int> EnsureCustomerAsync(ShopperIdentity shopper, string customerReference, CancellationToken cancellationToken)
    {
        var existingCustomer = await _maxioClient.LookupCustomerByReferenceAsync(customerReference, cancellationToken);
        if (existingCustomer is not null)
        {
            await UpsertCustomerLinkAsync(shopper.UserId, customerReference, existingCustomer.Id, cancellationToken);
            return existingCustomer.Id;
        }

        try
        {
            var createdCustomer = await _maxioClient.CreateCustomerAsync(
                new MaxioCreateCustomer
                {
                    FirstName = shopper.FirstName,
                    LastName = shopper.LastName,
                    Email = shopper.Email,
                    Reference = customerReference
                },
                cancellationToken);

            await UpsertCustomerLinkAsync(shopper.UserId, customerReference, createdCustomer.Id, cancellationToken);
            return createdCustomer.Id;
        }
        catch (MaxioApiException ex) when (ex.UpstreamStatusCode == 422)
        {
            var racedCustomer = await _maxioClient.LookupCustomerByReferenceAsync(customerReference, cancellationToken);
            if (racedCustomer is not null)
            {
                await UpsertCustomerLinkAsync(shopper.UserId, customerReference, racedCustomer.Id, cancellationToken);
                return racedCustomer.Id;
            }

            throw;
        }
    }

    private async Task UpsertCustomerLinkAsync(string userId, string customerReference, int maxioCustomerId, CancellationToken cancellationToken)
    {
        var link = await _context.MaxioCustomerLinks
            .FirstOrDefaultAsync(item => item.UserId == userId, cancellationToken);

        if (link is null)
        {
            _context.MaxioCustomerLinks.Add(new MaxioCustomerLink(userId, customerReference, maxioCustomerId));
        }
        else if (link.MaxioCustomerId != maxioCustomerId)
        {
            link.UpdateMaxioCustomerId(maxioCustomerId);
        }
        else
        {
            return;
        }

        await _context.SaveChangesAsync(cancellationToken);
    }

    private async Task UpsertSubscriptionLinkAsync(
        string userId,
        string subscriptionReference,
        int maxioCustomerId,
        int maxioSubscriptionId,
        string planHandle,
        CancellationToken cancellationToken)
    {
        var link = await _context.MaxioSubscriptionLinks
            .FirstOrDefaultAsync(item => item.SubscriptionReference == subscriptionReference, cancellationToken);

        if (link is null)
        {
            _context.MaxioSubscriptionLinks.Add(new MaxioSubscriptionLink(
                userId,
                subscriptionReference,
                maxioCustomerId,
                maxioSubscriptionId,
                planHandle));
        }
        else
        {
            link.Update(maxioCustomerId, maxioSubscriptionId, planHandle);
        }

        await _context.SaveChangesAsync(cancellationToken);
    }

    private async Task<ShopperIdentity> ResolveShopperAsync(string userName, CancellationToken cancellationToken)
    {
        var normalizedUserName = userName.Trim();
        var applicationUser = await _userManager.FindByNameAsync(normalizedUserName);

        // The token's user name is the stable identity across in-memory identity restarts.
        var userId = normalizedUserName;

        var email = !string.IsNullOrWhiteSpace(applicationUser?.Email)
            ? applicationUser!.Email!
            : normalizedUserName.Contains('@') ? normalizedUserName : $"{normalizedUserName}@eshop.local";

        var localPart = normalizedUserName.Split('@')[0];
        if (string.IsNullOrWhiteSpace(localPart))
        {
            localPart = "eShop";
        }

        var firstName = localPart.Length > 100 ? localPart[..100] : localPart;
        return new ShopperIdentity(userId, email, firstName, "Customer");
    }

    private string GetRequiredProductFamilyHandle()
    {
        var handle = _settings.Value.ProductFamilyHandle?.Trim();
        if (string.IsNullOrWhiteSpace(handle))
        {
            throw new MaxioConfigurationException("Maxio:ProductFamilyHandle must be configured.");
        }

        return handle;
    }

    private static SubscriptionPlan MapPlan(MaxioProduct product, string productFamilyHandle)
    {
        return new SubscriptionPlan
        {
            ProductId = product.Id,
            Handle = product.Handle ?? string.Empty,
            Name = product.Name ?? product.Handle ?? $"Plan {product.Id}",
            Description = product.Description,
            PriceInCents = product.PriceInCents,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit,
            TrialPriceInCents = product.TrialPriceInCents,
            TrialInterval = product.TrialInterval,
            TrialIntervalUnit = product.TrialIntervalUnit,
            RequireCreditCard = product.RequireCreditCard,
            ProductFamilyHandle = product.ProductFamily?.Handle ?? productFamilyHandle,
            PricePointId = product.ProductPricePointId ?? product.DefaultProductPricePointId,
            PricePointHandle = product.ProductPricePointHandle,
            PricePointName = product.ProductPricePointName
        };
    }

    private static SubscriptionDetails MapDetails(MaxioSubscription subscription, string? fallbackPlanHandle)
    {
        var product = subscription.Product;
        var priceInCents = subscription.ProductPriceInCents
            ?? product?.PriceInCents
            ?? subscription.CurrentBillingAmountInCents
            ?? 0;

        return new SubscriptionDetails
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            PlanHandle = product?.Handle ?? fallbackPlanHandle,
            PlanName = product?.Name,
            ProductId = product?.Id,
            PricePointId = subscription.ProductPricePointId ?? product?.ProductPricePointId,
            PriceInCents = priceInCents,
            Interval = product?.Interval,
            IntervalUnit = product?.IntervalUnit,
            State = subscription.State ?? "unknown",
            NextBillingDate = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            NextAssessmentAt = subscription.NextAssessmentAt,
            CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
            ActivatedAt = subscription.ActivatedAt,
            CreatedAt = subscription.CreatedAt,
            CustomerId = subscription.Customer?.Id,
            CustomerReference = subscription.Customer?.Reference,
            BalanceInCents = subscription.BalanceInCents ?? 0,
            Currency = subscription.Currency
        };
    }

    private static string BuildCustomerReference(string userId)
    {
        return $"eshop-{userId}";
    }

    private static string BuildSubscriptionReference(string userId, string planHandle, SubscribeCommand command)
    {
        var discriminator = !string.IsNullOrWhiteSpace(command.IdempotencyKey)
            ? $"idem-{command.IdempotencyKey.Trim()}"
            : !string.IsNullOrWhiteSpace(command.PricePointHandle)
                ? $"pp-{command.PricePointHandle.Trim()}"
                : command.PricePointId.HasValue
                    ? $"pp-{command.PricePointId.Value}"
                    : "default";

        var raw = $"eshop-sub-{userId}-{planHandle}-{discriminator}";
        if (raw.Length <= 200)
        {
            return raw;
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
        return $"eshop-sub-{hash}";
    }

    private sealed record ShopperIdentity(string UserId, string Email, string FirstName, string LastName);
}
