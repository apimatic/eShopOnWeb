using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record PlanDto(string Handle, string? Name, long? PriceInCents, int? Interval, string? IntervalUnit);
public record PlanList(IReadOnlyList<PlanDto> Plans, bool Truncated, string? Currency, string? PaymentCollectionMethod);
public record SubscriptionDto(int? Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingDate, string? PaymentCollectionMethod);
public record EnrollmentResult(SubscriptionDto? Subscription, bool Pending);
public record MySubscriptionList(IReadOnlyList<SubscriptionDto> Subscriptions, bool Pending);

public sealed class BillingService(MaxioAdvancedBillingClient client, MaxioSettings settings, AppIdentityDbContext db, ILogger<BillingService> logger)
{
    private const string CustomerKind = "customer";
    private const string SubscriptionKind = "subscription";

    public async Task<PlanList> GetPlans(CancellationToken ct)
    {
        var site = await GetSite(ct);
        var collectionMethod = site.RelationshipInvoicingEnabled switch
        {
            true => MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance.Value,
            false => MaxioAdvancedBilling.Models.Enums.CollectionMethod.Invoice.Value,
            _ => null
        };
        var families = await client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct);
        var family = families.Select(x => x.ProductFamily).SingleOrDefault(x => x?.Handle == settings.ProductFamilyHandle && x.ArchivedAt == null)
            ?? throw new InvalidOperationException("Configured product family was not found.");
        if (family.Id is null) throw new InvalidOperationException("The product family has no ID.");
        var plans = new List<PlanDto>();
        const int size = 100;
        for (var page = 1; page <= 20; page++)
        {
            var products = await client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            { ProductFamilyId = family.Id.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), Page = page, PerPage = size }, cancellationToken: ct);
            plans.AddRange(products.Select(x => x.Product).Where(x => x.ArchivedAt == null && !string.IsNullOrWhiteSpace(x.Handle))
                .Select(x => new PlanDto(x.Handle!, x.Name, x.PriceInCents, x.Interval, x.IntervalUnit?.Value)));
            if (products.Count < size) return new PlanList(plans, false, site.Currency, collectionMethod);
        }
        return new PlanList(plans, true, site.Currency, collectionMethod);
    }

    public async Task<EnrollmentResult> Subscribe(ApplicationUser user, string planHandle, CancellationToken ct)
    {
        var plans = await GetPlans(ct);
        if (!plans.Plans.Any(p => p.Handle == planHandle))
        {
            if (plans.Truncated) throw new InvalidOperationException("The offered plan list is incomplete.");
            throw new ArgumentException("The requested plan is not offered.");
        }
        var collectionMethod = plans.PaymentCollectionMethod == MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance.Value
            ? MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance
            : plans.PaymentCollectionMethod == MaxioAdvancedBilling.Models.Enums.CollectionMethod.Invoice.Value
                ? MaxioAdvancedBilling.Models.Enums.CollectionMethod.Invoice
                : throw new InvalidOperationException("The site's invoice architecture is unknown.");
        var customer = await GetOrCreateCustomer(user, ct);
        if (customer is null) return new EnrollmentResult(null, true);
        var (claim, created) = await Claim(user.Id, SubscriptionKind, planHandle, ct);
        if (!created)
        {
            var existing = await FindSubscription(claim.Reference, ct);
            if (existing is null) return new EnrollmentResult(null, true);
            if (existing.Customer?.Id != customer.Id) throw new InvalidOperationException("Subscription ownership could not be verified.");
            await Complete(claim, existing.Id, ct);
            return new EnrollmentResult(ToDto(existing), false);
        }
        try
        {
            var result = await client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest { Subscription = new CreateSubscription { ProductHandle = planHandle, CustomerId = customer.Id, Reference = claim.Reference, PaymentCollectionMethod = collectionMethod, ReceivesInvoiceEmails = "false" } }
            }, cancellationToken: ct);
            var subscription = result.Subscription ?? throw new InvalidOperationException("Provider returned an empty subscription.");
            await Complete(claim, subscription.Id, ct);
            return new EnrollmentResult(ToDto(subscription), false);
        }
        catch (ApiException e) when (e.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // A 422 can describe a post-authentication flow, so it is not proof that no record exists.
            throw;
        }
        catch (SdkException)
        {
            // The write may have succeeded. The persistent claim is reconciled by reference.
            return new EnrollmentResult(null, true);
        }
    }

    private async Task<Customer?> GetOrCreateCustomer(ApplicationUser user, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(user.Email)) throw new InvalidOperationException("User email is required.");
        var (claim, created) = await Claim(user.Id, CustomerKind, "", ct);
        if (!created)
        {
            var found = await FindCustomer(claim.Reference, ct);
            if (found != null) await Complete(claim, found.Id, ct);
            return found;
        }
        try
        {
            var response = await client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest { Customer = new CreateCustomer { FirstName = user.UserName ?? "Shopper", LastName = user.UserName ?? "Shopper", Email = user.Email ?? throw new InvalidOperationException("User email is required."), Reference = claim.Reference } }
            }, cancellationToken: ct);
            await Complete(claim, response.Customer.Id, ct);
            return response.Customer;
        }
        catch (ApiException e) when (e.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // Keep the reference until reconciliation confirms the outcome.
            throw;
        }
        catch (SdkException)
        {
            // Retain the claim: another request or the reconciler can discover the customer.
            return null;
        }
    }

    private async Task<(BillingClaim Claim, bool Created)> Claim(string userId, string kind, string plan, CancellationToken ct)
    {
        var tracked = db.BillingClaims.Local.FirstOrDefault(c => c.UserId == userId && c.Kind == kind && c.PlanHandle == plan);
        if (tracked != null) return (tracked, false);
        var claim = new BillingClaim { UserId = userId, Kind = kind, PlanHandle = plan, Reference = "eshop-" + Guid.NewGuid().ToString("N") };
        db.BillingClaims.Add(claim);
        try { await db.SaveChangesAsync(ct); return (claim, true); }
        catch (Exception e) when (e is DbUpdateException or ArgumentException)
        {
            db.Entry(claim).State = EntityState.Detached;
            var existing = await db.BillingClaims.FindAsync(new object[] { userId, kind, plan }, ct);
            if (existing is null) throw;
            return (existing, false);
        }
    }

    private async Task Complete(BillingClaim claim, int? id, CancellationToken ct)
    {
        if (id is null) throw new InvalidOperationException("Provider returned no ID.");
        claim.ProviderId = id;
        await db.SaveChangesAsync(ct);
    }

    private async Task<Customer?> FindCustomer(string reference, CancellationToken ct)
    {
        try { return (await client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct)).Customer; }
        catch (ApiException e) when (e.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<Subscription?> FindSubscription(string reference, CancellationToken ct)
    {
        try { return (await client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct)).Subscription; }
        catch (ApiException e) when (e.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    public async Task<MySubscriptionList> MySubscriptions(string userId, CancellationToken ct)
    {
        var pending = await db.BillingClaims.AnyAsync(c => c.UserId == userId && c.ProviderId == null, ct);
        var claim = await db.BillingClaims.FindAsync(new object[] { userId, CustomerKind, "" }, ct);
        if (claim is null) return new MySubscriptionList(Array.Empty<SubscriptionDto>(), pending);
        await GetSite(ct);
        var customer = await FindCustomer(claim.Reference, ct);
        if (customer?.Id is null) return new MySubscriptionList(Array.Empty<SubscriptionDto>(), true);
        var subscriptions = await client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customer.Id.Value }, cancellationToken: ct);
        return new MySubscriptionList(subscriptions.Where(x => x.Subscription != null).Select(x => ToDto(x.Subscription!)).ToList(), pending);
    }

    public async Task<int> ReconcilePending(int offset, CancellationToken ct)
    {
        var claims = await db.BillingClaims.Where(c => c.ProviderId == null)
            .OrderBy(c => c.UserId).ThenBy(c => c.Kind).ThenBy(c => c.PlanHandle)
            .Skip(offset).Take(100).ToListAsync(ct);
        if (claims.Count > 0) await GetSite(ct);
        foreach (var claim in claims)
        {
            try
            {
                int? id = claim.Kind == CustomerKind ? (await FindCustomer(claim.Reference, ct))?.Id : (await FindSubscription(claim.Reference, ct))?.Id;
                if (id != null) await Complete(claim, id, ct);
            }
            catch (SdkException ex)
            {
                logger.LogWarning("Billing claim reconciliation failed ({Type}).", ex.GetType().Name);
            }
        }
        return claims.Count;
    }

    private async Task<Site> GetSite(CancellationToken ct)
    {
        var site = (await client.Sites.ReadSite(cancellationToken: ct)).Site;
        if (settings.SandboxOnly && site.Test != true)
            throw new InvalidOperationException("Development and testing require a Maxio test site.");
        return site;
    }

    private static SubscriptionDto ToDto(Subscription s) => new(s.Id, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents, s.Currency, s.State?.Value, s.CurrentPeriodEndsAt, s.PaymentCollectionMethod?.Value);
}
