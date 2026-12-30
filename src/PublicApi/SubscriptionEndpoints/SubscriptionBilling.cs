using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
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
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionBilling(
    MaxioAdvancedBillingClient client,
    MaxioSettings settings,
    BillingWriteClaims claims,
    UserManager<ApplicationUser> users,
    ILogger<SubscriptionBilling> logger)
{
    private const int PageSize = 200;
    private const int MaxPlanPages = 10;
    private static readonly RequestOptions NoWriteRetries = new() { MaxRetries = 0 };

    internal async Task<IResult> ListPlansAsync(CancellationToken cancellationToken)
    {
        var plans = await ReadPlansAsync(cancellationToken);
        return Results.Ok(plans);
    }

    internal async Task<IResult> SubscribeAsync(ClaimsPrincipal principal, SubscribeRequest request, CancellationToken cancellationToken)
    {
        var user = await FindUserAsync(principal);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.BadRequest(new { error = "A planHandle is required." });
        }

        var plans = await ReadPlansAsync(cancellationToken);
        if (!plans.Plans.Any(plan => plan.Handle == request.PlanHandle))
        {
            return plans.HasMore
                ? Results.Problem("The available plans could not all be checked.", statusCode: StatusCodes.Status503ServiceUnavailable)
                : Results.NotFound(new { error = "That subscription plan is unavailable." });
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Results.Problem("Add an email address to your account before subscribing.", statusCode: StatusCodes.Status422UnprocessableEntity);
        }

        var customer = await EnsureCustomerAsync(user, cancellationToken);
        var customerId = customer.Id!.Value;
        var reference = $"eshop-s-{Digest($"{user.Id}\n{request.PlanHandle}")[..32]}";
        var (subscription, created) = await ResolveOrCreateAsync(reference,
            token => FindSubscriptionAsync(reference, customerId, token),
            token => CreateSubscriptionAsync(reference, customerId, request.PlanHandle, token),
            result => result.Id!.Value,
            cancellationToken);

        var details = ToDetails(subscription);
        return created ? Results.Json(details, statusCode: StatusCodes.Status201Created) : Results.Ok(details);
    }

    internal async Task<IResult> ListSubscriptionsAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        var user = await FindUserAsync(principal);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var customer = await FindCustomerAsync(CustomerReference(user.Id), cancellationToken);
        if (customer is null)
        {
            return Results.Ok(new MySubscriptionsResponse([]));
        }

        var response = await client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest
        {
            CustomerId = customer.Id!.Value
        }, cancellationToken: cancellationToken);
        return Results.Ok(new MySubscriptionsResponse(response.Select(item => ToDetails(item.Subscription)).ToArray()));
    }

    internal async Task<IResult> RunAsync(HttpContext context, Func<CancellationToken, Task<IResult>> operation, bool writes = false)
    {
        if (!settings.IsConfigured)
        {
            return Results.Problem("Subscription billing is unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        // Finish reconciling submitted writes even if the shopper closes the connection.
        if (context.RequestAborted.IsCancellationRequested)
        {
            return Results.Empty;
        }
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(writes ? CancellationToken.None : context.RequestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            return await operation(budget.Token);
        }
        catch (BillingPendingException)
        {
            context.Response.Headers.RetryAfter = "2";
            return Results.Json(new SubscriptionPendingResponse("pending"), statusCode: StatusCodes.Status202Accepted);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !context.RequestAborted.IsCancellationRequested)
        {
            return Results.Problem("Subscription billing timed out.", statusCode: StatusCodes.Status504GatewayTimeout);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return Results.Empty;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            logger.LogWarning("Maxio rejected the billing request with HTTP 422");
            return Results.Problem("The billing provider could not accept the enrollment.", statusCode: StatusCodes.Status422UnprocessableEntity);
        }
        catch (Exception ex) when (ex is SdkException or BillingResponseException or DbUpdateException or SqlException)
        {
            logger.LogWarning("Billing request failed with {ErrorType} and provider status {ProviderStatus}",
                ex.GetType().Name, (ex as ApiException)?.StatusCode);
            var status = ex switch
            {
                SdkTimeoutException => StatusCodes.Status504GatewayTimeout,
                SdkConnectionException or DbUpdateException or SqlException => StatusCodes.Status503ServiceUnavailable,
                ApiException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable } => StatusCodes.Status503ServiceUnavailable,
                _ => StatusCodes.Status502BadGateway
            };
            return Results.Problem("The billing request could not be completed.", statusCode: status);
        }
    }

    private async Task<SubscriptionPlansResponse> ReadPlansAsync(CancellationToken cancellationToken)
    {
        var plans = new Dictionary<string, SubscriptionPlan>(StringComparer.Ordinal);
        for (var page = 1; page <= MaxPlanPages + 1; page++)
        {
            var products = await client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = $"handle:{settings.ProductFamilyHandle}",
                IncludeArchived = false,
                Page = page,
                PerPage = PageSize
            }, cancellationToken: cancellationToken);

            if (page > MaxPlanPages)
            {
                return new SubscriptionPlansResponse(plans.Values.ToArray(), products.Count > 0);
            }

            foreach (var response in products)
            {
                if (response.Product is { ArchivedAt: null, RequireCreditCard: not true } product &&
                    !string.IsNullOrWhiteSpace(product.Handle))
                {
                    if (product.PriceInCents is not long price || product.Interval is not int interval ||
                        product.IntervalUnit is null || interval <= 0 || price < 0)
                    {
                        throw new BillingResponseException();
                    }

                    plans.TryAdd(product.Handle, new SubscriptionPlan(product.Handle, product.Name ?? product.Handle,
                        product.Description, price, interval, product.IntervalUnit.Value.ToString()));
                }
            }

            if (products.Count == 0)
            {
                break;
            }
        }

        return new SubscriptionPlansResponse(plans.Values.ToArray(), false);
    }

    private async Task<Customer> EnsureCustomerAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(user.Id);
        var (customer, _) = await ResolveOrCreateAsync(reference,
            token => FindCustomerAsync(reference, token),
            token => CreateCustomerAsync(reference, user, token),
            result => result.Id!.Value,
            cancellationToken);
        return customer;
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest
            {
                Reference = reference
            }, cancellationToken: cancellationToken);
            return VerifyCustomer(response.Customer, reference);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> CreateCustomerAsync(string reference, ApplicationUser user, CancellationToken cancellationToken)
    {
        // The eShop identity has no first or last name fields. Maxio requires both.
        var response = await client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = "eShop",
                    LastName = "Shopper",
                    Email = user.Email!,
                    Reference = reference
                }
            }
        }, NoWriteRetries, cancellationToken);
        return VerifyCustomer(response.Customer, reference);
    }

    private async Task<Subscription?> FindSubscriptionAsync(string reference, int customerId, CancellationToken cancellationToken)
    {
        try
        {
            var response = await client.Subscriptions.FindSubscription(new FindSubscriptionRequest
            {
                Reference = reference
            }, cancellationToken: cancellationToken);
            return VerifySubscription(response.Subscription, reference, customerId);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Subscription> CreateSubscriptionAsync(string reference, int customerId, string planHandle, CancellationToken cancellationToken)
    {
        var response = await client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = planHandle,
                    CustomerId = customerId,
                    Reference = reference,
                    PaymentCollectionMethod = CollectionMethod.Remittance
                }
            }
        }, NoWriteRetries, cancellationToken);
        return VerifySubscription(response.Subscription, reference, customerId);
    }

    private async Task<(T Result, bool Created)> ResolveOrCreateAsync<T>(string reference,
        Func<CancellationToken, Task<T?>> lookup, Func<CancellationToken, Task<T>> create,
        Func<T, int> providerId, CancellationToken cancellationToken) where T : class
    {
        var key = Digest($"{settings.Subdomain.ToLowerInvariant()}\n{reference}");
        var existing = await lookup(cancellationToken);
        if (existing is not null)
        {
            await claims.RecordRecoveryAsync(key, providerId(existing), cancellationToken);
            return (existing, false);
        }

        var claim = await claims.TryClaimAsync(key, reference, cancellationToken);
        if (claim is null)
        {
            existing = await lookup(cancellationToken);
            if (existing is null)
            {
                throw new BillingPendingException();
            }

            await claims.RecordRecoveryAsync(key, providerId(existing), cancellationToken);
            return (existing, false);
        }

        T result;
        try
        {
            result = await create(cancellationToken);
        }
        catch (Exception ex) when (ex is SdkException or BillingResponseException or OperationCanceledException)
        {
            logger.LogWarning("Reconciling a Maxio {Resource} create after {ErrorType} with provider status {ProviderStatus}",
                typeof(T).Name, ex.GetType().Name, (ex as ApiException)?.StatusCode);

            existing = await ReconcileAsync(lookup, cancellationToken);
            if (existing is not null)
            {
                await claims.CompleteAsync(claim, providerId(existing), cancellationToken);
                return (existing, false);
            }

            if (ex is ApiException
                {
                    StatusCode: HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or
                        HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.UnprocessableEntity
                })
            {
                await claims.ReleaseAsync(claim, cancellationToken);
                throw;
            }

            throw new BillingPendingException();
        }

        await claims.CompleteAsync(claim, providerId(result), cancellationToken);
        return (result, true);
    }

    private async Task<T?> ReconcileAsync<T>(Func<CancellationToken, Task<T?>> lookup, CancellationToken cancellationToken)
    {
        try
        {
            return await lookup(cancellationToken);
        }
        catch (Exception ex) when (ex is SdkException or BillingResponseException or OperationCanceledException)
        {
            logger.LogWarning("Maxio billing outcome remains unresolved after {ErrorType}", ex.GetType().Name);
            throw new BillingPendingException();
        }
    }

    private static Customer VerifyCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer : throw new BillingResponseException();

    private static Subscription VerifySubscription(Subscription? subscription, string reference, int customerId) =>
        subscription is { Id: > 0 } && subscription.Reference == reference && subscription.Customer?.Id == customerId
            ? subscription : throw new BillingResponseException();

    private static SubscriptionDetails ToDetails(Subscription? subscription)
    {
        if (subscription?.Id is not > 0)
        {
            throw new BillingResponseException();
        }

        return new SubscriptionDetails(subscription.Id.Value, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents, subscription.Currency,
            subscription.State?.ToString(), subscription.NextAssessmentAt);
    }

    private async Task<ApplicationUser?> FindUserAsync(ClaimsPrincipal principal)
    {
        if (principal.HasClaim(claim => claim.Type == ClaimTypes.NameIdentifier))
        {
            return await users.GetUserAsync(principal);
        }

        // Earlier eShop JWTs have only the user's login name.
        return principal.Identity?.Name is { } name ? await users.FindByNameAsync(name) : null;
    }

    private static string CustomerReference(string userId) => $"eshop-c-{Digest(userId)[..32]}";

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private sealed class BillingPendingException : Exception;
    private sealed class BillingResponseException : Exception;
}
