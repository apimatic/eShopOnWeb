using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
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
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The only class that calls Maxio. No SDK type or exception leaves it.</summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 10;
    private const string SiteCacheKey = "maxio-site";
    private static readonly TimeSpan SiteCacheDuration = TimeSpan.FromHours(1);

    // A write is never sent twice: a resend could create a second record.
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(15) };
    private static readonly RequestOptions BestEffortOptions = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(5) };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, IMemoryCache cache, ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _cache = cache;
        _logger = logger;
    }

    public async Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = new List<Product>();
        var isTruncated = false;

        for (var page = 1; ; page++)
        {
            var response = await CallAsync("list plans", isWrite: false, () => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                    Page = page,
                    PerPage = PlansPerPage,
                    IncludeArchived = false
                }, cancellationToken: cancellationToken));

            products.AddRange(response.Select(r => r.Product));

            if (response.Count < PlansPerPage)
            {
                break;
            }
            if (page == MaxPlanPages)
            {
                isTruncated = true;
                _logger.LogWarning("The plan catalog was cut short after {Pages} pages.", MaxPlanPages);
                break;
            }
        }

        var site = await GetSiteAsync(cancellationToken);
        var plans = products
            // Plans are chosen by handle, so one without a handle cannot be offered.
            .Where(p => p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Handle))
            .Select(p => new SubscriptionPlan
            {
                Id = p.Id,
                Handle = p.Handle!,
                Name = p.Name ?? p.Handle!,
                Description = p.Description,
                PriceInCents = p.PriceInCents,
                Currency = site?.Currency,
                Interval = p.Interval,
                IntervalUnit = p.IntervalUnit?.Value,
                RequiresPaymentMethod = p.RequireCreditCard == true
            })
            .ToList();

        return new PlanCatalog(plans, isTruncated);
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await FindAsync("find customer", () => _client.Customers.ReadCustomerByReference(
            new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: cancellationToken));

        return response is null ? null : ToCustomer(response, isWrite: false);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken)
    {
        var response = await CallAsync("create customer", isWrite: true, () => _client.Customers.CreateCustomer(
            new CreateCustomerOperationRequest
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
            }, WriteOptions, cancellationToken));

        return ToCustomer(response, isWrite: true);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        var response = await CallAsync("list subscriptions", isWrite: false, () => _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: cancellationToken));

        var subscriptions = new List<CustomerSubscription>();
        foreach (var item in response)
        {
            if (item.Subscription is not null)
            {
                subscriptions.Add(await ToSubscriptionAsync(item.Subscription, isWrite: false, cancellationToken));
            }
        }
        return subscriptions;
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await FindAsync("find subscription", () => _client.Subscriptions.FindSubscription(
            new FindSubscriptionRequest { Reference = reference }, cancellationToken: cancellationToken));

        return response is null ? null : await ToSubscriptionAsync(response.Subscription, isWrite: false, cancellationToken);
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference, CancellationToken cancellationToken)
    {
        // No payment details are captured, so the subscription is billed by invoice instead of charged automatically.
        // What that is called depends on the site's invoicing architecture.
        var site = await GetSiteAsync(cancellationToken);
        var collectionMethod = site?.RelationshipInvoicingEnabled == false ? CollectionMethod.Invoice : CollectionMethod.Remittance;

        var response = await CallAsync("create subscription", isWrite: true, () => _client.Subscriptions.CreateSubscription(
            new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        CustomerId = customerId,
                        ProductHandle = planHandle,
                        Reference = reference,
                        PaymentCollectionMethod = collectionMethod
                    }
                }
            }, WriteOptions, cancellationToken));

        return await ToSubscriptionAsync(response.Subscription, isWrite: true, cancellationToken);
    }

    /// <summary>Site-wide facts that only refine a response, so failing to read them never fails a request.</summary>
    private async Task<Site?> GetSiteAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(SiteCacheKey, out Site? cached))
        {
            return cached;
        }

        try
        {
            var site = (await _client.Sites.ReadSite(BestEffortOptions, cancellationToken)).Site;
            _logger.LogInformation("Billing against a Maxio {SiteKind} site.", site.Test == true ? "test" : "live");
            return _cache.Set(SiteCacheKey, site, SiteCacheDuration);
        }
        catch (SdkException ex)
        {
            _logger.LogWarning(ex, "Could not read the Maxio site; continuing without its currency.");
            return null;
        }
    }

    private BillingCustomer ToCustomer(CustomerResponse response, bool isWrite) =>
        new(response.Customer.Id ?? throw IncompleteAnswer("customer", isWrite));

    private async Task<CustomerSubscription> ToSubscriptionAsync(Subscription? subscription, bool isWrite, CancellationToken cancellationToken)
    {
        if (subscription?.Id is not { } id)
        {
            throw IncompleteAnswer("subscription", isWrite);
        }

        var hasEnded = HasEnded(subscription.State);
        return new CustomerSubscription
        {
            Id = id,
            PlanId = subscription.Product?.Id,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            // What this subscription pays, which can differ from the plan's current price.
            PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
            Currency = subscription.Currency ?? (await GetSiteAsync(cancellationToken))?.Currency,
            Interval = subscription.Product?.Interval,
            IntervalUnit = subscription.Product?.IntervalUnit?.Value,
            State = subscription.State?.Value,
            HasEnded = hasEnded,
            NextBillingAt = hasEnded || subscription.CancelAtEndOfPeriod == true
                ? null
                : subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod == true,
            CreatedAt = subscription.CreatedAt,
            CanceledAt = subscription.CanceledAt
        };
    }

    /// <summary>
    /// On-hold and suspended subscriptions can return to active, and an unrecognized state may be a live one. Treating
    /// those as ended would let a shopper buy a plan they are already paying for.
    /// </summary>
    private static bool HasEnded(SubscriptionState? state) =>
        state == SubscriptionState.Canceled
        || state == SubscriptionState.Expired
        || state == SubscriptionState.FailedToCreate
        || state == SubscriptionState.TrialEnded;

    private BillingException IncompleteAnswer(string what, bool isWrite)
    {
        _logger.LogError("Maxio returned a {Record} without an id.", what);
        return new BillingException(BillingFailure.ProviderError, "The billing service returned an unexpected answer.", outcomeUnknown: isWrite);
    }

    /// <summary>Only a 404 means "no such record". Every other failure leaves the question open and is raised.</summary>
    private async Task<T?> FindAsync<T>(string operation, Func<Task<T>> call) where T : class
    {
        try
        {
            return await CallAsync(operation, isWrite: false, call);
        }
        catch (BillingException ex) when (ex.InnerException is ApiException { StatusCode: HttpStatusCode.NotFound })
        {
            return null;
        }
    }

    private async Task<T> CallAsync<T>(string operation, bool isWrite, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException ex)
        {
            throw TranslateAnswer(operation, isWrite, ex);
        }
        catch (SdkConnectionException ex)
        {
            // The request may have been received before the connection failed.
            _logger.LogError(ex, "Maxio could not be reached to {Operation}.", operation);
            throw new BillingException(BillingFailure.ProviderUnavailable, "The billing service could not be reached. Please try again.", ex, outcomeUnknown: isWrite);
        }
        catch (SdkException ex)
        {
            // Raised before anything was sent, for example when a credential cannot be applied.
            _logger.LogError(ex, "The Maxio request to {Operation} could not be made.", operation);
            throw new BillingException(BillingFailure.ProviderError, "The billing service is not available.", ex);
        }
    }

    private BillingException TranslateAnswer(string operation, bool isWrite, ApiException ex)
    {
        var status = (int)ex.StatusCode;
        var errors = ReadErrors(ex);

        if (ex.StatusCode == HttpStatusCode.NotFound && !isWrite)
        {
            _logger.LogDebug("Maxio answered 404 to {Operation}.", operation);
        }
        else if (status is >= 400 and < 500 and not (401 or 403))
        {
            _logger.LogWarning("Maxio refused to {Operation} with status {Status}: {Errors}", operation, status, string.Join("; ", errors));
        }
        else
        {
            _logger.LogError(ex, "Maxio failed to {Operation} with status {Status}.", operation, status);
        }

        return status switch
        {
            422 => new BillingException(BillingFailure.Rejected,
                errors.Count > 0 ? string.Join(" ", errors) : "The billing service refused the request.", ex),
            429 => new BillingException(BillingFailure.ProviderUnavailable, "The billing service is busy. Please try again shortly.", ex),
            // Our credentials, our product family or our request is wrong. The caller cannot do anything about it.
            >= 400 and < 500 and not 408 => new BillingException(BillingFailure.ProviderError, "The billing service is not available.", ex),
            // A server error, or a success whose body could not be read: a write may have been carried out.
            _ => new BillingException(BillingFailure.ProviderError, "The billing service returned an unexpected answer.", ex, outcomeUnknown: isWrite)
        };
    }

    private static IReadOnlyList<string> ReadErrors(ApiException exception)
    {
        switch (exception)
        {
            case ApiException<CreateSubscriptionError> ex when ex.Error.TryGetErrorListResponseModel(out var body):
                return body.Errors;

            case ApiException<CreateCustomerError> ex when ex.Error.TryGetCustomerErrorResponseModel(out var body) && body.Errors is not null:
                if (body.Errors.TryGetListOfString(out var messages))
                {
                    return messages;
                }
                return body.Errors.TryGetCustomerError(out var error) && error.Customer is not null ? [error.Customer] : [];

            default:
                return [];
        }
    }
}
