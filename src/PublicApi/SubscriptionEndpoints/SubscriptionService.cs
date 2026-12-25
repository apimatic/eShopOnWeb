using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionService : ISubscriptionService
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> EnrollmentLocks = new(StringComparer.Ordinal);
    private static readonly HashSet<string> CurrentStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "pending", "awaiting_signup", "trialing", "assessing", "active", "soft_failure", "past_due", "paused", "on_hold", "suspended", "unpaid"
    };

    private readonly IMaxioBillingClient _maxio;
    private readonly AppIdentityDbContext _identityDb;
    public SubscriptionService(
        IMaxioBillingClient maxio,
        AppIdentityDbContext identityDb)
    {
        _maxio = maxio;
        _identityDb = identityDb;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var productsTask = _maxio.ListProductsForConfiguredFamilyAsync(cancellationToken);
        var siteTask = _maxio.GetSiteAsync(cancellationToken);
        await Task.WhenAll(productsTask, siteTask);
        var products = await productsTask;
        var currency = (await siteTask).Currency;
        return products
            .Where(product => product.ArchivedAt is null && !product.RequireCreditCard && product.PriceInCents.HasValue && !string.IsNullOrWhiteSpace(product.Handle))
            .Select(product => ToPlanDto(product, currency))
            .OrderBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<SubscribeResponse> SubscribeAsync(ApplicationUser user, string planHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionFlowException(HttpStatusCode.BadRequest, "PlanHandle is required.");
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new SubscriptionFlowException(HttpStatusCode.Conflict, "The signed-in account needs an email address before it can subscribe.");
        }

        var plans = await _maxio.ListProductsForConfiguredFamilyAsync(cancellationToken);
        var plan = plans.FirstOrDefault(product =>
            product.ArchivedAt is null && !product.RequireCreditCard && product.PriceInCents.HasValue && string.Equals(product.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            throw new SubscriptionFlowException(HttpStatusCode.NotFound, "That plan is not available.");
        }

        var lockKey = user.Id + ":" + planHandle;
        var enrollmentLock = EnrollmentLocks.GetOrAdd(lockKey, _ => new SemaphoreSlim(1, 1));
        await enrollmentLock.WaitAsync(cancellationToken);
        try
        {
            return await SubscribeUnderLockAsync(user, plan, cancellationToken);
        }
        finally
        {
            enrollmentLock.Release();
        }
    }

    public async Task<MySubscriptionsResponse> ListMySubscriptionsAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var customer = await _maxio.FindCustomerByReferenceAsync(user.Id, cancellationToken);
        if (customer is null)
        {
            return new MySubscriptionsResponse();
        }

        var products = await _maxio.ListProductsForConfiguredFamilyAsync(cancellationToken);
        var familyHandles = products
            .Where(product => !string.IsNullOrWhiteSpace(product.Handle))
            .Select(product => product.Handle!)
            .ToHashSet(StringComparer.Ordinal);

        var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var site = await _maxio.GetSiteAsync(cancellationToken);
        var result = subscriptions
            .Where(subscription => subscription.Product?.Handle is { } handle && familyHandles.Contains(handle))
            .Select(subscription => ToSubscriptionDto(subscription, site.Currency))
            .OrderByDescending(subscription => subscription.SubscriptionId)
            .ToArray();

        return new MySubscriptionsResponse { Subscriptions = result };
    }

    private async Task<SubscribeResponse> SubscribeUnderLockAsync(ApplicationUser user, MaxioProduct plan, CancellationToken cancellationToken)
    {
        var customer = await EnsureCustomerAsync(user, cancellationToken);
        var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var site = await _maxio.GetSiteAsync(cancellationToken);
        var currentPlanSubscription = subscriptions.FirstOrDefault(subscription =>
            string.Equals(subscription.Product?.Handle, plan.Handle, StringComparison.Ordinal) && IsCurrent(subscription.State));

        var enrollment = await _identityDb.MaxioSubscriptionEnrollments
            .SingleOrDefaultAsync(item => item.EnrollmentKey == CreateEnrollmentKey(user.Id, plan.Handle!), cancellationToken);

        if (enrollment?.Status == MaxioSubscriptionEnrollment.Pending)
        {
            var reconciled = subscriptions.FirstOrDefault(subscription =>
                string.Equals(subscription.Reference, enrollment.RequestReference, StringComparison.Ordinal));
            if (reconciled is not null)
            {
                CompleteEnrollment(enrollment, customer.Id, reconciled);
                await _identityDb.SaveChangesAsync(cancellationToken);
                return ToSubscribeResponse(reconciled, site.Currency, created: false);
            }

            if (currentPlanSubscription is not null)
            {
                CompleteEnrollment(enrollment, customer.Id, currentPlanSubscription);
                await _identityDb.SaveChangesAsync(cancellationToken);
                return ToSubscribeResponse(currentPlanSubscription, site.Currency, created: false);
            }

            throw EnrollmentPending();
        }

        if (currentPlanSubscription is not null)
        {
            enrollment ??= new MaxioSubscriptionEnrollment
            {
                EnrollmentKey = CreateEnrollmentKey(user.Id, plan.Handle!),
                UserId = user.Id,
                ProductHandle = plan.Handle!,
                RequestReference = currentPlanSubscription.Reference ?? CreateSubscriptionReference(),
                CreatedAtUtc = DateTimeOffset.UtcNow
            };
            CompleteEnrollment(enrollment, customer.Id, currentPlanSubscription);
            if (_identityDb.Entry(enrollment).State == EntityState.Detached)
            {
                _identityDb.MaxioSubscriptionEnrollments.Add(enrollment);
            }
            await SaveEnrollmentAsync(enrollment, cancellationToken);
            return ToSubscribeResponse(currentPlanSubscription, site.Currency, created: false);
        }

        if (enrollment is not null)
        {
            // A completed enrollment can be replaced only after Maxio reports no current subscription.
            // Failed requests are retried with a fresh reference; pending requests stay reserved until reconciled.
            enrollment.RequestReference = CreateSubscriptionReference();
            enrollment.MaxioCustomerId = customer.Id;
            enrollment.MaxioSubscriptionId = null;
            enrollment.Status = MaxioSubscriptionEnrollment.Pending;
            enrollment.LastError = null;
            enrollment.UpdatedAtUtc = DateTimeOffset.UtcNow;
            enrollment.ConcurrencyVersion = Guid.NewGuid();
        }
        else
        {
            enrollment = new MaxioSubscriptionEnrollment
            {
                EnrollmentKey = CreateEnrollmentKey(user.Id, plan.Handle!),
                UserId = user.Id,
                ProductHandle = plan.Handle!,
                RequestReference = CreateSubscriptionReference(),
                MaxioCustomerId = customer.Id,
                Status = MaxioSubscriptionEnrollment.Pending,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            _identityDb.MaxioSubscriptionEnrollments.Add(enrollment);
        }

        try
        {
            await _identityDb.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw EnrollmentPending();
        }
        catch (DbUpdateException)
        {
            if (_identityDb.Entry(enrollment).State == EntityState.Added)
            {
                _identityDb.Entry(enrollment).State = EntityState.Detached;
            }
            throw EnrollmentPending();
        }

        try
        {
            var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
            var created = await _maxio.CreateSubscriptionAsync(plan.Handle!, customer.Id, enrollment.RequestReference, collectionMethod, cancellationToken);
            CompleteEnrollment(enrollment, customer.Id, created);
            await _identityDb.SaveChangesAsync(cancellationToken);
            return ToSubscribeResponse(created, site.Currency, created: true);
        }
        catch (MaxioApiException exception)
        {
            if (exception.OutcomeMayBeUnknown)
            {
                try
                {
                    var reconciledSubscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
                    var reconciled = reconciledSubscriptions.FirstOrDefault(subscription =>
                        string.Equals(subscription.Reference, enrollment.RequestReference, StringComparison.Ordinal));
                    if (reconciled is not null)
                    {
                        CompleteEnrollment(enrollment, customer.Id, reconciled);
                        await _identityDb.SaveChangesAsync(cancellationToken);
                        return ToSubscribeResponse(reconciled, site.Currency, created: false);
                    }
                }
                catch (Exception reconciliationException) when (reconciliationException is MaxioApiException or HttpRequestException or TaskCanceledException)
                {
                    // Leave the durable reservation pending; another request can reconcile it after Maxio recovers.
                }

                throw;
            }

            try
            {
                var reconciledSubscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
                var reconciled = reconciledSubscriptions.FirstOrDefault(subscription =>
                    string.Equals(subscription.Reference, enrollment.RequestReference, StringComparison.Ordinal));
                if (reconciled is not null)
                {
                    CompleteEnrollment(enrollment, customer.Id, reconciled);
                    await _identityDb.SaveChangesAsync(cancellationToken);
                    return ToSubscribeResponse(reconciled, site.Currency, created: false);
                }
            }
            catch (Exception reconciliationException) when (reconciliationException is MaxioApiException or HttpRequestException or TaskCanceledException)
            {
                // Preserve the original Maxio error below.
            }

            enrollment.Status = MaxioSubscriptionEnrollment.Failed;
            enrollment.LastError = exception.Message.Length <= 1000 ? exception.Message : exception.Message[..1000];
            enrollment.UpdatedAtUtc = DateTimeOffset.UtcNow;
            enrollment.ConcurrencyVersion = Guid.NewGuid();
            await _identityDb.SaveChangesAsync(cancellationToken);
            throw;
        }
        catch (HttpRequestException)
        {
            // The remote create may have completed before the connection failed. Keep the reservation to prevent duplicates.
            throw;
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // HttpClient timeout leaves the remote outcome unknown, so keep the reservation for reconciliation.
            throw;
        }
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var existing = await _maxio.FindCustomerByReferenceAsync(user.Id, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            return await _maxio.CreateCustomerAsync(user.Id, user.Email!, cancellationToken);
        }
        catch (MaxioApiException exception) when (exception.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // Maxio enforces customer-reference uniqueness; resolve a concurrent create by reading that reference.
            var concurrentCustomer = await _maxio.FindCustomerByReferenceAsync(user.Id, cancellationToken);
            if (concurrentCustomer is not null)
            {
                return concurrentCustomer;
            }

            throw;
        }
    }

    private async Task SaveEnrollmentAsync(MaxioSubscriptionEnrollment enrollment, CancellationToken cancellationToken)
    {
        enrollment.UpdatedAtUtc = DateTimeOffset.UtcNow;
        enrollment.ConcurrencyVersion = Guid.NewGuid();
        await _identityDb.SaveChangesAsync(cancellationToken);
    }

    private static void CompleteEnrollment(MaxioSubscriptionEnrollment enrollment, long customerId, MaxioSubscription subscription)
    {
        enrollment.MaxioCustomerId = customerId;
        enrollment.MaxioSubscriptionId = subscription.Id;
        enrollment.Status = MaxioSubscriptionEnrollment.Completed;
        enrollment.LastError = null;
        enrollment.UpdatedAtUtc = DateTimeOffset.UtcNow;
        enrollment.ConcurrencyVersion = Guid.NewGuid();
    }

    private static bool IsCurrent(string state) => CurrentStates.Contains(state);

    private static SubscriptionPlanDto ToPlanDto(MaxioProduct product, string currency)
    {
        var cents = product.PriceInCents ?? 0;
        return new SubscriptionPlanDto
        {
            Handle = product.Handle!,
            Name = product.Name,
            Description = product.Description,
            Price = cents / 100m,
            PriceInCents = cents,
            Currency = currency,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit,
            RequiresPaymentMethod = product.RequireCreditCard
        };
    }

    private static UserSubscriptionDto ToSubscriptionDto(MaxioSubscription subscription, string currency)
    {
        var priceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents;
        return new UserSubscriptionDto
        {
            SubscriptionId = subscription.Id,
            PlanHandle = subscription.Product?.Handle ?? string.Empty,
            PlanName = subscription.Product?.Name ?? string.Empty,
            PriceInCents = priceInCents,
            Price = priceInCents.HasValue ? priceInCents.Value / 100m : null,
            Currency = currency,
            State = subscription.State,
            NextBillingAt = subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
            NextAssessmentAt = subscription.NextAssessmentAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt
        };
    }

    private static SubscribeResponse ToSubscribeResponse(MaxioSubscription subscription, string currency, bool created)
    {
        var detail = ToSubscriptionDto(subscription, currency);
        return new SubscribeResponse
        {
            SubscriptionId = detail.SubscriptionId,
            PlanHandle = detail.PlanHandle,
            PlanName = detail.PlanName,
            PriceInCents = detail.PriceInCents,
            Price = detail.Price,
            Currency = detail.Currency,
            State = detail.State,
            NextBillingAt = detail.NextBillingAt,
            NextAssessmentAt = detail.NextAssessmentAt,
            CurrentPeriodEndsAt = detail.CurrentPeriodEndsAt,
            Created = created
        };
    }

    private static string CreateSubscriptionReference() => $"eshop-{Guid.NewGuid():N}";

    private static string CreateEnrollmentKey(string userId, string planHandle)
    {
        var keyBytes = SHA256.HashData(Encoding.UTF8.GetBytes(userId + "\0" + planHandle));
        return Convert.ToHexString(keyBytes);
    }

    private static SubscriptionFlowException EnrollmentPending() =>
        new(HttpStatusCode.Conflict, "A subscription request for this plan is already in progress. Retry after it completes.");
}
