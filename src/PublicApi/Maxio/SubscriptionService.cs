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
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class SubscriptionService : ISubscriptionService
{
    private const int PER_PAGE = 200;
    private const int MAX_PAGES = 50;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, Converge converge,
        IOptions<MaxioSettings> settings, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _converge = converge;
        _settings = settings.Value;
        _logger = logger;
    }

    // ---- reads ---------------------------------------------------------------------------------

    public Task<IReadOnlyList<PlanDto>> ListPlansAsync(CancellationToken ct) =>
        Run("list plans", read: true, ct, async token =>
            (IReadOnlyList<PlanDto>)(await LoadOfferedPlans(token)).Select(ToPlan).ToList());

    public Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(Shopper shopper, CancellationToken ct) =>
        Run("list subscriptions", read: true, ct, async token =>
        {
            var customer = await FindCustomer(shopper.UserId, token);
            if (customer?.Id is not int customerId)
                return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();
            var subs = await ListSubscriptions(customerId, token);
            return subs.Select(ToDto).ToList();
        });

    // ---- writes --------------------------------------------------------------------------------

    public Task<SubscriptionDto> SubscribeAsync(Shopper shopper, string planHandle, CancellationToken ct) =>
        Run("subscribe", read: false, ct, async token =>
        {
            planHandle = RequireHandle(planHandle);
            var plan = (await LoadOfferedPlans(token)).FirstOrDefault(p => p.Handle == planHandle)
                ?? throw new SubscriptionException((int)HttpStatusCode.BadRequest, "Unknown subscription plan.");

            var sub = await _converge.Once($"sub:{shopper.UserId}:{plan.Handle}",
                find: async t => await FindLiveSubscription(shopper, plan.Handle!, t),
                write: async t =>
                {
                    var customerId = await EnsureCustomer(shopper, t);
                    SubscriptionResponse response;
                    try
                    {
                        response = await _client.Subscriptions.CreateSubscription(
                            new CreateSubscriptionOperationRequest
                            {
                                Body = new CreateSubscriptionRequest
                                {
                                    Subscription = new CreateSubscription
                                    {
                                        ProductHandle = plan.Handle,
                                        CustomerId = customerId,
                                        // No card is captured by this storefront: the customer pays by invoice (remittance).
                                        PaymentCollectionMethod = CollectionMethod.Remittance
                                    }
                                }
                            }, cancellationToken: t);
                    }
                    catch (ApiException<CreateSubscriptionError> ex)
                    {
                        LogProviderBody("create subscription", ex.StatusCode, ex.Error.Match(
                            onErrorListResponseModel: e => string.Join("; ", e.Errors),
                            otherwise: raw => raw.ReadAsString()));
                        throw;
                    }
                    return response.Subscription ?? throw new SubscriptionException(502, "Billing provider returned no subscription.");
                }, token);

            _logger.LogInformation("Subscribe: user {UserId} holds subscription {SubscriptionId} on plan {Plan}",
                shopper.UserId, sub.Id, plan.Handle);
            return ToDto(sub);
        });

    public Task<SubscriptionDto> SwitchAsync(Shopper shopper, int subscriptionId, string planHandle, CancellationToken ct) =>
        Run("switch plan", read: false, ct, async token =>
        {
            planHandle = RequireHandle(planHandle);
            var plan = (await LoadOfferedPlans(token)).FirstOrDefault(p => p.Handle == planHandle)
                ?? throw new SubscriptionException((int)HttpStatusCode.BadRequest, "Unknown subscription plan.");

            var sub = await _converge.Once($"subid:{subscriptionId}",
                find: async t =>
                {
                    var current = await ReadOwned(shopper, subscriptionId, t);
                    if (!IsLive(current))
                        throw new SubscriptionException((int)HttpStatusCode.Conflict, "Subscription is not active.");
                    return current.Product?.Handle == plan.Handle ? current : null;
                },
                write: async t =>
                {
                    SubscriptionResponse response;
                    try
                    {
                        response = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                            new MigrateSubscriptionProductRequest
                            {
                                SubscriptionId = subscriptionId,
                                Body = new SubscriptionProductMigrationRequest
                                {
                                    Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                                }
                            }, cancellationToken: t);
                    }
                    catch (ApiException<MigrateSubscriptionProductError> ex)
                    {
                        LogProviderBody("migrate subscription", ex.StatusCode, ex.Error.Match(
                            onErrorListResponseModel: e => string.Join("; ", e.Errors),
                            otherwise: raw => raw.ReadAsString()));
                        throw;
                    }
                    return response.Subscription ?? throw new SubscriptionException(502, "Billing provider returned no subscription.");
                }, token);

            _logger.LogInformation("Switch: user {UserId} subscription {SubscriptionId} is on plan {Plan}",
                shopper.UserId, subscriptionId, plan.Handle);
            return ToDto(sub);
        });

    public Task<SubscriptionDto> CancelAsync(Shopper shopper, int subscriptionId, CancellationToken ct) =>
        Run("cancel", read: false, ct, async token =>
        {
            var sub = await _converge.Once($"subid:{subscriptionId}",
                find: async t =>
                {
                    var current = await ReadOwned(shopper, subscriptionId, t);
                    return current.State == SubscriptionState.Canceled ? current : null;
                },
                write: async t =>
                {
                    var response = await _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t);
                    return response.Subscription ?? throw new SubscriptionException(502, "Billing provider returned no subscription.");
                }, token);

            _logger.LogInformation("Cancel: user {UserId} subscription {SubscriptionId} is {State}",
                shopper.UserId, subscriptionId, sub.State);
            return ToDto(sub);
        });

    // ---- Maxio lookups -------------------------------------------------------------------------

    /// <summary>The offered set: every non-archived plan of the configured family. Fails rather than returning a partial list.</summary>
    private async Task<List<Product>> LoadOfferedPlans(CancellationToken ct)
    {
        var plans = new List<Product>();
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PER_PAGE
                }, cancellationToken: ct);
            if (items.Count == 0) return plans;
            plans.AddRange(items.Select(i => i.Product)
                .Where(p => p is { Handle: not null, ArchivedAt: null })!);
        }
        throw new SubscriptionException(502, "Billing catalog could not be read completely.");
    }

    private async Task<Customer?> FindCustomer(string userId, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = userId }, cancellationToken: ct);
            // A match must carry the reference we sent.
            return response.Customer is { } c && c.Reference == userId ? c : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomer(Shopper shopper, CancellationToken ct)
    {
        var customer = await _converge.Once($"cust:{shopper.UserId}",
            find: t => FindCustomer(shopper.UserId, t),
            write: async t =>
            {
                var local = shopper.Email.Contains('@') ? shopper.Email[..shopper.Email.IndexOf('@')] : shopper.Email;
                var response = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                            LastName = "eShopOnWeb",
                            Email = shopper.Email,
                            Reference = shopper.UserId
                        }
                    }
                }, cancellationToken: t);
                return response.Customer ?? throw new SubscriptionException(502, "Billing provider returned no customer.");
            }, ct);
        return customer.Id ?? throw new SubscriptionException(502, "Billing provider returned no customer id.");
    }

    private async Task<List<Subscription>> ListSubscriptions(int customerId, CancellationToken ct)
    {
        var response = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return response.Select(r => r.Subscription)
            .Where(s => s is { Id: not null, Product: not null }
                        && s.Product!.ProductFamily?.Handle == _settings.ProductFamilyHandle)
            .ToList()!;
    }

    private async Task<Subscription?> FindLiveSubscription(Shopper shopper, string planHandle, CancellationToken ct)
    {
        var customer = await FindCustomer(shopper.UserId, ct);
        if (customer?.Id is not int customerId) return null;
        return (await ListSubscriptions(customerId, ct))
            .FirstOrDefault(s => s.Product!.Handle == planHandle && IsLive(s));
    }

    /// <summary>Reads a subscription and requires that it belongs to the caller; otherwise it does not exist as far as they know.</summary>
    private async Task<Subscription> ReadOwned(Shopper shopper, int subscriptionId, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct);
            var sub = response.Subscription;
            if (sub?.Customer?.Reference != shopper.UserId)
            {
                _logger.LogWarning("Ownership check failed: user {UserId} asked for subscription {SubscriptionId}",
                    shopper.UserId, subscriptionId);
                throw NotFound();
            }
            return sub;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw NotFound();
        }
    }

    // ---- helpers ----

    /// <summary>Provider error text goes to our logs only, never to the caller.</summary>
    private void LogProviderBody(string operation, HttpStatusCode status, string body) =>
        _logger.LogWarning("Maxio {Operation} answered {Status}: {Body}", operation, (int)status,
            body.Length > 500 ? body[..500] : body);

    private static SubscriptionException NotFound() => new((int)HttpStatusCode.NotFound, "Subscription not found.");

    private static string RequireHandle(string? handle) =>
        string.IsNullOrWhiteSpace(handle)
            ? throw new SubscriptionException((int)HttpStatusCode.BadRequest, "A plan handle is required.")
            : handle.Trim();

    private static bool IsLive(Subscription s) =>
        s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing;

    private static PlanDto ToPlan(Product p) => new()
    {
        Handle = p.Handle!,
        Name = p.Name ?? p.Handle!,
        PriceInCents = p.PriceInCents ?? 0,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value
    };

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        PlanHandle = s.Product?.Handle ?? "",
        PlanName = s.Product?.Name ?? "",
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
        State = s.State?.Value ?? "",
        NextBillingDate = s.NextAssessmentAt,
        CanceledAt = s.CanceledAt
    };

    /// <summary>
    /// Single boundary: applies the whole-call budget (reads also stop when the caller hangs up; writes do not,
    /// so a hang-up never cuts a write the provider may already be carrying out) and turns every SDK failure
    /// into a SubscriptionException with a caller-safe message.
    /// </summary>
    private async Task<T> Run<T>(string operation, bool read, CancellationToken requestAborted, Func<CancellationToken, Task<T>> body)
    {
        using var cts = read
            ? CancellationTokenSource.CreateLinkedTokenSource(requestAborted)
            : new CancellationTokenSource();
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (SubscriptionException)
        {
            throw;
        }
        catch (ApiException ex)
        {
            // Covers ApiException<TError> (typed and raw) and ResponseDeserializationException.
            _logger.LogWarning(ex, "Maxio refused or could not be read during {Operation} (HTTP {Status})", operation, (int)ex.StatusCode);
            var status = (int)ex.StatusCode;
            throw status switch
            {
                422 => new SubscriptionException(422, "The billing provider refused the request.", ex),
                429 => new SubscriptionException(503, "Billing is temporarily unavailable.", ex),
                _ => new SubscriptionException(502, "Billing provider error.", ex)
            };
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "Maxio timed out during {Operation}", operation);
            throw new SubscriptionException(504, "The billing provider did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio unreachable during {Operation}", operation);
            throw new SubscriptionException(502, "The billing provider is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected during {Operation}", operation);
            throw new SubscriptionException(502, "Billing provider error.", ex);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested && cts.IsCancellationRequested)
        {
            throw new SubscriptionException(504, "The billing provider did not answer in time.");
        }
    }
}
