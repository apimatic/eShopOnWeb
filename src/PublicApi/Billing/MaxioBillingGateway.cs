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
using RawError = MaxioAdvancedBilling.Core.ErrorResponse.RawError;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Maxio Advanced Billing as the billing system of record. SDK types and SDK exceptions stop here.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200;
    private const int MaxPages = 10;

    // Reads may be retried. Creates are sent once: Maxio takes no idempotency key for them, so a lost
    // reply is settled by reading instead of resending.
    private static readonly RequestOptions Read = new() { MaxRetries = 2 };
    private static readonly RequestOptions Write = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        IMemoryCache cache, ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _cache = cache;
        _logger = logger;
    }

    public async Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken)
    {
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var request = new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                Page = page,
                PerPage = PageSize
            };

            var products = await CallAsync("list plans", isWrite: false,
                () => _client.ProductFamilies.ListProductsForProductFamily(request, Read, cancellationToken));

            plans.AddRange(products
                .Select(p => p.Product)
                .Where(p => p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Handle))
                .Select(p => new SubscriptionPlan(
                    p.Handle!,
                    p.Name ?? p.Handle!,
                    p.Description,
                    p.PriceInCents,
                    p.Interval,
                    p.IntervalUnit?.Value)));

            if (products.Count < PageSize)
            {
                return new PlanCatalog(plans, IsTruncated: false);
            }
        }

        _logger.LogWarning("Plan list cut off after {Pages} pages.", MaxPages);
        return new PlanCatalog(plans, IsTruncated: true);
    }

    public async Task<int?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await CallAsync<CustomerResponse?>("read customer", isWrite: false,
            async () =>
            {
                try
                {
                    return await _client.Customers.ReadCustomerByReference(
                        new ReadCustomerByReferenceRequest { Reference = reference }, Read, cancellationToken);
                }
                catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    // Only a 404 means "no such customer"; anything else stays a failure.
                    return null;
                }
            });

        if (response is null)
        {
            return null;
        }

        return response.Customer.Id
            ?? throw new BillingException(BillingFailure.ProviderError, "The billing system returned a customer without an id.");
    }

    public async Task<int> CreateCustomerAsync(BillingCustomerProfile profile, CancellationToken cancellationToken)
    {
        var request = new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = profile.FirstName,
                    LastName = profile.LastName,
                    Email = profile.Email,
                    Reference = profile.Reference
                }
            }
        };

        var response = await CallAsync("create customer", isWrite: true,
            () => _client.Customers.CreateCustomer(request, Write, cancellationToken));

        return response.Customer.Id
            ?? throw new BillingException(BillingFailure.OutcomeUnknown, "The billing system did not return a customer id.");
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId,
        CancellationToken cancellationToken)
    {
        var responses = await CallAsync("list subscriptions", isWrite: false,
            () => _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId }, Read, cancellationToken));

        return responses
            .Select(r => r.Subscription)
            .OfType<Subscription>()
            .Select(Map)
            .ToList();
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference,
        CancellationToken cancellationToken)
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
                    PaymentCollectionMethod = await InvoicedCollectionMethodAsync(cancellationToken)
                }
            }
        };

        var response = await CallAsync("create subscription", isWrite: true,
            () => _client.Subscriptions.CreateSubscription(request, Write, cancellationToken));

        return response.Subscription is { } subscription
            ? Map(subscription)
            : throw new BillingException(BillingFailure.OutcomeUnknown, "The billing system did not return the subscription.");
    }

    /// <summary>
    /// This store captures no card, so subscriptions are billed by invoice. (Maxio's default, automatic
    /// collection, refuses a paid plan with no payment method.) The name of that method depends on the
    /// site's invoicing architecture, which is read once and cached.
    /// </summary>
    private async Task<CollectionMethod> InvoicedCollectionMethodAsync(CancellationToken cancellationToken)
    {
        var method = await _cache.GetOrCreateAsync("maxio:invoiced-collection-method", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1);

            var response = await CallAsync("read site", isWrite: false,
                () => _client.Sites.ReadSite(Read, cancellationToken));

            return response.Site.RelationshipInvoicingEnabled == false
                ? CollectionMethod.Invoice
                : CollectionMethod.Remittance;
        });

        return method!;
    }

    private static CustomerSubscription Map(Subscription subscription)
    {
        var mapped = new CustomerSubscription(
            subscription.Id,
            subscription.State?.Value,
            subscription.Reference,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
            subscription.Currency,
            subscription.Product?.Interval,
            subscription.Product?.IntervalUnit?.Value,
            subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            subscription.CreatedAt);

        // A subscription that has ended has no next bill, whatever dates it still carries.
        return mapped.IsLive ? mapped : mapped with { NextBillingDate = null };
    }

    /// <summary>The one place SDK failures become <see cref="BillingException"/>.</summary>
    private async Task<T> CallAsync<T>(string operation, bool isWrite, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            throw FromStatus(operation, isWrite, ex.StatusCode, Messages(ex.Error), ex);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            throw FromStatus(operation, isWrite, ex.StatusCode, Messages(ex.Error), ex);
        }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode is >= 200 and < 300)
        {
            _logger.LogError(ex, "Maxio {Operation}: unreadable {Status} response.", operation, (int)ex.StatusCode);
            throw new BillingException(isWrite ? BillingFailure.OutcomeUnknown : BillingFailure.ProviderError,
                "The billing system returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            // Every other error status, including an error body that did not match its declared shape.
            throw FromStatus(operation, isWrite, ex.StatusCode, Array.Empty<string>(), ex);
        }
        catch (SdkConnectionException ex)
        {
            // Includes SdkTimeoutException.
            _logger.LogWarning("Maxio {Operation}: no response ({Error}).", operation, ex.GetType().Name);
            throw new BillingException(isWrite ? BillingFailure.OutcomeUnknown : BillingFailure.Unavailable,
                "The billing system could not be reached. Please try again.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio {Operation}: credentials could not be applied.", operation);
            throw new BillingException(BillingFailure.ProviderError, "The billing system is not available.", ex);
        }
        catch (OperationCanceledException ex) when (isWrite)
        {
            // Cancelled while the request may already have been on the wire.
            throw new BillingException(BillingFailure.OutcomeUnknown, "The billing system did not answer in time.", ex);
        }
    }

    private BillingException FromStatus(string operation, bool isWrite, HttpStatusCode statusCode,
        IReadOnlyList<string> errors, Exception inner)
    {
        var status = (int)statusCode;
        _logger.LogWarning("Maxio {Operation} failed with status {Status}: {Errors}",
            operation, status, string.Join("; ", errors));

        switch (status)
        {
            case 401 or 403:
                _logger.LogError("Maxio rejected the configured credentials.");
                return new BillingException(BillingFailure.ProviderError, "The billing system is not available.", inner);
            case 404:
                _logger.LogError("Maxio {Operation}: not found. Check Maxio:ProductFamilyHandle and the site settings.", operation);
                return new BillingException(BillingFailure.ProviderError, "The billing system is not available.", inner);
            case 429:
                return new BillingException(BillingFailure.Unavailable,
                    "The billing system is busy. Please try again shortly.", inner);
            case 408:
                return new BillingException(isWrite ? BillingFailure.OutcomeUnknown : BillingFailure.Unavailable,
                    "The billing system did not answer in time.", inner);
            case >= 400 and < 500:
                return new BillingException(BillingFailure.Rejected, "The billing system refused the request.", inner)
                {
                    Errors = errors
                };
            default:
                return new BillingException(isWrite ? BillingFailure.OutcomeUnknown : BillingFailure.ProviderError,
                    "The billing system reported an error.", inner);
        }
    }

    private static IReadOnlyList<string> Messages(CreateSubscriptionError error) =>
        error.TryGetErrorListResponseModel(out var model) ? model.Errors : Array.Empty<string>();

    private static IReadOnlyList<string> Messages(CreateCustomerError error)
    {
        if (!error.TryGetCustomerErrorResponseModel(out var model) || model.Errors is null)
        {
            return Array.Empty<string>();
        }

        if (model.Errors.TryGetListOfString(out var list))
        {
            return list;
        }

        return model.Errors.TryGetCustomerError(out var customerError) && customerError.Customer is not null
            ? new[] { customerError.Customer }
            : Array.Empty<string>();
    }
}
