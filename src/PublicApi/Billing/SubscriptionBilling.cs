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
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class SubscriptionBilling(MaxioClient maxio, AppIdentityDbContext db, IdentityTokenSigningKey signingKey,
    ILogger<SubscriptionBilling> logger)
{
    public bool IsEnabled => !signingKey.IsDemoKey && maxio.IsConfigured;

    public async Task<SubscriptionPlan[]> ListPlansAsync(CancellationToken ct)
    {
        var plans = await GetEligibleProductsAsync(ct);
        if (plans.Length == 0)
        {
            return Array.Empty<SubscriptionPlan>();
        }

        var site = await maxio.GetSiteAsync(ct);
        if (string.IsNullOrWhiteSpace(site.Site?.Currency))
        {
            throw new MaxioException("read site currency");
        }

        return plans.Select(plan => new SubscriptionPlan(plan.Handle, plan.Name, plan.PriceInCents,
            site.Site.Currency, plan.Interval, plan.IntervalUnit)).ToArray();
    }

    public async Task<(SubscriptionDetails Details, bool Created)> SubscribeAsync(ApplicationUser user, string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle) || handle.Length > 255)
        {
            throw new BillingRequestException(StatusCodes.Status400BadRequest, "A valid planHandle is required.");
        }

        var customerReference = Reference("eshop-c-", user.Id);
        var enrollmentReference = Reference("eshop-s-", maxio.BaseAddress!.AbsoluteUri.TrimEnd('/'), user.Id, handle);
        var existing = await FindEnrollmentAsync(enrollmentReference, customerReference, ct);
        if (existing is not null)
        {
            return (existing, false);
        }

        var plans = await GetEligibleProductsAsync(ct);
        if (!plans.Any(plan => plan.Handle == handle))
        {
            throw new BillingRequestException(StatusCodes.Status404NotFound, "That subscription plan is not available.");
        }

        var customer = await EnsureCustomerAsync(user, customerReference, ct);
        if (!await TryReserveAsync(enrollmentReference, ct))
        {
            // Another caller owns this operation, or a previous POST's outcome is unknown.
            // Reference lookup reconciles a success; a miss cannot authorize sending another POST.
            var resolved = await FindEnrollmentAsync(enrollmentReference, customerReference, ct);
            return resolved is not null ? (resolved, false) : throw PendingEnrollment();
        }

        try
        {
            // Now that the intent is durable, finish the bounded provider call even if the caller disconnects.
            // Relationship Invoicing uses remittance for recurring invoices without an on-file payment profile.
            var created = await maxio.CreateSubscriptionAsync(new NewSubscription(handle, customer.Id, enrollmentReference, "remittance"),
                CancellationToken.None);
            return (ToOwnedDetails(created.Subscription, customerReference, enrollmentReference, customer.Id), true);
        }
        catch (MaxioException ex)
        {
            // Even a 422 can leave a pending subscription. Keep the reservation in every case.
            logger.LogWarning("Maxio enrollment {Reference} was not confirmed by {Operation} (HTTP status {Status}).",
                enrollmentReference, ex.Operation, (int?)ex.Status);
            var resolved = await FindEnrollmentAsync(enrollmentReference, customerReference, CancellationToken.None);
            if (resolved is not null)
            {
                return (resolved, false);
            }

            if (ex.Status == HttpStatusCode.UnprocessableEntity)
            {
                throw;
            }

            throw PendingEnrollment();
        }
    }

    public async Task<SubscriptionDetails[]> ListSubscriptionsAsync(ApplicationUser user, CancellationToken ct)
    {
        var reference = Reference("eshop-c-", user.Id);
        var customer = await FindCustomerAsync(reference, ct);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        var subscriptions = await maxio.ListCustomerSubscriptionsAsync(customer.Id, ct);
        return subscriptions.Select(item => ToOwnedDetails(item?.Subscription, reference, customerId: customer.Id)).ToArray();
    }

    private async Task<MaxioProduct[]> GetEligibleProductsAsync(CancellationToken ct) =>
        (await maxio.ListProductsAsync(ct)).Where(product => product.ArchivedAt is null &&
            !product.RequireCreditCard && !product.RequireShippingAddress).ToArray();

    private async Task<MaxioCustomer> EnsureCustomerAsync(ApplicationUser user, string reference, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(reference, ct);
        if (existing is not null)
        {
            return existing;
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new BillingRequestException(StatusCodes.Status422UnprocessableEntity, "An account email is required for billing.");
        }

        // Identity has no given-name/surname fields; Maxio requires both fields for a customer.
        var alias = user.Email.Split('@', 2)[0];
        try
        {
            var created = await maxio.CreateCustomerAsync(new NewCustomer(alias, "Shopper", user.Email, reference), ct);
            return ValidateCustomer(created.Customer, reference);
        }
        catch (MaxioException)
        {
            // The provider guarantees customer reference uniqueness, including during a concurrent create.
            var resolved = await FindCustomerAsync(reference, ct);
            if (resolved is not null)
            {
                return resolved;
            }

            throw;
        }
    }

    private async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var response = await maxio.FindCustomerAsync(reference, ct);
        return response is null ? null : ValidateCustomer(response.Customer, reference);
    }

    private static MaxioCustomer ValidateCustomer(MaxioCustomer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer : throw new MaxioException("verify customer");

    private async Task<bool> TryReserveAsync(string reference, CancellationToken ct)
    {
        var reservation = new BillingEnrollment(reference);
        db.BillingEnrollments.Add(reservation);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException && db.Database.IsInMemory())
        {
            // A primary-key collision is the normal concurrency path, including across API instances.
            db.Entry(reservation).State = EntityState.Detached;
            if (await db.BillingEnrollments.AnyAsync(entry => entry.Reference == reference, ct))
            {
                return false;
            }

            throw;
        }
    }

    private async Task<SubscriptionDetails?> FindEnrollmentAsync(string reference, string customerReference, CancellationToken ct)
    {
        var response = await maxio.FindSubscriptionAsync(reference, ct);
        return response is null ? null : ToOwnedDetails(response.Subscription, customerReference, reference);
    }

    private static SubscriptionDetails ToOwnedDetails(MaxioSubscription? subscription, string customerReference,
        string? reference = null, long? customerId = null)
    {
        if (subscription is not { Id: > 0, Customer.Id: > 0 } || subscription.Customer.Reference != customerReference ||
            (customerId.HasValue && subscription.Customer.Id != customerId) ||
            (reference is not null && subscription.Reference != reference) ||
            string.IsNullOrWhiteSpace(subscription.State) || string.IsNullOrWhiteSpace(subscription.Currency))
        {
            throw new MaxioException("verify subscription");
        }

        var nextBillingDate = subscription.State is "canceled" or "expired" or "failed_to_create" or "on_hold" or
            "suspended" or "trial_ended" ? null : subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt;
        return new SubscriptionDetails(subscription.Id, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.ProductPriceInCents, subscription.Currency, subscription.State, nextBillingDate);
    }

    private static string Reference(string prefix, params string[] parts) =>
        prefix + Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts))).ToLowerInvariant();

    private static BillingRequestException PendingEnrollment() => new(StatusCodes.Status409Conflict,
        "Enrollment is pending confirmation. Retry the same plan to check its status; a new charge will not be attempted.");
}

internal sealed class BillingRequestException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}
