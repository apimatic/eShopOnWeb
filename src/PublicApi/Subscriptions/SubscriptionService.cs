using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class SubscriptionService(MaxioClient maxio, CatalogContext database)
{
    private static readonly SemaphoreSlim InMemoryReservationGate = new(1);

    public async Task<SubscriptionPlansResponse> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await maxio.ListProductsAsync(cancellationToken);
        var site = await maxio.GetSiteAsync(cancellationToken);
        var plans = AvailableProducts(products)
            .Select(product => new SubscriptionPlan(product.Handle!, product.Name, product.Description,
                product.PriceInCents, site.Currency, product.Interval, product.IntervalUnit, product.RequireCreditCard))
            .ToArray();
        return new SubscriptionPlansResponse(plans);
    }

    public async Task<MySubscriptionsResponse> ListMySubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await maxio.FindCustomerAsync(CustomerReference(userId), cancellationToken);
        if (customer is null)
            return new MySubscriptionsResponse(Array.Empty<SubscriptionDetails>());

        var subscriptions = await maxio.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return new MySubscriptionsResponse(subscriptions.Select(ToDetails).ToArray());
    }

    public async Task<IResult> SubscribeAsync(ApplicationUser user, string planHandle, CancellationToken cancellationToken)
    {
        var customerReference = CustomerReference(user.Id);
        var reference = SubscriptionReference(user.Id, planHandle);
        var existing = await FindOwnedSubscriptionAsync(reference, customerReference, cancellationToken);
        if (existing is not null)
            return Results.Ok(ToDetails(existing));

        var products = await maxio.ListProductsAsync(cancellationToken);
        var plan = AvailableProducts(products).FirstOrDefault(product => product.Handle == planHandle);
        if (plan is null)
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Subscription plan was not found.");

        if (plan.RequireCreditCard)
            return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity,
                title: "This plan requires a payment method.");

        var site = await maxio.GetSiteAsync(cancellationToken);
        var customer = await maxio.FindCustomerAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            if (string.IsNullOrWhiteSpace(user.Email))
                return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity,
                    title: "An account email is required to subscribe.");

            customer = await CreateOrFindCustomerAsync(customerReference, user.Email, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var enrollment = new SubscriptionEnrollment(site.Id, reference, DateTimeOffset.UtcNow);
        if (!await TryReserveEnrollmentAsync(enrollment))
        {
            existing = await FindOwnedSubscriptionAsync(reference, customerReference, cancellationToken);
            return existing is null
                ? Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "Subscription confirmation is pending.",
                    detail: "Check your subscriptions or retry this request in a moment.")
                : Results.Ok(ToDetails(existing));
        }

        // Once reserved, give the bounded Maxio write time to finish even if the shopper disconnects.
        // Keep the reservation after uncertain failures so a retry can reconcile without writing again.
        MaxioSubscription subscription;
        try
        {
            var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
            var signup = new MaxioCreateSubscription(planHandle, customer.Id, reference, collectionMethod,
                ReceivesInvoiceEmails: site.Test ? "false" : null);
            subscription = await maxio.CreateSubscriptionAsync(signup, CancellationToken.None);
        }
        catch (MaxioException error)
        {
            existing = await FindOwnedSubscriptionAsync(reference, customerReference, CancellationToken.None);
            if (existing is not null)
                return Results.Ok(ToDetails(existing));

            if (!error.IsValidationError)
                throw;

            database.SubscriptionEnrollments.Remove(enrollment);
            await database.SaveChangesAsync(CancellationToken.None);
            return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity,
                title: "Maxio could not enroll this account in the selected plan.");
        }

        EnsureOwnership(subscription, reference, customerReference);
        return Results.Created("/api/my-subscriptions", ToDetails(subscription));
    }

    private async Task<MaxioCustomer> CreateOrFindCustomerAsync(
        string reference, string email, CancellationToken cancellationToken)
    {
        try
        {
            return await maxio.CreateCustomerAsync(reference, email, cancellationToken);
        }
        catch (MaxioException error) when (error.IsValidationError)
        {
            // Maxio enforces customer-reference uniqueness across concurrent requests.
            var existing = await maxio.FindCustomerAsync(reference, cancellationToken);
            if (existing is null)
                throw;

            return existing;
        }
    }

    private async Task<bool> TryReserveEnrollmentAsync(SubscriptionEnrollment enrollment)
    {
        if (database.Database.IsInMemory())
        {
            await InMemoryReservationGate.WaitAsync();
            try
            {
                if (await database.SubscriptionEnrollments.AnyAsync(
                    other => other.SiteId == enrollment.SiteId && other.Reference == enrollment.Reference))
                    return false;

                database.SubscriptionEnrollments.Add(enrollment);
                await database.SaveChangesAsync();
                return true;
            }
            finally
            {
                InMemoryReservationGate.Release();
            }
        }

        database.SubscriptionEnrollments.Add(enrollment);
        try
        {
            await database.SaveChangesAsync();
            return true;
        }
        catch (DbUpdateException error) when (error.InnerException is SqlException { Number: 2601 or 2627 })
        {
            database.Entry(enrollment).State = EntityState.Detached;
            return false;
        }
    }

    private async Task<MaxioSubscription?> FindOwnedSubscriptionAsync(
        string reference, string customerReference, CancellationToken cancellationToken)
    {
        var subscription = await maxio.FindSubscriptionAsync(reference, cancellationToken);
        if (subscription is not null)
            EnsureOwnership(subscription, reference, customerReference);

        return subscription;
    }

    private static void EnsureOwnership(MaxioSubscription subscription, string reference, string customerReference)
    {
        if (subscription.Reference != reference || subscription.Customer.Reference != customerReference)
            throw new MaxioException("Validate subscription ownership");
    }

    private static IEnumerable<MaxioProduct> AvailableProducts(IEnumerable<MaxioProduct> products) =>
        products.Where(product => product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle));

    private static string CustomerReference(string userId) => $"eshoponweb-{userId}";

    private static string SubscriptionReference(string userId, string planHandle) =>
        "eshoponweb-" + Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { userId, planHandle })));

    private static SubscriptionDetails ToDetails(MaxioSubscription subscription) =>
        new(subscription.Id, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.ProductPriceInCents, subscription.Currency, subscription.Product?.Interval,
            subscription.Product?.IntervalUnit, subscription.State, subscription.CurrentPeriodEndsAt,
            subscription.PaymentCollectionMethod);
}
