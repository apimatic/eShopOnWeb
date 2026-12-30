using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public interface ISubscriptionBilling
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken);
    Task<(SubscriptionDetails Subscription, bool Created)> SubscribeAsync(ApplicationUser user, string handle,
        CancellationToken cancellationToken);
}

internal sealed class SubscriptionBilling(MaxioClient maxio, IOptions<MaxioOptions> options,
    AppIdentityDbContext database, SubscriptionSignupLocks signupLocks, ILogger<SubscriptionBilling> logger) : ISubscriptionBilling
{
    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var family = await maxio.FindFamilyAsync(options.Value.ProductFamilyHandle!, cancellationToken);
        if (family is null || family.ArchivedAt is not null)
        {
            throw new BillingException(503, "The subscription catalog is unavailable.");
        }

        var products = await maxio.ListProductsAsync(family.Id, cancellationToken);
        var site = await maxio.ReadSiteAsync(cancellationToken);
        return products.Where(CanSubscribe)
            .Select(product => new SubscriptionPlan(product.Handle!, product.Name, product.Description,
                product.PriceInCents ?? throw InvalidResponse(), site.Currency, product.Interval, product.IntervalUnit))
            .ToArray();
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(string userId,
        CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(CustomerReference(userId), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        var subscriptions = await maxio.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.Select(item => ToDetails(item.Subscription, customer.Id)).ToArray();
    }

    public async Task<(SubscriptionDetails Subscription, bool Created)> SubscribeAsync(ApplicationUser user, string handle,
        CancellationToken cancellationToken)
    {
        var customerReference = CustomerReference(user.Id);
        var reference = $"eshop-sub-{Digest($"{customerReference}:{handle}")}";
        var attemptId = Digest($"{maxio.SiteAddress}\n{reference}");
        var signupLock = signupLocks.For(customerReference);
        await signupLock.WaitAsync(cancellationToken);
        try
        {
            var customer = await FindCustomerAsync(customerReference, cancellationToken);
            var existing = await FindEnrollmentAsync(reference, customer, cancellationToken);
            if (existing is not null)
            {
                return (existing, false);
            }

            var product = await maxio.FindProductAsync(handle, cancellationToken);
            if (product is null || product.Handle != handle || product.ProductFamily?.Handle != options.Value.ProductFamilyHandle ||
                !CanSubscribe(product))
            {
                throw new BillingException(404, "This subscription plan is unavailable.");
            }

            var site = await maxio.ReadSiteAsync(cancellationToken);
            var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
            customer ??= await CreateCustomerAsync(user, customerReference, cancellationToken);
            var attempt = new SubscriptionSignupAttempt
            {
                Id = attemptId,
                SubscriptionReference = reference,
                CreatedAt = DateTimeOffset.UtcNow
            };

            cancellationToken.ThrowIfCancellationRequested();
            // The database owns the create reservation across hosts. Once reserved, finish independently of the client connection.
            if (!await TryReserveSignupAsync(attempt))
            {
                existing = await FindEnrollmentAsync(reference, customer, cancellationToken);
                return existing is not null
                    ? (existing, false)
                    : throw new BillingException(409, "A subscription signup is awaiting confirmation. Retry to check its status.");
            }

            try
            {
                var subscription = await maxio.CreateSubscriptionAsync(
                    new MaxioCreateSubscription(customer.Id, handle, reference, collectionMethod), CancellationToken.None);
                return (ToDetails(subscription, customer.Id, reference), true);
            }
            catch (BillingException exception) when (exception.StatusCode == 422)
            {
                // A documented validation rejection allows a new attempt. Transport failures leave the reservation in place.
                database.SubscriptionSignupAttempts.Remove(attempt);
                await database.SaveChangesAsync();
                throw;
            }
            catch (BillingException)
            {
                var confirmed = await FindEnrollmentAsync(reference, customer, CancellationToken.None);
                if (confirmed is not null)
                {
                    return (confirmed, false);
                }

                logger.LogWarning("Maxio subscription signup {Reference} could not be confirmed.", reference);
                throw;
            }
        }
        finally
        {
            signupLock.Release();
        }
    }

    private async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var customer = await maxio.FindCustomerAsync(reference, cancellationToken);
        return customer is null ? null : ValidateCustomer(customer, reference);
    }

    private async Task<MaxioCustomer> CreateCustomerAsync(ApplicationUser user, string reference,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new BillingException(422, "Add an email address to your account before subscribing.");
        }

        // Identity has no first or last name. Derive a display label from the account email.
        var displayName = user.Email.Split('@', 2)[0];
        try
        {
            var customer = await maxio.CreateCustomerAsync(
                new MaxioCreateCustomer(displayName, "eShopOnWeb", user.Email, reference), cancellationToken);
            return ValidateCustomer(customer, reference);
        }
        catch (BillingException exception) when (exception.StatusCode == 422)
        {
            // Maxio enforces unique customer references, including when another host creates the customer first.
            var existing = await FindCustomerAsync(reference, cancellationToken);
            if (existing is null)
            {
                throw;
            }

            return existing;
        }
    }

    private async Task<SubscriptionDetails?> FindEnrollmentAsync(string reference, MaxioCustomer? customer,
        CancellationToken cancellationToken)
    {
        if (customer is null)
        {
            return null;
        }

        var subscription = await maxio.FindSubscriptionAsync(reference, cancellationToken);
        return subscription is null ? null : ToDetails(subscription, customer.Id, reference);
    }

    private async Task<bool> TryReserveSignupAsync(SubscriptionSignupAttempt attempt)
    {
        if (await database.SubscriptionSignupAttempts.AnyAsync(saved => saved.Id == attempt.Id))
        {
            return false;
        }

        database.SubscriptionSignupAttempts.Add(attempt);
        try
        {
            await database.SaveChangesAsync();
            return true;
        }
        catch (DbUpdateException)
        {
            database.Entry(attempt).State = EntityState.Detached;
            if (await database.SubscriptionSignupAttempts.AnyAsync(saved => saved.Id == attempt.Id))
            {
                return false;
            }

            throw;
        }
    }

    private static MaxioCustomer ValidateCustomer(MaxioCustomer? customer, string reference) =>
        customer is not null && customer.Id > 0 && customer.Reference == reference ? customer : throw InvalidResponse();

    private static SubscriptionDetails ToDetails(MaxioSubscription? subscription, long customerId, string? reference = null)
    {
        if (subscription is null || subscription.Id <= 0 || subscription.Customer?.Id != customerId ||
            (reference is not null && reference != subscription.Reference) || string.IsNullOrEmpty(subscription.State))
        {
            throw InvalidResponse();
        }

        return new SubscriptionDetails(subscription.Id, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.Product is null ? null : subscription.ProductPriceInCents, subscription.Currency,
            subscription.Product?.Interval, subscription.Product?.IntervalUnit, subscription.State, subscription.NextAssessmentAt);
    }

    private static bool CanSubscribe(MaxioProduct product) =>
        !string.IsNullOrWhiteSpace(product.Handle) && product.ArchivedAt is null &&
        !product.RequireCreditCard && !product.RequireShippingAddress;

    private static string CustomerReference(string userId) => $"eshop-user-{Digest(userId)}";

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static BillingException InvalidResponse() => new(502, "Maxio returned an invalid billing response.");
}

internal sealed class SubscriptionSignupLocks
{
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public SemaphoreSlim For(string customerReference) =>
        _locks[(int)((uint)StringComparer.Ordinal.GetHashCode(customerReference) % _locks.Length)];
}
