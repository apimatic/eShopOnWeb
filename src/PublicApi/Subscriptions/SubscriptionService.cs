using System;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionService(MaxioClient maxio, UserManager<ApplicationUser> users, AppIdentityDbContext db)
{
    // Let concurrent requests on the same host wait for the first result without keeping a lock per account.
    private static readonly SemaphoreSlim[] EnrollmentLocks = Enumerable.Range(0, 64)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    internal async Task<SubscriptionPlansResponse> ListPlansAsync(CancellationToken cancellationToken)
    {
        var siteTask = maxio.GetSiteAsync(cancellationToken);
        var productsTask = maxio.ListProductsAsync(cancellationToken);
        await Task.WhenAll(siteTask, productsTask);

        var site = await siteTask;
        var products = await productsTask;
        return new SubscriptionPlansResponse(products.Where(IsAvailable)
            .OrderBy(product => product.PriceInCents)
            .ThenBy(product => product.Handle, StringComparer.Ordinal)
            .Select(product => new SubscriptionPlanDto(product.Handle!, product.Name, product.Description,
                product.PriceInCents, site.Currency, product.Interval, product.IntervalUnit)).ToArray());
    }

    internal async Task<MySubscriptionsResponse> ListMineAsync(ClaimsPrincipal caller, CancellationToken cancellationToken)
    {
        var user = await GetUserAsync(caller);
        var customer = await maxio.FindCustomerAsync(CustomerReference(user), cancellationToken);
        if (customer is null)
        {
            return new MySubscriptionsResponse([]);
        }

        var subscriptions = await maxio.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return new MySubscriptionsResponse(subscriptions.Select(subscription => Map(subscription, customer.Id)).ToArray());
    }

    internal async Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(ClaimsPrincipal caller,
        SubscribeRequest request, CancellationToken cancellationToken)
    {
        var user = await GetUserAsync(caller);
        var handle = request.PlanHandle?.Trim();
        if (string.IsNullOrEmpty(handle))
        {
            throw new MaxioException(StatusCodes.Status400BadRequest, "A plan handle is required.");
        }

        var products = await maxio.ListProductsAsync(cancellationToken);
        var product = products.FirstOrDefault(product => IsAvailable(product) && product.Handle == handle)
            ?? throw new MaxioException(StatusCodes.Status404NotFound, "The subscription plan is unavailable.");

        var site = await maxio.GetSiteAsync(cancellationToken);
        var reference = SubscriptionReference(user, product.Handle!);
        var enrollmentLock = EnrollmentLocks[(uint)reference.GetHashCode(StringComparison.Ordinal) % EnrollmentLocks.Length];
        await enrollmentLock.WaitAsync(cancellationToken);
        try
        {
            return await EnrollAsync(user, site, product.Handle!, reference, cancellationToken);
        }
        finally
        {
            enrollmentLock.Release();
        }
    }

    private async Task<(SubscriptionDto, bool)> EnrollAsync(ApplicationUser user, MaxioSite site, string planHandle,
        string reference, CancellationToken cancellationToken)
    {
        var customerReference = CustomerReference(user);
        var customer = await maxio.FindCustomerAsync(customerReference, cancellationToken);
        var existing = await maxio.FindSubscriptionAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return (MapEnrollment(existing, customer, reference), false);
        }

        customer ??= await CreateCustomerAsync(user, customerReference, cancellationToken);

        // The primary key arbitrates across hosts. Once committed, an ambiguous provider result must be
        // resolved by reference before a later request can report success. Never send a second create.
        var enrollment = new SubscriptionEnrollment { MaxioSiteId = site.Id, Reference = reference };
        if (!await TryClaimAsync(enrollment, cancellationToken))
        {
            existing = await maxio.FindSubscriptionAsync(reference, cancellationToken);
            return existing is not null
                ? (MapEnrollment(existing, customer, reference), false)
                : throw new MaxioException(StatusCodes.Status409Conflict,
                    "The enrollment is awaiting confirmation. Check your subscriptions or retry shortly.");
        }

        // Complete the bounded provider call even if the shopper disconnects after the claim commits.
        var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
        var subscription = await maxio.CreateSubscriptionAsync(
            new CreateSubscription(planHandle, customer.Id, reference, collectionMethod), CancellationToken.None);
        if (subscription is not null)
        {
            return (MapEnrollment(subscription, customer, reference), true);
        }

        db.SubscriptionEnrollments.Remove(enrollment);
        await db.SaveChangesAsync(CancellationToken.None);
        throw new MaxioException(StatusCodes.Status422UnprocessableEntity, "The billing provider declined the enrollment.");
    }

    private async Task<bool> TryClaimAsync(SubscriptionEnrollment enrollment, CancellationToken cancellationToken)
    {
        if (await db.SubscriptionEnrollments.FindAsync([enrollment.MaxioSiteId, enrollment.Reference], cancellationToken) is not null)
        {
            return false;
        }

        db.SubscriptionEnrollments.Add(enrollment);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            db.Entry(enrollment).State = EntityState.Detached;
            return false;
        }
    }

    private Task<MaxioCustomer> CreateCustomerAsync(ApplicationUser user, string reference, CancellationToken cancellationToken)
    {
        var email = user.Email;
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new MaxioException(StatusCodes.Status422UnprocessableEntity, "An account email is required for billing.");
        }

        // Identity has no given or family name. Use the account's email alias as its billing display name.
        var alias = email.Split('@', 2)[0];
        return maxio.CreateCustomerAsync(new CreateCustomer(alias, "Shopper", email, reference), cancellationToken);
    }

    private async Task<ApplicationUser> GetUserAsync(ClaimsPrincipal caller) =>
        await users.GetUserAsync(caller) ??
        throw new MaxioException(StatusCodes.Status401Unauthorized, "Sign in again to access subscription billing.");

    private static string CustomerReference(ApplicationUser user) => $"eshop-user-{user.Id}";

    private static string SubscriptionReference(ApplicationUser user, string planHandle) =>
        $"eshop-sub-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{user.Id}\n{planHandle}")))}";

    private static bool IsAvailable(MaxioProduct product) =>
        product.ArchivedAt is null && !product.RequireCreditCard && !string.IsNullOrWhiteSpace(product.Handle);

    private static SubscriptionDto MapEnrollment(MaxioSubscription subscription, MaxioCustomer? customer, string reference) =>
        customer is not null && subscription.Reference == reference
            ? Map(subscription, customer.Id) : throw MaxioException.InvalidResponse();

    private static SubscriptionDto Map(MaxioSubscription subscription, int customerId)
    {
        if (subscription.Customer?.Id != customerId || string.IsNullOrWhiteSpace(subscription.Currency))
        {
            throw MaxioException.InvalidResponse();
        }

        return new SubscriptionDto(subscription.Id, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.ProductPriceInCents, subscription.Currency, subscription.Product?.Interval,
            subscription.Product?.IntervalUnit, subscription.State, subscription.CurrentPeriodEndsAt);
    }
}
