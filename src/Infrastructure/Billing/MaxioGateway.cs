using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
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
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// The only place that talks to Maxio. Speaks this application's types and turns every SDK failure into a
/// <see cref="BillingProviderException"/> with a caller-safe message.
/// </summary>
internal sealed class MaxioGateway(
    MaxioAdvancedBillingClient client,
    IOptions<MaxioSettings> settings,
    IMemoryCache cache,
    ILogger<MaxioGateway> logger)
{
    private const int PlansPerPage = 200;
    internal const int MaxPlanPages = 50;
    private const string SiteCacheKey = "maxio:site";

    /// <summary>Writes are sent once: the SDK would otherwise resend a POST on 408, 425, 429 and 503.</summary>
    private static readonly RequestOptions _sendOnce = new() { MaxRetries = 0 };

    private static readonly RequestOptions _bestEffort = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(3) };

    /// <summary>
    /// States that never bill again. Anything else, including a state this SDK does not know,
    /// counts as live so that a shopper is never charged twice for a plan.
    /// </summary>
    private static readonly HashSet<string> _endedStates =
    [
        SubscriptionState.Canceled.Value,
        SubscriptionState.Expired.Value,
        SubscriptionState.FailedToCreate.Value,
        SubscriptionState.TrialEnded.Value
    ];

    public async Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken)
    {
        var currencyTask = ReadCurrencyAsync(cancellationToken);
        var (products, isTruncated) = await ListProductsAsync(cancellationToken);
        var currency = await currencyTask;

        var plans = products
            .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle) && p.PriceInCents is not null)
            .Select(p => new SubscriptionPlan(
                p.Handle!,
                p.Name ?? p.Handle!,
                p.Description,
                p.PriceInCents!.Value,
                currency,
                p.Interval,
                p.IntervalUnit?.Value,
                p.RequireCreditCard ?? false))
            .ToList();

        return new SubscriptionPlanList(plans, isTruncated);
    }

    private Task<(List<Product> Products, bool IsTruncated)> ListProductsAsync(CancellationToken cancellationToken) =>
        ReadAsync("list products", async () =>
        {
            var products = new List<Product>();

            for (var page = 1; page <= MaxPlanPages; page++)
            {
                IReadOnlyList<ProductResponse> batch;
                try
                {
                    batch = await client.ProductFamilies.ListProductsForProductFamily(
                        new ListProductsForProductFamilyRequest
                        {
                            ProductFamilyId = $"handle:{settings.Value.ProductFamilyHandle}",
                            Page = page,
                            PerPage = PlansPerPage,
                            IncludeArchived = false
                        },
                        cancellationToken: cancellationToken);
                }
                catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    logger.LogError("Maxio has no product family with the handle configured in Maxio:ProductFamilyHandle");
                    throw new BillingProviderException(BillingFailure.Misconfigured, "Subscription plans are not available.", ex);
                }

                products.AddRange(batch.Select(p => p.Product));

                if (batch.Count < PlansPerPage)
                {
                    return (products, false);
                }
            }

            logger.LogWarning("Stopped reading Maxio products after {Pages} pages; the plan list is partial", MaxPlanPages);
            return (products, true);
        });

    public Task<int?> FindCustomerAsync(string reference, CancellationToken cancellationToken) =>
        ReadAsync("look up customer", async () =>
        {
            try
            {
                var response = await client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: cancellationToken);

                return response.Customer.Id
                    ?? throw new BillingProviderException(BillingFailure.Unavailable, "The billing system returned an incomplete customer.");
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return (int?)null;
            }
        });

    public Task<int> CreateCustomerAsync(string reference, string email, CancellationToken cancellationToken) =>
        WriteAsync("create customer", async () =>
        {
            // The shop knows its users by email only, while Maxio requires both names.
            var localPart = email.Split('@')[0].Trim();

            try
            {
                var response = await client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = localPart.Length > 0 ? localPart : "eShop",
                                LastName = "eShopOnWeb Customer",
                                Email = email,
                                Reference = reference
                            }
                        }
                    },
                    _sendOnce,
                    cancellationToken);

                return response.Customer.Id ?? throw UnreadableWrite("create customer");
            }
            catch (ApiException<CreateCustomerError> ex) when (ex.Error.TryGetCustomerErrorResponseModel(out var body))
            {
                throw Rejected("create customer", ex, ReadMessages(body));
            }
        });

    public Task<List<CustomerSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken) =>
        ReadAsync("list customer subscriptions", async () =>
        {
            var response = await client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: cancellationToken);

            return response
                .Where(r => r.Subscription is not null)
                .Select(r => Map(r.Subscription!)
                    ?? throw new BillingProviderException(BillingFailure.Unavailable, "The billing system returned an incomplete subscription."))
                .ToList();
        });

    public Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken) =>
        ReadAsync("look up subscription", async () =>
        {
            try
            {
                var response = await client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = reference }, cancellationToken: cancellationToken);

                // Found but unreadable is not the same as absent: absence would allow another create.
                return Map(response.Subscription)
                    ?? throw new BillingProviderException(BillingFailure.Unavailable, "The billing system returned an incomplete subscription.");
            }
            catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return (CustomerSubscription?)null;
            }
        });

    public async Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, SubscriptionPlan plan, string reference, CancellationToken cancellationToken)
    {
        // Before the write, so that a failure here is known to have created nothing.
        var collectionMethod = await ChooseCollectionMethodAsync(plan, cancellationToken);

        return await WriteAsync("create subscription", async () =>
        {
            try
            {
                var response = await client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                Reference = reference,
                                PaymentCollectionMethod = collectionMethod
                            }
                        }
                    },
                    _sendOnce,
                    cancellationToken);

                return Map(response.Subscription) ?? throw UnreadableWrite("create subscription");
            }
            catch (ApiException<CreateSubscriptionError> ex) when (ex.Error.TryGetErrorListResponseModel(out var body))
            {
                throw Rejected("create subscription", ex, body.Errors);
            }
        });
    }

    /// <summary>Products carry no currency, so it comes from the site. Nice to have: a failure must not hide the plans.</summary>
    private async Task<string?> ReadCurrencyAsync(CancellationToken cancellationToken)
    {
        try
        {
            return (await ReadSiteAsync(_bestEffort, cancellationToken)).Currency;
        }
        catch (BillingProviderException)
        {
            // Logged by the guard.
            return null;
        }
    }

    private async Task<Site> ReadSiteAsync(RequestOptions? options, CancellationToken cancellationToken)
    {
        if (cache.TryGetValue(SiteCacheKey, out Site? cached))
        {
            return cached!;
        }

        var site = await ReadAsync("read site", async () => (await client.Sites.ReadSite(options, cancellationToken)).Site);
        return cache.Set(SiteCacheKey, site, TimeSpan.FromHours(1));
    }

    /// <summary>
    /// How a new subscription is paid. This shop captures no cards, and Maxio's default, automatic collection, refuses
    /// a paid plan when there is no card to charge. So a plan that needs no payment method is billed by invoice, under
    /// the name the site's invoicing architecture has for it. A plan that does need one keeps the default, and
    /// Maxio's refusal reaches the shopper.
    /// </summary>
    private async Task<CollectionMethod?> ChooseCollectionMethodAsync(SubscriptionPlan plan, CancellationToken cancellationToken)
    {
        if (plan.RequiresPaymentMethod)
        {
            return null;
        }

        var site = await ReadSiteAsync(options: null, cancellationToken);
        return site.RelationshipInvoicingEnabled is false ? CollectionMethod.Invoice : CollectionMethod.Remittance;
    }

    private static CustomerSubscription? Map(Subscription? subscription)
    {
        if (subscription?.Id is not int id)
        {
            return null;
        }

        var state = subscription.State?.Value ?? "unknown";
        var isEnded = _endedStates.Contains(state);
        var cancelsAtPeriodEnd = subscription.CancelAtEndOfPeriod ?? false;
        var product = subscription.Product;

        return new CustomerSubscription(
            id,
            subscription.Reference,
            product?.Handle,
            product?.Name,
            subscription.ProductPriceInCents ?? product?.PriceInCents,
            subscription.Currency,
            product?.Interval,
            product?.IntervalUnit?.Value,
            state,
            isEnded,
            isEnded || cancelsAtPeriodEnd ? null : subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            subscription.CurrentPeriodEndsAt,
            cancelsAtPeriodEnd,
            subscription.CreatedAt);
    }

    private static List<string> ReadMessages(CustomerErrorResponseModel body)
    {
        var messages = new List<string>();

        body.Errors?.Match(
            onCustomerError: error =>
            {
                if (!string.IsNullOrEmpty(error.Customer))
                {
                    messages.Add(error.Customer);
                }

                // Field errors other than "customer" are not modelled by the SDK: {"email": ["..."]}
                foreach (var (field, value) in error.AdditionalProperties)
                {
                    if (value.ValueKind == JsonValueKind.Array)
                    {
                        messages.AddRange(value.EnumerateArray()
                            .Where(v => v.ValueKind == JsonValueKind.String)
                            .Select(v => $"{field}: {v.GetString()}"));
                    }
                    else if (value.ValueKind == JsonValueKind.String)
                    {
                        messages.Add($"{field}: {value.GetString()}");
                    }
                }
            },
            onListOfString: errors => messages.AddRange(errors),
            otherwise: _ => { });

        return messages;
    }

    private Task<T> ReadAsync<T>(string operation, Func<Task<T>> call) => GuardAsync(operation, isWrite: false, call);

    private Task<T> WriteAsync<T>(string operation, Func<Task<T>> call) => GuardAsync(operation, isWrite: true, call);

    /// <summary>
    /// The one mapping from SDK failure to application failure. A write that may have reached Maxio is
    /// <see cref="BillingFailure.OutcomeUnknown"/>, which the caller must settle rather than report as failed.
    /// </summary>
    private async Task<T> GuardAsync<T>(string operation, bool isWrite, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException ex)
        {
            throw FromStatus(operation, isWrite, ex);
        }
        catch (SdkConnectionException ex)
        {
            var isTimeout = ex is SdkTimeoutException;
            logger.LogWarning("Maxio call failed: {Operation} got no response ({Failure})", operation, ex.GetType().Name);

            if (isWrite && !NeverLeft(ex))
            {
                throw new BillingProviderException(BillingFailure.OutcomeUnknown, "The billing system did not confirm the request.", ex);
            }

            throw isTimeout
                ? new BillingProviderException(BillingFailure.TimedOut, "The billing system did not respond in time.", ex)
                : new BillingProviderException(BillingFailure.Unavailable, "The billing system is currently unavailable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            logger.LogError("Maxio call failed: {Operation} has no usable credential", operation);
            throw new BillingProviderException(BillingFailure.Misconfigured, "The billing system is currently unavailable.", ex);
        }
        catch (OperationCanceledException ex)
        {
            // Our own deadline: the SDK passes it through unwrapped.
            logger.LogWarning("Maxio call failed: {Operation} exceeded the time budget", operation);
            throw isWrite
                ? new BillingProviderException(BillingFailure.OutcomeUnknown, "The billing system did not confirm the request.", ex)
                : new BillingProviderException(BillingFailure.TimedOut, "The billing system did not respond in time.", ex);
        }
    }

    private BillingProviderException FromStatus(string operation, bool isWrite, ApiException ex)
    {
        var status = (int)ex.StatusCode;

        if (status is 401 or 403)
        {
            logger.LogError("Maxio call failed: {Operation} was denied with status {Status}; check Maxio:ApiKey", operation, status);
            return new BillingProviderException(BillingFailure.Misconfigured, "The billing system is currently unavailable.", ex);
        }

        logger.LogWarning("Maxio call failed: {Operation} returned status {Status} ({Failure})", operation, status, ex.GetType().Name);

        return status switch
        {
            429 => new BillingProviderException(BillingFailure.Unavailable, "The billing system is busy. Try again shortly.", ex),
            >= 400 and < 500 and not 408 => isWrite
                ? new BillingProviderException(BillingFailure.Rejected, "The billing system rejected the request.", ex)
                : new BillingProviderException(BillingFailure.Misconfigured, "The billing system is currently unavailable.", ex),
            _ => isWrite
                ? new BillingProviderException(BillingFailure.OutcomeUnknown, "The billing system did not confirm the request.", ex)
                : new BillingProviderException(BillingFailure.Unavailable, "The billing system is currently unavailable.", ex)
        };
    }

    private BillingProviderException Rejected(string operation, ApiException ex, IReadOnlyCollection<string> messages)
    {
        logger.LogWarning("Maxio call failed: {Operation} was rejected with status {Status}", operation, (int)ex.StatusCode);

        return new BillingProviderException(
            BillingFailure.Rejected,
            messages.Count > 0 ? string.Join(" ", messages) : "The billing system rejected the request.",
            ex);
    }

    private BillingProviderException UnreadableWrite(string operation)
    {
        logger.LogWarning("Maxio call failed: {Operation} succeeded without returning the record", operation);
        return new BillingProviderException(BillingFailure.OutcomeUnknown, "The billing system did not confirm the request.");
    }

    /// <summary>True when no connection was made, so the request certainly did not reach Maxio.</summary>
    private static bool NeverLeft(SdkConnectionException ex) => ex.InnerException is HttpRequestException
    {
        HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError
    };
}
