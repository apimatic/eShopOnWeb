using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class SubscriptionService
{
    private readonly MaxioClient maxio;
    private readonly AppIdentityDbContext db;
    private readonly ILogger<SubscriptionService> logger;

    internal SubscriptionService(MaxioClient maxio, AppIdentityDbContext db, ILogger<SubscriptionService> logger)
    {
        this.maxio = maxio;
        this.db = db;
        this.logger = logger;
    }

    public async Task<SubscriptionPlansResponse> ListPlansAsync(CancellationToken ct)
    {
        var site = await maxio.ReadSiteAsync(ct);
        var currency = Required(site.Currency);
        const int pageSize = 200;
        var plans = new Dictionary<string, SubscriptionPlan>(StringComparer.Ordinal);
        for (var page = 1; page <= 100; page++)
        {
            var products = await maxio.ListProductsAsync(page, pageSize, ct);
            foreach (var item in products)
            {
                if (item.Product is { } product && IsAvailable(product))
                    plans[product.Handle!] = ToPlan(product, currency);
            }

            if (products.Length < pageSize)
                return new(plans.Values.OrderBy(plan => plan.Name, StringComparer.Ordinal)
                    .ThenBy(plan => plan.Handle, StringComparer.Ordinal).ToArray());
        }
        throw new MaxioException(); // Do not silently return a partial catalog.
    }

    public async Task<MySubscriptionsResponse> ListMineAsync(ApplicationUser user, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(CustomerReference(user), ct);
        if (customer is null)
            return new(Array.Empty<SubscriptionDetails>());

        var items = await maxio.ListCustomerSubscriptionsAsync(customer.Id, ct);
        return new(items.Select(item =>
        {
            if (item.Subscription is not { } subscription ||
                (subscription.Customer is { } owner && owner.Id != customer.Id))
                throw new MaxioException();
            return ToDetails(subscription);
        }).ToArray());
    }

    public async Task<(SubscriptionDetails Subscription, bool Created)> SubscribeAsync(
        ApplicationUser user, SubscribeRequest request, string handle, CancellationToken ct)
    {
        var site = await maxio.ReadSiteAsync(ct);
        if (site.Id <= 0)
            throw new MaxioException();

        var customerReference = CustomerReference(user);
        var reference = Reference("eshop-subscription-v1", user.Id, maxio.ProductFamilyHandle, handle);
        var customer = await FindCustomerAsync(customerReference, ct);
        if (customer is not null && await FindEnrollmentAsync(customer, reference, handle, ct) is { } prior)
            return (prior, false);

        var product = await maxio.ReadProductAsync(handle, ct);
        if (product is null || product.Handle != handle || !IsAvailable(product))
            throw new EnrollmentException(404, "This subscription plan is not available.");

        if (customer is null)
            customer = await CreateCustomerAsync(user, request, customerReference, ct);

        var reservation = new BillingEnrollment
        {
            Id = Reference("eshop-reservation-v1", site.Id.ToString(CultureInfo.InvariantCulture), reference),
            SubscriptionReference = reference,
            CreatedAtUtc = DateTimeOffset.UtcNow
        };
        if (!await TryReserveAsync(reservation, ct))
        {
            // A simultaneous caller may still be waiting for Maxio. A miss is NOT proof it failed.
            foreach (var delay in new[] { 0, 250, 500, 1000 })
            {
                await Task.Delay(delay, ct);
                if (await FindEnrollmentAsync(customer, reference, handle, ct) is { } existing)
                    return (existing, false);
            }
            throw Pending();
        }

        try
        {
            // No card is collected by this API. Use the invoice method specified for the site's architecture.
            var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
            var subscription = await maxio.CreateSubscriptionAsync(customer.Id, handle, reference, collectionMethod, ct);
            var details = VerifyEnrollment(subscription, customer, reference, handle);
            return IsConfirmed(details) ? (details, true) : throw Pending();
        }
        catch (MaxioException ex)
        {
            logger.LogWarning("Maxio enrollment {Reference} requires reconciliation (upstream status {Status}).",
                reference, ex.StatusCode);
            if (await FindEnrollmentAsync(customer, reference, handle, ct) is { } recovered)
                return (recovered, false);
            throw Pending();
        }
    }

    private async Task<bool> TryReserveAsync(BillingEnrollment reservation, CancellationToken ct)
    {
        if (await ReservationExistsAsync(reservation.Id, ct))
            return false;

        db.BillingEnrollments.Add(reservation);
        try
        {
            // SQL Server's primary key is the arbiter across processes, before any provider POST.
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException || (ex is ArgumentException && db.Database.IsInMemory()))
        {
            db.Entry(reservation).State = EntityState.Detached;
            if (await ReservationExistsAsync(reservation.Id, ct))
                return false;
            throw;
        }
    }

    private Task<bool> ReservationExistsAsync(string id, CancellationToken ct) =>
        db.BillingEnrollments.AnyAsync(enrollment => enrollment.Id == id, ct);

    private async Task<MaxioClient.Customer> CreateCustomerAsync(ApplicationUser user, SubscribeRequest request,
        string reference, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
            throw new EnrollmentException(422, "Your account needs an email address to subscribe.");

        try
        {
            // eShop's Identity model does not store names. Maxio requires both names on creation.
            return VerifyCustomer(await maxio.CreateCustomerAsync(reference, user.Email,
                NameOrDefault(request.FirstName, "eShop"), NameOrDefault(request.LastName, "Shopper"), ct), reference);
        }
        catch (MaxioException ex)
        {
            // Maxio enforces customer reference uniqueness. A simultaneous create may have won.
            var customer = await FindCustomerAsync(reference, ct);
            if (customer is not null)
                return customer;
            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
                throw new EnrollmentException(422, "The billing provider rejected the billing contact.");
            throw;
        }
    }

    private async Task<MaxioClient.Customer?> FindCustomerAsync(string reference, CancellationToken ct) =>
        await maxio.FindCustomerAsync(reference, ct) is { } customer ? VerifyCustomer(customer, reference) : null;

    private static MaxioClient.Customer VerifyCustomer(MaxioClient.Customer customer, string reference) =>
        customer.Id > 0 && customer.Reference == reference ? customer : throw new MaxioException();

    private async Task<SubscriptionDetails?> FindEnrollmentAsync(MaxioClient.Customer customer, string reference,
        string handle, CancellationToken ct)
    {
        var subscription = await maxio.FindSubscriptionAsync(reference, ct);
        if (subscription is null)
            return null;

        var details = VerifyEnrollment(subscription, customer, reference, handle);
        return IsConfirmed(details) ? details : null;
    }

    // Maxio documents pending as a transient creation state. A lookup can see it even if creation fails.
    private static bool IsConfirmed(SubscriptionDetails subscription) => subscription.State is not ("pending" or "failed_to_create");

    private SubscriptionDetails VerifyEnrollment(MaxioClient.Subscription subscription, MaxioClient.Customer customer,
        string reference, string handle) => subscription.Reference == reference && subscription.Customer?.Id == customer.Id &&
            subscription.Product?.Handle == handle && subscription.Product?.ProductFamily?.Handle == maxio.ProductFamilyHandle
            ? ToDetails(subscription) : throw new MaxioException();

    private bool IsAvailable(MaxioClient.Product product) => !string.IsNullOrWhiteSpace(product.Handle) &&
        product.ProductFamily?.Handle == maxio.ProductFamilyHandle && product.ArchivedAt is null &&
        !product.RequireCreditCard && !product.RequireBillingAddress && !product.RequireShippingAddress;

    private static SubscriptionPlan ToPlan(MaxioClient.Product product, string currency) =>
        new(product.Handle!, Required(product.Name), product.Description, product.PriceInCents ?? throw new MaxioException(),
            currency, product.Interval is > 0 ? product.Interval.Value : throw new MaxioException(), Required(product.IntervalUnit));

    private static SubscriptionDetails ToDetails(MaxioClient.Subscription subscription) =>
        new(subscription.Id > 0 ? subscription.Id : throw new MaxioException(), subscription.Product?.Handle,
            subscription.Product?.Name, subscription.ProductPriceInCents, Required(subscription.Currency),
            Required(subscription.State), subscription.CurrentPeriodEndsAt);

    private static string Required(string? value) => !string.IsNullOrWhiteSpace(value) ? value : throw new MaxioException();
    private static string NameOrDefault(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
    private static string CustomerReference(ApplicationUser user) => Reference("eshop-customer-v1", user.Id);
    private static string Reference(params string[] parts) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts))).ToLowerInvariant();
    private static EnrollmentException Pending() => new(503, "Enrollment is pending confirmation. Retry this same plan or check your subscriptions.");
}

internal sealed class EnrollmentException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}
