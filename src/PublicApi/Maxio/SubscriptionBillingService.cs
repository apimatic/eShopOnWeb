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
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Subscription billing on top of Maxio Advanced Billing (the system of record).
/// No local state: repeats are settled against Maxio's own records via <see cref="Converge"/>.
/// </summary>
public class SubscriptionBillingService : ISubscriptionBillingService
{
    private const int PerPage = 200;
    private const int MaxPlanPages = 10;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(MaxioAdvancedBillingClient client, Converge converge,
        IOptions<MaxioSettings> settings, ILogger<SubscriptionBillingService> logger)
    {
        _client = client;
        _converge = converge;
        _settings = settings.Value;
        _logger = logger;
    }

    // ---------- plans ----------

    public Task<PlanListResult> ListPlansAsync(CancellationToken ct) =>
        Read(async token =>
        {
            var (products, truncated) = await LoadOfferedProductsAsync(token);
            return new PlanListResult { Plans = products.Select(ToPlan).ToList(), Truncated = truncated };
        }, ct);

    private async Task<(List<Product> Products, bool Truncated)> LoadOfferedProductsAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct);
            all.AddRange(items.Select(i => i.Product).Where(p => p is not null && p.ArchivedAt is null)!);
            if (items.Count < PerPage) return (all, false);
        }
        return (all, true);
    }

    /// <summary>Invariant: a plan handle is acceptable only if it is one of the family's live plans.</summary>
    private async Task<Product> RequireOfferedPlanAsync(string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "A plan handle is required.");
        var (products, truncated) = await LoadOfferedProductsAsync(ct);
        var plan = products.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (truncated)
            throw new BillingException(503, "The plan catalogue could not be read completely; try again later.");
        throw new BillingException(400, $"'{planHandle}' is not an available subscription plan.");
    }

    // ---------- subscribe ----------

    public Task<SubscriptionDto> SubscribeAsync(BillingUser user, string planHandle, CancellationToken ct) =>
        Write(async token =>
        {
            var plan = await RequireOfferedPlanAsync(planHandle, token);
            if (plan.RequireCreditCard == true)
                throw new BillingException(422, "This plan requires a payment method, which is not supported here.");

            var customer = await EnsureCustomerAsync(user, token);
            var customerId = customer.Id!.Value;

            var subscription = await _converge.Once<SubscriptionResponse>(
                $"sub:{user.Reference}:{plan.Handle}",
                async t => (await ListCustomerSubscriptionsAsync(customerId, t))
                    .FirstOrDefault(s => IsLive(s) && s.Subscription?.Product?.Handle == plan.Handle),
                async t =>
                {
                    var created = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                // No card is captured: the customer is invoiced (business-rules createSubscription.40)
                                // instead of being charged automatically, so no payment method is needed.
                                PaymentCollectionMethod = CollectionMethod.Remittance,
                            }
                        }
                    }, cancellationToken: t);
                    _logger.LogInformation("Created Maxio subscription {SubscriptionId} for {User} on {Plan}",
                        created.Subscription?.Id, user.Reference, plan.Handle);
                    return created;
                }, token);

            if (!IsLive(subscription))
                throw new BillingException(422, $"The subscription was not activated (state: {subscription.Subscription?.State}).");
            return ToDto(subscription.Subscription!);
        }, ct);

    private async Task<Customer> EnsureCustomerAsync(BillingUser user, CancellationToken ct)
    {
        var customer = await _converge.Once<CustomerResponse>(
            $"cust:{user.Reference}",
            async t => await FindCustomerAsync(user.Reference, t),
            async t =>
            {
                var (first, last) = SplitName(user);
                var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = first,
                            LastName = last,
                            Email = user.Email,
                            Reference = user.Reference,
                        }
                    }
                }, cancellationToken: t);
                _logger.LogInformation("Created Maxio customer {CustomerId} for {User}", created.Customer?.Id, user.Reference);
                return created;
            }, ct);

        if (customer.Customer?.Id is null)
            throw new BillingException(502, "Billing provider returned a customer without an id.");
        return customer.Customer;
    }

    private async Task<CustomerResponse?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var found = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            // A match carries the key we sent.
            return string.Equals(found.Customer?.Reference, reference, StringComparison.Ordinal) ? found : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;   // documented empty answer
        }
    }

    // The app holds no first/last name for a shopper: derive them from the e-mail local part.
    private static (string First, string Last) SplitName(BillingUser user)
    {
        var local = (user.Email.Contains('@') ? user.Email[..user.Email.IndexOf('@')] : user.Email);
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        string Cap(string s) => char.ToUpperInvariant(s[0]) + s[1..];
        var first = parts.Length > 0 ? Cap(parts[0]) : "Shopper";
        var last = parts.Length > 1 ? string.Join(' ', parts.Skip(1).Select(Cap)) : "Customer";
        return (first, last);
    }

    // ---------- list ----------

    public Task<IReadOnlyList<SubscriptionDto>> ListSubscriptionsAsync(string userReference, CancellationToken ct) =>
        Read<IReadOnlyList<SubscriptionDto>>(async token =>
        {
            var customer = await FindCustomerAsync(userReference, token);
            if (customer?.Customer?.Id is not { } id) return Array.Empty<SubscriptionDto>();
            var subs = await ListCustomerSubscriptionsAsync(id, token);
            return subs.Where(s => s.Subscription is not null).Select(s => ToDto(s.Subscription!)).ToList();
        }, ct);

    private async Task<IReadOnlyList<SubscriptionResponse>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct) =>
        await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);

    // ---------- switch ----------

    public Task<SubscriptionDto> SwitchPlanAsync(string userReference, int subscriptionId, string planHandle, CancellationToken ct) =>
        Write(async token =>
        {
            var plan = await RequireOfferedPlanAsync(planHandle, token);
            await RequireOwnedAsync(userReference, subscriptionId, token);

            var result = await _converge.Once<SubscriptionResponse>(
                $"switch:{subscriptionId}:{plan.Handle}",
                async t =>
                {
                    var current = await ReadSubscriptionAsync(subscriptionId, t);
                    return current is not null && IsLive(current) && current.Subscription?.Product?.Handle == plan.Handle ? current : null;
                },
                async t =>
                {
                    var migrated = await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                        }
                    }, cancellationToken: t);
                    _logger.LogInformation("Switched Maxio subscription {SubscriptionId} of {User} to {Plan}",
                        subscriptionId, userReference, plan.Handle);
                    return migrated;
                }, token);
            return ToDto(result.Subscription!);
        }, ct);

    // ---------- cancel ----------

    public Task<SubscriptionDto> CancelAsync(string userReference, int subscriptionId, CancellationToken ct) =>
        Write(async token =>
        {
            await RequireOwnedAsync(userReference, subscriptionId, token);

            var result = await _converge.Once<SubscriptionResponse>(
                $"cancel:{subscriptionId}",
                async t =>
                {
                    var current = await ReadSubscriptionAsync(subscriptionId, t);
                    return current?.Subscription?.State == SubscriptionState.Canceled ? current : null;
                },
                async t =>
                {
                    var canceled = await _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t);
                    _logger.LogInformation("Canceled Maxio subscription {SubscriptionId} of {User}", subscriptionId, userReference);
                    return canceled;
                }, token);
            return ToDto(result.Subscription!);
        }, ct);

    /// <summary>Invariant: a subscription id is acted on only if it belongs to the caller's customer (else: not found).</summary>
    private async Task RequireOwnedAsync(string userReference, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(userReference, ct);
        var subscription = customer?.Customer?.Id is null ? null : await ReadSubscriptionAsync(subscriptionId, ct);
        if (subscription?.Subscription?.Customer?.Id is not { } owner || owner != customer!.Customer!.Id)
            throw new BillingException(404, "Subscription not found.");
    }

    private async Task<SubscriptionResponse?> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            return await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    // ---------- mapping ----------

    private static bool IsLive(SubscriptionResponse s)
    {
        var state = s.Subscription?.State;
        return state is not null && state != SubscriptionState.Canceled && state != SubscriptionState.Expired
               && state != SubscriptionState.FailedToCreate;
    }

    private static PlanDto ToPlan(Product p) => new()
    {
        Handle = p.Handle,
        Name = p.Name,
        Description = p.Description,
        PriceInCents = p.PriceInCents,
        Price = p.PriceInCents / 100m,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
    };

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        SubscriptionId = s.Id,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.Product?.PriceInCents ?? s.ProductPriceInCents,
        Price = (s.Product?.PriceInCents ?? s.ProductPriceInCents) / 100m,
        State = s.State?.Value,
        NextBillingDate = s.NextAssessmentAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };

    // ---------- boundary: budget + one error ladder ----------

    /// <summary>A read: bounded by the budget and the caller's own cancellation.</summary>
    private async Task<T> Read<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(_settings.CallBudgetSeconds));
        return await Translate(call, cts.Token);
    }

    /// <summary>A write: bounded by the budget alone, so a caller hanging up never cuts a write Maxio may be carrying out.</summary>
    private async Task<T> Write<T>(Func<CancellationToken, Task<T>> call, CancellationToken _)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(_settings.CallBudgetSeconds));
        return await Translate(call, cts.Token);
    }

    private async Task<T> Translate<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        try
        {
            return await call(ct);
        }
        catch (BillingException)
        {
            throw;
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            throw Refused(ex, ex.Error.TryGetErrorListResponseModel(out var m) ? m : null);
        }
        catch (ApiException<MigrateSubscriptionProductError> ex)
        {
            throw Refused(ex, ex.Error.TryGetErrorListResponseModel(out var m) ? m : null);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            throw Refused(ex, null);
        }
        catch (ApiException<CancelSubscriptionError> ex)
        {
            throw Refused(ex, ex.Error.TryGetCancelSubscriptionErrorResponse(out var m)
                ? m.TryGetErrorListResponseModel(out var l) ? l : null
                : null);
        }
        catch (ResponseDeserializationException ex)
        {
            // 2xx: the outcome is unknown; otherwise the provider rejected and only the detail is lost.
            _logger.LogWarning(ex, "Maxio returned an unreadable body ({Status})", (int)ex.StatusCode);
            throw new BillingException(502,
                "The billing provider returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            throw Refused(ex, null);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "Maxio did not answer within {Timeout}", ex.Timeout);
            throw new BillingException(504, "The billing provider did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio unreachable");
            throw new BillingException(502, "The billing provider is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or were not applied");
            throw new BillingException(502, "The billing provider is not available.", ex);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing operation exceeded its time budget.");
        }
    }

    private BillingException Refused(ApiException ex, ErrorListResponseModel? errors)
    {
        var status = (int)ex.StatusCode;
        var detail = errors is { Errors.Count: > 0 } ? string.Join(" ", errors.Errors) : null;
        _logger.LogWarning("Maxio refused {Method} {Status}: {Detail}", ex.Method, status, detail ?? "(no detail)");
        return status switch
        {
            401 or 403 => new BillingException(502, "The billing provider is not available.", ex),   // our credentials, not the caller's fault
            429 => new BillingException(503, "The billing provider is busy; try again shortly.", ex),
            404 => new BillingException(404, detail ?? "Not found at the billing provider.", ex),
            >= 400 and < 500 => new BillingException(status, detail ?? "The billing provider rejected the request.", ex),
            _ => new BillingException(502, "The billing provider failed to process the request.", ex),
        };
    }
}
