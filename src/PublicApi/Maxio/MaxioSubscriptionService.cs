using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioSubscriptionService
{
    private static readonly TimeSpan EnrollmentWaitLimit = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan EnrollmentLeaseDuration = TimeSpan.FromMinutes(5);
    private readonly IMaxioBillingClient _maxio;
    private readonly AppIdentityDbContext _identityDb;
    private readonly MaxioOptions _options;

    public MaxioSubscriptionService(
        IMaxioBillingClient maxio,
        AppIdentityDbContext identityDb,
        Microsoft.Extensions.Options.IOptions<MaxioOptions> options)
    {
        _maxio = maxio;
        _identityDb = identityDb;
        _options = options.Value;
    }

    public async Task<IReadOnlyList<SubscriptionPlanResponse>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var site = await GetSandboxSiteAsync(cancellationToken);
        var products = await _maxio.GetFamilyProductsAsync(cancellationToken);
        return products
            .Where(IsAvailablePlan)
            .Where(product => string.Equals(product.ProductFamily?.Handle, _options.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase))
            .OrderBy(product => product.Name, StringComparer.OrdinalIgnoreCase)
            .Select(product => ToPlanResponse(product, site.Currency))
            .ToArray();
    }

    public async Task<SubscriptionResponse> SubscribeAsync(ApplicationUser user, string productHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(productHandle))
            throw new ArgumentException("A plan handle is required.", nameof(productHandle));

        var site = await GetSandboxSiteAsync(cancellationToken);
        var products = await _maxio.GetFamilyProductsAsync(cancellationToken);
        var plan = products.FirstOrDefault(product => IsAvailablePlan(product)
            && string.Equals(product.ProductFamily?.Handle, _options.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase)
            && string.Equals(product.Handle, productHandle, StringComparison.OrdinalIgnoreCase));
        if (plan is null)
            throw new MaxioPlanNotFoundException();

        var normalizedHandle = plan.Handle!;
        var customerReference = CreateCustomerReference(user.Id);
        var subscriptionReference = CreateSubscriptionReference(user.Id, normalizedHandle);
        var enrollment = await AcquireEnrollmentAsync(user.Id, normalizedHandle, subscriptionReference, cancellationToken);

        if (!enrollment.OwnsLease && enrollment.Record.State == MaxioSubscriptionEnrollment.Succeeded)
        {
            var existing = await FindMappedSubscriptionAsync(enrollment.Record, cancellationToken);
            if (existing is null)
                throw new MaxioApiException(HttpStatusCode.NotFound, "subscriptions/lookup.json");
            if (enrollment.Record.MaxioCustomerId is long mappedCustomerId)
                EnsureSubscriptionBelongsToExpectedAccount(existing, mappedCustomerId, normalizedHandle);
            return ToSubscriptionResponse(existing, site.Currency);
        }

        try
        {
            var customer = await EnsureCustomerAsync(user, customerReference, cancellationToken);
            var foundSubscription = await _maxio.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
            if (foundSubscription is not null)
            {
                EnsureSubscriptionBelongsToExpectedAccount(foundSubscription, customer.Id, normalizedHandle);
                await CompleteEnrollmentAsync(enrollment.Record, customer.Id, foundSubscription.Id, cancellationToken);
                return ToSubscriptionResponse(foundSubscription, site.Currency);
            }

            // Without a stored payment profile, use Maxio's supported invoice-based
            // collection method for the site's billing architecture. This avoids
            // collecting a card or attempting an automatic signup charge.
            var paymentCollectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
            var createdSubscription = await _maxio.CreateSubscriptionAsync(
                normalizedHandle, customer.Id, subscriptionReference, paymentCollectionMethod, cancellationToken);
            EnsureSubscriptionBelongsToExpectedAccount(createdSubscription, customer.Id, normalizedHandle);
            await CompleteEnrollmentAsync(enrollment.Record, customer.Id, createdSubscription.Id, cancellationToken);
            return ToSubscriptionResponse(createdSubscription, site.Currency);
        }
        catch (Exception exception)
        {
            if (enrollment.OwnsLease)
            {
                // A timed-out or rejected create can race with a successful Maxio commit. Look up
                // the stable reference before deciding that this enrollment may be retried.
                try
                {
                    var recovered = await _maxio.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
                    if (recovered is not null)
                    {
                        var customer = await _maxio.FindCustomerByReferenceAsync(customerReference, cancellationToken);
                        if (customer is not null)
                        {
                            EnsureSubscriptionBelongsToExpectedAccount(recovered, customer.Id, normalizedHandle);
                            await CompleteEnrollmentAsync(enrollment.Record, customer.Id, recovered.Id, cancellationToken);
                            return ToSubscriptionResponse(recovered, site.Currency);
                        }
                    }
                }
                catch (Exception)
                {
                    // Keep the lease pending if Maxio could not confirm the result. Once it expires,
                    // the next request will reconcile by reference before it attempts another create.
                }

                if (exception is MaxioApiException apiException && IsDefinitiveClientRejection(apiException.StatusCode))
                    await MarkEnrollmentFailedAsync(enrollment.Record, cancellationToken);
            }

            throw;
        }
    }

    public async Task<IReadOnlyList<SubscriptionResponse>> GetMySubscriptionsAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var site = await GetSandboxSiteAsync(cancellationToken);
        var customer = await _maxio.FindCustomerByReferenceAsync(CreateCustomerReference(user.Id), cancellationToken);
        if (customer is null)
            return Array.Empty<SubscriptionResponse>();

        var subscriptions = await _maxio.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .Where(subscription => subscription.Product is not null)
            .OrderByDescending(subscription => subscription.Id)
            .Select(subscription => ToSubscriptionResponse(subscription, site.Currency))
            .ToArray();
    }

    private async Task<MaxioSite> GetSandboxSiteAsync(CancellationToken cancellationToken)
    {
        var site = await _maxio.GetSiteAsync(cancellationToken);
        if (!site.Test)
            throw new MaxioConfigurationException("Configured Maxio site is not a test site. Subscription billing is restricted to the sandbox during development.");
        if (string.IsNullOrWhiteSpace(site.Currency))
            throw new MaxioConfigurationException("Maxio did not return a site currency.");
        return site;
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(ApplicationUser user, string reference, CancellationToken cancellationToken)
    {
        var existing = await _maxio.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
            return existing;

        var email = user.Email ?? user.UserName;
        if (string.IsNullOrWhiteSpace(email))
            throw new MaxioConfigurationException("The authenticated eShopOnWeb account has no email address.");

        var givenName = email.Split('@', 2)[0];
        var customer = new MaxioCreateCustomer
        {
            FirstName = string.IsNullOrWhiteSpace(givenName) ? "eShopOnWeb" : givenName,
            LastName = "Customer",
            Email = email,
            Reference = reference
        };

        try
        {
            return await _maxio.CreateCustomerAsync(customer, cancellationToken);
        }
        catch (MaxioApiException)
        {
            // Customer references are unique in Maxio, so a concurrent create may have won.
            var createdByAnotherRequest = await _maxio.FindCustomerByReferenceAsync(reference, cancellationToken);
            if (createdByAnotherRequest is not null)
                return createdByAnotherRequest;
            throw;
        }
    }

    private async Task<EnrollmentLease> AcquireEnrollmentAsync(string userId, string productHandle, string reference, CancellationToken cancellationToken)
    {
        var stopWaitingAt = DateTime.UtcNow.Add(EnrollmentWaitLimit);
        while (true)
        {
            var record = await _identityDb.MaxioSubscriptionEnrollments.FindAsync(new object[] { userId, productHandle }, cancellationToken);
            if (record is null)
            {
                var newRecord = new MaxioSubscriptionEnrollment
                {
                    UserId = userId,
                    ProductHandle = productHandle,
                    SubscriptionReference = reference,
                    State = MaxioSubscriptionEnrollment.InProgress,
                    LeaseToken = Guid.NewGuid(),
                    LeaseExpiresAtUtc = DateTime.UtcNow.Add(EnrollmentLeaseDuration),
                    UpdatedAtUtc = DateTime.UtcNow
                };
                _identityDb.MaxioSubscriptionEnrollments.Add(newRecord);
                try
                {
                    await _identityDb.SaveChangesAsync(cancellationToken);
                    return new EnrollmentLease(newRecord, true);
                }
                catch (DbUpdateException)
                {
                    _identityDb.Entry(newRecord).State = EntityState.Detached;
                    if (await EnrollmentExistsAsync(userId, productHandle, cancellationToken))
                        continue;
                    throw;
                }
                catch (ArgumentException exception) when (exception.Message.Contains("same key", StringComparison.OrdinalIgnoreCase))
                {
                    // EF's in-memory provider reports a concurrent duplicate composite key as
                    // ArgumentException instead of DbUpdateException.
                    _identityDb.Entry(newRecord).State = EntityState.Detached;
                    if (await EnrollmentExistsAsync(userId, productHandle, cancellationToken))
                        continue;
                    throw;
                }
            }

            if (record.State == MaxioSubscriptionEnrollment.Succeeded)
                return new EnrollmentLease(record, false);

            var now = DateTime.UtcNow;
            if (record.State == MaxioSubscriptionEnrollment.Failed || record.LeaseExpiresAtUtc <= now)
            {
                var oldLease = record.LeaseToken;
                record.LeaseToken = Guid.NewGuid();
                record.State = MaxioSubscriptionEnrollment.InProgress;
                record.LeaseExpiresAtUtc = now.Add(EnrollmentLeaseDuration);
                record.UpdatedAtUtc = now;
                // EF uses the prior token in the UPDATE predicate to ensure that only one instance
                // can claim an expired or failed enrollment at a time.
                _identityDb.Entry(record).Property(enrollment => enrollment.LeaseToken).OriginalValue = oldLease;
                try
                {
                    await _identityDb.SaveChangesAsync(cancellationToken);
                    return new EnrollmentLease(record, true);
                }
                catch (DbUpdateConcurrencyException)
                {
                    await _identityDb.Entry(record).ReloadAsync(cancellationToken);
                    continue;
                }
            }

            if (DateTime.UtcNow >= stopWaitingAt)
                throw new MaxioEnrollmentInProgressException();

            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
            await _identityDb.Entry(record).ReloadAsync(cancellationToken);
        }
    }

    private Task<bool> EnrollmentExistsAsync(string userId, string productHandle, CancellationToken cancellationToken) =>
        _identityDb.MaxioSubscriptionEnrollments.AsNoTracking()
            .AnyAsync(enrollment => enrollment.UserId == userId && enrollment.ProductHandle == productHandle, cancellationToken);

    private async Task<MaxioSubscription?> FindMappedSubscriptionAsync(MaxioSubscriptionEnrollment enrollment, CancellationToken cancellationToken)
    {
        var foundByReference = await _maxio.FindSubscriptionByReferenceAsync(enrollment.SubscriptionReference, cancellationToken);
        if (foundByReference is not null)
            return foundByReference;
        if (enrollment.MaxioSubscriptionId.HasValue)
            return await _maxio.GetSubscriptionAsync(enrollment.MaxioSubscriptionId.Value, cancellationToken);
        return null;
    }

    private async Task CompleteEnrollmentAsync(MaxioSubscriptionEnrollment enrollment, long customerId, long subscriptionId, CancellationToken cancellationToken)
    {
        enrollment.MaxioCustomerId = customerId;
        enrollment.MaxioSubscriptionId = subscriptionId;
        enrollment.State = MaxioSubscriptionEnrollment.Succeeded;
        enrollment.LeaseExpiresAtUtc = DateTime.UtcNow;
        enrollment.UpdatedAtUtc = DateTime.UtcNow;
        await _identityDb.SaveChangesAsync(cancellationToken);
    }

    private async Task MarkEnrollmentFailedAsync(MaxioSubscriptionEnrollment enrollment, CancellationToken cancellationToken)
    {
        enrollment.State = MaxioSubscriptionEnrollment.Failed;
        enrollment.LeaseExpiresAtUtc = DateTime.UtcNow;
        enrollment.UpdatedAtUtc = DateTime.UtcNow;
        try
        {
            await _identityDb.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // A recovery request has already taken ownership.
        }
    }

    private static bool IsDefinitiveClientRejection(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        return code >= 400 && code < 500 && statusCode != HttpStatusCode.RequestTimeout && code != 429;
    }

    private static bool IsAvailablePlan(MaxioProduct product) =>
        product.ArchivedAt is null
        && !string.IsNullOrWhiteSpace(product.Handle)
        && product.PriceInCents >= 0
        && !product.RequireCreditCard
        && product.Interval > 0
        && (string.Equals(product.IntervalUnit, "day", StringComparison.OrdinalIgnoreCase)
            || string.Equals(product.IntervalUnit, "month", StringComparison.OrdinalIgnoreCase));

    private static SubscriptionPlanResponse ToPlanResponse(MaxioProduct product, string currency) => new()
    {
        Handle = product.Handle!,
        Name = product.Name,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Currency = currency,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit,
        PricePointName = product.PricePointName
    };

    private static SubscriptionResponse ToSubscriptionResponse(MaxioSubscription subscription, string siteCurrency)
    {
        var product = subscription.Product;
        return new SubscriptionResponse
        {
            Id = subscription.Id,
            ProductHandle = product?.Handle ?? string.Empty,
            PlanName = product?.Name ?? "Subscription",
            PriceInCents = subscription.ProductPriceInCents ?? product?.PriceInCents ?? 0,
            Currency = string.IsNullOrWhiteSpace(subscription.Currency) ? siteCurrency : subscription.Currency,
            Interval = product?.Interval ?? 0,
            IntervalUnit = product?.IntervalUnit ?? string.Empty,
            State = subscription.State,
            NextBillingDate = subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
            NextAssessmentAt = subscription.NextAssessmentAt
        };
    }

    private static string CreateCustomerReference(string userId) => $"eshop-user:{userId}";
    private static string CreateSubscriptionReference(string userId, string productHandle) => $"eshop-subscription:{userId}:{productHandle}";

    private static void EnsureSubscriptionBelongsToExpectedAccount(MaxioSubscription subscription, long customerId, string productHandle)
    {
        if (subscription.Customer is not null && subscription.Customer.Id != customerId)
            throw new MaxioConfigurationException("Maxio returned a subscription for a different customer reference.");
        if (subscription.Product?.Handle is not null
            && !string.Equals(subscription.Product.Handle, productHandle, StringComparison.OrdinalIgnoreCase))
            throw new MaxioConfigurationException("Maxio returned a subscription for a different product handle.");
    }

    private sealed record EnrollmentLease(MaxioSubscriptionEnrollment Record, bool OwnsLease);
}

public sealed class MaxioPlanNotFoundException : Exception
{
    public MaxioPlanNotFoundException() : base("The requested subscription plan is not available.")
    {
    }
}

public sealed class MaxioEnrollmentInProgressException : Exception
{
    public MaxioEnrollmentInProgressException() : base("A subscription request for this plan is already in progress.")
    {
    }
}

