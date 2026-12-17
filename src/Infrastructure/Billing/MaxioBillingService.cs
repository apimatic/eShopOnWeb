using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioBillingService : IMaxioBillingService
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> UserLocks = new();
    private static readonly HashSet<string> EndedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create",
        "trial_ended"
    };

    private readonly IMaxioApiClient _maxioClient;
    private readonly CatalogContext _dbContext;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(
        IMaxioApiClient maxioClient,
        CatalogContext dbContext,
        IOptions<MaxioOptions> options,
        ILogger<MaxioBillingService> logger)
    {
        _maxioClient = maxioClient;
        _dbContext = dbContext;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanModel>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var family = await ResolveProductFamilyAsync(cancellationToken);
        var products = await _maxioClient.ListProductsForFamilyAsync(family.Id, cancellationToken);

        var plans = new List<SubscriptionPlanModel>();
        foreach (var product in products.Where(p => p.ArchivedAt is null).OrderBy(p => p.Id))
        {
            IReadOnlyList<MaxioProductPricePoint> pricePoints;
            try
            {
                pricePoints = await _maxioClient.ListProductPricePointsAsync(product.Id, cancellationToken);
            }
            catch (MaxioApiException ex) when (ex.UpstreamStatusCode == 404)
            {
                pricePoints = Array.Empty<MaxioProductPricePoint>();
            }

            var activePricePoints = pricePoints
                .Where(pp => pp.ArchivedAt is null)
                .OrderBy(pp => pp.Id)
                .ToList();

            var defaultPricePointId = product.DefaultProductPricePointId
                ?? product.ProductPricePointId
                ?? activePricePoints.FirstOrDefault(pp => string.Equals(pp.Type, "default", StringComparison.OrdinalIgnoreCase))?.Id;

            var pricePointModels = activePricePoints
                .Select(pp => new SubscriptionPricePointModel(
                    pp.Id,
                    pp.Name,
                    pp.Handle,
                    pp.PriceInCents,
                    pp.Interval,
                    pp.IntervalUnit,
                    pp.Id == defaultPricePointId || string.Equals(pp.Type, "default", StringComparison.OrdinalIgnoreCase),
                    pp.Type,
                    pp.TrialPriceInCents,
                    pp.TrialInterval,
                    pp.TrialIntervalUnit,
                    pp.InitialChargeInCents))
                .ToList();

            plans.Add(new SubscriptionPlanModel(
                product.Id,
                product.Handle,
                product.Name ?? product.Handle ?? $"Plan {product.Id}",
                product.Description,
                product.PriceInCents,
                product.Interval,
                product.IntervalUnit,
                defaultPricePointId,
                product.ProductPricePointName,
                product.RequireCreditCard,
                product.Taxable,
                product.TrialPriceInCents,
                product.TrialInterval,
                product.TrialIntervalUnit,
                product.InitialChargeInCents,
                pricePointModels));
        }

        return plans;
    }

    public async Task<SubscribeOutcome> SubscribeAsync(
        BillingUser user,
        SubscriptionPurchaseRequest request,
        CancellationToken cancellationToken = default)
    {
        var userLock = UserLocks.GetOrAdd(user.UserId, _ => new SemaphoreSlim(1, 1));
        await userLock.WaitAsync(cancellationToken);
        try
        {
            var family = await ResolveProductFamilyAsync(cancellationToken);
            var products = await _maxioClient.ListProductsForFamilyAsync(family.Id, cancellationToken);
            var product = ResolvePlan(products, request);
            var pricePointId = await ResolvePricePointIdAsync(product, request, cancellationToken);
            var account = await EnsureCustomerAsync(user, cancellationToken);

            var existingSubscriptions = await ListSubscriptionsForAccountAsync(account, user, cancellationToken);
            var currentSubscription = existingSubscriptions
                .Where(s => !EndedStates.Contains(s.State ?? string.Empty))
                .OrderByDescending(s => s.Id)
                .FirstOrDefault();

            if (currentSubscription is not null)
            {
                var samePlan = (product.Handle is not null
                        && string.Equals(currentSubscription.Product?.Handle, product.Handle, StringComparison.OrdinalIgnoreCase))
                    || currentSubscription.Product?.Id == product.Id;

                if (!samePlan)
                {
                    var currentPlanName = currentSubscription.Product?.Name
                        ?? currentSubscription.Product?.Handle
                        ?? "another plan";
                    throw new BillingException(
                        $"The user already has an active subscription to '{currentPlanName}'. Cancel or change the existing subscription before subscribing to '{product.Name ?? product.Handle}'.",
                        409);
                }

                var existingSummary = MapSummary(currentSubscription, account);
                UpdateAccount(account, existingSummary);
                await _dbContext.SaveChangesAsync(cancellationToken);
                return new SubscribeOutcome(existingSummary, false);
            }

            var createRequest = new CreateSubscriptionBody
            {
                ProductHandle = product.Handle,
                ProductId = product.Handle is null ? product.Id : null,
                ProductPricePointId = pricePointId,
                CustomerId = account.MaxioCustomerId,
                Reference = BuildSubscriptionReference(user, product.Handle ?? product.Id.ToString()),
                PaymentCollectionMethod = "remittance"
            };

            var createdSubscription = await _maxioClient.CreateSubscriptionAsync(createRequest, cancellationToken);
            var summary = MapSummary(createdSubscription, account);
            UpdateAccount(account, summary);
            await _dbContext.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} for user {UserId} on plan {PlanHandle}.",
                summary.Id,
                user.UserId,
                summary.PlanHandle);

            return new SubscribeOutcome(summary, true);
        }
        finally
        {
            userLock.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionSummary>> GetMySubscriptionsAsync(
        BillingUser user,
        CancellationToken cancellationToken = default)
    {
        var customerReference = GetCustomerReference(user);
        var account = await _dbContext.SubscriptionAccounts
            .FirstOrDefaultAsync(a => a.UserId == user.UserId, cancellationToken);

        if (account is null || account.MaxioCustomerId <= 0)
        {
            var existingCustomer = await _maxioClient.FindCustomerByReferenceAsync(customerReference, cancellationToken);
            if (existingCustomer is null)
            {
                return Array.Empty<SubscriptionSummary>();
            }

            if (account is null)
            {
                account = new SubscriptionAccount
                {
                    UserId = user.UserId,
                    UserName = user.UserName
                };
                _dbContext.SubscriptionAccounts.Add(account);
            }

            account.MaxioCustomerId = existingCustomer.Id;
            account.UserName = user.UserName;
            account.UpdatedAt = DateTimeOffset.UtcNow;
            await _dbContext.SaveChangesAsync(cancellationToken);
        }

        IReadOnlyList<MaxioSubscription> subscriptions;
        try
        {
            subscriptions = await _maxioClient.ListCustomerSubscriptionsAsync(account.MaxioCustomerId, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.UpstreamStatusCode == 404)
        {
            account.MaxioCustomerId = 0;
            account.UpdatedAt = DateTimeOffset.UtcNow;
            await _dbContext.SaveChangesAsync(cancellationToken);
            return Array.Empty<SubscriptionSummary>();
        }

        var summaries = subscriptions
            .OrderByDescending(s => s.Id)
            .Select(s => MapSummary(s, account))
            .ToList();

        var current = subscriptions
            .Where(s => !EndedStates.Contains(s.State ?? string.Empty))
            .OrderByDescending(s => s.Id)
            .FirstOrDefault()
            ?? subscriptions.OrderByDescending(s => s.Id).FirstOrDefault();

        if (current is not null)
        {
            UpdateAccount(account, MapSummary(current, account));
            await _dbContext.SaveChangesAsync(cancellationToken);
        }

        return summaries;
    }

    private async Task<MaxioProductFamily> ResolveProductFamilyAsync(CancellationToken cancellationToken)
    {
        var handle = _options.ResolveProductFamilyHandle();
        var families = await _maxioClient.ListProductFamiliesAsync(cancellationToken);
        var family = families.FirstOrDefault(f => string.Equals(f.Handle, handle, StringComparison.OrdinalIgnoreCase));
        if (family is null)
        {
            throw new BillingException($"Maxio product family '{handle}' was not found.", 503);
        }

        return family;
    }

    private static MaxioProduct ResolvePlan(IReadOnlyList<MaxioProduct> products, SubscriptionPurchaseRequest request)
    {
        var planHandle = request.PlanHandle?.Trim();
        if (string.IsNullOrWhiteSpace(planHandle) && !request.PlanId.HasValue)
        {
            throw new BillingException("A planHandle or planId is required.", 400);
        }

        var activeProducts = products.Where(p => p.ArchivedAt is null).ToList();
        MaxioProduct? product;

        if (!string.IsNullOrWhiteSpace(planHandle))
        {
            product = activeProducts.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
            if (product is null)
            {
                throw new BillingException($"Plan '{planHandle}' was not found in the configured Maxio product family.", 404);
            }

            if (request.PlanId.HasValue && product.Id != request.PlanId.Value)
            {
                throw new BillingException("planHandle and planId refer to different plans.", 400);
            }
        }
        else
        {
            product = activeProducts.FirstOrDefault(p => p.Id == request.PlanId!.Value);
            if (product is null)
            {
                throw new BillingException($"Plan '{request.PlanId}' was not found in the configured Maxio product family.", 404);
            }
        }

        return product;
    }

    private async Task<int?> ResolvePricePointIdAsync(
        MaxioProduct product,
        SubscriptionPurchaseRequest request,
        CancellationToken cancellationToken)
    {
        var hasExplicitPricePoint = !string.IsNullOrWhiteSpace(request.PricePointHandle) || request.PricePointId.HasValue;
        if (!hasExplicitPricePoint)
        {
            var defaultId = product.DefaultProductPricePointId ?? product.ProductPricePointId;
            if (defaultId.HasValue)
            {
                return defaultId;
            }

            try
            {
                var pricePoints = await _maxioClient.ListProductPricePointsAsync(product.Id, cancellationToken);
                return pricePoints
                    .Where(pp => pp.ArchivedAt is null)
                    .OrderByDescending(pp => string.Equals(pp.Type, "default", StringComparison.OrdinalIgnoreCase))
                    .ThenBy(pp => pp.Id)
                    .Select(pp => (int?)pp.Id)
                    .FirstOrDefault();
            }
            catch (MaxioApiException ex) when (ex.UpstreamStatusCode == 404)
            {
                return null;
            }
        }

        var availablePricePoints = await _maxioClient.ListProductPricePointsAsync(product.Id, cancellationToken);
        var pricePointHandle = request.PricePointHandle?.Trim();
        var match = availablePricePoints
            .Where(pp => pp.ArchivedAt is null)
            .FirstOrDefault(pp =>
                (!request.PricePointId.HasValue || pp.Id == request.PricePointId.Value)
                && (string.IsNullOrWhiteSpace(pricePointHandle)
                    || string.Equals(pp.Handle, pricePointHandle, StringComparison.OrdinalIgnoreCase)));

        if (match is null)
        {
            var identifier = request.PricePointId?.ToString() ?? pricePointHandle;
            throw new BillingException($"Price point '{identifier}' was not found for plan '{product.Handle ?? product.Name}'.", 400);
        }

        return match.Id;
    }

    private async Task<SubscriptionAccount> EnsureCustomerAsync(BillingUser user, CancellationToken cancellationToken)
    {
        var customerReference = GetCustomerReference(user);
        var account = await _dbContext.SubscriptionAccounts
            .FirstOrDefaultAsync(a => a.UserId == user.UserId, cancellationToken);

        if (account is not null && account.MaxioCustomerId > 0)
        {
            return account;
        }

        var customer = await _maxioClient.FindCustomerByReferenceAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            var (firstName, lastName) = SplitName(user);
            try
            {
                customer = await _maxioClient.CreateCustomerAsync(
                    new CreateCustomerBody
                    {
                        FirstName = firstName,
                        LastName = lastName,
                        Email = user.Email,
                        Reference = customerReference
                    },
                    cancellationToken);
            }
            catch (MaxioApiException ex) when (ex.UpstreamStatusCode == 422)
            {
                customer = await _maxioClient.FindCustomerByReferenceAsync(customerReference, cancellationToken);
                if (customer is null)
                {
                    throw;
                }
            }
        }

        if (customer is null)
        {
            throw new BillingException("Unable to create or find a Maxio customer for the current user.", 502);
        }

        if (account is null)
        {
            account = new SubscriptionAccount
            {
                UserId = user.UserId,
                UserName = user.UserName
            };
            _dbContext.SubscriptionAccounts.Add(account);
        }

        account.MaxioCustomerId = customer.Id;
        account.UserName = user.UserName;
        account.UpdatedAt = DateTimeOffset.UtcNow;
        await _dbContext.SaveChangesAsync(cancellationToken);
        return account;
    }

    private async Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsForAccountAsync(
        SubscriptionAccount account,
        BillingUser user,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _maxioClient.ListCustomerSubscriptionsAsync(account.MaxioCustomerId, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.UpstreamStatusCode == 404)
        {
            account.MaxioCustomerId = 0;
            await _dbContext.SaveChangesAsync(cancellationToken);
            var refreshedAccount = await EnsureCustomerAsync(user, cancellationToken);
            return await _maxioClient.ListCustomerSubscriptionsAsync(refreshedAccount.MaxioCustomerId, cancellationToken);
        }
    }

    private static SubscriptionSummary MapSummary(MaxioSubscription subscription, SubscriptionAccount? account)
    {
        var product = subscription.Product;
        var priceInCents = subscription.ProductPriceInCents != 0
            ? subscription.ProductPriceInCents
            : product?.PriceInCents ?? account?.PriceInCents ?? 0;

        return new SubscriptionSummary(
            subscription.Id,
            subscription.Customer?.Id ?? account?.MaxioCustomerId ?? 0,
            subscription.Customer?.Reference ?? account?.UserName,
            product?.Id,
            product?.Handle ?? account?.PlanHandle,
            product?.Name ?? account?.PlanName,
            priceInCents,
            product?.Interval ?? account?.Interval,
            product?.IntervalUnit ?? account?.IntervalUnit,
            subscription.ProductPricePointId ?? product?.DefaultProductPricePointId,
            subscription.State ?? string.Empty,
            subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            subscription.NextAssessmentAt,
            subscription.CurrentPeriodEndsAt,
            subscription.CurrentPeriodStartedAt,
            subscription.ActivatedAt,
            subscription.CreatedAt,
            subscription.UpdatedAt,
            subscription.Reference);
    }

    private static void UpdateAccount(SubscriptionAccount account, SubscriptionSummary summary)
    {
        account.MaxioSubscriptionId = summary.Id;
        account.PlanHandle = summary.PlanHandle ?? account.PlanHandle;
        account.PlanName = summary.PlanName ?? account.PlanName;
        account.PriceInCents = summary.PriceInCents;
        account.Interval = summary.Interval;
        account.IntervalUnit = summary.IntervalUnit;
        account.State = summary.State;
        account.NextBillingAt = summary.NextBillingAt;
        account.CurrentPeriodEndsAt = summary.CurrentPeriodEndsAt;
        account.UpdatedAt = DateTimeOffset.UtcNow;
    }

    private static string BuildSubscriptionReference(BillingUser user, string planIdentifier)
    {
        return $"{GetCustomerReference(user)}:subscription:{planIdentifier}";
    }

    private static string GetCustomerReference(BillingUser user)
    {
        var identity = !string.IsNullOrWhiteSpace(user.UserName) ? user.UserName : user.UserId;
        return $"eshop-web:{identity}";
    }

    private static (string FirstName, string LastName) SplitName(BillingUser user)
    {
        var source = !string.IsNullOrWhiteSpace(user.Email) ? user.Email : user.UserName;
        var atIndex = source.IndexOf('@');
        var localPart = atIndex > 0 ? source[..atIndex] : source;
        var parts = localPart.Split(new[] { '.', '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length >= 2)
        {
            return (Capitalize(parts[0]), string.Join(" ", parts.Skip(1).Select(Capitalize)));
        }

        var firstName = parts.Length == 1 ? Capitalize(parts[0]) : "eShopOnWeb";
        return (firstName, "Customer");
    }

    private static string Capitalize(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        return char.ToUpperInvariant(value[0]) + value[1..];
    }
}
