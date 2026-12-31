using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>The only class that talks to Maxio Advanced Billing. No SDK type or exception leaves it.</summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 10;
    private const string SiteCacheKey = "maxio-site";
    private static readonly TimeSpan SiteCacheDuration = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan SiteReadBudget = TimeSpan.FromSeconds(15);

    // A repeated create could bill twice, and the SDK would re-send even a POST on some statuses.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;
    private readonly string _productFamilyHandle;

    public MaxioBillingGateway(MaxioAdvancedBillingClient client,
        IMemoryCache cache,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _cache = cache;
        _logger = logger;
        _productFamilyHandle = settings.Value.ProductFamilyHandle!;
    }

    public async Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = new List<Product>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            var batch = await ReadAsync("ListProductsForProductFamily", ct => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = $"handle:{_productFamilyHandle}",
                    Page = page,
                    PerPage = PlansPerPage,
                    IncludeArchived = false
                }, cancellationToken: ct), cancellationToken);

            products.AddRange(batch.Select(p => p.Product));
            if (batch.Count < PlansPerPage)
            {
                break;
            }

            if (page == MaxPlanPages)
            {
                truncated = true;
                break;
            }
        }

        string? currency = null;
        try
        {
            currency = (await GetSiteAsync(cancellationToken)).Currency;
        }
        catch (BillingException)
        {
            // Already logged. The plans are still worth showing without their currency.
        }

        var plans = products
            .Where(p => p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Handle))
            .Where(p => p.PriceInCents is not null && p.Interval is not null && p.IntervalUnit is not null)
            .Select(p => new SubscriptionPlan(
                p.Handle!,
                p.Name ?? p.Handle!,
                p.Description,
                p.PriceInCents!.Value,
                currency,
                p.Interval!.Value,
                p.IntervalUnit!.Value,
                p.RequireCreditCard == true))
            .ToList();

        return new SubscriptionPlanList(plans, truncated);
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await ReadAsync("ReadCustomerByReference", async ct =>
        {
            try
            {
                return await _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        }, cancellationToken);

        return response is null ? null : MapCustomer(response, reference) ?? throw Unusable("ReadCustomerByReference");
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer)
    {
        var response = await WriteAsync("CreateCustomer", async () =>
        {
            try
            {
                return await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = customer.FirstName,
                            LastName = customer.LastName,
                            Email = customer.Email,
                            Reference = customer.Reference
                        }
                    }
                }, SendOnce);
            }
            catch (ApiException<CreateCustomerError> ex)
                when (ex.Error.TryGetCustomerErrorResponseModel(out _))
            {
                ex.Error.TryGetCustomerErrorResponseModel(out var error);
                throw Rejected("CreateCustomer", Messages(error), ex);
            }
        });

        return MapCustomer(response, customer.Reference) ?? throw UnknownOutcome("CreateCustomer");
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        var response = await ReadAsync("ListCustomerSubscriptions", ct => _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct), cancellationToken);

        // Skipping an unreadable entry could hide a subscription and lead to a second one.
        return response
            .Select(r => MapSubscription(r) ?? throw Unusable("ListCustomerSubscriptions"))
            .ToList();
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await ReadAsync("FindSubscription", async ct =>
        {
            try
            {
                return await _client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
            }
            catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
            {
                return null;
            }
        }, cancellationToken);

        return response is null ? null : MapSubscription(response) ?? throw Unusable("FindSubscription");
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference)
    {
        // Read before the write, so that failing here means nothing was sent.
        using var siteBudget = new CancellationTokenSource(SiteReadBudget);
        Site site;
        try
        {
            site = await GetSiteAsync(siteBudget.Token);
        }
        catch (OperationCanceledException ex)
        {
            throw Unavailable(ex);
        }

        var response = await WriteAsync("CreateSubscription", async () =>
        {
            try
            {
                return await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            CustomerId = customerId,
                            ProductHandle = planHandle,
                            Reference = reference,
                            // No payment method is collected, so there is nothing to charge automatically. Which
                            // method stands for "send an invoice" depends on the site's invoicing architecture.
                            PaymentCollectionMethod = site.RelationshipInvoicingEnabled == false
                                ? CollectionMethod.Invoice
                                : CollectionMethod.Remittance
                        }
                    }
                }, SendOnce);
            }
            catch (ApiException<CreateSubscriptionError> ex)
                when (ex.Error.TryGetErrorListResponseModel(out _))
            {
                ex.Error.TryGetErrorListResponseModel(out var error);
                throw Rejected("CreateSubscription", error!.Errors, ex);
            }
        });

        return MapSubscription(response) ?? throw UnknownOutcome("CreateSubscription");
    }

    private async Task<Site> GetSiteAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(SiteCacheKey, out Site? cached) && cached is not null)
        {
            return cached;
        }

        var response = await ReadAsync("ReadSite", ct => _client.Sites.ReadSite(cancellationToken: ct), cancellationToken);
        return _cache.Set(SiteCacheKey, response.Site, SiteCacheDuration);
    }

    /// <summary>Runs a read, translating every SDK failure. The caller's own cancellation passes through.</summary>
    private async Task<T> ReadAsync<T>(string operation, Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken)
    {
        try
        {
            return await call(cancellationToken);
        }
        catch (SdkException ex)
        {
            LogFailure(operation, ex);
            throw ex switch
            {
                ApiException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError } => Unavailable(ex),
                SdkConnectionException => Unavailable(ex),
                // Our credentials or configuration, or an answer we cannot read: nothing the caller can correct.
                _ => Unusable(operation, ex)
            };
        }
    }

    /// <summary>
    /// Runs a create. Only an answer that rules out that Maxio applied it counts as a failure; everything else
    /// is reported as an unknown outcome for the caller to settle.
    /// </summary>
    private async Task<T> WriteAsync<T>(string operation, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (SdkException ex)
        {
            LogFailure(operation, ex);
            throw ex switch
            {
                AuthSchemeException => Unusable(operation, ex),
                ApiException { StatusCode: HttpStatusCode.TooManyRequests } => Unavailable(ex),
                ApiException { StatusCode: HttpStatusCode.UnprocessableEntity } => Rejected(operation, [], ex),
                ApiException
                {
                    StatusCode: >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError and not HttpStatusCode.RequestTimeout
                } => Unusable(operation, ex),
                _ => UnknownOutcome(operation, ex)
            };
        }
    }

    private void LogFailure(string operation, SdkException exception) =>
        _logger.LogWarning(exception, "Maxio {Operation} failed with {FailureKind}, status {StatusCode}.",
            operation, exception.GetType().Name, (int?)(exception as ApiException)?.StatusCode);

    private BillingException Rejected(string operation, IReadOnlyList<string> messages, Exception exception)
    {
        _logger.LogWarning("Maxio {Operation} was rejected: {Messages}", operation, string.Join("; ", messages));
        return new BillingException(BillingErrorKind.Rejected,
            messages.Count == 0
                ? "The billing provider rejected the request."
                : $"The billing provider rejected the request: {string.Join("; ", messages)}",
            exception);
    }

    private BillingException Unusable(string operation, Exception? exception = null)
    {
        if (exception is null)
        {
            _logger.LogWarning("Maxio {Operation} returned an incomplete response.", operation);
        }

        return new BillingException(BillingErrorKind.ProviderError, "The billing provider could not process the request.", exception);
    }

    private static BillingException Unavailable(Exception exception) =>
        new(BillingErrorKind.Unavailable, "The billing provider is temporarily unavailable. Please try again shortly.", exception);

    private BillingException UnknownOutcome(string operation, Exception? exception = null)
    {
        _logger.LogWarning("The outcome of Maxio {Operation} is unknown.", operation);
        return new BillingException(BillingErrorKind.OutcomeUnknown,
            "Your request is still being confirmed. Please try again shortly.", exception);
    }

    private static IReadOnlyList<string> Messages(CustomerErrorResponseModel? error)
    {
        if (error?.Errors is null)
        {
            return [];
        }

        return error.Errors.Match<IReadOnlyList<string>>(
            onCustomerError: e => (e.Customer is null ? [] : new[] { e.Customer })
                .Concat(e.AdditionalProperties.Select(p => $"{p.Key}: {Text(p.Value)}"))
                .ToList(),
            onListOfString: messages => messages,
            otherwise: raw => [Text(raw)]);

        static string Text(JsonElement element) => element.ValueKind == JsonValueKind.String
            ? element.GetString()!
            : element.GetRawText();
    }

    private static BillingCustomer? MapCustomer(CustomerResponse response, string reference) =>
        response.Customer.Id is { } id ? new BillingCustomer(id, reference) : null;

    private static CustomerSubscription? MapSubscription(SubscriptionResponse response)
    {
        if (response.Subscription is not { Id: { } id } subscription)
        {
            return null;
        }

        // An unrecognised state counts as not ended: wrongly allowing a second subscription is the costlier mistake.
        var state = subscription.State;
        var hasEnded = state == SubscriptionState.Canceled
            || state == SubscriptionState.Expired
            || state == SubscriptionState.FailedToCreate
            || state == SubscriptionState.TrialEnded;
        var cancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod == true;

        return new CustomerSubscription(
            id,
            subscription.Reference,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
            subscription.Currency,
            subscription.Product?.Interval,
            subscription.Product?.IntervalUnit?.Value,
            state?.Value ?? "unknown",
            hasEnded,
            subscription.CurrentPeriodEndsAt,
            hasEnded || cancelAtEndOfPeriod ? null : subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            cancelAtEndOfPeriod,
            subscription.CreatedAt);
    }
}
