using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioBillingService : IMaxioBillingService
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> CustomerLocks = new(StringComparer.OrdinalIgnoreCase);

    private readonly MaxioApiClient _apiClient;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioApiClient apiClient, IOptions<MaxioOptions> options, ILogger<MaxioBillingService> logger)
    {
        _apiClient = apiClient;
        _options = options;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var products = await GetProductsAsync(cancellationToken).ConfigureAwait(false);
        var currency = await TryGetSiteCurrencyAsync(cancellationToken).ConfigureAwait(false);

        return products
            .Where(product => product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle))
            .Select(product => new SubscriptionPlan
            {
                ProductId = product.Id,
                Handle = product.Handle!,
                Name = product.Name ?? product.Handle!,
                Description = product.Description,
                PriceInCents = product.PriceInCents,
                Currency = currency,
                Interval = product.Interval,
                IntervalUnit = product.IntervalUnit ?? string.Empty,
                RequiresCreditCard = product.RequireCreditCard,
                Taxable = product.Taxable,
                DefaultPricePointId = product.DefaultProductPricePointId,
                DefaultPricePointHandle = product.ProductPricePointHandle
            })
            .ToList();
    }

    public async Task<CustomerSubscriptions> GetSubscriptionsAsync(string customerReference, CancellationToken cancellationToken = default)
    {
        var customer = await GetCustomerByReferenceAsync(customerReference, cancellationToken).ConfigureAwait(false);
        if (customer is null)
        {
            return new CustomerSubscriptions
            {
                CustomerExists = false,
                CustomerReference = customerReference
            };
        }

        var subscriptions = await GetCustomerSubscriptionsAsync(customer.Id, customer.Reference ?? customerReference, cancellationToken).ConfigureAwait(false);
        return new CustomerSubscriptions
        {
            CustomerExists = true,
            CustomerId = customer.Id,
            CustomerReference = customer.Reference ?? customerReference,
            Subscriptions = subscriptions
        };
    }

    public async Task<SubscriptionResult> SubscribeAsync(SubscriptionCustomer customer, string planHandle, CancellationToken cancellationToken = default)
    {
        var products = await GetProductsAsync(cancellationToken).ConfigureAwait(false);
        var plan = products.FirstOrDefault(product =>
            product.ArchivedAt is null
            && !string.IsNullOrWhiteSpace(product.Handle)
            && string.Equals(product.Handle, planHandle, StringComparison.OrdinalIgnoreCase));

        if (plan is null)
        {
            throw new SubscriptionPlanNotFoundException(planHandle);
        }

        var gate = CustomerLocks.GetOrAdd(customer.Reference, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var maxioCustomer = await GetCustomerByReferenceAsync(customer.Reference, cancellationToken).ConfigureAwait(false)
                ?? await CreateCustomerAsync(customer, cancellationToken).ConfigureAwait(false);

            var existingSubscriptions = await GetCustomerSubscriptionsAsync(maxioCustomer.Id, maxioCustomer.Reference ?? customer.Reference, cancellationToken).ConfigureAwait(false);
            var existingSamePlan = existingSubscriptions.FirstOrDefault(subscription =>
                IsLiveState(subscription.State)
                && string.Equals(subscription.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase));

            if (existingSamePlan is not null)
            {
                _logger.LogInformation("Customer {CustomerReference} already has an active subscription to plan {PlanHandle}; returning subscription {SubscriptionId}.", customer.Reference, plan.Handle, existingSamePlan.Id);
                return new SubscriptionResult
                {
                    CustomerId = maxioCustomer.Id,
                    CustomerReference = maxioCustomer.Reference ?? customer.Reference,
                    Subscription = existingSamePlan,
                    AlreadyExisted = true
                };
            }

            var customerReference = maxioCustomer.Reference ?? customer.Reference;
            var uniquenessTokens = new[]
            {
                BuildUniquenessToken("subscription", $"{customerReference}:{plan.Handle}"),
                Guid.NewGuid().ToString("D")
            };

            SubscriptionInfo? createdSubscription = null;
            MaxioApiException? lastConflict = null;

            foreach (var uniquenessToken in uniquenessTokens)
            {
                try
                {
                    createdSubscription = await CreateSubscriptionAsync(maxioCustomer.Id, customerReference, plan, uniquenessToken, cancellationToken).ConfigureAwait(false);
                    break;
                }
                catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
                {
                    lastConflict = ex;
                    var subscriptionsAfterConflict = await GetCustomerSubscriptionsAsync(maxioCustomer.Id, customerReference, cancellationToken).ConfigureAwait(false);
                    var matchingSubscription = subscriptionsAfterConflict.FirstOrDefault(subscription =>
                        IsLiveState(subscription.State)
                        && string.Equals(subscription.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase));

                    if (matchingSubscription is not null)
                    {
                        return new SubscriptionResult
                        {
                            CustomerId = maxioCustomer.Id,
                            CustomerReference = customerReference,
                            Subscription = matchingSubscription,
                            AlreadyExisted = true
                        };
                    }
                }
            }

            if (createdSubscription is null)
            {
                throw lastConflict ?? new MaxioApiException(HttpStatusCode.BadGateway, string.Empty, Array.Empty<string>(), "Unable to create the Maxio subscription.");
            }

            _logger.LogInformation("Created Maxio subscription {SubscriptionId} for customer {CustomerReference} on plan {PlanHandle}.", createdSubscription.Id, customerReference, plan.Handle);
            return new SubscriptionResult
            {
                CustomerId = maxioCustomer.Id,
                CustomerReference = customerReference,
                Subscription = createdSubscription,
                AlreadyExisted = false
            };
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<SubscriptionInfo> CreateSubscriptionAsync(long customerId, string customerReference, MaxioProduct plan, string uniquenessToken, CancellationToken cancellationToken)
    {
        var subscriptionAttributes = new Dictionary<string, object?>
        {
            ["product_handle"] = plan.Handle,
            ["customer_id"] = customerId
        };

        if (!plan.RequireCreditCard)
        {
            subscriptionAttributes["payment_collection_method"] = "remittance";
        }

        var body = new Dictionary<string, object?>
        {
            ["subscription"] = subscriptionAttributes,
            ["uniqueness_token"] = uniquenessToken
        };

        var response = await _apiClient.PostAsync<MaxioSubscriptionResponse>("subscriptions.json", body, cancellationToken).ConfigureAwait(false);
        if (response.Subscription is null)
        {
            throw new MaxioApiException(HttpStatusCode.BadGateway, string.Empty, Array.Empty<string>(), "Maxio did not return a subscription when creating one.");
        }

        return MapSubscription(response.Subscription, customerId, customerReference);
    }

    private async Task<List<MaxioProduct>> GetProductsAsync(CancellationToken cancellationToken)
    {
        var familyHandle = _options.Value.ProductFamilyHandle;
        var path = $"product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json?per_page=200";
        var envelopes = await _apiClient.GetAsync<List<MaxioProductEnvelope>>(path, cancellationToken).ConfigureAwait(false);
        return envelopes
            .Where(envelope => envelope.Product is not null)
            .Select(envelope => envelope.Product!)
            .ToList();
    }

    private async Task<string?> TryGetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        try
        {
            var response = await _apiClient.GetAsync<MaxioSiteResponse>("site.json", cancellationToken).ConfigureAwait(false);
            return response.Site?.Currency;
        }
        catch (Exception ex) when (ex is MaxioApiException || ex is InvalidOperationException)
        {
            _logger.LogWarning(ex, "Unable to read Maxio site currency; continuing without it.");
            return null;
        }
    }

    private async Task<MaxioCustomer?> GetCustomerByReferenceAsync(string customerReference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(customerReference)}";
        var response = await _apiClient.GetOptionalAsync<MaxioCustomerResponse>(path, cancellationToken).ConfigureAwait(false);
        return response?.Customer;
    }

    private async Task<MaxioCustomer> CreateCustomerAsync(SubscriptionCustomer customer, CancellationToken cancellationToken)
    {
        var customerAttributes = new Dictionary<string, object?>
        {
            ["first_name"] = string.IsNullOrWhiteSpace(customer.FirstName) ? "eShopOnWeb" : customer.FirstName,
            ["last_name"] = string.IsNullOrWhiteSpace(customer.LastName) ? "Customer" : customer.LastName,
            ["email"] = customer.Email,
            ["reference"] = customer.Reference
        };

        var uniquenessTokens = new[]
        {
            BuildUniquenessToken("customer", customer.Reference),
            Guid.NewGuid().ToString("D")
        };

        MaxioApiException? lastConflict = null;
        foreach (var uniquenessToken in uniquenessTokens)
        {
            var body = new Dictionary<string, object?>
            {
                ["customer"] = customerAttributes,
                ["uniqueness_token"] = uniquenessToken
            };

            try
            {
                var response = await _apiClient.PostAsync<MaxioCustomerResponse>("customers.json", body, cancellationToken).ConfigureAwait(false);
                if (response.Customer is null)
                {
                    throw new MaxioApiException(HttpStatusCode.BadGateway, string.Empty, Array.Empty<string>(), "Maxio did not return a customer when creating one.");
                }

                _logger.LogInformation("Created Maxio customer {CustomerId} with reference {CustomerReference}.", response.Customer.Id, customer.Reference);
                return response.Customer;
            }
            catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict || ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                var existingCustomer = await GetCustomerByReferenceAsync(customer.Reference, cancellationToken).ConfigureAwait(false);
                if (existingCustomer is not null)
                {
                    return existingCustomer;
                }

                lastConflict = ex;
                if (ex.StatusCode != HttpStatusCode.Conflict)
                {
                    throw;
                }
            }
        }

        throw lastConflict ?? new MaxioApiException(HttpStatusCode.BadGateway, string.Empty, Array.Empty<string>(), "Unable to create the Maxio customer.");
    }

    private async Task<IReadOnlyList<SubscriptionInfo>> GetCustomerSubscriptionsAsync(long customerId, string customerReference, CancellationToken cancellationToken)
    {
        var envelopes = await _apiClient.GetAsync<List<MaxioSubscriptionEnvelope>>($"customers/{customerId}/subscriptions.json", cancellationToken).ConfigureAwait(false);
        return envelopes
            .Where(envelope => envelope.Subscription is not null)
            .Select(envelope => MapSubscription(envelope.Subscription!, customerId, customerReference))
            .ToList();
    }

    private static SubscriptionInfo MapSubscription(MaxioSubscription subscription, long customerId, string customerReference)
    {
        return new SubscriptionInfo
        {
            Id = subscription.Id,
            CustomerId = subscription.Customer?.Id ?? customerId,
            CustomerReference = subscription.Customer?.Reference ?? customerReference,
            ProductId = subscription.Product?.Id,
            ProductPricePointId = subscription.ProductPricePointId,
            PlanHandle = subscription.Product?.Handle ?? string.Empty,
            PlanName = subscription.Product?.Name ?? string.Empty,
            PriceInCents = subscription.ProductPriceInCents,
            Currency = subscription.Currency,
            Interval = subscription.Product?.Interval ?? 0,
            IntervalUnit = subscription.Product?.IntervalUnit ?? string.Empty,
            State = subscription.State ?? string.Empty,
            NextBillingDate = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CreatedAt = subscription.CreatedAt,
            ActivatedAt = subscription.ActivatedAt,
            TrialEndedAt = subscription.TrialEndedAt,
            ExpiresAt = subscription.ExpiresAt,
            CanceledAt = subscription.CanceledAt,
            BalanceInCents = subscription.BalanceInCents,
            Reference = subscription.Reference
        };
    }

    private static bool IsLiveState(string? state)
    {
        if (string.IsNullOrWhiteSpace(state))
        {
            return false;
        }

        return !state.Equals("canceled", StringComparison.OrdinalIgnoreCase)
            && !state.Equals("expired", StringComparison.OrdinalIgnoreCase)
            && !state.Equals("failed_to_create", StringComparison.OrdinalIgnoreCase)
            && !state.Equals("trial_ended", StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildUniquenessToken(string scope, string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{scope}:{key}"));
        return new Guid(hash.AsSpan(0, 16)).ToString("D");
    }
}
