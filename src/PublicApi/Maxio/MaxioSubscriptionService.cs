using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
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
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public interface IMaxioSubscriptionService
{
    Task<PlanList> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(string reference, string planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string reference, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(string reference, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(string reference, int subscriptionId, CancellationToken ct);
}

/// <summary>
/// The one class that fronts the Maxio SDK. Every SDK failure leaves it as a <see cref="MaxioException"/>.
/// </summary>
public sealed class MaxioSubscriptionService : IMaxioSubscriptionService
{
    /// <summary>Per-attempt bound handed to the SDK.</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(10);
    /// <summary>Total bound for one request, whatever the number of SDK calls in it.</summary>
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(45);

    private const int PlanPageSize = 200;
    private const int MaxPlanPages = 10;

    /// <summary>Writes go out once: the SDK never resends them.</summary>
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly KeyedTurns _turns;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        KeyedTurns turns,
        UserManager<ApplicationUser> users,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _turns = turns;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<PlanList> ListPlansAsync(CancellationToken ct) =>
        Guard("list-plans", false, ct, (read, _) => ReadPlansAsync(read));

    /// <summary>Plans = what the configured product family returns (archived excluded). Truncated when the page ceiling was hit.</summary>
    private async Task<PlanList> ReadPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PlanPageSize,
                }, cancellationToken: ct);

            foreach (var item in batch)
            {
                var p = item.Product;
                if (string.IsNullOrEmpty(p.Handle)) continue;
                plans.Add(new PlanDto(p.Handle, p.Name, p.Description, p.PriceInCents,
                    p.PriceInCents is { } c ? c / 100m : null, p.Interval, p.IntervalUnit?.Value));
            }

            if (batch.Count < PlanPageSize) break;
            if (page >= MaxPlanPages) { truncated = true; break; }
        }
        return new PlanList(plans, truncated);
    }

    /// <summary>Invariant: a handle accepted by subscribe/switch must be one the configured family returns.</summary>
    private async Task EnsureOfferedPlanAsync(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new MaxioException(400, "A plan handle is required.");
        var list = await ReadPlansAsync(ct);
        if (list.Plans.Any(p => p.Handle == planHandle)) return;
        if (list.Truncated)
            throw new MaxioException(503, "The plan catalog is too large to verify the requested plan; try again later.");
        throw new MaxioException(422, $"'{planHandle}' is not an available plan.");
    }

    // ---------------------------------------------------------------- reads

    public Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string reference, CancellationToken ct) =>
        Guard("my-subscriptions", false, ct, async (read, _) =>
        {
            var customer = await FindCustomerAsync(reference, read);
            if (customer is null) return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();
            var subs = await ListOwnedAsync(customer.Id!.Value, read);
            return subs.Select(ToDto).ToList();
        });

    // ---------------------------------------------------------------- subscribe

    public Task<SubscriptionDto> SubscribeAsync(string reference, string planHandle, CancellationToken ct) =>
        Guard("subscribe", true, ct, (read, write) => _turns.Take(reference, async () =>
        {
            await EnsureOfferedPlanAsync(planHandle, read);

            var customer = await FindCustomerAsync(reference, read);
            if (customer is null) customer = await CreateCustomerAsync(reference, read, write);

            // REPEAT read: the user's live subscription to this very plan is the answer.
            var existing = (await ListOwnedAsync(customer.Id!.Value, read))
                .FirstOrDefault(s => s.Product?.Handle == planHandle && s.State == SubscriptionState.Active);
            if (existing is not null)
            {
                _logger.LogInformation("subscribe: user already holds an active subscription {SubscriptionId} to the plan", existing.Id);
                return ToDto(existing);
            }

            try
            {
                var created = await _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customer.Id,
                                // Invoice-based collection: the plans need no card on file, so no payment method is captured.
                                PaymentCollectionMethod = CollectionMethod.Remittance,
                            },
                        },
                    }, SendOnce, write);
                var sub = created.Subscription ?? throw new MaxioException(502, "Billing provider returned no subscription; outcome unknown.");
                _logger.LogInformation("subscribe: created subscription {SubscriptionId}", sub.Id);
                return ToDto(sub);
            }
            catch (ApiException<CreateSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                throw new MaxioException(422, ex.Error.TryGetErrorListResponseModel(out var m)
                    ? string.Join("; ", m.Errors) : "The subscription could not be created.", ex);
            }
        }, read));

    // ---------------------------------------------------------------- switch

    public Task<SubscriptionDto> SwitchAsync(string reference, int subscriptionId, string planHandle, CancellationToken ct) =>
        Guard("switch", true, ct, (read, write) => _turns.Take(reference, async () =>
        {
            await EnsureOfferedPlanAsync(planHandle, read);
            var owned = await FindOwnedAsync(reference, subscriptionId, read);

            // REPEAT read: already on the requested plan and live.
            if (owned.Product?.Handle == planHandle && owned.State == SubscriptionState.Active)
                return ToDto(owned);

            if (owned.State != SubscriptionState.Active && owned.State != SubscriptionState.Trialing)
                throw new MaxioException(409, $"A subscription in state '{owned.State?.Value}' cannot be switched.");

            try
            {
                var migrated = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                        },
                    }, SendOnce, write);
                var sub = migrated.Subscription ?? throw new MaxioException(502, "Billing provider returned no subscription; outcome unknown.");
                _logger.LogInformation("switch: subscription {SubscriptionId} migrated", subscriptionId);
                return ToDto(sub);
            }
            catch (ApiException<MigrateSubscriptionProductError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                throw new MaxioException(422, ex.Error.TryGetErrorListResponseModel(out var m)
                    ? string.Join("; ", m.Errors) : "The subscription could not be switched.", ex);
            }
        }, read));

    // ---------------------------------------------------------------- cancel

    public Task<SubscriptionDto> CancelAsync(string reference, int subscriptionId, CancellationToken ct) =>
        Guard("cancel", true, ct, (read, write) => _turns.Take(reference, async () =>
        {
            var owned = await FindOwnedAsync(reference, subscriptionId, read);

            // REPEAT read: already canceled is the success.
            if (owned.State == SubscriptionState.Canceled)
                return ToDto(owned);

            try
            {
                var canceled = await _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, SendOnce, write);
                var sub = canceled.Subscription ?? throw new MaxioException(502, "Billing provider returned no subscription; outcome unknown.");
                _logger.LogInformation("cancel: subscription {SubscriptionId} now {State}", subscriptionId, sub.State?.Value);
                return ToDto(sub);
            }
            catch (ApiException<CancelSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                throw new MaxioException(422, "The subscription could not be canceled.", ex);
            }
        }, read));

    // ---------------------------------------------------------------- customer + ownership helpers

    /// <summary>ReadCustomerByReference; 404 (or a different reference in a 200) is "no such customer".</summary>
    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var found = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return found.Customer.Reference == reference && found.Customer.Id is not null ? found.Customer : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> CreateCustomerAsync(string reference, CancellationToken read, CancellationToken write)
    {
        var user = await _users.FindByNameAsync(reference);
        if (user is null || string.IsNullOrWhiteSpace(user.Email))
            throw new MaxioException(422, "The account has no e-mail address, which billing requires.");

        // The token carries no first/last name; Maxio requires both. First name = the local part of the
        // e-mail address, last name = a fixed marker, so neither is blank.
        var first = user.Email.Split('@')[0];
        try
        {
            var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new MaxioAdvancedBilling.Models.CreateCustomer
                    {
                        FirstName = first,
                        LastName = "eShopOnWeb",
                        Email = user.Email,
                        Reference = reference,
                    },
                },
            }, SendOnce, write);
            _logger.LogInformation("created Maxio customer {CustomerId}", created.Customer.Id);
            return created.Customer;
        }
        catch (ApiException<CreateCustomerError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // Possibly a racing creation from another instance (reference already exists): the lookup finds it.
            var again = await FindCustomerAsync(reference, read);
            if (again is not null) return again;
            throw new MaxioException(422, "The billing customer could not be created.", ex);
        }
    }

    /// <summary>The user's own subscriptions in the configured product family.</summary>
    private async Task<List<MaxioAdvancedBilling.Models.Subscription>> ListOwnedAsync(int customerId, CancellationToken ct)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return list.Select(r => r.Subscription)
            .Where(s => s?.Id is not null && s.Product?.ProductFamily?.Handle == _settings.ProductFamilyHandle)
            .Select(s => s!).ToList();
    }

    /// <summary>Invariant: a subscription id accepted by switch/cancel must be held by the caller's own customer. Else 404.</summary>
    private async Task<MaxioAdvancedBilling.Models.Subscription> FindOwnedAsync(string reference, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(reference, ct);
        var owned = customer is null ? null : (await ListOwnedAsync(customer.Id!.Value, ct)).FirstOrDefault(s => s.Id == subscriptionId);
        return owned ?? throw new MaxioException(404, "Subscription not found.");
    }

    private static SubscriptionDto ToDto(MaxioAdvancedBilling.Models.Subscription s)
    {
        var cents = s.ProductPriceInCents ?? s.Product?.PriceInCents;
        return new SubscriptionDto(
            s.Id ?? 0,
            s.Product?.Handle,
            s.Product?.Name,
            cents,
            cents is { } c ? c / 100m : null,
            s.State?.Value,
            s.NextAssessmentAt ?? s.CurrentPeriodEndsAt);
    }

    // ---------------------------------------------------------------- budget + error boundary

    /// <summary>
    /// Runs <paramref name="body"/> on one total budget. Reads link the caller's abort token; writes run on the
    /// budget alone, so a hang-up never cuts a write after Maxio may have acted. Every SDK failure becomes a
    /// <see cref="MaxioException"/>: a 4xx stays the caller's 4xx, anything else is a 5xx, and a failed write
    /// says its outcome is unknown.
    /// </summary>
    private async Task<T> Guard<T>(string operation, bool isWrite, CancellationToken ct,
        Func<CancellationToken, CancellationToken, Task<T>> body)
    {
        using var budget = new CancellationTokenSource(CallBudget);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        try
        {
            return await body(linked.Token, budget.Token);
        }
        catch (MaxioException)
        {
            throw;
        }
        catch (ApiException ex)   // typed ApiException<TError> and ResponseDeserializationException
        {
            throw Translate(operation, isWrite, ex.StatusCode, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "{Operation}: Maxio did not answer in time", operation);
            throw new MaxioException(504, Unknown(isWrite, "Billing provider timed out"), ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "{Operation}: Maxio unreachable", operation);
            throw new MaxioException(502, Unknown(isWrite, "Billing provider unreachable"), ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "{Operation}: Maxio credentials missing or rejected", operation);
            throw new MaxioException(502, "Billing provider unavailable.", ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
        {
            _logger.LogError("{Operation}: call budget exhausted", operation);
            throw new MaxioException(504, Unknown(isWrite, "Billing provider timed out"));
        }
    }

    private static string Unknown(bool isWrite, string what) =>
        isWrite ? $"{what}. The outcome is unknown; check your subscriptions and retry." : $"{what}.";

    private MaxioException Translate(string operation, bool isWrite, HttpStatusCode status, ApiException ex)
    {
        var code = (int)status;
        string? detail = null;
        if (ex is ApiException<RawError> raw)
        {
            try { detail = raw.Error.ReadAsString(); } catch { /* body is for logs only */ }
        }
        if (ex is ResponseDeserializationException)
            _logger.LogError(ex, "{Operation}: unreadable Maxio response (HTTP {Status})", operation, code);
        else if (code >= 500 || code is 401 or 403 or 429)
            _logger.LogError("{Operation}: Maxio answered HTTP {Status} {Detail}", operation, code, detail);
        else
            _logger.LogWarning("{Operation}: Maxio refused with HTTP {Status} {Detail}", operation, code, detail);

        // Our credentials / quota are not the caller's fault; an unreadable 2xx is an unknown outcome.
        if (code is 401 or 403) return new MaxioException(502, "Billing provider unavailable.", ex);
        if (code == 429) return new MaxioException(503, "Billing provider is busy; try again shortly.", ex);
        if (code == 404 && operation == "list-plans")
            return new MaxioException(502, "The configured product family was not found at the billing provider.", ex);
        if (code >= 400 && code < 500)
            return new MaxioException(code == 404 ? 404 : 422, "The billing provider refused the request.", ex);
        return new MaxioException(502, Unknown(isWrite, "Billing provider error"), ex);
    }
}
