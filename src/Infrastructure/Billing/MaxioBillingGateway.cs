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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Talks to Maxio Advanced Billing through its SDK. No SDK type or exception leaves this class.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 10;
    private const int SettleAttempts = 3;
    private static readonly TimeSpan SettleBudget = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan SettleInterval = TimeSpan.FromSeconds(1);

    // A create must reach Maxio at most once per call: its creates have no idempotency key.
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(10) };

    private static readonly RequestOptions SiteOptions = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(3) };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IOptions<MaxioSettings> _settings;
    private readonly ILogger<MaxioBillingGateway> _logger;
    private volatile Site? _site;

    public MaxioBillingGateway(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public async Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = new List<Product>();
        var isTruncated = true;

        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var request = new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = $"handle:{_settings.Value.ProductFamilyHandle}",
                Page = page,
                PerPage = PlansPerPage
            };
            var batch = await ReadAsync("list plans",
                () => _client.ProductFamilies.ListProductsForProductFamily(request, cancellationToken: cancellationToken));

            products.AddRange(batch.Select(p => p.Product));
            if (batch.Count < PlansPerPage)
            {
                isTruncated = false;
                break;
            }
        }

        // Products carry no currency; it is a property of the site.
        var currency = (await TryGetSiteAsync(cancellationToken))?.Currency;
        var plans = products
            .Where(p => !string.IsNullOrEmpty(p.Handle) && p.ArchivedAt is null)
            .Select(p => new SubscriptionPlan(p.Handle!, p.Name ?? p.Handle!, p.Description, p.PriceInCents, currency,
                p.Interval, p.IntervalUnit?.Value, p.RequireCreditCard ?? false))
            .ToList();

        return new SubscriptionPlanList(plans, isTruncated);
    }

    public async Task<int?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await FindAsync("find customer",
            () => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: cancellationToken));

        return response is null ? null : response.Customer.Id ?? throw Unreadable("find customer");
    }

    public async Task<int> CreateCustomerAsync(NewBillingCustomer customer)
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

        var id = await WriteAsync("create customer", customer.Reference,
            async () => (await _client.Customers.CreateCustomer(request, WriteOptions)).Customer.Id,
            FindCustomerAsync,
            ex => ex is ApiException<CreateCustomerError> typed ? MessagesOf(typed.Error) : []);

        return id!.Value;
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        var response = await ReadAsync("list subscriptions",
            () => _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: cancellationToken));

        // An unreadable entry could be the live subscription a duplicate check is looking for, so it is not skipped.
        return response
            .Select(r => ToSubscription(r) ?? throw Unreadable("list subscriptions"))
            .OrderByDescending(s => s.CreatedAt)
            .ToList();
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await FindAsync("find subscription",
            () => _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: cancellationToken));

        return response is null ? null : ToSubscription(response) ?? throw Unreadable("find subscription");
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference)
    {
        var site = await TryGetSiteAsync(CancellationToken.None);
        var request = new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    CustomerId = customerId,
                    ProductHandle = planHandle,
                    Reference = reference,
                    PaymentCollectionMethod = CollectionMethodFor(site)
                }
            }
        };

        var subscription = await WriteAsync("create subscription", reference,
            async () => ToSubscription(await _client.Subscriptions.CreateSubscription(request, WriteOptions)),
            FindSubscriptionAsync,
            ex => ex is ApiException<CreateSubscriptionError> typed && typed.Error.TryGetErrorListResponseModel(out var body) ? body.Errors : []);

        return subscription!;
    }

    private async Task<T> ReadAsync<T>(string operation, Func<Task<T>> read)
    {
        try
        {
            return await read();
        }
        catch (SdkException ex)
        {
            throw TranslateFailure(operation, ex);
        }
    }

    /// <summary>A lookup, where 404 is an answer. Anything else that goes wrong must never look like "not there".</summary>
    private async Task<T?> FindAsync<T>(string operation, Func<Task<T>> find) where T : class
    {
        try
        {
            return await find();
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException ex)
        {
            throw TranslateFailure(operation, ex);
        }
    }

    /// <summary>Sends a create once. Never returns null: it yields the created record, or throws.</summary>
    private async Task<T> WriteAsync<T>(string operation,
        string reference,
        Func<Task<T>> create,
        Func<string, CancellationToken, Task<T>> find,
        Func<SdkException, IReadOnlyList<string>> messagesOf)
    {
        T created;
        try
        {
            created = await create();
        }
        catch (SdkException ex)
        {
            var failure = TranslateWriteFailure(operation, reference, ex, messagesOf(ex));
            return await SettleAsync(operation, reference, find, failure);
        }

        return created is not null
            ? created
            : await SettleAsync(operation, reference, find, UnknownOutcome());
    }

    /// <summary>
    /// Asks Maxio what became of a create that failed. When the outcome is unknown it may still have taken
    /// effect; when it was rejected, the reason may be that an earlier attempt already took the reference.
    /// </summary>
    private async Task<T> SettleAsync<T>(string operation, string reference, Func<string, CancellationToken, Task<T>> find, BillingException failure)
    {
        var attempts = failure.Failure switch
        {
            BillingFailure.OutcomeUnknown => SettleAttempts,
            BillingFailure.Rejected => 1,
            _ => 0
        };

        using var budget = new CancellationTokenSource(SettleBudget);
        try
        {
            for (var attempt = 1; attempt <= attempts; attempt++)
            {
                if (attempt > 1)
                {
                    await Task.Delay(SettleInterval, budget.Token);
                }

                var existing = await find(reference, budget.Token);
                if (existing is not null)
                {
                    _logger.LogInformation("Maxio {Operation} for {Reference} failed, but the record exists.", operation, reference);
                    return existing;
                }
            }
        }
        catch (Exception ex) when (ex is BillingException or OperationCanceledException)
        {
            throw UnknownOutcome(ex);
        }

        throw failure;
    }

    private BillingException TranslateWriteFailure(string operation, string reference, SdkException exception, IReadOnlyList<string> messages)
    {
        switch (exception)
        {
            case ApiException { StatusCode: HttpStatusCode.UnprocessableEntity }:
                _logger.LogWarning("Maxio rejected {Operation} for {Reference}: {Messages}", operation, reference, string.Join("; ", messages));
                return new BillingException(BillingFailure.Rejected,
                    messages.Count > 0
                        ? $"The billing system declined the request: {string.Join("; ", messages)}"
                        : "The billing system declined the request.",
                    exception);

            // Any other 4xx says Maxio did not act on the request. 408 does not.
            case ApiException { StatusCode: >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError and not HttpStatusCode.RequestTimeout }:
            case AuthSchemeException:
                return TranslateFailure(operation, exception);

            default:
                _logger.LogWarning(exception, "Outcome of Maxio {Operation} for {Reference} is unknown.", operation, reference);
                return UnknownOutcome(exception);
        }
    }

    private BillingException TranslateFailure(string operation, SdkException exception)
    {
        switch (exception)
        {
            case SdkConnectionException:
            case ApiException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout or HttpStatusCode.ServiceUnavailable }:
                _logger.LogWarning(exception, "Maxio is unavailable for {Operation}.", operation);
                return new BillingException(BillingFailure.Unavailable, "The billing system is temporarily unavailable. Please try again.", exception);

            // Everything else is ours or Maxio's to fix: credentials, settings, an outage, a reply we cannot read.
            default:
                _logger.LogError(exception, "Maxio {Operation} failed with status {StatusCode}.", operation, (int?)(exception as ApiException)?.StatusCode);
                return ProviderFault(exception);
        }
    }

    private BillingException Unreadable(string operation)
    {
        _logger.LogError("Maxio answered {Operation} without the fields this application depends on.", operation);
        return ProviderFault();
    }

    private static BillingException ProviderFault(Exception? innerException = null) =>
        new(BillingFailure.ProviderFault, "The billing system could not process the request.", innerException);

    private static BillingException UnknownOutcome(Exception? innerException = null) =>
        new(BillingFailure.OutcomeUnknown, "The billing system did not confirm the request.", innerException);

    /// <summary>
    /// Reads the site once and keeps it. What it is used for has a sensible fallback, so failing to read it
    /// is not a failure of the operation.
    /// </summary>
    private async Task<Site?> TryGetSiteAsync(CancellationToken cancellationToken)
    {
        if (_site is not null)
        {
            return _site;
        }

        try
        {
            _site = (await _client.Sites.ReadSite(SiteOptions, cancellationToken)).Site;
        }
        catch (SdkException ex)
        {
            _logger.LogWarning(ex, "The Maxio site settings could not be read.");
        }

        return _site;
    }

    /// <summary>
    /// Shoppers subscribe without giving a card, so they are billed by invoice. With automatic collection
    /// Maxio charges the first period at once and refuses the signup when there is nothing to charge. The
    /// name of the method depends on which invoicing architecture the site uses.
    /// </summary>
    private static CollectionMethod CollectionMethodFor(Site? site) =>
        site?.RelationshipInvoicingEnabled == false ? CollectionMethod.Invoice : CollectionMethod.Remittance;

    private static CustomerSubscription? ToSubscription(SubscriptionResponse response)
    {
        if (response.Subscription is not { Id: { } id } subscription)
        {
            return null;
        }

        var hasEnded = HasEnded(subscription.State);
        return new CustomerSubscription(id,
            subscription.Reference,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
            subscription.Currency,
            subscription.Product?.Interval,
            subscription.Product?.IntervalUnit?.Value,
            subscription.State?.Value ?? "unknown",
            hasEnded,
            subscription.CancelAtEndOfPeriod ?? false,
            hasEnded ? null : subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            subscription.CreatedAt);
    }

    // States Maxio may add later count as live: the safe mistake is refusing a second subscription, not billing twice.
    private static bool HasEnded(SubscriptionState? state) =>
        state is not null
        && (state == SubscriptionState.Canceled
            || state == SubscriptionState.Expired
            || state == SubscriptionState.FailedToCreate
            || state == SubscriptionState.TrialEnded);

    private static IReadOnlyList<string> MessagesOf(CreateCustomerError error)
    {
        if (!error.TryGetCustomerErrorResponseModel(out var body) || body.Errors is null)
        {
            return [];
        }

        return body.Errors.Match<IReadOnlyList<string>>(
            onCustomerError: e => e.Customer is null ? [] : [e.Customer],
            onListOfString: messages => messages,
            otherwise: _ => []);
    }
}
