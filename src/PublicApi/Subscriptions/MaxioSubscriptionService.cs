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
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Subscription use-cases on top of Maxio Advanced Billing (the system of record).
/// The eShop user is identified by the token's name claim; the Maxio customer carries a reference derived from it.
/// </summary>
public class MaxioSubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPlanPages = 5;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, Converge converge,
        UserManager<ApplicationUser> userManager, IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _converge = converge;
        _userManager = userManager;
        _settings = settings.Value;
        _logger = logger;
    }

    // ---- plans -----------------------------------------------------------------------------------------

    public Task<PlanCatalog> ListPlansAsync(CancellationToken ct) =>
        Guard(readCt => LoadPlansAsync(readCt), ct, write: false);

    private async Task<PlanCatalog> LoadPlansAsync(CancellationToken ct)
    {
        var catalog = new PlanCatalog();
        for (var page = 1; ; page++)
        {
            if (page > MaxPlanPages)
            {
                catalog.Truncated = true;
                break;
            }

            var rows = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PerPage
                }, cancellationToken: ct);

            foreach (var p in rows.Select(r => r.Product).Where(p => p is { Handle: not null, ArchivedAt: null }))
            {
                catalog.Plans.Add(new PlanDto
                {
                    Handle = p!.Handle!,
                    Name = p.Name,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents ?? 0,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value
                });
            }

            if (rows.Count < PerPage) break;
        }

        return catalog;
    }

    /// <summary>The handle must be a plan this application offers (not merely one that exists on the site).</summary>
    private async Task RequireOfferedPlanAsync(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "A plan handle is required.");
        var catalog = await LoadPlansAsync(ct);
        if (catalog.Plans.Any(p => p.Handle == planHandle)) return;
        if (catalog.Truncated)
            throw new SubscriptionException(503, "The plan catalog is too large to verify the requested plan right now.");
        throw new SubscriptionException(400, $"'{planHandle}' is not an available plan.");
    }

    // ---- subscribe -------------------------------------------------------------------------------------

    public Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken ct) =>
        Guard(async budget =>
        {
            await RequireOfferedPlanAsync(planHandle, budget);
            var customer = await EnsureCustomerAsync(userName, budget);
            var customerId = customer.Id ?? throw new SubscriptionException(502, "Billing returned a customer without an id.");

            var subscription = await _converge.Once($"subscribe:{customerId}:{planHandle}",
                async c => (await ListCustomerSubscriptionsAsync(customerId, c))
                    .FirstOrDefault(s => s.Product?.Handle == planHandle && IsLive(s)),
                async c => (await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = planHandle,
                            CustomerId = customerId,
                            // No card is captured in this flow, so the balance is collected by invoice (remittance).
                            PaymentCollectionMethod = CollectionMethod.Remittance
                        }
                    }
                }, cancellationToken: c)).Subscription
                    ?? throw new SubscriptionException(502, "Billing returned no subscription."),
                budget);

            _logger.LogInformation("Subscription {SubscriptionId} for customer {CustomerId} on plan {Plan} is {State}",
                subscription.Id, customerId, planHandle, subscription.State?.Value);
            return ToDto(subscription);
        }, ct, write: true);

    private async Task<Customer> EnsureCustomerAsync(string userName, CancellationToken ct)
    {
        var reference = CustomerReference(userName);
        return await _converge.Once($"customer:{reference}",
            c => FindCustomerAsync(reference, c),
            async c =>
            {
                var user = await _userManager.FindByNameAsync(userName);
                var email = string.IsNullOrWhiteSpace(user?.Email) ? userName : user!.Email!;
                var local = email.Split('@')[0];
                return (await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new MaxioAdvancedBilling.Models.CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                            LastName = "Shopper",
                            Email = email,
                            Reference = reference
                        }
                    }
                }, cancellationToken: c)).Customer
                    ?? throw new SubscriptionException(502, "Billing returned no customer.");
            }, ct);
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var customer = (await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct)).Customer;
            return customer?.Reference == reference ? customer : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // a miss is a fact only when the provider says 404
        }
    }

    // ---- read ------------------------------------------------------------------------------------------

    public Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userName, CancellationToken ct) =>
        Guard<IReadOnlyList<SubscriptionDto>>(async readCt =>
        {
            var customer = await FindCustomerAsync(CustomerReference(userName), readCt);
            if (customer?.Id is not { } id) return Array.Empty<SubscriptionDto>();
            return (await ListCustomerSubscriptionsAsync(id, readCt)).Select(ToDto).ToList();
        }, ct, write: false);

    private async Task<List<MaxioAdvancedBilling.Models.Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct) =>
        (await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct))
        .Select(r => r.Subscription).Where(s => s is not null).Select(s => s!).ToList();

    /// <summary>Ownership: the id must be one of the caller's own customer's subscriptions (404 otherwise).</summary>
    private async Task<MaxioAdvancedBilling.Models.Subscription> RequireOwnedAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(CustomerReference(userName), ct);
        if (customer?.Id is { } id)
        {
            var owned = (await ListCustomerSubscriptionsAsync(id, ct)).FirstOrDefault(s => s.Id == subscriptionId);
            if (owned is not null) return owned;
        }
        throw new SubscriptionException(404, "Subscription not found.");
    }

    // ---- switch ----------------------------------------------------------------------------------------

    public Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct) =>
        Guard(async budget =>
        {
            var current = await RequireOwnedAsync(userName, subscriptionId, budget);
            await RequireOfferedPlanAsync(planHandle, budget);
            if (current.Product?.Handle == planHandle && !IsEnded(current)) return ToDto(current);

            var result = await _converge.Once($"switch:{subscriptionId}:{planHandle}",
                async c =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, c);
                    return s.Product?.Handle == planHandle && !IsEnded(s) ? s : null;
                },
                async c => (await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = planHandle }
                    }
                }, cancellationToken: c)).Subscription
                    ?? throw new SubscriptionException(502, "Billing returned no subscription."),
                budget);

            _logger.LogInformation("Subscription {SubscriptionId} switched to plan {Plan}", subscriptionId, planHandle);
            return ToDto(result);
        }, ct, write: true);

    // ---- cancel ----------------------------------------------------------------------------------------

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct) =>
        Guard(async budget =>
        {
            await RequireOwnedAsync(userName, subscriptionId, budget);

            var result = await _converge.Once($"cancel:{subscriptionId}",
                async c =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, c);
                    return s.State == SubscriptionState.Canceled ? s : null;
                },
                async c => (await _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: c)).Subscription
                    ?? throw new SubscriptionException(502, "Billing returned no subscription."),
                budget);

            _logger.LogInformation("Subscription {SubscriptionId} is {State}", subscriptionId, result.State?.Value);
            return ToDto(result);
        }, ct, write: true);

    private async Task<MaxioAdvancedBilling.Models.Subscription> ReadSubscriptionAsync(int id, CancellationToken ct) =>
        (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription
        ?? throw new SubscriptionException(502, "Billing returned no subscription.");

    // ---- helpers ---------------------------------------------------------------------------------------

    private static string CustomerReference(string userName) => "eshop:" + userName.Trim().ToLowerInvariant();

    private static bool IsEnded(MaxioAdvancedBilling.Models.Subscription s) =>
        s.State is { } st && (st == SubscriptionState.Canceled || st == SubscriptionState.Expired || st == SubscriptionState.FailedToCreate);

    private static bool IsLive(MaxioAdvancedBilling.Models.Subscription s) => !IsEnded(s);

    private static SubscriptionDto ToDto(MaxioAdvancedBilling.Models.Subscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        State = s.State?.Value,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.Product?.PriceInCents,
        Interval = s.Product?.Interval,
        IntervalUnit = s.Product?.IntervalUnit?.Value,
        NextBillingDate = s.NextAssessmentAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt
    };

    /// <summary>
    /// The single boundary converting SDK failures into <see cref="SubscriptionException"/>. Reads run on the
    /// caller's token plus the budget; writes run on the budget alone so a hang-up never cuts a write mid-flight.
    /// </summary>
    private async Task<T> Guard<T>(Func<CancellationToken, Task<T>> action, CancellationToken requestCt, bool write)
    {
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(requestCt);
        cts.CancelAfter(_settings.CallBudget);
        try
        {
            return await action(cts.Token);
        }
        catch (SubscriptionException)
        {
            throw;
        }
        catch (OperationCanceledException) when (requestCt.IsCancellationRequested && !write)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new SubscriptionException(504, "Billing did not answer in time.", ex);
        }
        catch (ApiException ex)
        {
            var code = (int)ex.StatusCode;
            _logger.LogWarning("Maxio call failed with HTTP {Status}: {Detail}", code, Detail(ex));
            // 401/403/429 are our credentials/quota, not the caller's fault; unknowns stay 5xx.
            if (ex is ResponseDeserializationException || code is 401 or 403 or 429 or < 400 or >= 500)
                throw new SubscriptionException(code == 429 ? 503 : 502, "Billing is unavailable.", ex);
            if (code == 404) throw new SubscriptionException(404, "Subscription not found.", ex);
            throw new SubscriptionException(422, Detail(ex) ?? "Billing refused the request.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new SubscriptionException(504, "Billing did not answer in time; the outcome is unknown, retry to confirm.", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new SubscriptionException(502, "Billing is unreachable; the outcome is unknown, retry to confirm.", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw new SubscriptionException(502, "Billing is unavailable.", ex);
        }
    }

    private static string? Detail(ApiException ex) => ex switch
    {
        ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var m) => string.Join("; ", m.Errors),
        ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var m) => string.Join("; ", m.Errors),
        ApiException<CancelSubscriptionError> e when e.Error.TryGetCancelSubscriptionErrorResponse(out var u) =>
            u.TryGetErrorListResponseModel(out var l) ? string.Join("; ", l.Errors)
            : u.TryGetSingleErrorResponseModel(out var one) ? one.Error : null,
        _ => null
    };
}
