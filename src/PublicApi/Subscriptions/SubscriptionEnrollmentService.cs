using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionEnrollmentService
{
    private static readonly HashSet<string> LiveSubscriptionStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "active", "trialing", "assessing", "past_due", "soft_failure", "on_hold"
    };

    private readonly AppIdentityDbContext _identityDbContext;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IMaxioAdvancedBillingClient _maxio;

    public SubscriptionEnrollmentService(
        AppIdentityDbContext identityDbContext,
        UserManager<ApplicationUser> userManager,
        IMaxioAdvancedBillingClient maxio)
    {
        _identityDbContext = identityDbContext;
        _userManager = userManager;
        _maxio = maxio;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await _maxio.ListPlansAsync(cancellationToken);
        var site = await _maxio.ReadSiteAsync(cancellationToken);

        return products
            .Where(product => !string.IsNullOrWhiteSpace(product.Handle))
            .OrderBy(product => product.Name, StringComparer.OrdinalIgnoreCase)
            .Select(product => new SubscriptionPlanDto(
                product.Handle!,
                product.Name,
                product.Description,
                ToPrice(product.PriceInCents),
                product.PriceInCents,
                site.Currency,
                product.Interval,
                product.IntervalUnit,
                product.RequireCreditCard))
            .ToArray();
    }

    public async Task<SubscriptionEnrollmentResult> SubscribeAsync(string? username, string? planHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionFlowException(400, "PlanHandle is required.");
        }

        if (planHandle.Length > 255)
        {
            throw new SubscriptionFlowException(400, "PlanHandle is too long.");
        }

        var user = await FindUserAsync(username);
        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new SubscriptionFlowException(400, "The account must have an email address before subscribing.");
        }

        var products = await _maxio.ListPlansAsync(cancellationToken);
        var plan = products.FirstOrDefault(product => string.Equals(product.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            throw new SubscriptionFlowException(404, "The selected plan is not available.");
        }

        if (plan.RequireCreditCard)
        {
            throw new SubscriptionFlowException(409, "This plan requires a payment method and cannot be enrolled through this payment-free flow.");
        }

        var site = await _maxio.ReadSiteAsync(cancellationToken);
        var idempotencyKey = ComputeIdempotencyKey(user.Id, plan.Handle!);
        var enrollment = await _identityDbContext.MaxioSubscriptionEnrollments
            .SingleOrDefaultAsync(item => item.IdempotencyKey == idempotencyKey, cancellationToken);
        var createdReservation = false;

        if (enrollment is null)
        {
            enrollment = new MaxioSubscriptionEnrollment
            {
                // Use the idempotency key as the reservation primary key too. SQL enforces the unique
                // index below; the deterministic primary key also prevents duplicate claims when the
                // PublicApi is running with EF's in-memory provider, which does not enforce indexes.
                Id = Guid.ParseExact(idempotencyKey[..32], "N"),
                UserId = user.Id,
                PlanHandle = plan.Handle!,
                IdempotencyKey = idempotencyKey,
                SubscriptionReference = Guid.NewGuid().ToString("N")
            };
            _identityDbContext.MaxioSubscriptionEnrollments.Add(enrollment);

            try
            {
                await _identityDbContext.SaveChangesAsync(cancellationToken);
                createdReservation = true;
            }
            catch (DbUpdateException)
            {
                _identityDbContext.Entry(enrollment).State = EntityState.Detached;
                enrollment = await _identityDbContext.MaxioSubscriptionEnrollments
                    .SingleOrDefaultAsync(item => item.IdempotencyKey == idempotencyKey, cancellationToken);
                if (enrollment is null)
                {
                    throw;
                }
            }
        }

        var customer = await GetOrCreateCustomerAsync(user, cancellationToken);
        if (enrollment.MaxioCustomerId != customer.Id)
        {
            enrollment.MaxioCustomerId = customer.Id;
            await _identityDbContext.SaveChangesAsync(cancellationToken);
        }

        var customerSubscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        if (enrollment.MaxioSubscriptionId.HasValue)
        {
            var mapped = customerSubscriptions.FirstOrDefault(subscription => subscription.Id == enrollment.MaxioSubscriptionId.Value);
            if (mapped is null)
            {
                throw new SubscriptionFlowException(502, "The saved Maxio subscription could not be found for this account.");
            }

            return new SubscriptionEnrollmentResult(ToDto(mapped, site.Currency), Created: false);
        }

        var previouslyCreated = customerSubscriptions.FirstOrDefault(subscription =>
            string.Equals(subscription.Reference, enrollment.SubscriptionReference, StringComparison.Ordinal));
        if (previouslyCreated is not null)
        {
            var confirmed = await RefreshSubscriptionAsync(customer.Id, previouslyCreated, cancellationToken);
            await CompleteEnrollmentAsync(enrollment, customer.Id, confirmed.Id, cancellationToken);
            return new SubscriptionEnrollmentResult(ToDto(confirmed, site.Currency), Created: false);
        }

        var existingLiveSubscription = customerSubscriptions.FirstOrDefault(subscription =>
            string.Equals(subscription.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase) &&
            subscription.State is not null && LiveSubscriptionStates.Contains(subscription.State));
        if (existingLiveSubscription is not null)
        {
            await CompleteEnrollmentAsync(enrollment, customer.Id, existingLiveSubscription.Id, cancellationToken);
            return new SubscriptionEnrollmentResult(ToDto(existingLiveSubscription, site.Currency), Created: false);
        }

        if (!createdReservation)
        {
            // A parallel request owns the durable claim. Poll Maxio briefly so a double-click can return the
            // winner's subscription instead of creating a second one or immediately surfacing a conflict.
            for (var attempt = 0; attempt < 12; attempt++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
                customerSubscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
                var concurrentSubscription = customerSubscriptions.FirstOrDefault(subscription =>
                    string.Equals(subscription.Reference, enrollment.SubscriptionReference, StringComparison.Ordinal) ||
                    (string.Equals(subscription.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase) &&
                     subscription.State is not null && LiveSubscriptionStates.Contains(subscription.State)));

                if (concurrentSubscription is not null && IsConfirmationReady(concurrentSubscription))
                {
                    await CompleteEnrollmentAsync(enrollment, customer.Id, concurrentSubscription.Id, cancellationToken);
                    return new SubscriptionEnrollmentResult(ToDto(concurrentSubscription, site.Currency), Created: false);
                }
            }

            throw new SubscriptionFlowException(409, "A subscription request for this plan is still being reconciled. Retry to retrieve its result.");
        }

        try
        {
            var subscription = await _maxio.CreateSubscriptionAsync(
                plan.Handle!,
                customer.Id,
                enrollment.SubscriptionReference,
                cancellationToken);
            subscription = await RefreshSubscriptionAsync(customer.Id, subscription, cancellationToken);
            await CompleteEnrollmentAsync(enrollment, customer.Id, subscription.Id, cancellationToken);
            return new SubscriptionEnrollmentResult(ToDto(subscription, site.Currency), Created: true);
        }
        catch (MaxioApiException exception) when (exception.StatusCode >= 400 && exception.StatusCode < 500)
        {
            await ReleaseReservationAsync(enrollment, cancellationToken);
            throw;
        }
    }

    public async Task<IReadOnlyList<MySubscriptionDto>> GetMySubscriptionsAsync(string? username, CancellationToken cancellationToken)
    {
        var user = await FindUserAsync(username);
        var customer = await _maxio.ReadCustomerByReferenceAsync(user.Id, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<MySubscriptionDto>();
        }

        var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var site = await _maxio.ReadSiteAsync(cancellationToken);
        return subscriptions.Select(subscription => ToDto(subscription, site.Currency)).ToArray();
    }

    private async Task<MaxioCustomer> GetOrCreateCustomerAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var customer = await _maxio.ReadCustomerByReferenceAsync(user.Id, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        var email = user.Email!;
        var userName = user.UserName ?? email;
        var firstName = userName.Split('@', 2)[0];
        if (string.IsNullOrWhiteSpace(firstName))
        {
            firstName = "eShopOnWeb";
        }

        try
        {
            return await _maxio.CreateCustomerAsync(new MaxioCreateCustomer
            {
                FirstName = firstName,
                LastName = "Customer",
                Email = email,
                Reference = user.Id
            }, cancellationToken);
        }
        catch (MaxioApiException exception) when (exception.StatusCode == 422)
        {
            // Maxio makes customer reference values unique, so a concurrent create can be recovered by reference.
            customer = await _maxio.ReadCustomerByReferenceAsync(user.Id, cancellationToken);
            if (customer is not null)
            {
                return customer;
            }

            throw;
        }
    }

    private async Task<ApplicationUser> FindUserAsync(string? username)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new SubscriptionFlowException(401, "The authenticated token has no user identity.");
        }

        var user = await _userManager.FindByNameAsync(username);
        return user ?? throw new SubscriptionFlowException(401, "The authenticated user no longer exists.");
    }

    private async Task CompleteEnrollmentAsync(
        MaxioSubscriptionEnrollment enrollment,
        int customerId,
        int subscriptionId,
        CancellationToken cancellationToken)
    {
        enrollment.MaxioCustomerId = customerId;
        enrollment.MaxioSubscriptionId = subscriptionId;
        enrollment.CompletedAtUtc = DateTime.UtcNow;
        await _identityDbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task ReleaseReservationAsync(MaxioSubscriptionEnrollment enrollment, CancellationToken cancellationToken)
    {
        _identityDbContext.MaxioSubscriptionEnrollments.Remove(enrollment);
        await _identityDbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task<MaxioSubscription> RefreshSubscriptionAsync(
        int customerId,
        MaxioSubscription subscription,
        CancellationToken cancellationToken)
    {
        if (IsConfirmationReady(subscription))
        {
            return subscription;
        }

        for (var attempt = 0; attempt < 12; attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
            var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customerId, cancellationToken);
            var refreshed = subscriptions.FirstOrDefault(item => item.Id == subscription.Id);
            if (refreshed is null)
            {
                continue;
            }

            subscription = refreshed;
            if (IsConfirmationReady(subscription))
            {
                return subscription;
            }
        }

        return subscription;
    }

    private static bool IsConfirmationReady(MaxioSubscription subscription) =>
        !string.Equals(subscription.State, "pending", StringComparison.OrdinalIgnoreCase) ||
        subscription.CurrentPeriodEndsAt.HasValue ||
        subscription.NextAssessmentAt.HasValue;

    private static string ComputeIdempotencyKey(string userId, string planHandle)
    {
        var value = Encoding.UTF8.GetBytes($"{userId}\n{planHandle.ToLowerInvariant()}");
        return Convert.ToHexString(SHA256.HashData(value));
    }

    private static decimal? ToPrice(long? priceInCents) => priceInCents.HasValue ? priceInCents.Value / 100m : null;

    private static MySubscriptionDto ToDto(MaxioSubscription subscription, string? currency)
    {
        var priceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents;
        return new MySubscriptionDto(
            subscription.Id,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            subscription.State,
            ToPrice(priceInCents),
            priceInCents,
            currency,
            subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
            subscription.NextAssessmentAt);
    }
}
