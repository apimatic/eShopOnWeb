using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class SubscriptionService(MaxioClient maxio, AppIdentityDbContext identity)
{
    private static readonly object InMemoryReservationLock = new();

    public async Task<IReadOnlyList<SubscriptionPlanResponse>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var site = await maxio.GetSiteAsync(cancellationToken);
        var products = await maxio.ListProductsAsync(cancellationToken);
        return products.Where(CanEnroll)
            .Select(product => new SubscriptionPlanResponse(product.Handle!, product.Name, product.Description,
                product.PriceInCents, site.Currency, product.Interval, product.IntervalUnit))
            .ToArray();
    }

    public async Task<IReadOnlyList<SubscriptionResponse>> ListForUserAsync(
        ApplicationUser user, CancellationToken cancellationToken)
    {
        var customerReference = GetCustomerReference(user);
        var customer = await maxio.FindCustomerAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionResponse>();
        }

        EnsureCustomer(customer, customerReference);
        var site = await maxio.GetSiteAsync(cancellationToken);
        var subscriptions = await maxio.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .Where(subscription => subscription.Product?.ProductFamily?.Handle == maxio.ProductFamilyHandle)
            .Select(subscription => ToResponse(subscription, customerReference, site.Currency))
            .ToArray();
    }

    public async Task<(SubscriptionResponse Subscription, bool Created)> EnrollAsync(
        ApplicationUser user, string handle, CancellationToken cancellationToken)
    {
        var site = await maxio.GetSiteAsync(cancellationToken);
        var customerReference = GetCustomerReference(user);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(customerReference + "\n" + handle));
        var reference = "eshoponweb-subscription-" + Convert.ToHexString(digest).ToLowerInvariant();

        var existing = await maxio.FindSubscriptionAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return (ToEnrollmentResponse(existing, reference, customerReference, site.Currency), false);
        }

        var available = await maxio.ListProductsAsync(cancellationToken);
        if (!available.Any(product => product.Handle == handle && CanEnroll(product)))
        {
            throw new BillingException(StatusCodes.Status404NotFound, "The subscription plan is unavailable.");
        }

        var customer = await EnsureCustomerAsync(user, customerReference, cancellationToken);
        var attempt = new MaxioEnrollmentAttempt(site.Id, reference, DateTimeOffset.UtcNow);
        if (!await ReserveAsync(attempt, cancellationToken))
        {
            // The other request may have committed in Maxio since the first lookup.
            existing = await maxio.FindSubscriptionAsync(reference, cancellationToken);
            if (existing is null)
            {
                throw new BillingException(StatusCodes.Status409Conflict,
                    "The enrollment is awaiting confirmation. Retry this plan to check its status.");
            }

            return (ToEnrollmentResponse(existing, reference, customerReference, site.Currency), false);
        }

        MaxioSubscription subscription;
        try
        {
            // A lost response can still mean Maxio enrolled the customer. Retain the reservation
            // in that case so retries reconcile by reference instead of sending another POST.
            subscription = await maxio.CreateSubscriptionAsync(site, handle, customer.Id, reference, cancellationToken);
        }
        catch (BillingException exception) when (exception.UpstreamStatus == HttpStatusCode.UnprocessableEntity)
        {
            identity.MaxioEnrollmentAttempts.Remove(attempt);
            await identity.SaveChangesAsync(CancellationToken.None);
            throw;
        }

        return (ToEnrollmentResponse(subscription, reference, customerReference, site.Currency), true);
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(
        ApplicationUser user, string reference, CancellationToken cancellationToken)
    {
        var existing = await maxio.FindCustomerAsync(reference, cancellationToken);
        if (existing is not null)
        {
            EnsureCustomer(existing, reference);
            return existing;
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new BillingException(StatusCodes.Status422UnprocessableEntity, "Add an email address to your account to subscribe.");
        }

        MaxioCustomer customer;
        try
        {
            customer = await maxio.CreateCustomerAsync(user.Email, reference, cancellationToken);
        }
        catch (BillingException exception) when (exception.UpstreamStatus == HttpStatusCode.UnprocessableEntity)
        {
            // Maxio enforces unique customer references even when both lookups miss.
            var concurrentCustomer = await maxio.FindCustomerAsync(reference, cancellationToken);
            if (concurrentCustomer is null)
            {
                throw;
            }

            customer = concurrentCustomer;
        }

        EnsureCustomer(customer, reference);
        return customer;
    }

    private async Task<bool> ReserveAsync(MaxioEnrollmentAttempt attempt, CancellationToken cancellationToken)
    {
        if (identity.Database.IsInMemory())
        {
            lock (InMemoryReservationLock)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (identity.MaxioEnrollmentAttempts.Find(attempt.SiteId, attempt.Reference) is not null)
                {
                    return false;
                }

                identity.MaxioEnrollmentAttempts.Add(attempt);
                identity.SaveChanges();
                return true;
            }
        }

        identity.MaxioEnrollmentAttempts.Add(attempt);
        try
        {
            await identity.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException exception) when (exception.InnerException is SqlException { Number: 2601 or 2627 })
        {
            return false;
        }
    }

    private static string GetCustomerReference(ApplicationUser user) => "eshoponweb-" + user.Id;

    private bool CanEnroll(MaxioProduct product) =>
        !string.IsNullOrWhiteSpace(product.Handle) &&
        product.ProductFamily?.Handle == maxio.ProductFamilyHandle &&
        product.ArchivedAt is null && !product.RequireCreditCard && !product.RequireShippingAddress;

    private static void EnsureCustomer(MaxioCustomer? customer, string reference)
    {
        if (customer is null || customer.Id <= 0 || customer.Reference != reference)
        {
            throw new BillingException(StatusCodes.Status502BadGateway, "The billing provider returned an unexpected customer.");
        }
    }

    private static SubscriptionResponse ToResponse(MaxioSubscription subscription, string customerReference, string siteCurrency)
    {
        EnsureCustomer(subscription.Customer, customerReference);
        if (subscription.Product is not { Handle: { Length: > 0 } } product)
        {
            throw new BillingException(StatusCodes.Status502BadGateway, "The billing provider returned an unexpected subscription.");
        }

        return new SubscriptionResponse(subscription.Id, product.Handle, product.Name, subscription.ProductPriceInCents,
            subscription.Currency ?? siteCurrency, product.Interval, product.IntervalUnit, subscription.State,
            subscription.NextAssessmentAt, subscription.PaymentCollectionMethod);
    }

    private static SubscriptionResponse ToEnrollmentResponse(
        MaxioSubscription subscription, string reference, string customerReference, string siteCurrency)
    {
        if (subscription.Reference != reference)
        {
            throw new BillingException(StatusCodes.Status502BadGateway, "The billing provider returned an unexpected subscription.");
        }

        return ToResponse(subscription, customerReference, siteCurrency);
    }
}
