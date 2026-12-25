using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionBilling
{
    private readonly MaxioClient _maxio;
    private readonly MaxioSettings _settings;
    private readonly bool _development;

    // Keep the settings internal to the billing feature; the public endpoint only needs this service.
    internal SubscriptionBilling(MaxioClient maxio, IOptions<MaxioSettings> settings, IHostEnvironment environment)
    {
        _maxio = maxio;
        _settings = settings.Value;
        _development = environment.IsDevelopment();
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken ct)
    {
        var site = await ReadSiteAsync(ct);
        var products = await GetAvailableProductsAsync(ct);
        return products.Select(product => product.ToPlan(site.Currency)).ToArray();
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsAsync(string userId, CancellationToken ct)
    {
        var reference = CustomerReference(userId);
        var customer = await FindCustomerAsync(reference, ct);
        if (customer is null) return Array.Empty<SubscriptionDetails>();

        var subscriptions = await _maxio.ListSubscriptionsAsync(customer.Id, ct);
        return subscriptions.Select(row => ToDetails(row, customer.Id)).ToArray();
    }

    public async Task<(SubscriptionDetails Subscription, bool Created)> SubscribeAsync(string userId, string? email,
        string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle) || planHandle.Length > 255 || planHandle.Any(char.IsControl))
        {
            throw new BillingException(StatusCodes.Status400BadRequest, "A valid planHandle is required.");
        }

        var site = await ReadSiteAsync(ct);
        var collectionMethod = site.RelationshipInvoicingEnabled switch
        {
            true => "remittance",
            false => "invoice",
            null => throw BillingException.InvalidResponse()
        };
        var customerReference = CustomerReference(userId);
        var subscriptionReference = "eshop-sub-" + ReferenceId(customerReference + "\n" + planHandle).ToString("N");
        var customer = await FindCustomerAsync(customerReference, ct);
        if (customer is not null && await FindSubscriptionAsync(subscriptionReference, customer.Id, ct) is { } existing)
        {
            return (VerifyEnrollment(existing, planHandle), false);
        }

        var products = await GetAvailableProductsAsync(ct);
        var product = products.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (product is null)
        {
            throw new BillingException(StatusCodes.Status404NotFound, "That subscription plan is not available.");
        }

        if (customer is null)
        {
            if (string.IsNullOrWhiteSpace(email))
            {
                throw new BillingException(StatusCodes.Status422UnprocessableEntity,
                    "Add an email address to your account before subscribing.");
            }
            customer = await CreateCustomerAsync(customerReference, email, ct);
        }

        // Maxio enforces the durable reference, and the stable token also closes the in-flight race.
        // A duplicate token only confirms receipt; reconcile by reference rather than assuming success.
        var token = ReferenceId(FormattableString.Invariant($"{subscriptionReference}:{customer.Id}:{product.Id}:{collectionMethod}")).ToString("D");
        try
        {
            var created = await _maxio.CreateSubscriptionAsync(customer.Id, product.Id, subscriptionReference, token, collectionMethod, ct);
            return (VerifyEnrollment(ToDetails(created, customer.Id, subscriptionReference), planHandle), true);
        }
        catch (MaxioResponseException ex) when (IsPossibleDuplicate(ex))
        {
            var found = await ReconcileAsync(() => FindSubscriptionAsync(subscriptionReference, customer.Id, ct), ct);
            if (found is not null) return (VerifyEnrollment(found, planHandle), false);
            throw;
        }
    }

    private static SubscriptionDetails VerifyEnrollment(SubscriptionDetails subscription, string planHandle)
    {
        if (subscription.State == "failed_to_create")
        {
            throw new BillingException(StatusCodes.Status502BadGateway, "The billing service did not complete enrollment.");
        }
        if (!string.Equals(subscription.Plan?.Handle, planHandle, StringComparison.Ordinal))
        {
            throw new BillingException(StatusCodes.Status409Conflict, "The existing enrollment is no longer on the requested plan.");
        }
        return subscription;
    }

    private async Task<MaxioCustomer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        try
        {
            var created = await _maxio.CreateCustomerAsync(reference, email, ct);
            return VerifyCustomer(created, reference);
        }
        catch (MaxioResponseException ex) when (IsPossibleDuplicate(ex))
        {
            var found = await ReconcileAsync(() => FindCustomerAsync(reference, ct), ct);
            if (found is not null) return found;
            throw;
        }
    }

    private async Task<MaxioSite> ReadSiteAsync(CancellationToken ct)
    {
        var site = await _maxio.ReadSiteAsync(ct);
        if (_development && !site.Test) throw BillingException.Unavailable();
        if (string.IsNullOrWhiteSpace(site.Currency)) throw BillingException.InvalidResponse();
        return site;
    }

    private async Task<MaxioProduct[]> GetAvailableProductsAsync(CancellationToken ct)
    {
        var rows = await _maxio.ListProductsAsync(_settings.ProductFamilyHandle!, ct);
        if (rows.Any(row => row?.Product is not { Id: > 0, Interval: > 0 } product ||
            string.IsNullOrWhiteSpace(product.Name) || string.IsNullOrWhiteSpace(product.IntervalUnit)))
        {
            throw BillingException.InvalidResponse();
        }
        return rows.Select(row => row.Product)
            .Where(product => product.ArchivedAt is null && !product.RequireCreditCard && !string.IsNullOrWhiteSpace(product.Handle))
            .ToArray();
    }

    private async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var found = await _maxio.FindCustomerAsync(reference, ct);
        return found is null ? null : VerifyCustomer(found, reference);
    }

    private async Task<SubscriptionDetails?> FindSubscriptionAsync(string reference, long customerId, CancellationToken ct)
    {
        var found = await _maxio.FindSubscriptionAsync(reference, ct);
        return found is null ? null : ToDetails(found, customerId, reference);
    }

    private static MaxioCustomer VerifyCustomer(MaxioCustomerEnvelope row, string reference) =>
        row.Customer is { Id: > 0 } customer && string.Equals(customer.Reference, reference, StringComparison.Ordinal)
            ? customer : throw BillingException.InvalidResponse();

    private static SubscriptionDetails ToDetails(MaxioSubscriptionEnvelope row, long customerId, string? reference = null)
    {
        if (row?.Subscription is not { Id: > 0 } subscription || subscription.Customer?.Id != customerId ||
            (reference is not null && !string.Equals(subscription.Reference, reference, StringComparison.Ordinal)) ||
            subscription.ProductPriceInCents is not long price || string.IsNullOrWhiteSpace(subscription.Currency) ||
            string.IsNullOrWhiteSpace(subscription.State))
        {
            throw BillingException.InvalidResponse();
        }
        return new SubscriptionDetails(subscription.Id, subscription.Product?.ToPlan(subscription.Currency, price),
            price, subscription.Currency, subscription.State, subscription.NextAssessmentAt);
    }

    private static bool IsPossibleDuplicate(MaxioResponseException ex) =>
        ex.UpstreamStatus is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity;

    private static async Task<T?> ReconcileAsync<T>(Func<Task<T?>> lookup, CancellationToken ct) where T : class
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (attempt > 0) await Task.Delay(TimeSpan.FromMilliseconds(150 * attempt), ct);
            var found = await lookup();
            if (found is not null) return found;
        }
        return null;
    }

    private static string CustomerReference(string userId) => "eshop-customer-" + ReferenceId(userId).ToString("N");
    private static Guid ReferenceId(string value) => new(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 16));
}
