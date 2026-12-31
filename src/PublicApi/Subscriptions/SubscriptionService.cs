using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionService(MaxioClient maxio, AppIdentityDbContext database)
{
    // Serialize same-customer enrollment within this host. SQL's primary key also arbitrates across hosts.
    private static readonly SemaphoreSlim[] EnrollmentLocks = Enumerable.Range(0, 64)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    internal async Task<SubscriptionPlansResponse> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await maxio.ListProductsAsync(cancellationToken);
        var site = await maxio.ReadSiteAsync(cancellationToken);
        var plans = products.Where(IsAvailable).Select(product => new SubscriptionPlan(product.Handle!, product.Name,
            product.Description, product.PriceInCents, site.Currency, product.Interval, product.IntervalUnit,
            product.RequireCreditCard)).ToArray();
        return new SubscriptionPlansResponse(plans);
    }

    internal async Task<MySubscriptionsResponse> ListForUserAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await maxio.FindCustomerAsync(CustomerReference(userId), cancellationToken);
        if (customer is null)
        {
            return new MySubscriptionsResponse(Array.Empty<SubscriptionDetails>());
        }

        var subscriptions = await maxio.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return new MySubscriptionsResponse(subscriptions.Select(ToDetails).ToArray());
    }

    internal async Task<(SubscriptionDetails Subscription, bool Created)> SubscribeAsync(ApplicationUser user,
        string planHandle, CancellationToken cancellationToken)
    {
        var customerReference = CustomerReference(user.Id);
        var subscriptionReference = $"{customerReference}:{planHandle}";
        var gate = EnrollmentLocks[(uint)StringComparer.Ordinal.GetHashCode(customerReference) % EnrollmentLocks.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var customer = await maxio.FindCustomerAsync(customerReference, cancellationToken);
            if (customer is not null)
            {
                var subscriptions = await maxio.ListSubscriptionsAsync(customer.Id, cancellationToken);
                var existing = subscriptions.FirstOrDefault(subscription => subscription.Reference == subscriptionReference);
                if (existing is not null)
                {
                    return (ToDetails(existing), false);
                }
            }

            var products = await maxio.ListProductsAsync(cancellationToken);
            var plan = products.FirstOrDefault(product => IsAvailable(product) && product.Handle == planHandle);
            if (plan is null)
            {
                throw new BillingException(StatusCodes.Status404NotFound, "The requested subscription plan is unavailable.");
            }
            if (plan.RequireCreditCard)
            {
                throw new BillingException(StatusCodes.Status422UnprocessableEntity, "This plan requires a payment method.");
            }
            if (string.IsNullOrWhiteSpace(user.Email))
            {
                throw new BillingException(StatusCodes.Status422UnprocessableEntity, "Add an email address to your account before subscribing.");
            }

            var site = await maxio.ReadSiteAsync(cancellationToken);
            // Identity has no name fields. Maxio requires both, so use the account name and storefront name.
            customer ??= await maxio.CreateCustomerAsync(new MaxioNewCustomer(user.UserName ?? "Shopper", "eShopOnWeb",
                user.Email, customerReference), cancellationToken);

            var reservation = await ReserveAsync(site.Id, subscriptionReference, cancellationToken);
            if (reservation is null)
            {
                // The competing request may have finished since the first read.
                var subscriptions = await maxio.ListSubscriptionsAsync(customer.Id, cancellationToken);
                var existing = subscriptions.FirstOrDefault(subscription => subscription.Reference == subscriptionReference);
                if (existing is not null)
                {
                    return (ToDetails(existing), false);
                }
                throw new BillingException(StatusCodes.Status503ServiceUnavailable,
                    "Enrollment is awaiting confirmation. Check your subscriptions or retry later.");
            }

            var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
            var created = await maxio.CreateSubscriptionAsync(new MaxioNewSubscription(planHandle, customer.Id,
                subscriptionReference, collectionMethod));
            if (created is null)
            {
                // A documented validation rejection is definitive. Allow a later attempt after correction.
                database.SubscriptionEnrollments.Remove(reservation);
                await database.SaveChangesAsync(CancellationToken.None);
                throw new BillingException(StatusCodes.Status422UnprocessableEntity, "Maxio declined this enrollment.",
                    "createSubscription", StatusCodes.Status422UnprocessableEntity);
            }

            return (ToDetails(created), true);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<SubscriptionEnrollment?> ReserveAsync(long siteId, string reference, CancellationToken cancellationToken)
    {
        var identity = FormattableString.Invariant($"{siteId}:{reference}");
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        if (await database.SubscriptionEnrollments.AnyAsync(row => row.Id == id, cancellationToken))
        {
            return null;
        }

        var reservation = new SubscriptionEnrollment { Id = id, SiteId = siteId, Reference = reference, CreatedAt = DateTimeOffset.UtcNow };
        database.SubscriptionEnrollments.Add(reservation);
        // Once a commit is attempted, finish the write path independently of a client disconnect.
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await database.SaveChangesAsync(CancellationToken.None);
            return reservation;
        }
        catch (DbUpdateException exception) when (exception.InnerException is SqlException { Number: 2601 or 2627 })
        {
            database.Entry(reservation).State = EntityState.Detached;
            return null;
        }
    }

    private static string CustomerReference(string userId) => $"eshoponweb:{userId}";

    private static bool IsAvailable(MaxioProduct product) =>
        product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle);

    private static SubscriptionDetails ToDetails(MaxioSubscription subscription) => new(subscription.Id,
        subscription.Product?.Handle, subscription.Product?.Name, subscription.ProductPriceInCents,
        subscription.Currency, subscription.Product?.Interval, subscription.Product?.IntervalUnit,
        subscription.State, subscription.NextAssessmentAt);
}
