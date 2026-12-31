using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>A write that may or may not have taken effect at Maxio.</summary>
internal sealed class WriteOutcomeUnknownException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>
/// The only place that calls the Maxio SDK. Turns every SDK failure into a <see cref="BillingException"/>,
/// or into <see cref="WriteOutcomeUnknownException"/> for a write that may still have happened.
/// </summary>
internal sealed class MaxioGateway(
    MaxioAdvancedBillingClient client,
    IOptions<MaxioSettings> settings,
    ILogger<MaxioGateway> logger)
{
    public static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(15);

    private const int PageSize = 200;
    private const int MaxPages = 10;

    // The SDK would resend a POST on 408, 425, 429 and 503.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0, Timeout = WriteTimeout };

    /// <summary>The products of the configured family that are not archived.</summary>
    public async Task<(IReadOnlyList<Product> Products, bool IsTruncated)> ListProductsAsync(CancellationToken ct)
    {
        var products = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await ReadAsync("list products", () => client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = $"handle:{settings.Value.ProductFamilyHandle}",
                    Page = page,
                    PerPage = PageSize,
                    IncludeArchived = false
                }, cancellationToken: ct));

            products.AddRange(batch.Select(item => item.Product).Where(product => product.ArchivedAt == null));
            if (batch.Count < PageSize)
            {
                return (products, false);
            }
        }

        logger.LogWarning("The Maxio product family has more than {Limit} products; the plan list is cut short", MaxPages * PageSize);
        return (products, true);
    }

    public async Task<Site> ReadSiteAsync(CancellationToken ct) =>
        (await ReadAsync("read site", () => client.Sites.ReadSite(cancellationToken: ct))).Site;

    public Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct) =>
        ReadAsync("find customer", async () =>
        {
            try
            {
                var response = await client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
                return response.Customer;
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return (Customer?)null;
            }
        });

    public Task<Subscription?> FindSubscriptionAsync(string reference, CancellationToken ct) =>
        ReadAsync("find subscription", async () =>
        {
            try
            {
                var response = await client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
                return response.Subscription;
            }
            catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        });

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var response = await ReadAsync("list subscriptions", () => client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct));
        return response.Select(item => item.Subscription).OfType<Subscription>().ToList();
    }

    public Task<Customer> CreateCustomerAsync(CreateCustomer customer) =>
        WriteAsync("create customer", async () =>
        {
            try
            {
                var response = await client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest { Body = new CreateCustomerRequest { Customer = customer } },
                    SendOnce, CancellationToken.None);
                return response.Customer.Id == null ? null : response.Customer;
            }
            catch (ApiException<CreateCustomerError> ex)
                when (ex.Error.TryGetCustomerErrorResponseModel(out var body))
            {
                var errors = body.Errors?.Match(
                    onCustomerError: error => error.Customer,
                    onListOfString: list => string.Join("; ", list),
                    otherwise: _ => null);
                throw Refused("create customer", errors, "The billing provider did not accept the account details.", ex);
            }
        });

    public Task<Subscription> CreateSubscriptionAsync(CreateSubscription subscription) =>
        WriteAsync("create subscription", async () =>
        {
            try
            {
                var response = await client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest { Body = new CreateSubscriptionRequest { Subscription = subscription } },
                    SendOnce, CancellationToken.None);
                return response.Subscription?.Id == null ? null : response.Subscription;
            }
            catch (ApiException<CreateSubscriptionError> ex)
                when (ex.Error.TryGetErrorListResponseModel(out var body))
            {
                throw Refused("create subscription", string.Join("; ", body.Errors),
                    "The billing provider did not accept the subscription.", ex);
            }
        });

    private BillingException Refused(string operation, string? errors, string message, ApiException ex)
    {
        logger.LogWarning("Maxio refused to {Operation} with status {StatusCode}: {Errors}", operation, (int)ex.StatusCode, errors);
        return new BillingException(BillingError.Rejected, message, ex);
    }

    private async Task<T> ReadAsync<T>(string operation, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException ex)
        {
            throw Translate(operation, ex);
        }
        catch (SdkConnectionException ex)
        {
            throw Unreachable(operation, ex);
        }
        catch (AuthSchemeException ex)
        {
            throw NotAuthorized(operation, ex);
        }
    }

    /// <param name="operation">Names the call in the logs.</param>
    /// <param name="call">Returns null when a successful response lacks the created object.</param>
    private async Task<T> WriteAsync<T>(string operation, Func<Task<T?>> call) where T : class
    {
        try
        {
            return await call() ?? throw new WriteOutcomeUnknownException($"The response to '{operation}' was incomplete.");
        }
        catch (ApiException ex) when (ex.StatusCode is HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError or < HttpStatusCode.BadRequest)
        {
            throw new WriteOutcomeUnknownException($"'{operation}' was answered with {(int)ex.StatusCode} and no usable result.", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new WriteOutcomeUnknownException($"'{operation}' received no response.", ex);
        }
        catch (ApiException ex) when (ex.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests))
        {
            // Any other 4xx, including a 422 whose body could not be read.
            throw Refused(operation, "no readable details", "The billing provider did not accept the request.", ex);
        }
        catch (ApiException ex)
        {
            throw Translate(operation, ex);
        }
        catch (AuthSchemeException ex)
        {
            throw NotAuthorized(operation, ex);
        }
    }

    private BillingException Translate(string operation, ApiException ex)
    {
        switch (ex.StatusCode)
        {
            case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                return NotAuthorized(operation, ex);
            case HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError:
                return Unreachable(operation, ex);
            default:
                // A 404 on a product list means that the configured family does not exist on this site.
                logger.LogError(ex, "Maxio answered '{Operation}' with unexpected status {StatusCode} or an unreadable body; check the Maxio configuration",
                    operation, (int)ex.StatusCode);
                return new BillingException(BillingError.ProviderFailure, "The billing provider returned an unexpected response.", ex);
        }
    }

    private BillingException Unreachable(string operation, Exception ex)
    {
        logger.LogWarning(ex, "Maxio was unavailable for '{Operation}'", operation);
        return new BillingException(BillingError.Unavailable, "Billing is temporarily unavailable. Please try again later.", ex);
    }

    private BillingException NotAuthorized(string operation, Exception ex)
    {
        logger.LogError(ex, "Maxio did not accept our credentials for '{Operation}'; check Maxio:ApiKey", operation);
        return new BillingException(BillingError.ProviderFailure, "Billing is currently not available.", ex);
    }
}
