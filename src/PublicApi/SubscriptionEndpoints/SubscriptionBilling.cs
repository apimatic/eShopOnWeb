using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Maxio;
using Microsoft.Extensions.Hosting;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class SubscriptionBilling(MaxioClient maxio, AppIdentityDbContext db, EnrollmentGate gate,
    IHostEnvironment environment)
{
    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken ct)
    {
        var site = await maxio.ReadSiteAsync(ct);
        var products = await maxio.ListProductsAsync(ct);
        return products.Where(IsEnrollable).Select(product =>
        {
            if (product.PriceInCents is not >= 0 || product.Interval <= 0 ||
                string.IsNullOrWhiteSpace(product.IntervalUnit) || string.IsNullOrWhiteSpace(product.Name))
                throw MaxioException.InvalidResponse();

            return new SubscriptionPlan(product.Handle!, product.Name, product.Description,
                product.PriceInCents.Value, site.Currency, product.Interval, product.IntervalUnit);
        }).ToArray();
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsAsync(string userId, CancellationToken ct)
    {
        var customer = await maxio.FindCustomerAsync(CustomerReference(userId), ct);
        if (customer is null) return Array.Empty<SubscriptionDetails>();

        return (await maxio.ListSubscriptionsAsync(customer.Id, ct)).Select(ToDetails).ToArray();
    }

    public async Task<EnrollmentResult> SubscribeAsync(ApplicationUser user, SubscribeRequest request,
        CancellationToken ct)
    {
        var handle = request.ProductHandle.Trim();
        var customerReference = CustomerReference(user.Id);
        // One enrollment per account and product handle; customer/contact input does not affect identity.
        var enrollmentReference = "eshop-enrollment-" + StableKey(user.Id, handle);
        var stripe = gate.For(customerReference);
        await stripe.WaitAsync(ct);
        try
        {
            var site = await maxio.ReadSiteAsync(ct);
            if (environment.IsDevelopment() && !site.Test)
                throw MaxioException.Configuration();

            // Paid plans without a payment profile use Maxio's manual invoicing mode.
            var collectionMethod = site.RelationshipInvoicingEnabled switch
            {
                true => "remittance",
                false => "invoice",
                null => throw MaxioException.InvalidResponse()
            };

            var customer = await maxio.FindCustomerAsync(customerReference, ct);
            if (customer is not null && await FindEnrollmentAsync(customer.Id, enrollmentReference, ct) is { } existing)
                return new(ToDetails(existing), Created: false);

            var product = await maxio.FindProductAsync(handle, ct);
            if (product is null || product.Handle != handle || !IsEnrollable(product))
                throw new MaxioException("This subscription plan is not available.", StatusCodes.Status404NotFound);

            customer ??= await EnsureCustomerAsync(user, request, customerReference, ct);
            var key = StableKey(site.Id, site.Subdomain, enrollmentReference);
            if (!await TryReserveAsync(new SubscriptionEnrollment(key, site.Id, customer.Id, enrollmentReference, DateTimeOffset.UtcNow), ct))
            {
                // Another request may be in flight, or a previous response may have been lost.
                existing = await FindEnrollmentAsync(customer.Id, enrollmentReference, ct);
                if (existing is not null) return new(ToDetails(existing), Created: false);

                throw new MaxioException("Enrollment could not yet be confirmed. Check your subscriptions before retrying.",
                    StatusCodes.Status503ServiceUnavailable);
            }

            // The spec does not guarantee uniqueness for a subscription reference. Never re-send a
            // subscription POST after a timeout, cancellation, bad response, or process crash.
            try
            {
                var created = await maxio.CreateSubscriptionAsync(
                    new NewSubscription(customer.Id, handle, enrollmentReference, collectionMethod), ct);
                if (created.Reference != enrollmentReference) throw MaxioException.InvalidResponse();
                return new(ToDetails(created), Created: true);
            }
            catch (MaxioException ex) when (ex.ProviderStatus == HttpStatusCode.UnprocessableEntity)
            {
                throw new MaxioException("The billing provider did not accept this enrollment.", StatusCodes.Status422UnprocessableEntity);
            }
        }
        finally
        {
            stripe.Release();
        }
    }

    private async Task<Customer> EnsureCustomerAsync(ApplicationUser user, SubscribeRequest request,
        string reference, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
            throw new MaxioException("An email address on your account is required to subscribe.",
                StatusCodes.Status422UnprocessableEntity);

        // Identity has no name fields. Callers can supply billing contact names, or use a demo label.
        var first = string.IsNullOrWhiteSpace(request.FirstName) ? "eShop" : request.FirstName.Trim();
        var last = string.IsNullOrWhiteSpace(request.LastName) ? "Shopper" : request.LastName.Trim();
        try
        {
            return await maxio.CreateCustomerAsync(new NewCustomer(first, last, user.Email, reference), ct);
        }
        catch (MaxioException ex) when (ex.ProviderStatus == HttpStatusCode.UnprocessableEntity)
        {
            // Customer references are unique per the Create Customer operation; another host may have won.
            var existing = await maxio.FindCustomerAsync(reference, ct);
            if (existing is not null) return existing;
            throw;
        }
    }

    private async Task<Subscription?> FindEnrollmentAsync(long customerId, string reference, CancellationToken ct)
    {
        var matches = (await maxio.ListSubscriptionsAsync(customerId, ct))
            .Where(subscription => subscription.Reference == reference).Take(2).ToArray();
        return matches.Length switch
        {
            0 => null,
            1 => matches[0],
            _ => throw new MaxioException("The billing provider has conflicting enrollments for this plan.",
                StatusCodes.Status409Conflict)
        };
    }

    private async Task<bool> TryReserveAsync(SubscriptionEnrollment enrollment, CancellationToken ct)
    {
        var key = enrollment.Key;
        if (await db.SubscriptionEnrollments.AnyAsync(item => item.Key == key, ct)) return false;

        db.SubscriptionEnrollments.Add(enrollment);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            db.Entry(enrollment).State = EntityState.Detached;
            if (await db.SubscriptionEnrollments.AnyAsync(item => item.Key == key, ct)) return false;
            throw;
        }
    }

    private bool IsEnrollable(Product product) => product.ProductFamily?.Handle == maxio.FamilyHandle &&
        !string.IsNullOrWhiteSpace(product.Handle) && product.ArchivedAt is null && product.RequireCreditCard == false;

    private static SubscriptionDetails ToDetails(Subscription subscription) => new(subscription.Id,
        subscription.Product?.Handle, subscription.Product?.Name, subscription.ProductPriceInCents,
        subscription.Currency, subscription.State, subscription.NextAssessmentAt);

    private static string CustomerReference(string userId) => "eshop-user-" + StableKey(userId);

    private static string StableKey(params object[] parts) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts))).ToLowerInvariant();
}
