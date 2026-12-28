using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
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

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The only class that talks to Maxio Advanced Billing. Maxio is the system of record; nothing is stored locally.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45); // total per HTTP request, all SDK calls
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 }; // resends are owned by Converge

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly MaxioOptions _options;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, Converge converge,
        IOptions<MaxioOptions> options, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _converge = converge;
        _options = options.Value;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<PlanCatalog> GetPlansAsync(CancellationToken ct) =>
        Guard(ct, (read, _) => LoadPlansAsync(read));

    private async Task<PlanCatalog> LoadPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var complete = false;
        for (var page = 1; page <= MaxPages; page++)
        {
            var rows = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _options.ProductFamilyHandle!.Trim(),
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct);
            foreach (var row in rows)
            {
                var p = row.Product;
                if (string.IsNullOrEmpty(p.Handle)) continue;
                plans.Add(new PlanDto
                {
                    Handle = p.Handle!,
                    Name = p.Name,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents ?? 0,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                });
            }
            if (rows.Count < PerPage) { complete = true; break; }
        }
        return new PlanCatalog { Plans = plans, IsComplete = complete };
    }

    /// <summary>INV-1/INV-2: a plan handle must be one the configured family lists.</summary>
    private async Task<string> RequirePlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new SubscriptionException(400, "A plan handle is required (see GET /api/subscription-plans).");
        handle = handle.Trim();
        var catalog = await LoadPlansAsync(ct);
        var match = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (match is not null) return match.Handle;
        if (!catalog.IsComplete)
            throw new SubscriptionException(503, "The plan catalog could not be fully read; try again shortly.");
        throw new SubscriptionException(400, $"Unknown plan '{handle}'. Available plans: {string.Join(", ", catalog.Plans.Select(p => p.Handle))}.");
    }

    // ---------------------------------------------------------------- reads

    public Task<IReadOnlyList<SubscriptionDto>> GetSubscriptionsAsync(string userName, CancellationToken ct) =>
        Guard(ct, async (read, _) =>
        {
            var customer = await FindCustomerAsync(Reference(userName), read);
            if (customer?.Id is not int id) return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();
            var subs = await ListSubscriptionsAsync(id, read);
            return subs.Select(ToDto).ToList();
        });

    // ---------------------------------------------------------------- subscribe

    public Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, CancellationToken ct) =>
        Guard(ct, async (read, write) =>
        {
            var plan = await RequirePlanAsync(planHandle, read);
            var customerRef = Reference(userName);
            var customer = await EnsureCustomerAsync(customerRef, userName, read, write);
            if (customer.Id is not int customerId)
                throw new SubscriptionException(502, "Billing system returned an unreadable customer.");

            var subRef = $"eshop-sub:{customerRef}:{plan}";
            var sub = await _converge.Once($"sub:{subRef}",
                // Already holding this plan is the success.
                async c => (await ListSubscriptionsAsync(customerId, c))
                    .FirstOrDefault(s => s.Product?.Handle == plan && !IsTerminal(s)),
                async c => (await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan,
                            CustomerId = customerId,
                            Reference = subRef,
                            // No card is captured (the plans do not require a payment method): bill by invoice/remittance.
                            PaymentCollectionMethod = CollectionMethod.Remittance,
                        },
                    },
                }, NoRetry, c)).Subscription
                    ?? throw new SubscriptionException(502, "Billing system returned an empty subscription."),
                read, write);
            _logger.LogInformation("Subscribe settled: subscription {SubscriptionId} plan {Plan} state {State} user {User}",
                sub.Id, plan, sub.State?.Value, Hash(customerRef));
            return ToDto(sub);
        }, Detail);

    // ---------------------------------------------------------------- switch

    public Task<SubscriptionDto> SwitchPlanAsync(string userName, int subscriptionId, string? planHandle, CancellationToken ct) =>
        Guard(ct, async (read, write) =>
        {
            var plan = await RequirePlanAsync(planHandle, read);
            var (customerId, owned) = await RequireOwnedAsync(userName, subscriptionId, read);
            if (IsTerminal(owned))
                throw new SubscriptionException(409, "The subscription is no longer active and cannot be switched.");

            var sub = await _converge.Once($"switch:{subscriptionId}:{plan}",
                async c => (await ListSubscriptionsAsync(customerId, c))
                    .FirstOrDefault(s => s.Id == subscriptionId && s.Product?.Handle == plan),
                async c => (await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan },
                    },
                }, NoRetry, c)).Subscription
                    ?? throw new SubscriptionException(502, "Billing system returned an empty subscription."),
                read, write);
            _logger.LogInformation("Switch settled: subscription {SubscriptionId} now on {Plan}", subscriptionId, plan);
            return ToDto(sub);
        }, Detail);

    // ---------------------------------------------------------------- cancel

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct) =>
        Guard(ct, async (read, write) =>
        {
            var (customerId, _) = await RequireOwnedAsync(userName, subscriptionId, read);
            var sub = await _converge.Once($"cancel:{subscriptionId}",
                async c => (await ListSubscriptionsAsync(customerId, c))
                    .FirstOrDefault(s => s.Id == subscriptionId && IsCanceled(s)),
                async c => (await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
                {
                    SubscriptionId = subscriptionId,
                }, NoRetry, c)).Subscription
                    ?? throw new SubscriptionException(502, "Billing system returned an empty subscription."),
                read, write);
            _logger.LogInformation("Cancel settled: subscription {SubscriptionId} state {State}", subscriptionId, sub.State?.Value);
            return ToDto(sub);
        }, Detail);

    // ---------------------------------------------------------------- customers / ownership

    private async Task<Customer> EnsureCustomerAsync(string reference, string userName, CancellationToken read, CancellationToken write) =>
        await _converge.Once($"cust:{reference}",
            c => FindCustomerAsync(reference, c),
            async c =>
            {
                var local = userName.Contains('@') ? userName[..userName.IndexOf('@')] : userName;
                var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "eShop" : local,
                            LastName = "Shopper",
                            Email = userName.Contains('@') ? userName.Trim() : $"{reference}@users.eshop.invalid",
                            Reference = reference,
                        },
                    },
                }, NoRetry, c);
                _logger.LogInformation("Maxio customer created for user {User}", Hash(reference));
                return created.Customer;
            }, read, write);

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return r.Customer.Reference == reference ? r.Customer : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var rows = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return rows.Select(r => r.Subscription).Where(s => s is not null).Select(s => s!).ToList();
    }

    /// <summary>INV-3: the subscription must belong to the caller's own Maxio customer.</summary>
    private async Task<(int CustomerId, Subscription Sub)> RequireOwnedAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(Reference(userName), ct);
        if (customer?.Id is int id)
        {
            var owned = (await ListSubscriptionsAsync(id, ct)).FirstOrDefault(s => s.Id == subscriptionId);
            if (owned is not null) return (id, owned);
        }
        throw new SubscriptionException(404, "Subscription not found.");
    }

    // ---------------------------------------------------------------- helpers

    private static string Reference(string userName) => userName.Trim().ToLowerInvariant();

    private static bool IsCanceled(Subscription s) => s.State?.Value == "canceled";

    private static bool IsTerminal(Subscription s) => s.State?.Value is "canceled" or "expired" or "failed_to_create";

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..8].ToLowerInvariant();

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        State = s.State?.Value,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
        Interval = s.Product?.Interval,
        IntervalUnit = s.Product?.IntervalUnit?.Value,
        NextBillingDate = s.NextAssessmentAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
        Reference = s.Reference,
    };

    private static string? Detail(ApiException ex)
    {
        IReadOnlyList<string>? errors = null;
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var m): errors = m.Errors; break;
            case ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var m): errors = m.Errors; break;
            case ApiException<CancelSubscriptionError> e
                when e.Error.TryGetCancelSubscriptionErrorResponse(out var r) && r.TryGetErrorListResponseModel(out var m):
                errors = m.Errors; break;
        }
        return errors is { Count: > 0 } ? string.Join("; ", errors) : null;
    }

    /// <summary>
    /// The single place SDK failures become caller-facing failures. Gives every operation one total budget:
    /// reads also stop when the caller hangs up, writes run on the budget alone.
    /// </summary>
    private async Task<T> Guard<T>(CancellationToken caller, Func<CancellationToken, CancellationToken, Task<T>> body,
        Func<ApiException, string?>? detail = null)
    {
        using var budget = new CancellationTokenSource(Budget);
        using var read = CancellationTokenSource.CreateLinkedTokenSource(budget.Token, caller);
        try
        {
            return await body(read.Token, budget.Token);
        }
        catch (SubscriptionException) { throw; }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            throw new SubscriptionException(504, "The billing system did not answer in time.");
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio returned an unreadable body (HTTP {Status}) for {Call}", (int)ex.StatusCode, ex.Method);
            throw new SubscriptionException(502, "The billing system returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            var message = detail?.Invoke(ex);
            if (status is 401 or 403)
            {
                _logger.LogError(ex, "Maxio rejected our credentials (HTTP {Status})", status);
                throw new SubscriptionException(502, "The billing system is unavailable.", ex);
            }
            if (status == 429)
            {
                _logger.LogWarning(ex, "Maxio rate limited us");
                throw new SubscriptionException(503, "The billing system is busy; try again shortly.", ex);
            }
            if (status is >= 400 and < 500)
            {
                _logger.LogWarning("Maxio refused the request: HTTP {Status} {Detail}", status, message);
                throw new SubscriptionException(status, message ?? (status == 404 ? "Not found." : "The billing system rejected the request."), ex);
            }
            _logger.LogError(ex, "Maxio failed with HTTP {Status}", status);
            throw new SubscriptionException(502, "The billing system failed to process the request.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio timed out");
            throw new SubscriptionException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new SubscriptionException(503, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or unusable");
            throw new SubscriptionException(502, "The billing system is unavailable.", ex);
        }
    }
}
