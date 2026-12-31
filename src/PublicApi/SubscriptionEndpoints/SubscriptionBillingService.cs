using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionBillingService(
    BillingWriteClaims claims, MaxioSettings? settings = null, MaxioAdvancedBillingClient? sdk = null)
{
    private const int PageSize = 200;
    private const int MaxPlanPages = 20;
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(30);
    private static readonly RequestOptions CreateOptions = new() { MaxRetries = 0 };

    private MaxioAdvancedBillingClient Client => sdk
        ?? throw new BillingException(StatusCodes.Status503ServiceUnavailable, "Subscription billing is unavailable.");

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(OperationTimeout);
        return await ReadPlansAsync(deadline.Token);
    }

    public async Task<Enrollment> SubscribeAsync(ApplicationUser user, string planHandle, CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(OperationTimeout);
        var ct = deadline.Token;
        var plans = await ReadPlansAsync(ct);
        var plan = plans.FirstOrDefault(plan => plan.Handle == planHandle);
        if (plan is null)
        {
            throw new BillingException(StatusCodes.Status400BadRequest, "The selected subscription plan is unavailable.");
        }

        // Once a write starts, keep its deadline independent of the shopper's connection.
        cancellationToken.ThrowIfCancellationRequested();
        var customerId = await GetOrCreateCustomerAsync(user, ct);
        var reference = "eshop-subscription-" + Digest(CustomerReference(user.Id) + ":" + plan.Handle);
        var (subscription, created) = await CreateOnceAsync(reference,
            () => FindSubscriptionAsync(reference, customerId, ct),
            async () =>
            {
                var response = await Client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            CustomerId = customerId,
                            ProductHandle = plan.Handle,
                            PaymentCollectionMethod = CollectionMethod.Remittance,
                            Reference = reference
                        }
                    }
                }, CreateOptions, ct);
                return RequireSubscription(response, reference, customerId);
            },
            subscription => subscription.Id!.Value, ct);
        return new Enrollment(ToDetails(subscription), created);
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(OperationTimeout);
        var ct = deadline.Token;
        var customer = await ReadCustomerAsync(CustomerReference(userId), ct);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        var customerId = customer.Id!.Value;
        var rows = await Client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest
        {
            CustomerId = customerId
        }, cancellationToken: ct);

        return rows.Select(row => ToDetails(RequireSubscription(row, customerId: customerId))).ToArray();
    }

    private async Task<IReadOnlyList<SubscriptionPlan>> ReadPlansAsync(CancellationToken cancellationToken)
    {
        var products = Client.ProductFamilies;
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var results = await products.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + settings!.ProductFamilyHandle,
                IncludeArchived = false,
                Page = page,
                PerPage = PageSize
            }, cancellationToken: cancellationToken);

            foreach (var row in results)
            {
                var product = row.Product;
                if (product.ArchivedAt is null && product.RequireCreditCard is not true &&
                    !string.IsNullOrWhiteSpace(product.Handle) && !string.IsNullOrWhiteSpace(product.Name) &&
                    product.PriceInCents is long price && product.Interval is int interval && product.IntervalUnit is not null)
                {
                    plans.Add(new SubscriptionPlan(product.Handle, product.Name, product.Description,
                        price, interval, product.IntervalUnit.Value));
                }
            }

            if (results.Count < PageSize)
            {
                return plans;
            }
        }

        throw new BillingException(StatusCodes.Status502BadGateway, "The billing provider's plan catalog exceeded the page limit.");
    }

    private async Task<int> GetOrCreateCustomerAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new BillingException(StatusCodes.Status422UnprocessableEntity, "An email address is required to subscribe.");
        }

        var reference = CustomerReference(user.Id);
        var (customer, _) = await CreateOnceAsync(reference,
            () => ReadCustomerAsync(reference, cancellationToken),
            async () =>
            {
                var response = await Client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = "eShop",
                            LastName = "Shopper",
                            Email = user.Email,
                            Reference = reference
                        }
                    }
                }, CreateOptions, cancellationToken);
                return RequireCustomer(response, reference);
            },
            customer => customer.Id!.Value, cancellationToken);
        return customer.Id!.Value;
    }

    private async Task<Customer?> ReadCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await Client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest
            {
                Reference = reference
            }, cancellationToken: cancellationToken);
            return RequireCustomer(response, reference);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Subscription?> FindSubscriptionAsync(string reference, int customerId, CancellationToken cancellationToken)
    {
        try
        {
            var response = await Client.Subscriptions.FindSubscription(new FindSubscriptionRequest
            {
                Reference = reference
            }, cancellationToken: cancellationToken);
            return RequireSubscription(response, reference, customerId);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<(T Record, bool Created)> CreateOnceAsync<T>(string reference, Func<Task<T?>> read,
        Func<Task<T>> create, Func<T, int> getId, CancellationToken cancellationToken) where T : class
    {
        var claimId = Digest(settings!.SiteScope + ":" + reference);
        var existing = await read();
        if (existing is not null)
        {
            await claims.CompleteAsync(claimId, getId(existing), cancellationToken);
            return (existing, false);
        }

        var claim = await claims.TryAcquireAsync(claimId, cancellationToken);
        if (claim is null)
        {
            var found = await read() ?? throw Pending();
            await claims.CompleteAsync(claimId, getId(found), cancellationToken);
            return (found, false);
        }

        T record;
        try
        {
            record = await create();
        }
        catch (Exception ex) when (ex is SdkException or BillingException)
        {
            if (ex is AuthSchemeException or ApiException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden })
            {
                await claims.ReleaseAsync(claim, cancellationToken);
                throw;
            }

            T? recovered;
            try
            {
                recovered = await read();
            }
            catch (Exception lookupFailure) when (lookupFailure is SdkException or BillingException)
            {
                throw Pending(ex);
            }

            if (recovered is not null)
            {
                await claims.CompleteAsync(claimId, getId(recovered), cancellationToken);
                return (recovered, false);
            }

            if ((ex is ApiException<CreateCustomerError> customerError &&
                    customerError.Error.TryGetCustomerErrorResponseModel(out _))
                || (ex is ApiException<CreateSubscriptionError> subscriptionError &&
                    subscriptionError.Error.TryGetErrorListResponseModel(out _)))
            {
                await claims.ReleaseAsync(claim, cancellationToken);
                throw new BillingException(StatusCodes.Status422UnprocessableEntity,
                    "The billing provider declined the enrollment.", ex);
            }

            // The provider may still finish the write. Keep its claim for reconciliation on a later request.
            throw Pending(ex);
        }

        await claims.CompleteAsync(claimId, getId(record), cancellationToken);
        return (record, true);
    }

    private static Customer RequireCustomer(CustomerResponse response, string reference)
    {
        if (response.Customer is { Id: > 0 } customer && customer.Reference == reference)
        {
            return customer;
        }

        throw InvalidProviderResponse();
    }

    private static Subscription RequireSubscription(SubscriptionResponse response, string? reference = null, int? customerId = null)
    {
        if (response.Subscription is { Id: > 0 } subscription &&
            (reference is null || subscription.Reference == reference) &&
            (customerId is null || subscription.Customer?.Id == customerId))
        {
            return subscription;
        }

        throw InvalidProviderResponse();
    }

    private static SubscriptionDetails ToDetails(Subscription subscription) =>
        new(subscription.Id!.Value, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.ProductPriceInCents, subscription.Currency, subscription.State?.Value,
            subscription.NextAssessmentAt);

    private static BillingException InvalidProviderResponse() =>
        new(StatusCodes.Status502BadGateway, "The billing provider returned an unexpected record.");

    private static BillingException Pending(Exception? error = null) =>
        new(StatusCodes.Status409Conflict, "Enrollment is pending confirmation. Retry to check its status.", error);

    private static string CustomerReference(string userId) => "eshop-customer-" + Digest(userId);

    private static string Digest(string input) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
}
