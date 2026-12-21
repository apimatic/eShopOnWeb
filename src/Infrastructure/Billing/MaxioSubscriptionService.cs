using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Subscription capability backed by Maxio Advanced Billing. Maxio is the billing system of
/// record; the local UserSubscriptions table is only an idempotency/lookup index.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const string CustomerReferencePrefix = "eshoponweb:";
    private const string SubscriptionReferenceMarker = ":subscription:";
    private static readonly string[] TerminalStates = { "canceled", "expired", "failed_to_create", "trial_ended" };

    private readonly IMaxioClient _client;
    private readonly MaxioSettings _settings;
    private readonly CatalogContext _db;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        IMaxioClient client,
        IOptions<MaxioSettings> settings,
        CatalogContext db,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _db = db;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var familyHandle = _settings.ProductFamilyHandle;
            if (string.IsNullOrWhiteSpace(familyHandle) || !MaxioSettings.IsSafeHandle(familyHandle))
            {
                throw new BillingUnavailableException($"{MaxioSettings.SectionName}:ProductFamilyHandle is not configured or is invalid.");
            }

            // Product family handles are stable across Maxio re-seeds; ids are not.
            var family = await _client.GetAsync<FamilyEnvelope>(
                $"product_families/handle:{familyHandle}.json", cancellationToken);
            if (family?.ProductFamily is null)
            {
                throw new BillingUnavailableException("The configured Maxio product family could not be found.");
            }

            var products = await _client.GetListAsync<ProductEnvelope>(
                $"product_families/{family.ProductFamily.Id}/products.json?per_page=200", cancellationToken);

            return products
                // Only self-serviceable plans: this flow deliberately collects no payment details.
                .Where(p => p.Product is not null && !p.Product.ArchivedAt.HasValue
                    && p.Product.Handle is not null && !p.Product.RequireCreditCard)
                .Select(p => new SubscriptionPlan(
                    p.Product!.Handle!,
                    p.Product.Name,
                    p.Product.Description ?? string.Empty,
                    p.Product.PriceInCents / 100m,
                    p.Product.Interval,
                    p.Product.IntervalUnit,
                    p.Product.RequireCreditCard))
                .OrderBy(p => p.Price)
                .ThenBy(p => p.Handle, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (MaxioApiException ex)
        {
            throw Translate(ex, "read subscription plans");
        }
    }

    public async Task<SubscriptionResult> SubscribeAsync(
        SubscriptionIdentity user,
        string planHandle,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(planHandle) || !MaxioSettings.IsSafeHandle(planHandle))
        {
            throw new SubscriptionPlanNotFoundException(planHandle ?? string.Empty);
        }

        try
        {
            var plans = await GetPlansAsync(cancellationToken);
            var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
                ?? throw new SubscriptionPlanNotFoundException(planHandle);

            var customer = await EnsureCustomerAsync(user, cancellationToken);
            var customerReference = CustomerReferencePrefix + user.UserReference;
            var subscriptionReference = $"{customerReference}{SubscriptionReferenceMarker}{plan.Handle}";
            var existing = await GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);

            var samePlan = existing.FirstOrDefault(s => string.Equals(s.Reference, subscriptionReference, StringComparison.OrdinalIgnoreCase));
            if (samePlan is not null && !IsTerminal(samePlan.State))
            {
                // A double-click (or a retry after a timeout) returns the original subscription.
                _logger.LogInformation("Subscription {Reference} already exists for {Customer}; returning it", subscriptionReference, customer.Id);
                var confirmedExisting = await ReloadAsync(samePlan, cancellationToken);
                return new SubscriptionResult(ToDetails(confirmedExisting, customer.Id), false);
            }

            if (existing.Any(s => !IsTerminal(s.State)))
            {
                throw new ActiveSubscriptionExistsException(
                    "This user already has an active subscription. Cancel it in Maxio before subscribing to another plan.");
            }

            // Stable across processes and clicks, so two concurrent requests share Maxio's
            // 60-minute duplicate-submission window instead of creating two subscriptions.
            var uniquenessToken = StableGuid(samePlan is null
                ? subscriptionReference
                : $"{subscriptionReference}:{samePlan.Id}");

            SubscriptionEnvelope created;
            try
            {
                created = await _client.PostAsync<SubscriptionEnvelope>(
                    "subscriptions.json",
                    "subscription",
                    new
                    {
                        product_handle = plan.Handle,
                        customer_id = customer.Id,
                        reference = subscriptionReference,
                        // The seeded plans do not require a payment method; remittance avoids
                        // card capture / 3-DS while still creating a real recurring subscription.
                        payment_collection_method = "remittance"
                    },
                    uniquenessToken,
                    cancellationToken);
            }
            catch (MaxioApiException ex) when (ex.IsDuplicate)
            {
                var raced = await ReadSubscriptionByReferenceAsync(customer.Id, subscriptionReference, cancellationToken);
                if (raced is not null)
                {
                    var confirmedRace = await ReloadAsync(raced, cancellationToken);
                    return new SubscriptionResult(ToDetails(confirmedRace, customer.Id), false);
                }

                throw new BillingUnavailableException(
                    "Maxio reported a duplicate subscription but it could not be read back yet. Please retry.");
            }

            if (created.Subscription is null)
            {
                throw new BillingUnavailableException("Maxio did not return a subscription after signup.");
            }

            // Read back so state, price and next billing date come from the system of record.
            var subscription = await ReloadAsync(created.Subscription, cancellationToken);
            var details = ToDetails(subscription, customer.Id);
            await PersistMappingAsync(user, customer.Id, details, cancellationToken);

            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} for customer {CustomerId} on plan {Plan}",
                subscription.Id, customer.Id, plan.Handle);
            return new SubscriptionResult(details, true);
        }
        catch (MaxioApiException ex)
        {
            throw Translate(ex, "create subscription");
        }
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsAsync(
        SubscriptionIdentity user,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var customer = await FindCustomerAsync(user, cancellationToken);
            if (customer is null)
            {
                return Array.Empty<SubscriptionDetails>();
            }

            var subscriptions = await GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);
            var details = subscriptions.Select(s => ToDetails(s, customer.Id)).ToList();

            foreach (var subscription in subscriptions.Where(s => ExtractPlanHandle(s.Reference) is not null))
            {
                await PersistMappingAsync(user, customer.Id, ToDetails(subscription, customer.Id), cancellationToken);
            }

            return details;
        }
        catch (MaxioApiException ex)
        {
            throw Translate(ex, "read subscriptions");
        }
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(SubscriptionIdentity user, CancellationToken cancellationToken)
    {
        var reference = CustomerReferencePrefix + user.UserReference;
        var existing = await FindCustomerAsync(user, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var email = user.Email;
        var firstName = string.IsNullOrWhiteSpace(user.FirstName) ? email.Split('@')[0] : user.FirstName;
        var lastName = string.IsNullOrWhiteSpace(user.LastName) ? "eShopOnWeb" : user.LastName;

        try
        {
            var created = await _client.PostAsync<CustomerEnvelope>(
                "customers.json",
                "customer",
                new
                {
                    first_name = firstName,
                    last_name = lastName,
                    email,
                    reference
                },
                StableGuid($"{reference}:customer"),
                cancellationToken);

            if (created.Customer is null)
            {
                throw new BillingUnavailableException("Maxio did not return a customer after lookup/creation.");
            }

            return created.Customer;
        }
        catch (MaxioApiException ex) when (ex.IsDuplicate)
        {
            // A concurrent request created the customer first; look it up instead of retrying the POST.
            var raced = await FindCustomerAsync(user, cancellationToken);
            if (raced is not null)
            {
                return raced;
            }

            throw new BillingUnavailableException(
                "Maxio reported a duplicate customer but it could not be read back yet. Please retry.");
        }
    }

    private async Task<MaxioCustomer?> FindCustomerAsync(SubscriptionIdentity user, CancellationToken cancellationToken)
    {
        var reference = CustomerReferencePrefix + user.UserReference;
        var envelope = await _client.GetAsync<CustomerEnvelope>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return envelope?.Customer;
    }

    private async Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var envelopes = await _client.GetListAsync<SubscriptionEnvelope>(
            $"customers/{customerId}/subscriptions.json?per_page=200", cancellationToken);
        return envelopes.Where(s => s.Subscription is not null).Select(s => s.Subscription!).ToList();
    }

    /// <summary>
    /// A subscription can briefly be reported as "pending" while Maxio finishes provisioning.
    /// Read it by id until it settles so callers see a usable state and billing date.
    /// </summary>
    private async Task<MaxioSubscription> ReloadAsync(MaxioSubscription subscription, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var fresh = await _client.GetAsync<SubscriptionEnvelope>(
                $"subscriptions/{subscription.Id}.json", cancellationToken);
            if (fresh?.Subscription is not null)
            {
                subscription = fresh.Subscription;
                if (!string.Equals(subscription.State, "pending", StringComparison.OrdinalIgnoreCase))
                {
                    return subscription;
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
        }

        return subscription;
    }

    private async Task<MaxioSubscription?> ReadSubscriptionByReferenceAsync(
        long customerId, string reference, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var subscriptions = await GetCustomerSubscriptionsAsync(customerId, cancellationToken);
            var match = subscriptions.FirstOrDefault(s =>
                string.Equals(s.Reference, reference, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
        }

        return null;
    }

    private async Task PersistMappingAsync(
        SubscriptionIdentity user, long customerId, SubscriptionDetails details, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var existing = await _db.UserSubscriptions.SingleOrDefaultAsync(
            x => x.UserReference == user.UserReference && x.ProductHandle == details.PlanHandle, cancellationToken);

        if (existing is null)
        {
            _db.UserSubscriptions.Add(new UserSubscription
            {
                UserReference = user.UserReference,
                SubscriptionReference = details.SubscriptionReference,
                MaxioCustomerId = customerId,
                MaxioSubscriptionId = details.MaxioSubscriptionId,
                ProductHandle = details.PlanHandle,
                CreatedAtUtc = now,
                LastVerifiedAtUtc = now
            });
        }
        else
        {
            existing.SubscriptionReference = details.SubscriptionReference;
            existing.MaxioCustomerId = customerId;
            existing.MaxioSubscriptionId = details.MaxioSubscriptionId;
            existing.LastVerifiedAtUtc = now;
        }

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            // A local write failure must not mask a successful Maxio signup; Maxio can be
            // reconciled by customer reference on the next read.
            _logger.LogWarning(ex, "Could not persist the local subscription mapping for {User}", user.UserReference);
        }
    }

    private static SubscriptionDetails ToDetails(MaxioSubscription subscription, long customerId)
    {
        var planHandle = ExtractPlanHandle(subscription.Reference) ?? subscription.Product?.Handle ?? string.Empty;
        var priceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0;
        return new SubscriptionDetails(
            subscription.Id,
            customerId,
            subscription.Reference ?? string.Empty,
            planHandle,
            subscription.Product?.Name ?? planHandle,
            priceInCents / 100m,
            subscription.State,
            subscription.NextBillingAt ?? subscription.CurrentPeriodEndsAt,
            subscription.CurrentPeriodEndsAt);
    }

    private static string? ExtractPlanHandle(string? subscriptionReference)
    {
        if (string.IsNullOrEmpty(subscriptionReference))
        {
            return null;
        }

        var marker = subscriptionReference.LastIndexOf(SubscriptionReferenceMarker, StringComparison.Ordinal);
        if (marker < 0)
        {
            return null;
        }

        var handle = subscriptionReference[(marker + SubscriptionReferenceMarker.Length)..];
        return string.IsNullOrWhiteSpace(handle) ? null : handle;
    }

    private static bool IsTerminal(string state) =>
        TerminalStates.Contains(state ?? string.Empty, StringComparer.OrdinalIgnoreCase);

    private static Guid StableGuid(string seed)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        return new Guid(bytes.AsSpan(0, 16));
    }

    private static BillingUnavailableException Translate(MaxioApiException exception, string operation) =>
        exception.IsRateLimited
            ? new BillingUnavailableException("Maxio is rate limiting requests right now; please retry shortly.")
            : new BillingUnavailableException($"Unable to {operation} via Maxio: {exception.Message}");
}
