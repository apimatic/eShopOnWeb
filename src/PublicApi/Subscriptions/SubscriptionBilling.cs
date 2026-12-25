using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionBilling
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken);
    Task<EnrollmentResult?> SubscribeAsync(ApplicationUser user, string planHandle, CancellationToken cancellationToken);
    Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken);
}

public sealed record EnrollmentResult(SubscriptionDetails Subscription, bool Created);

internal sealed class SubscriptionBilling : ISubscriptionBilling
{
    private readonly MaxioClient _maxio;

    public SubscriptionBilling(MaxioClient maxio) => _maxio = maxio;

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await _maxio.ListProductsAsync(cancellationToken);
        var site = await _maxio.ReadSiteAsync(cancellationToken);
        return products.Where(IsAvailable).Select(product =>
        {
            if (string.IsNullOrWhiteSpace(product.Name) || product.PriceInCents is null or < 0 ||
                product.Interval is null or <= 0 || string.IsNullOrWhiteSpace(product.IntervalUnit))
            {
                throw MaxioException.InvalidResponse();
            }
            return new SubscriptionPlan(product.Handle, product.Name, product.Description,
                product.PriceInCents.Value, site.Currency, product.Interval.Value, product.IntervalUnit);
        }).ToArray();
    }

    public async Task<EnrollmentResult?> SubscribeAsync(ApplicationUser user, string planHandle, CancellationToken cancellationToken)
    {
        // Only sell products from the current configured family, never an arbitrary Maxio product.
        var products = await _maxio.ListProductsAsync(cancellationToken);
        if (!products.Any(product => IsAvailable(product) && product.Handle == planHandle))
        {
            return null;
        }

        var customerReference = CustomerReference(user.Id);
        var customer = await _maxio.FindCustomerAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            if (string.IsNullOrWhiteSpace(user.Email))
            {
                throw new MaxioException(StatusCodes.Status422UnprocessableEntity, "An account email is required to subscribe.");
            }

            customer = await _maxio.TryCreateCustomerAsync(customerReference, user.Email, cancellationToken)
                // Maxio enforces customer-reference uniqueness; another request may have won.
                ?? await ReconcileAsync(ct => _maxio.FindCustomerAsync(customerReference, ct), cancellationToken)
                ?? throw new MaxioException(StatusCodes.Status422UnprocessableEntity, "The billing provider could not create the customer.");
        }

        // A durable reference makes replays discoverable after Maxio's duplicate-prevention window.
        // A deterministic token handles simultaneous writes that both observed no subscription.
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{customerReference}\n{planHandle}"));
        var token = Convert.ToHexString(hash.AsSpan(0, 16));
        var subscriptionReference = $"eshop-sub-{token}";
        var existing = await _maxio.FindSubscriptionAsync(subscriptionReference, cancellationToken);
        if (existing is not null)
        {
            return await ConfirmAsync(existing, customer.Id, planHandle, subscriptionReference, created: false, cancellationToken);
        }

        var site = await _maxio.ReadSiteAsync(cancellationToken);
        // Billing without a stored payment method uses Maxio's invoice collection, not its automatic gateway.
        var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
        var write = await _maxio.TryCreateSubscriptionAsync(customer.Id, planHandle, subscriptionReference, token,
            collectionMethod, cancellationToken);
        if (write.Subscription is not null)
        {
            return await ConfirmAsync(write.Subscription, customer.Id, planHandle, subscriptionReference, created: true, cancellationToken);
        }

        // A 409 means Maxio received this token, not necessarily that it created a subscription.
        // Confirm from Maxio before returning success; never retry the write with a new token.
        existing = await ReconcileAsync(ct => _maxio.FindSubscriptionAsync(subscriptionReference, ct), cancellationToken);
        if (existing is not null)
        {
            return await ConfirmAsync(existing, customer.Id, planHandle, subscriptionReference, created: false, cancellationToken);
        }

        throw write.Status == HttpStatusCode.Conflict
            ? new MaxioException(StatusCodes.Status409Conflict, "The previous enrollment could not be confirmed. Check your subscriptions before retrying.")
            : new MaxioException(StatusCodes.Status422UnprocessableEntity, "The billing provider rejected this enrollment.");
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await _maxio.FindCustomerAsync(CustomerReference(userId), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        var items = await _maxio.ListSubscriptionsAsync(customer.Id, cancellationToken);
        if (items.Any(subscription => subscription.Customer?.Id != customer.Id))
        {
            throw MaxioException.InvalidResponse();
        }

        // This app sells plans, not component-only subscriptions.
        return items.Where(subscription => subscription.Product is not null && subscription.State != "failed_to_create")
            .Select(ToDetails).ToArray();
    }

    private static string CustomerReference(string userId) => $"eshop-user-{userId}";

    private static bool IsAvailable(MaxioProduct product) =>
        product.ArchivedAt is null && product.RequireCreditCard != true && !string.IsNullOrWhiteSpace(product.Handle);

    private async Task<EnrollmentResult> ConfirmAsync(MaxioSubscription subscription, long customerId, string planHandle,
        string reference, bool created, CancellationToken cancellationToken)
    {
        // Maxio can expose a pending row while the first request is still completing signup.
        if (subscription.State == "pending")
        {
            subscription = await ReconcileAsync(async ct =>
            {
                var found = await _maxio.FindSubscriptionAsync(reference, ct);
                return found?.State == "pending" ? null : found;
            }, cancellationToken) ?? throw new MaxioException(StatusCodes.Status409Conflict,
                "Enrollment is pending. Check your subscriptions before retrying.");
        }

        if (subscription.Customer?.Id != customerId || subscription.Product?.Handle != planHandle || subscription.Reference != reference)
        {
            throw MaxioException.InvalidResponse();
        }
        if (subscription.State == "failed_to_create")
        {
            throw new MaxioException(StatusCodes.Status422UnprocessableEntity, "The billing provider rejected this enrollment.");
        }
        return new EnrollmentResult(ToDetails(subscription), created);
    }

    private static SubscriptionDetails ToDetails(MaxioSubscription subscription)
    {
        var product = subscription.Product;
        if (subscription.Id <= 0 || string.IsNullOrWhiteSpace(product?.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            subscription.ProductPriceInCents is null or < 0 || string.IsNullOrWhiteSpace(subscription.Currency) ||
            string.IsNullOrWhiteSpace(subscription.State))
        {
            throw MaxioException.InvalidResponse();
        }

        var nextBillingDate = subscription.State is "canceled" or "expired" ? null
            : subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt;
        return new SubscriptionDetails(subscription.Id, product.Handle, product.Name, subscription.ProductPriceInCents.Value,
            subscription.Currency, subscription.State, nextBillingDate);
    }

    private static async Task<T?> ReconcileAsync<T>(Func<CancellationToken, Task<T?>> lookup, CancellationToken cancellationToken)
        where T : class
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200 * (1 << (attempt - 1))), cancellationToken);
            }
            var found = await lookup(cancellationToken);
            if (found is not null)
            {
                return found;
            }
        }
        return null;
    }
}
