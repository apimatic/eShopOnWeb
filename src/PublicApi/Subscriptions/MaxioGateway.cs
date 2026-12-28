using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// The only place that touches the Maxio SDK. Every call passes a concurrency gate (Maxio allows a small number
/// of concurrent calls per site) and every SDK failure leaves as a <see cref="SubscriptionException"/>.
/// </summary>
public class MaxioGateway
{
    private const int PageSize = 200;
    private const int MaxPlanPages = 10;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly string _familyHandle;
    private readonly ILogger<MaxioGateway> _logger;
    private readonly SemaphoreSlim _gate = new(4, 4);

    public MaxioGateway(MaxioAdvancedBillingClient client, Microsoft.Extensions.Options.IOptions<MaxioSettings> settings,
        ILogger<MaxioGateway> logger)
    {
        _client = client;
        _familyHandle = settings.Value.ProductFamilyHandle!;
        _logger = logger;
    }

    public string FamilyHandle => _familyHandle;

    /// <summary>The plans the configured family offers (non-archived). IsComplete=false if the page cap stopped the walk.</summary>
    public Task<(IReadOnlyList<Product> Plans, bool IsComplete)> ListPlansAsync(CancellationToken ct) =>
        Run("ListProductsForProductFamily", async () =>
        {
            var plans = new List<Product>();
            for (var page = 1; page <= MaxPlanPages; page++)
            {
                var items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _familyHandle,
                        Page = page,
                        PerPage = PageSize,
                    }, cancellationToken: ct);
                plans.AddRange(items.Select(i => i.Product).Where(p => p.ArchivedAt is null));
                if (items.Count < PageSize) return ((IReadOnlyList<Product>)plans, true);
            }
            return ((IReadOnlyList<Product>)plans, false);
        }, ct);

    /// <summary>Null only when Maxio answers 404 for the reference.</summary>
    public async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            return await Run("ReadCustomerByReference", async () =>
            {
                var r = await _client.Customers.ReadCustomerByReference(
                    new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
                    cancellationToken: ct);
                // a match carries the key we sent
                return string.Equals(r.Customer.Reference, reference, StringComparison.Ordinal) ? r.Customer : null;
            }, ct);
        }
        catch (SubscriptionException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    public Task<Customer> CreateCustomerAsync(string reference, string email, string firstName, string lastName, CancellationToken ct) =>
        Run("CreateCustomer", async () =>
        {
            try
            {
                var r = await _client.Customers.CreateCustomer(
                    new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = firstName,
                                LastName = lastName,
                                Email = email,
                                Reference = reference,
                            },
                        },
                    }, cancellationToken: ct);
                return r.Customer;
            }
            catch (ApiException<CreateCustomerError> ex) when (ex.Error.TryGetCustomerErrorResponseModel(out var body))
            {
                throw new SubscriptionException((int)ex.StatusCode, "Maxio rejected the customer: " + body.ToString(), false, ex);
            }
        }, ct);

    public Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct) =>
        Run("ListCustomerSubscriptions", async () =>
        {
            var r = await _client.Customers.ListCustomerSubscriptions(
                new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: ct);
            return (IReadOnlyList<Subscription>)r.Where(s => s.Subscription is not null).Select(s => s.Subscription!).ToList();
        }, ct);

    public Task<Subscription> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct) =>
        Run("ReadSubscription", async () =>
        {
            var r = await _client.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: ct);
            return r.Subscription ?? throw new SubscriptionException(502, "Billing provider returned an empty subscription.", false);
        }, ct);

    public Task<Subscription> CreateSubscriptionAsync(int customerId, string planHandle, CancellationToken ct) =>
        Run("CreateSubscription", async () =>
        {
            try
            {
                var r = await _client.Subscriptions.CreateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            // No card is captured here: remittance = Maxio invoices the customer rather than charging a stored payment method.
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance,
                            },
                        },
                    }, cancellationToken: ct);
                return r.Subscription ?? throw new SubscriptionException(502, "Billing provider returned an empty subscription.", true);
            }
            catch (ApiException<CreateSubscriptionError> ex) when (ex.Error.TryGetErrorListResponseModel(out var body))
            {
                throw new SubscriptionException((int)ex.StatusCode, "Maxio refused the subscription: " + string.Join("; ", body.Errors), false, ex);
            }
        }, ct);

    public Task<Subscription> MigrateAsync(int subscriptionId, string planHandle, CancellationToken ct) =>
        Run("MigrateSubscriptionProduct", async () =>
        {
            try
            {
                var r = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = planHandle, PreservePeriod = true },
                        },
                    }, cancellationToken: ct);
                return r.Subscription ?? throw new SubscriptionException(502, "Billing provider returned an empty subscription.", true);
            }
            catch (ApiException<MigrateSubscriptionProductError> ex) when (ex.Error.TryGetErrorListResponseModel(out var body))
            {
                throw new SubscriptionException((int)ex.StatusCode, "Maxio refused the plan switch: " + string.Join("; ", body.Errors), false, ex);
            }
        }, ct);

    public Task<Subscription> CancelAsync(int subscriptionId, CancellationToken ct) =>
        Run("CancelSubscription", async () =>
        {
            try
            {
                var r = await _client.SubscriptionStatus.CancelSubscription(
                    new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                    cancellationToken: ct);
                return r.Subscription ?? throw new SubscriptionException(502, "Billing provider returned an empty subscription.", true);
            }
            catch (ApiException<CancelSubscriptionError> ex)
            {
                throw new SubscriptionException((int)ex.StatusCode, $"Maxio refused the cancellation (HTTP {(int)ex.StatusCode}).", false, ex);
            }
        }, ct);

    /// <summary>Gate + translation of every non-domain failure into a caller-safe SubscriptionException.</summary>
    private async Task<T> Run<T>(string operation, Func<Task<T>> call, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return await call();
        }
        catch (SubscriptionException)
        {
            throw;
        }
        catch (ApiException<RawError> ex)
        {
            throw Translate(operation, ex, ex.StatusCode);
        }
        catch (ResponseDeserializationException ex)
        {
            var success = (int)ex.StatusCode is >= 200 and < 300;
            _logger.LogError(ex, "Maxio {Operation} returned an unreadable body (HTTP {Status})", operation, (int)ex.StatusCode);
            throw new SubscriptionException(success ? 502 : MapStatus((int)ex.StatusCode),
                "The billing provider returned a response that could not be processed.", success, ex);
        }
        catch (ApiException ex)
        {
            throw Translate(operation, ex, ex.StatusCode);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "Maxio {Operation} timed out", operation);
            throw new SubscriptionException(504, "The billing provider did not answer in time.", true, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio {Operation} unreachable", operation);
            throw new SubscriptionException(502, "The billing provider is unreachable.", true, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or not applicable for {Operation}", operation);
            throw new SubscriptionException(502, "The billing provider is unavailable.", false, ex);
        }
        finally
        {
            _gate.Release();
        }
    }

    private SubscriptionException Translate(string operation, ApiException ex, HttpStatusCode status)
    {
        var code = (int)status;
        _logger.LogWarning("Maxio {Operation} failed with HTTP {Status}", operation, code);
        return new SubscriptionException(MapStatus(code),
            code == 404 ? "Not found at the billing provider." : $"The billing provider answered HTTP {code}.", false, ex);
    }

    // 401/403/429 and 5xx are ours/unknown (502); other 4xx are the caller's to act on.
    private static int MapStatus(int code) => code switch
    {
        401 or 403 or 429 => 502,
        404 => 404,
        >= 400 and < 500 => code,
        _ => 502,
    };
}
