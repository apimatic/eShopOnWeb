using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class SubscriptionService
{
    private static readonly SemaphoreSlim[] EnrollmentLocks = Enumerable.Range(0, 64)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly MaxioClient _maxio;
    private readonly AppIdentityDbContext _identity;

    public SubscriptionService(MaxioClient maxio, AppIdentityDbContext identity)
    {
        _maxio = maxio;
        _identity = identity;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await _maxio.ListProductsAsync(cancellationToken);
        var site = await _maxio.ReadSiteAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(site.Currency))
        {
            throw new MaxioFailure();
        }

        return products.Where(IsAvailable).Select(product => new SubscriptionPlan(
            product.Handle!, product.Name, product.Description, product.PriceInCents,
            site.Currency, product.Interval, product.IntervalUnit)).ToArray();
    }

    public async Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(CustomerReference(userId), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<ShopperSubscription>();
        }

        var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.Select(subscription => ToDto(subscription, customer)).ToArray();
    }

    public async Task<(ShopperSubscription? Subscription, bool Created, bool Pending)> SubscribeAsync(
        ApplicationUser user, string planHandle, CancellationToken cancellationToken)
    {
        var customerReference = CustomerReference(user.Id);
        var reference = "eshoponweb-subscription-" + StableKey(user.Id, planHandle);
        var gate = EnrollmentLocks[(int)((uint)StringComparer.Ordinal.GetHashCode(reference) % EnrollmentLocks.Length)];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var existing = await FindSubscriptionAsync(reference, customerReference, cancellationToken);
            if (existing is not null)
            {
                return (existing, false, false);
            }

            var products = await _maxio.ListProductsAsync(cancellationToken);
            if (!products.Any(product => IsAvailable(product) && product.Handle == planHandle))
            {
                return (null, false, false);
            }

            var site = await _maxio.ReadSiteAsync(cancellationToken);
            var customer = await EnsureCustomerAsync(customerReference, user.Email!, cancellationToken);
            var enrollment = new SubscriptionEnrollment(
                StableKey(_maxio.SiteAddress, customer.Id, reference), reference, DateTimeOffset.UtcNow);
            if (!await TryReserveAsync(enrollment, cancellationToken))
            {
                existing = await FindSubscriptionAsync(reference, customerReference, cancellationToken);
                return (existing, false, existing is null);
            }

            try
            {
                // Maxio names manual/invoice collection differently on the two site architectures.
                var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
                var subscription = await _maxio.CreateSubscriptionAsync(new MaxioCreateSubscription(
                    reference, planHandle, customer.Id, collectionMethod), cancellationToken);
                if (subscription.Reference != reference || subscription.Product?.Handle != planHandle)
                {
                    throw new MaxioFailure();
                }

                return (ToDto(subscription, customer), true, false);
            }
            catch (MaxioFailure failure) when (failure.Status is HttpStatusCode.UnprocessableEntity
                or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            {
                if (failure.Status == HttpStatusCode.UnprocessableEntity)
                {
                    existing = await FindSubscriptionAsync(reference, customerReference, cancellationToken);
                    if (existing is not null)
                    {
                        return (existing, false, false);
                    }
                }

                _identity.SubscriptionEnrollments.Remove(enrollment);
                await _identity.SaveChangesAsync(cancellationToken);
                throw;
            }
            // A timeout, interruption or upstream failure could arrive after Maxio committed.
            // Keep the reservation so a later request only looks up the outcome.
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(string reference, string email, CancellationToken cancellationToken)
    {
        var existing = await FindCustomerAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            // Identity stores an email but has no first or last name.
            var customer = await _maxio.CreateCustomerAsync(
                new MaxioCreateCustomer(reference, "eShopOnWeb", "Customer", email), cancellationToken);
            return ValidateCustomer(customer, reference);
        }
        catch (MaxioFailure failure) when (failure.Status == HttpStatusCode.UnprocessableEntity)
        {
            // Maxio enforces uniqueness of customer references across simultaneous signups.
            existing = await FindCustomerAsync(reference, cancellationToken);
            if (existing is not null)
            {
                return existing;
            }

            throw;
        }
    }

    private async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var customer = await _maxio.FindCustomerAsync(reference, cancellationToken);
        return customer is null ? null : ValidateCustomer(customer, reference);
    }

    private async Task<ShopperSubscription?> FindSubscriptionAsync(
        string reference, string customerReference, CancellationToken cancellationToken)
    {
        var subscription = await _maxio.FindSubscriptionAsync(reference, cancellationToken);
        if (subscription is null)
        {
            return null;
        }

        if (subscription.Reference != reference || subscription.Customer is null)
        {
            throw new MaxioFailure();
        }

        return ToDto(subscription, ValidateCustomer(subscription.Customer, customerReference));
    }

    private async Task<bool> TryReserveAsync(SubscriptionEnrollment enrollment, CancellationToken cancellationToken)
    {
        if (await _identity.SubscriptionEnrollments.FindAsync(new object[] { enrollment.Id }, cancellationToken) is not null)
        {
            return false;
        }

        _identity.SubscriptionEnrollments.Add(enrollment);
        try
        {
            await _identity.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException exception) when (exception.InnerException is SqlException { Number: 2601 or 2627 })
        {
            _identity.Entry(enrollment).State = EntityState.Detached;
            return false;
        }
    }

    private static bool IsAvailable(MaxioProduct product) => product.ArchivedAt is null
        && product.RequireCreditCard == false && !string.IsNullOrWhiteSpace(product.Handle);

    private static string CustomerReference(string userId) => "eshoponweb-customer-" + StableKey(userId);

    private static string StableKey(params object[] parts)
        => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts))).ToLowerInvariant();

    private static MaxioCustomer ValidateCustomer(MaxioCustomer customer, string reference)
        => customer.Id > 0 && customer.Reference == reference ? customer : throw new MaxioFailure();

    private static ShopperSubscription ToDto(MaxioSubscription subscription, MaxioCustomer customer)
    {
        if (subscription.Id <= 0 || string.IsNullOrWhiteSpace(subscription.State)
            || subscription.Customer?.Id != customer.Id || subscription.Customer.Reference != customer.Reference)
        {
            throw new MaxioFailure();
        }

        return new ShopperSubscription(subscription.Id, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.ProductPriceInCents, subscription.Currency, subscription.Product?.Interval,
            subscription.Product?.IntervalUnit, subscription.State, subscription.NextAssessmentAt);
    }
}
