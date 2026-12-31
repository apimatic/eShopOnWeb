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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public class MaxioBillingGateway : IBillingGateway
{
    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 10;
    private const string SiteCacheKey = "maxio-site";
    private static readonly TimeSpan _siteCacheDuration = TimeSpan.FromMinutes(10);

    // A write is sent once: a resend could create a second record, and its outcome is settled by reference instead.
    private static readonly RequestOptions _writeOptions = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(10) };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;
    private readonly string _productFamilyId;

    public MaxioBillingGateway(MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        IMemoryCache cache,
        ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _cache = cache;
        _logger = logger;
        _productFamilyId = "handle:" + settings.Value.ProductFamilyHandle;
    }

    public async Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken)
    {
        var siteTask = TryReadSiteAsync(cancellationToken);
        var products = new List<Product>();
        var isComplete = false;

        for (var page = 1; page <= MaxPlanPages && !isComplete; page++)
        {
            var request = new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = _productFamilyId,
                Page = page,
                PerPage = PlansPerPage,
                IncludeArchived = false
            };
            var response = await ReadAsync("ListProductsForProductFamily",
                () => _client.ProductFamilies.ListProductsForProductFamily(request, cancellationToken: cancellationToken));

            products.AddRange(response.Select(r => r.Product));
            isComplete = response.Count < PlansPerPage;
        }

        if (!isComplete)
        {
            _logger.LogWarning("Only the first {Count} subscription plans were read.", products.Count);
        }

        var currency = (await siteTask)?.Currency;
        var plans = products
            .Where(p => p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Handle))
            .Select(p => new SubscriptionPlan(
                p.Handle!,
                p.Name ?? p.Handle!,
                p.Description,
                p.PriceInCents,
                currency,
                p.Interval,
                p.IntervalUnit?.Value,
                p.RequireCreditCard ?? false))
            .ToList();

        return new PlanCatalog(plans, isComplete);
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await FindAsync("ReadCustomerByReference",
            () => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: cancellationToken));

        return response is null
            ? null
            : ToCustomer(response, reference) ?? throw Unusable("ReadCustomerByReference", isWrite: false);
    }

    public async Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        var response = await ReadAsync("ListCustomerSubscriptions",
            () => _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: cancellationToken));

        // An entry without a subscription cannot be shown, and skipping it could hide one that must block a new write.
        return response
            .Select(r => ToSubscription(r) ?? throw Unusable("ListCustomerSubscriptions", isWrite: false))
            .ToList();
    }

    public async Task<ShopperSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await FindAsync("FindSubscription",
            () => _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: cancellationToken));

        return response is null
            ? null
            : ToSubscription(response) ?? throw Unusable("FindSubscription", isWrite: false);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer)
    {
        var request = new CreateCustomerOperationRequest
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
        };
        var response = await WriteAsync("CreateCustomer",
            () => _client.Customers.CreateCustomer(request, _writeOptions));

        return ToCustomer(response, customer.Reference) ?? throw Unusable("CreateCustomer", isWrite: true);
    }

    public async Task<ShopperSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference)
    {
        var request = new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    CustomerId = customerId,
                    ProductHandle = planHandle,
                    Reference = reference,
                    PaymentCollectionMethod = await GetCollectionMethodAsync()
                }
            }
        };
        var response = await WriteAsync("CreateSubscription",
            () => _client.Subscriptions.CreateSubscription(request, _writeOptions));

        return ToSubscription(response) ?? throw Unusable("CreateSubscription", isWrite: true);
    }

    // No card is captured, so the subscription must be billed by invoice. The name of that method depends on the
    // site's invoicing architecture; "remittance" is the one on every current site.
    private async Task<CollectionMethod> GetCollectionMethodAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Site? site = null;
        try
        {
            site = await TryReadSiteAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            // Nothing has been sent yet and the default is right for current sites.
        }
        return site?.RelationshipInvoicingEnabled == false ? CollectionMethod.Invoice : CollectionMethod.Remittance;
    }

    /// <summary>Site settings are supporting detail: when they cannot be read, callers go on without them.</summary>
    private async Task<Site?> TryReadSiteAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(SiteCacheKey, out Site? cached))
        {
            return cached;
        }

        try
        {
            var response = await ReadAsync("ReadSite", () => _client.Sites.ReadSite(cancellationToken: cancellationToken));
            return _cache.Set(SiteCacheKey, response.Site, _siteCacheDuration);
        }
        catch (BillingException)
        {
            return null; // already logged
        }
    }

    private static BillingCustomer? ToCustomer(CustomerResponse response, string reference) =>
        response.Customer.Id is { } id ? new BillingCustomer(id, reference) : null;

    private static ShopperSubscription? ToSubscription(SubscriptionResponse response)
    {
        if (response.Subscription is not { Id: { } id } subscription)
        {
            return null;
        }

        return new ShopperSubscription(
            id,
            subscription.Reference,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
            subscription.Currency,
            subscription.Product?.Interval,
            subscription.Product?.IntervalUnit?.Value,
            subscription.State?.Value,
            !HasEnded(subscription.State),
            subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            subscription.ActivatedAt,
            subscription.CanceledAt,
            subscription.CancelAtEndOfPeriod ?? false);
    }

    // Anything not known to be over counts as current, unknown states included: wrongly refusing a second
    // subscription is recoverable, billing somebody twice is not.
    private static bool HasEnded(SubscriptionState? state) =>
        state is not null && (state == SubscriptionState.Canceled
            || state == SubscriptionState.Expired
            || state == SubscriptionState.FailedToCreate
            || state == SubscriptionState.TrialEnded);

    private Task<T> ReadAsync<T>(string operation, Func<Task<T>> call) => CallAsync(operation, isWrite: false, call);

    private Task<T> WriteAsync<T>(string operation, Func<Task<T>> call) => CallAsync(operation, isWrite: true, call);

    private Task<T?> FindAsync<T>(string operation, Func<Task<T>> call) where T : class =>
        CallAsync<T?>(operation, isWrite: false, async () =>
        {
            try
            {
                return await call();
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        });

    /// <summary>The one place where SDK failures become <see cref="BillingException"/>.</summary>
    private async Task<T> CallAsync<T>(string operation, bool isWrite, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException ex)
        {
            // Covers the typed errors, the raw ones, and bodies that did not match their declared type.
            var details = DescribeErrors(ex);
            var failure = Classify(ex.StatusCode, isWrite);
            _logger.LogError("Maxio {Operation} returned {StatusCode}, treated as {Failure}. Errors: {Errors}",
                operation, (int)ex.StatusCode, failure, string.Join("; ", details));
            throw Failure(failure, details, ex);
        }
        catch (SdkConnectionException ex)
        {
            var failure = isWrite ? BillingFailure.OutcomeUnknown : BillingFailure.Unavailable;
            _logger.LogError(ex, "Maxio {Operation} got no usable response, treated as {Failure}.", operation, failure);
            throw Failure(failure, Array.Empty<string>(), ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} was not sent: the credentials could not be applied.", operation);
            throw Failure(BillingFailure.Misconfigured, Array.Empty<string>(), ex);
        }
    }

    private static BillingFailure Classify(HttpStatusCode status, bool isWrite) => (int)status switch
    {
        // Our credentials, not the caller's.
        401 or 403 => BillingFailure.Misconfigured,
        // Over quota: the provider did not process the request.
        429 => BillingFailure.Unavailable,
        // Everything a read sends comes from our own settings and records, so a refusal is ours to fix.
        >= 400 and < 500 and not 408 => isWrite ? BillingFailure.Rejected : BillingFailure.Misconfigured,
        // 408, 5xx, and answers that could not be read: a write may have been carried out.
        _ => isWrite ? BillingFailure.OutcomeUnknown : BillingFailure.Unavailable
    };

    private static IReadOnlyList<string> DescribeErrors(ApiException exception) => exception switch
    {
        ApiException<CreateSubscriptionError> ex => ex.Error.Match(
            onErrorListResponseModel: body => body.Errors,
            otherwise: _ => Array.Empty<string>()),
        ApiException<CreateCustomerError> ex => ex.Error.Match(
            onCustomerErrorResponseModel: body => body.Errors?.Match(
                onCustomerError: e => e.Customer is null ? Array.Empty<string>() : new[] { e.Customer },
                onListOfString: list => list,
                otherwise: _ => Array.Empty<string>()) ?? Array.Empty<string>(),
            otherwise: _ => Array.Empty<string>()),
        _ => Array.Empty<string>()
    };

    private BillingException Unusable(string operation, bool isWrite)
    {
        _logger.LogError("Maxio {Operation} returned a record without the fields that identify it.", operation);
        return Failure(isWrite ? BillingFailure.OutcomeUnknown : BillingFailure.Unavailable, Array.Empty<string>(), null);
    }

    private static BillingException Failure(BillingFailure failure, IReadOnlyList<string> details, Exception? cause)
    {
        var message = failure switch
        {
            BillingFailure.Rejected when details.Count > 0 => "The billing service refused the request: " + string.Join("; ", details),
            BillingFailure.Rejected => "The billing service refused the request.",
            BillingFailure.OutcomeUnknown =>
                "The billing service did not confirm the request, which may still have gone through. " +
                "Please check your subscriptions before trying again.",
            _ => "The billing service is currently unavailable. Please try again later."
        };
        return new BillingException(failure, message, cause);
    }
}
