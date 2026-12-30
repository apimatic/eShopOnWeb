using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.EntityFrameworkCore;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class SubscriptionService(MaxioClient maxio, CatalogContext catalog)
{
    internal async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await maxio.ListProductsAsync(cancellationToken);
        var site = await maxio.ReadSiteAsync(cancellationToken);
        return products.Where(CanEnroll).Select(product => new SubscriptionPlan(product.Handle!, product.Name,
            product.Description, product.PriceInCents, site.Currency, product.Interval, product.IntervalUnit)).ToArray();
    }

    internal async Task<IReadOnlyList<SubscriptionSummary>> ListSubscriptionsAsync(ApplicationUser user,
        CancellationToken cancellationToken)
    {
        var reference = CustomerReference(user);
        var customer = await maxio.FindCustomerAsync(reference, cancellationToken);
        if (customer == null)
        {
            return Array.Empty<SubscriptionSummary>();
        }

        ValidateCustomer(customer, reference);
        var subscriptions = await maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.Select(subscription => Summarize(subscription, reference)).ToArray();
    }

    internal async Task<(SubscriptionSummary? Subscription, bool Created)> SubscribeAsync(ApplicationUser user,
        string handle, CancellationToken cancellationToken)
    {
        var customerReference = CustomerReference(user);
        var reference = $"eshoponweb-signup-{Hash(customerReference, handle)}";
        var existing = await maxio.FindSubscriptionAsync(reference, cancellationToken);
        if (existing != null)
        {
            return (ConfirmSignup(existing, customerReference, reference), false);
        }

        var products = await maxio.ListProductsAsync(cancellationToken);
        if (!products.Any(product => product.Handle == handle && CanEnroll(product)))
        {
            return (null, false);
        }

        var site = await maxio.ReadSiteAsync(cancellationToken);
        var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
        var customer = await GetOrCreateCustomerAsync(user, customerReference, cancellationToken);
        var signup = new MaxioSignup
        {
            Id = Hash(maxio.BaseAddress.AbsoluteUri.TrimEnd('/'), reference),
            Reference = reference,
            StartedAt = DateTimeOffset.UtcNow
        };

        if (!await TryReserveSignupAsync(signup, cancellationToken))
        {
            existing = await maxio.FindSubscriptionAsync(reference, cancellationToken);
            if (existing != null)
            {
                return (ConfirmSignup(existing, customerReference, reference), false);
            }

            throw AwaitingConfirmation();
        }

        try
        {
            // Complete the provider request within its own timeout even if the shopper disconnects.
            var subscription = await maxio.CreateSubscriptionAsync(new(handle, customer.Id, reference, collectionMethod),
                CancellationToken.None);
            return (ConfirmSignup(subscription, customerReference, reference), true);
        }
        catch (MaxioException ex) when (ex.StatusCode == StatusCodes.Status422UnprocessableEntity)
        {
            // Only a documented validation rejection confirms that this reservation can be reused.
            // After an ambiguous result, retries look up the original reference without creating again.
            catalog.MaxioSignups.Remove(signup);
            await catalog.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task<MaxioCustomer> GetOrCreateCustomerAsync(ApplicationUser user, string reference,
        CancellationToken cancellationToken)
    {
        var customer = await maxio.FindCustomerAsync(reference, cancellationToken);
        if (customer == null)
        {
            if (string.IsNullOrWhiteSpace(user.Email))
            {
                throw new MaxioException(StatusCodes.Status422UnprocessableEntity,
                    "Add an email address to your account before subscribing.");
            }

            // Identity stores email but no first or last name. Maxio requires both at customer creation.
            var name = user.Email.Split('@', 2)[0];
            try
            {
                customer = await maxio.CreateCustomerAsync(new(name, "Customer", user.Email, reference), cancellationToken);
            }
            catch (MaxioException ex) when (ex.StatusCode == StatusCodes.Status422UnprocessableEntity)
            {
                // A concurrent request can win the race on Maxio's unique customer reference.
                customer = await maxio.FindCustomerAsync(reference, cancellationToken);
                if (customer == null) throw;
            }
        }

        ValidateCustomer(customer, reference);
        return customer;
    }

    private async Task<bool> TryReserveSignupAsync(MaxioSignup signup, CancellationToken cancellationToken)
    {
        if (await catalog.MaxioSignups.AnyAsync(attempt => attempt.Id == signup.Id, cancellationToken))
        {
            return false;
        }

        catalog.MaxioSignups.Add(signup);
        try
        {
            await catalog.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            catalog.Entry(signup).State = EntityState.Detached;
            return false;
        }
        catch (ArgumentException) when (catalog.Database.IsInMemory())
        {
            // The in-memory provider raises ArgumentException when another request inserts the key first.
            catalog.Entry(signup).State = EntityState.Detached;
            if (await catalog.MaxioSignups.AnyAsync(attempt => attempt.Id == signup.Id, cancellationToken)) return false;
            throw;
        }
    }

    private static bool CanEnroll(MaxioProduct product) => !string.IsNullOrWhiteSpace(product.Handle) &&
        product.ArchivedAt == null && !product.RequireCreditCard && !product.RequireShippingAddress;

    private static string CustomerReference(ApplicationUser user) => $"eshoponweb-user-{Hash(user.Id)}";

    private static string Hash(params string[] parts) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts)));

    private static void ValidateCustomer(MaxioCustomer? customer, string reference)
    {
        if (customer == null || customer.Id <= 0 || customer.Reference != reference)
        {
            throw MaxioException.InvalidResponse();
        }
    }

    private static SubscriptionSummary ConfirmSignup(MaxioSubscription subscription, string customerReference, string reference)
    {
        if (subscription.Reference != reference)
        {
            throw MaxioException.InvalidResponse();
        }

        if (subscription.State == "pending")
        {
            throw AwaitingConfirmation();
        }

        return Summarize(subscription, customerReference);
    }

    private static MaxioException AwaitingConfirmation() =>
        new(StatusCodes.Status409Conflict, "This enrollment is awaiting billing confirmation.");

    private static SubscriptionSummary Summarize(MaxioSubscription subscription, string customerReference)
    {
        ValidateCustomer(subscription.Customer, customerReference);
        if (subscription.Id <= 0 || string.IsNullOrWhiteSpace(subscription.State) || string.IsNullOrWhiteSpace(subscription.Currency))
        {
            throw MaxioException.InvalidResponse();
        }

        return new SubscriptionSummary(subscription.Id, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.ProductPriceInCents, subscription.Currency, subscription.State, subscription.NextAssessmentAt);
    }
}
