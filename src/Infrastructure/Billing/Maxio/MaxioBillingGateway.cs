using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// <see cref="IBillingGateway"/> backed by Maxio Advanced Billing: maps the application's
/// billing vocabulary onto Maxio products, customers and subscriptions, and Maxio failures
/// onto <see cref="BillingException"/>s.
/// </summary>
public sealed class MaxioBillingGateway : IBillingGateway
{
    // `per_page`: "The maximum allowed values is 200".
    public const int PageSize = 200;

    // Safety net against a server that never returns a short page.
    private const int MaxPages = 50;

    private readonly IMaxioClient _client;
    private readonly IOptionsMonitor<MaxioOptions> _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(IMaxioClient client,
        IOptionsMonitor<MaxioOptions> options,
        IMemoryCache cache,
        ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _options = options;
        _cache = cache;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(async () =>
        {
            var options = _options.CurrentValue;
            var cacheKey = $"maxio:plans:{options.ResolveBaseUrl()}:{options.ProductFamilyHandle}:{options.DefaultPlanHandle}";
            if (options.PlanCacheSeconds > 0 && _cache.TryGetValue(cacheKey, out IReadOnlyList<SubscriptionPlan>? cached) && cached is not null)
            {
                return cached;
            }

            var plans = await LoadPlansAsync(options, cancellationToken);
            if (options.PlanCacheSeconds > 0)
            {
                _cache.Set(cacheKey, plans, TimeSpan.FromSeconds(options.PlanCacheSeconds));
            }

            return plans;
        });
    }

    public Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(async () =>
        {
            var response = await _client.ReadCustomerByReferenceAsync(reference, cancellationToken);
            return response?.Customer is { } customer ? Map(customer) : null;
        });
    }

    public Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(async () =>
        {
            var response = await _client.CreateCustomerAsync(new MaxioCreateCustomerRequest
            {
                Customer = new MaxioCreateCustomer
                {
                    FirstName = customer.FirstName,
                    LastName = customer.LastName,
                    Email = customer.Email,
                    Reference = customer.Reference
                }
            }, cancellationToken);

            return Map(response.Customer ?? throw new MaxioTransportException("createCustomer", "the response carried no customer."));
        });
    }

    public Task<IReadOnlyList<BillingSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        return ExecuteAsync<IReadOnlyList<BillingSubscription>>(async () =>
        {
            var responses = await _client.ListCustomerSubscriptionsAsync(customerId, cancellationToken);
            return responses
                .Where(r => r.Subscription is not null)
                .Select(r => Map(r.Subscription!))
                .ToList();
        });
    }

    public Task<BillingSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(async () =>
        {
            var response = await _client.FindSubscriptionAsync(reference, cancellationToken);
            return response?.Subscription is { } subscription ? Map(subscription) : null;
        });
    }

    public Task<BillingSubscription> CreateSubscriptionAsync(NewBillingSubscription subscription, CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(async () =>
        {
            var options = _options.CurrentValue;
            var response = await _client.CreateSubscriptionAsync(new MaxioCreateSubscriptionRequest
            {
                Subscription = new MaxioCreateSubscription
                {
                    // Handles are the stable catalog keys; numeric product ids change on re-seed.
                    ProductHandle = subscription.PlanHandle,
                    CustomerId = subscription.CustomerId,
                    Reference = subscription.Reference,
                    PaymentCollectionMethod = options.PaymentCollectionMethod
                }
            }, cancellationToken);

            return Map(response.Subscription ?? throw new MaxioTransportException("createSubscription", "the response carried no subscription."));
        });
    }

    private async Task<IReadOnlyList<SubscriptionPlan>> LoadPlansAsync(MaxioOptions options, CancellationToken cancellationToken)
    {
        var productFamilyId = MaxioClient.HandlePrefix + options.ProductFamilyHandle;

        // Products carry no currency of their own: they are priced in the site's currency.
        var site = await _client.ReadSiteAsync(cancellationToken);
        var currency = site.Site?.Currency ?? string.Empty;

        var products = new List<MaxioProduct>();
        for (var page = 1; page <= MaxPages; page++)
        {
            IReadOnlyList<MaxioProductResponse> batch;
            try
            {
                batch = await _client.ListProductsForProductFamilyAsync(productFamilyId, page, PageSize, cancellationToken);
            }
            catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // Documented 404 of listProductsForProductFamily: the family does not exist.
                throw new BillingNotConfiguredException(
                    $"Subscription billing is not configured correctly: the product family named by {MaxioOptions.SectionName}:{nameof(MaxioOptions.ProductFamilyHandle)} was not found.", ex);
            }

            products.AddRange(batch.Where(r => r.Product is not null).Select(r => r.Product!));
            if (batch.Count < PageSize)
            {
                break;
            }
        }

        return products
            // A plan is addressed by its handle, so products without one cannot be offered.
            .Where(p => p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Handle))
            .OrderBy(p => p.PriceInCents)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(p => new SubscriptionPlan(
                Id: p.Id,
                Handle: p.Handle!,
                Name: p.Name ?? p.Handle!,
                Description: string.IsNullOrWhiteSpace(p.Description) ? null : p.Description,
                PriceInCents: p.PriceInCents,
                Currency: currency,
                Interval: p.Interval,
                IntervalUnit: p.IntervalUnit ?? string.Empty,
                TrialPriceInCents: p.TrialInterval is > 0 ? p.TrialPriceInCents : null,
                TrialInterval: p.TrialInterval is > 0 ? p.TrialInterval : null,
                TrialIntervalUnit: p.TrialInterval is > 0 ? p.TrialIntervalUnit : null,
                SetupFeeInCents: p.InitialChargeInCents is > 0 ? p.InitialChargeInCents : null,
                RequiresPaymentMethod: p.RequireCreditCard,
                IsDefault: string.Equals(p.Handle, options.DefaultPlanHandle?.Trim(), StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    private static BillingCustomer Map(MaxioCustomer customer)
    {
        return new BillingCustomer(customer.Id, customer.Reference, customer.Email);
    }

    private static BillingSubscription Map(MaxioSubscription subscription)
    {
        var state = subscription.State ?? string.Empty;
        var product = subscription.Product;

        return new BillingSubscription(
            Id: subscription.Id,
            State: state,
            Reference: subscription.Reference,
            CustomerId: subscription.Customer?.Id,
            PlanId: product?.Id,
            PlanHandle: product?.Handle,
            PlanName: product?.Name,
            PriceInCents: subscription.ProductPriceInCents ?? product?.PriceInCents,
            Currency: subscription.Currency,
            Interval: product?.Interval,
            IntervalUnit: product?.IntervalUnit,
            CurrentPeriodStartedAt: subscription.CurrentPeriodStartedAt,
            CurrentPeriodEndsAt: subscription.CurrentPeriodEndsAt,
            // `next_assessment_at` is when Maxio next attempts to collect; it tracks
            // `current_period_ends_at` unless a renewal payment is being retried.
            NextBillingAt: SubscriptionStates.IsEnded(state)
                ? null
                : subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            ActivatedAt: subscription.ActivatedAt,
            CreatedAt: subscription.CreatedAt,
            CanceledAt: subscription.CanceledAt);
    }

    private async Task<T> ExecuteAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (OptionsValidationException ex)
        {
            throw new BillingNotConfiguredException(
                $"Subscription billing is not configured: {string.Join(" ", ex.Failures)}", ex);
        }
        catch (MaxioApiException ex)
        {
            throw Translate(ex);
        }
        catch (MaxioTransportException ex)
        {
            throw new BillingUnavailableException("The billing system could not be reached. Please try again shortly.", ex);
        }
    }

    private BillingException Translate(MaxioApiException ex)
    {
        switch (ex.StatusCode)
        {
            // The documented business-rule rejection of createCustomer / createSubscription.
            case HttpStatusCode.UnprocessableEntity:
                return new BillingValidationException(ex.Errors, ex);

            case HttpStatusCode.Unauthorized:
            case HttpStatusCode.Forbidden:
                _logger.LogError("Maxio rejected the configured API key for {OperationId} (HTTP {StatusCode}). Check {Section}:ApiKey and the site settings.",
                    ex.OperationId, (int)ex.StatusCode, MaxioOptions.SectionName);
                return new BillingUnavailableException("The billing system rejected this application's credentials.", ex);

            case HttpStatusCode.TooManyRequests:
                return new BillingUnavailableException("The billing system is handling too many requests. Please try again shortly.", ex);

            default:
                _logger.LogError("Maxio {OperationId} failed with HTTP {StatusCode}: {Errors}",
                    ex.OperationId, (int)ex.StatusCode, string.Join(" ", ex.Errors));
                return new BillingUnavailableException(
                    $"The billing system returned an unexpected response (HTTP {(int)ex.StatusCode}). Please try again shortly.", ex);
        }
    }
}
