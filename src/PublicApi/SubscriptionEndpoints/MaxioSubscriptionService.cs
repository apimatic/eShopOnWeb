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
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Maxio is the system of record: nothing is stored locally. The customer reference is the eShop user name
/// taken from the JWT; ownership of a subscription is proven only through that customer's own list.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const int PageSize = 200;
    private const int MaxPages = 10;
    private const string FallbackDefaultPlan = "eshop-pro";

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly Converge _converge;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        Converge converge, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _converge = converge;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<PlanCatalog> ListPlansAsync(CancellationToken ct) =>
        Guard(isWrite: false, ct, token => LoadCatalog(token));

    private async Task<PlanCatalog> LoadCatalog(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var complete = false;
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle!.Trim(),
                    Page = page,
                    PerPage = PageSize,
                }, cancellationToken: ct);
            foreach (var item in items)
            {
                var p = item.Product;
                if (p?.Handle is null || p.ArchivedAt is not null) continue;
                plans.Add(new PlanDto
                {
                    Handle = p.Handle,
                    Name = p.Name ?? p.Handle,
                    PriceInCents = p.PriceInCents ?? 0,
                    Price = (p.PriceInCents ?? 0) / 100m,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                });
            }
            if (items.Count < PageSize) { complete = true; break; }
        }
        return new PlanCatalog(plans, complete);
    }

    private async Task<string> RequirePlan(string? requested, CancellationToken ct)
    {
        var handle = string.IsNullOrWhiteSpace(requested)
            ? (string.IsNullOrWhiteSpace(_settings.DefaultPlanHandle) ? FallbackDefaultPlan : _settings.DefaultPlanHandle!.Trim())
            : requested.Trim();
        var catalog = await LoadCatalog(ct);
        if (catalog.Plans.Any(p => p.Handle == handle)) return handle;
        if (!catalog.IsComplete)
            throw new SubscriptionException(503, "The plan catalog could not be fully read; try again.");
        throw new SubscriptionException(422, $"'{handle}' is not an available subscription plan.");
    }

    // ---------------------------------------------------------------- reads

    public Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userName, CancellationToken ct) =>
        Guard(isWrite: false, ct, async token =>
        {
            var reference = Reference(userName);
            var customer = await FindCustomer(reference, token);
            if (customer?.Id is null) return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();
            var subs = await ListSubscriptions(customer.Id.Value, reference, token);
            return subs.Select(ToDto).ToList();
        });

    // ---------------------------------------------------------------- subscribe

    public Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, CancellationToken ct) =>
        Guard(isWrite: true, ct, async token =>
        {
            var reference = Reference(userName);
            var handle = await RequirePlan(planHandle, token);
            var customer = await EnsureCustomer(reference, token);
            var customerId = customer.Id ?? throw new SubscriptionException(502, "Billing returned a customer without an id.");

            var sub = await _converge.Once("sub|" + reference + "|" + handle,
                async t => (await ListSubscriptions(customerId, reference, t))
                    .FirstOrDefault(s => s.Product?.Handle == handle && !IsTerminal(s)),
                async t =>
                {
                    var created = await _client.Subscriptions.CreateSubscription(
                        new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = handle,
                                    CustomerReference = reference,
                                    // No card is captured: Maxio refuses a paid plan with no payment method on file under
                                    // automatic collection, so the shopper is invoiced (remittance) instead.
                                    PaymentCollectionMethod = CollectionMethod.Remittance,
                                },
                            },
                        }, cancellationToken: t);
                    return created.Subscription ?? throw new SubscriptionException(502, "Billing returned no subscription.");
                }, token);

            _logger.LogInformation("Subscribed user {Reference} to {Plan}: subscription {Id} {State}",
                reference, handle, sub.Id, sub.State?.Value);
            return ToDto(sub);
        });

    // ---------------------------------------------------------------- switch

    public Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string? planHandle, CancellationToken ct) =>
        Guard(isWrite: true, ct, async token =>
        {
            var reference = Reference(userName);
            if (string.IsNullOrWhiteSpace(planHandle))
                throw new SubscriptionException(400, "A plan handle is required.");
            var handle = await RequirePlan(planHandle, token);
            var (customerId, owned) = await RequireOwned(reference, subscriptionId, token);
            if (IsTerminal(owned))
                throw new SubscriptionException(409, "The subscription is not active and cannot be switched.");

            var sub = await _converge.Once("switch|" + reference + "|" + subscriptionId + "|" + handle,
                async t => (await ListSubscriptions(customerId, reference, t))
                    .FirstOrDefault(s => s.Id == subscriptionId && s.Product?.Handle == handle && !IsTerminal(s)),
                async t =>
                {
                    var migrated = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = handle },
                            },
                        }, cancellationToken: t);
                    return migrated.Subscription ?? throw new SubscriptionException(502, "Billing returned no subscription.");
                }, token);

            _logger.LogInformation("Switched subscription {Id} of {Reference} to {Plan}", subscriptionId, reference, handle);
            return ToDto(sub);
        });

    // ---------------------------------------------------------------- cancel

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct) =>
        Guard(isWrite: true, ct, async token =>
        {
            var reference = Reference(userName);
            var (customerId, owned) = await RequireOwned(reference, subscriptionId, token);
            if (owned.State == SubscriptionState.Canceled) return ToDto(owned);

            var sub = await _converge.Once("cancel|" + reference + "|" + subscriptionId,
                async t => (await ListSubscriptions(customerId, reference, t))
                    .FirstOrDefault(s => s.Id == subscriptionId && s.State == SubscriptionState.Canceled),
                async t =>
                {
                    var canceled = await _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t);
                    return canceled.Subscription ?? throw new SubscriptionException(502, "Billing returned no subscription.");
                }, token);

            _logger.LogInformation("Canceled subscription {Id} of {Reference}", subscriptionId, reference);
            return ToDto(sub);
        });

    // ---------------------------------------------------------------- helpers

    private async Task<(int CustomerId, Subscription Sub)> RequireOwned(string reference, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomer(reference, ct);
        if (customer?.Id is null) throw new SubscriptionException(404, "Subscription not found.");
        var sub = (await ListSubscriptions(customer.Id.Value, reference, ct)).FirstOrDefault(s => s.Id == subscriptionId);
        if (sub is null) throw new SubscriptionException(404, "Subscription not found.");
        return (customer.Id.Value, sub);
    }

    private static string Reference(string userName)
    {
        var r = userName?.Trim();
        if (string.IsNullOrEmpty(r)) throw new SubscriptionException(401, "Unknown caller.");
        return r;
    }

    private static bool IsTerminal(Subscription s) =>
        s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired || s.State == SubscriptionState.FailedToCreate;

    private async Task<Customer?> FindCustomer(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return r.Customer.Reference == reference ? r.Customer : null;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    private Task<Customer> EnsureCustomer(string reference, CancellationToken ct) =>
        _converge.Once("cust|" + reference,
            t => FindCustomer(reference, t),
            async t =>
            {
                if (!reference.Contains('@'))
                    throw new SubscriptionException(422, "The account has no e-mail style user name; a billing customer cannot be created.");
                var local = reference[..reference.IndexOf('@')];
                var created = await _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = string.IsNullOrWhiteSpace(local) ? "eShop" : local,
                                LastName = "Shopper",
                                Email = reference,
                                Reference = reference,
                            },
                        },
                    }, cancellationToken: t);
                return created.Customer;
            }, ct);

    private async Task<List<Subscription>> ListSubscriptions(int customerId, string reference, CancellationToken ct)
    {
        var rows = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return rows.Select(r => r.Subscription)
            .Where(s => s is not null && (s.Customer?.Reference is null || s.Customer.Reference == reference))
            .Select(s => s!)
            .ToList();
    }

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        PlanHandle = s.Product?.Handle ?? "",
        PlanName = s.Product?.Name ?? "",
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
        Price = (s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0) / 100m,
        State = s.State?.Value ?? "",
        NextBillingDate = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };

    /// <summary>
    /// One budget for the whole request. A read also stops when the caller hangs up; a write runs on the
    /// budget alone so a hang-up never cuts it after Maxio may have acted. All SDK failures are translated here.
    /// </summary>
    private async Task<T> Guard<T>(bool isWrite, CancellationToken callerAbort, Func<CancellationToken, Task<T>> call)
    {
        using var cts = isWrite
            ? new CancellationTokenSource()
            : CancellationTokenSource.CreateLinkedTokenSource(callerAbort);
        cts.CancelAfter(TimeSpan.FromSeconds(_settings.RequestBudgetSeconds));
        try
        {
            return await call(cts.Token);
        }
        catch (SubscriptionException) { throw; }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            throw Reject(ex, ex.Error.TryGetErrorListResponseModel(out var m) ? string.Join("; ", m.Errors) : null);
        }
        catch (ApiException<CreateCustomerError> ex) { throw Reject(ex, null); }
        catch (ApiException<MigrateSubscriptionProductError> ex)
        {
            throw Reject(ex, ex.Error.TryGetErrorListResponseModel(out var m) ? string.Join("; ", m.Errors) : null);
        }
        catch (ApiException ex) { throw Reject(ex, null); }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio did not answer in time");
            throw new SubscriptionException(504, "Billing did not answer in time; the outcome may be unknown, check your subscriptions.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new SubscriptionException(502, "Billing is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new SubscriptionException(502, "Billing is unavailable.", ex);
        }
        catch (OperationCanceledException) when (!callerAbort.IsCancellationRequested || isWrite)
        {
            throw new SubscriptionException(504, "The request exceeded its time budget.");
        }
    }

    private SubscriptionException Reject(ApiException ex, string? detail)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Maxio answered {Status} for {Method} {Uri}: {Detail}", status, ex.Method, ex.RequestUri, detail);
        if (ex is ResponseDeserializationException)
            return new SubscriptionException(status is >= 400 and < 500 && status != 401 && status != 403 && status != 429 ? status : 502,
                "Billing returned a response that could not be processed.", ex);
        return status switch
        {
            401 or 403 => new SubscriptionException(502, "Billing is unavailable.", ex),
            429 => new SubscriptionException(503, "Billing is temporarily unavailable.", ex),
            404 => new SubscriptionException(404, "Not found.", ex),
            >= 400 and < 500 => new SubscriptionException(status, detail is { Length: > 0 } ? "Billing refused the request: " + detail : "Billing refused the request.", ex),
            _ => new SubscriptionException(502, "Billing is unavailable.", ex),
        };
    }
}
