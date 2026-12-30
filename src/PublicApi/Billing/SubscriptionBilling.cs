using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class SubscriptionBilling(
    CatalogContext database,
    MaxioSettings settings,
    ILogger<SubscriptionBilling> logger,
    MaxioAdvancedBillingClient? client = null)
{
    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 20;
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };
    private static readonly SemaphoreSlim[] ShopperLocks = Enumerable.Range(0, 128)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private MaxioAdvancedBillingClient Client => client
        ?? throw new SubscriptionBillingException(StatusCodes.Status503ServiceUnavailable, "Subscription billing is unavailable.");

    public Task<SubscriptionPlansResponse> ListPlansAsync(CancellationToken cancellationToken) =>
        WithBillingErrorsAsync("list plans", async token =>
        {
            var plansTask = ReadPlansAsync(token);
            var siteTask = Client.Sites.ReadSite(cancellationToken: token);
            await Task.WhenAll(plansTask, siteTask);

            var (plans, isTruncated) = await plansTask;
            return new SubscriptionPlansResponse(plans, (await siteTask).Site.Currency, isTruncated);
        }, cancellationToken);

    public Task<MySubscriptionsResponse> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken) =>
        WithBillingErrorsAsync("list subscriptions", async token =>
        {
            var customer = await FindCustomerAsync(CustomerReference(userId), token);
            if (customer is null)
            {
                return new MySubscriptionsResponse([]);
            }

            var subscriptions = await Client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = CustomerId(customer) },
                cancellationToken: token);
            return new MySubscriptionsResponse(subscriptions.Select(item => ToDetails(item.Subscription)).ToArray());
        }, cancellationToken);

    public Task<(SubscriptionDetails Subscription, bool Created)> SubscribeAsync(
        ApplicationUser shopper, string planHandle, CancellationToken cancellationToken) =>
        WithBillingErrorsAsync("subscribe", async token =>
        {
            var (plans, isTruncated) = await ReadPlansAsync(token);
            var plan = plans.FirstOrDefault(plan => string.Equals(plan.Handle, planHandle, StringComparison.Ordinal));
            if (plan is null)
            {
                throw isTruncated
                    ? new SubscriptionBillingException(StatusCodes.Status503ServiceUnavailable, "The plan catalog could not be fully checked.")
                    : new SubscriptionBillingException(StatusCodes.Status400BadRequest, "The selected subscription plan is unavailable.");
            }

            var site = (await Client.Sites.ReadSite(cancellationToken: token)).Site;
            var collectionMethod = site.RelationshipInvoicingEnabled == false
                ? CollectionMethod.Invoice
                : CollectionMethod.Remittance;
            var customerReference = CustomerReference(shopper.Id);
            var subscriptionReference = "eshop-plan-" + Digest(shopper.Id + "\n" + plan.Handle)[..32];
            var gate = ShopperLocks[(int)((uint)StringComparer.Ordinal.GetHashCode(customerReference) % ShopperLocks.Length)];
            await gate.WaitAsync(token);
            try
            {
                var (customer, _) = await EnsureCreatedAsync(customerReference, "customer",
                    ct => FindCustomerAsync(customerReference, ct),
                    ct => CreateCustomerAsync(shopper, customerReference, ct),
                    CustomerId, token);
                var customerId = CustomerId(customer);
                var (subscription, created) = await EnsureCreatedAsync(subscriptionReference, "subscription",
                    ct => FindSubscriptionAsync(customerId, subscriptionReference, ct),
                    ct => CreateSubscriptionAsync(customerId, plan.Handle, subscriptionReference, collectionMethod, ct),
                    SubscriptionId, token);
                return (ToDetails(subscription), created);
            }
            finally
            {
                gate.Release();
            }
        }, cancellationToken);

    private async Task<(IReadOnlyList<SubscriptionPlan> Plans, bool IsTruncated)> ReadPlansAsync(CancellationToken token)
    {
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var results = await Client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + settings.ProductFamilyHandle,
                IncludeArchived = false,
                Page = page,
                PerPage = PlansPerPage
            }, cancellationToken: token);

            foreach (var item in results)
            {
                var product = item.Product;
                if (product.ArchivedAt is not null || product.RequireCreditCard == true)
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name)
                    || product.PriceInCents is not long price || product.Interval is not int interval
                    || product.IntervalUnit is null)
                {
                    throw IncompleteResponse();
                }

                plans.Add(new SubscriptionPlan(product.Handle, product.Name, product.Description,
                    price, interval, product.IntervalUnit.Value));
            }

            if (results.Count < PlansPerPage)
            {
                return (plans, false);
            }
        }

        return (plans, true);
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken token)
    {
        try
        {
            var response = await Client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: token);
            return MatchCustomer(response.Customer, reference);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> CreateCustomerAsync(ApplicationUser shopper, string reference, CancellationToken token)
    {
        var response = await Client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = "eShop",
                    LastName = "Customer",
                    Email = shopper.Email!,
                    Reference = reference
                }
            }
        }, WriteOptions, token);
        return MatchCustomer(response.Customer, reference);
    }

    private async Task<Subscription?> FindSubscriptionAsync(int customerId, string reference, CancellationToken token)
    {
        try
        {
            var response = await Client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: token);
            return MatchSubscription(response.Subscription, customerId, reference);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Subscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference,
        CollectionMethod collectionMethod, CancellationToken token)
    {
        var response = await Client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    CustomerId = customerId,
                    ProductHandle = planHandle,
                    Reference = reference,
                    PaymentCollectionMethod = collectionMethod,
                    ReceivesInvoiceEmails = "false"
                }
            }
        }, WriteOptions, token);
        return MatchSubscription(response.Subscription, customerId, reference);
    }

    private async Task<(T Record, bool Created)> EnsureCreatedAsync<T>(string reference, string kind,
        Func<CancellationToken, Task<T?>> lookup, Func<CancellationToken, Task<T>> create,
        Func<T, int> providerId, CancellationToken token) where T : class
    {
        var key = Digest(settings.SiteIdentity + "\n" + reference);
        var existing = await lookup(token);
        if (existing is not null)
        {
            await RecordConfirmationAsync(key, providerId(existing), token);
            return (existing, false);
        }

        var claim = await TryClaimAsync(key, token);
        if (claim is null)
        {
            existing = await lookup(token);
            if (existing is null)
            {
                throw PendingConfirmation();
            }

            await RecordConfirmationAsync(key, providerId(existing), token);
            return (existing, false);
        }

        // Finish an issued billing write even if the HTTP caller disconnects.
        using var writeBudget = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        T record;
        var created = true;
        try
        {
            record = await create(writeBudget.Token);
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException or SubscriptionBillingException)
        {
            LogBillingFailure("create " + kind, ex, key);
            using var confirmationBudget = new CancellationTokenSource(TimeSpan.FromSeconds(9));
            try
            {
                existing = await lookup(confirmationBudget.Token);
            }
            catch (Exception confirmation) when (confirmation is SdkException or OperationCanceledException or SubscriptionBillingException)
            {
                LogBillingFailure("confirm " + kind, confirmation, key);
                throw PendingConfirmation();
            }

            if (existing is null)
            {
                if (ex is AuthSchemeException || ex is ApiException
                    {
                        StatusCode: HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                            or HttpStatusCode.NotFound or HttpStatusCode.UnsupportedMediaType
                            or HttpStatusCode.UnprocessableEntity or HttpStatusCode.TooManyRequests
                    })
                {
                    database.BillingWriteClaims.Remove(claim);
                    await database.SaveChangesAsync(CancellationToken.None);
                    if (ex is ApiException { StatusCode: HttpStatusCode.UnprocessableEntity } && kind == "subscription")
                    {
                        throw new SubscriptionBillingException(StatusCodes.Status422UnprocessableEntity,
                            "Maxio declined enrollment for this plan.");
                    }

                    throw ProviderFailure(ex);
                }

                throw PendingConfirmation();
            }

            record = existing;
            created = false;
        }

        claim.ProviderId = providerId(record);
        await database.SaveChangesAsync(CancellationToken.None);
        return (record, created);
    }

    private async Task<BillingWriteClaim?> TryClaimAsync(string key, CancellationToken token)
    {
        if (await database.BillingWriteClaims.FindAsync([key], token) is not null)
        {
            return null;
        }

        var claim = new BillingWriteClaim { Key = key, CreatedAt = DateTimeOffset.UtcNow };
        database.BillingWriteClaims.Add(claim);
        try
        {
            await database.SaveChangesAsync(token);
            return claim;
        }
        catch (DbUpdateException)
        {
            database.Entry(claim).State = EntityState.Detached;
            if (await database.BillingWriteClaims.AnyAsync(existing => existing.Key == key, token))
            {
                return null;
            }

            throw;
        }
    }

    private async Task RecordConfirmationAsync(string key, int providerId, CancellationToken token)
    {
        var claim = await database.BillingWriteClaims.FindAsync([key], token);
        if (claim is { ProviderId: null })
        {
            claim.ProviderId = providerId;
            await database.SaveChangesAsync(token);
        }
    }

    private async Task<T> WithBillingErrorsAsync<T>(string operation, Func<CancellationToken, Task<T>> execute,
        CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            return await execute(budget.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SubscriptionBillingException(StatusCodes.Status504GatewayTimeout, "Billing took too long to respond.");
        }
        catch (SdkException ex)
        {
            LogBillingFailure(operation, ex);
            throw ProviderFailure(ex);
        }
        catch (Exception ex) when (ex is DbUpdateException or DbException)
        {
            LogBillingFailure("access billing claim", ex);
            throw new SubscriptionBillingException(StatusCodes.Status503ServiceUnavailable, "Billing confirmation is unavailable.");
        }
    }

    private void LogBillingFailure(string operation, Exception error, string? claimKey = null) =>
        logger.LogWarning("Billing operation {Operation} failed with {ErrorType} and HTTP status {ProviderStatus} (trace {TraceId}, claim {ClaimKey}).",
            operation, error.GetType().Name, (error as ApiException)?.StatusCode, Activity.Current?.TraceId, claimKey);

    private static SubscriptionBillingException ProviderFailure(Exception error) => error switch
    {
        SdkTimeoutException =>
            new(StatusCodes.Status504GatewayTimeout, "Billing took too long to respond."),
        SdkConnectionException or ApiException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable } =>
            new(StatusCodes.Status503ServiceUnavailable, "Subscription billing is temporarily unavailable."),
        _ => new(StatusCodes.Status502BadGateway, "Maxio could not complete the billing request.")
    };

    private static SubscriptionBillingException PendingConfirmation() =>
        new(StatusCodes.Status503ServiceUnavailable, "Billing confirmation is pending. Check your subscriptions shortly.");

    private static SubscriptionBillingException IncompleteResponse() =>
        new(StatusCodes.Status502BadGateway, "Maxio returned an incomplete billing record.");

    private static Customer MatchCustomer(Customer customer, string reference) =>
        customer.Id is > 0 && customer.Reference == reference ? customer : throw IncompleteResponse();

    private static Subscription MatchSubscription(Subscription? subscription, int customerId, string reference) =>
        subscription is { Id: > 0, State: not null, Product: not null }
        && subscription.Customer?.Id == customerId && subscription.Reference == reference
            ? subscription : throw IncompleteResponse();

    private static int CustomerId(Customer customer) => customer.Id ?? throw IncompleteResponse();
    private static int SubscriptionId(Subscription subscription) => subscription.Id ?? throw IncompleteResponse();

    private static SubscriptionDetails ToDetails(Subscription? subscription)
    {
        if (subscription is not { Id: > 0, State: not null })
        {
            throw IncompleteResponse();
        }

        return new SubscriptionDetails(SubscriptionId(subscription), subscription.Product?.Handle, subscription.Product?.Name,
            subscription.ProductPriceInCents, subscription.Currency, subscription.State.Value, subscription.NextAssessmentAt,
            subscription.Product?.Interval, subscription.Product?.IntervalUnit?.Value);
    }

    private static string CustomerReference(string userId) => "eshop-user-" + Digest(userId)[..32];

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
