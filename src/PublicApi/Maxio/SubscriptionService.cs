using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Subscription billing use cases on top of Maxio Advanced Billing (system of record).
/// All state lives at Maxio; the only in-process state is the in-flight <see cref="Converge"/> map.
/// </summary>
public class SubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 25;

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

    // ---- public use cases -------------------------------------------------------------------

    public Task<PlanCatalog> ListPlansAsync(CancellationToken ct) =>
        Run(false, ct, token => LoadCatalogAsync(token));

    public Task<SubscriptionList> ListMineAsync(Shopper shopper, CancellationToken ct) =>
        Run(false, ct, async token =>
        {
            var catalog = await LoadCatalogAsync(token);
            var customer = await FindCustomerAsync(CustomerKey(shopper), token);
            if (customer?.Id is not int customerId) return new SubscriptionList(Array.Empty<SubscriptionDto>(), false);

            var (subs, truncated) = await ListCustomerSubscriptionsAsync(customerId, token);
            var handles = Handles(catalog);
            var mine = subs.Where(s => s.Product?.Handle is { } h && handles.Contains(h)).Select(ToDto).ToList();
            return new SubscriptionList(mine, truncated || catalog.Truncated);
        });

    public Task<SubscriptionDto> SubscribeAsync(Shopper shopper, string? planHandle, CancellationToken ct) =>
        Run(true, ct, async token =>
        {
            var plan = await RequireFamilyPlanAsync(planHandle, token);
            var customerKey = CustomerKey(shopper);

            // Parent first: the Maxio customer standing for this user (key = customer reference).
            var customer = await _converge.Once(
                "customer:" + customerKey,
                find: t => FindCustomerAsync(customerKey, t),
                write: async t => (await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = FirstName(shopper),
                            LastName = "Customer",
                            Email = shopper.Email,
                            Reference = customerKey,
                        },
                    },
                }, cancellationToken: t)).Customer,
                token);

            var customerId = customer.Id ?? throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing returned an unreadable customer.");
            var subscriptionKey = customerKey + ":" + plan;

            var subscription = await _converge.Once(
                "subscription:" + subscriptionKey,
                find: async t =>
                {
                    var (subs, truncated) = await ListCustomerSubscriptionsAsync(customerId, t);
                    var match = subs.FirstOrDefault(s => IsLive(s) && s.Product?.Handle == plan);
                    if (match is null && truncated)
                        throw new SubscriptionException(SubscriptionFailure.Unavailable, "Could not determine existing subscriptions; try again.");
                    return match;
                },
                write: async t => (await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan,
                            CustomerId = customerId,
                            Reference = subscriptionKey,
                            // Plans do not require a payment method: bill by invoice (remittance) rather than charging a card at signup.
                            PaymentCollectionMethod = CollectionMethod.Remittance,
                        },
                    },
                }, cancellationToken: t)).Subscription
                    ?? throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing returned an unreadable subscription."),
                token);

            _logger.LogInformation("Subscribed user {UserId} to {Plan}: subscription {SubscriptionId}", shopper.Id, plan, subscription.Id);
            return ToDto(subscription);
        });

    public Task<SubscriptionDto> SwitchAsync(Shopper shopper, int subscriptionId, string? planHandle, CancellationToken ct) =>
        Run(true, ct, async token =>
        {
            var target = await RequireFamilyPlanAsync(planHandle, token);
            var current = await RequireOwnedAsync(shopper, subscriptionId, token);
            if (!IsLive(current))
                throw new SubscriptionException(SubscriptionFailure.Rejected, "The subscription is not active.");

            var result = await _converge.Once(
                $"switch:{subscriptionId}:{target}",
                find: async t =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, t);
                    return s?.Product?.Handle == target ? s : null;
                },
                write: async t => (await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = target },
                    },
                }, cancellationToken: t)).Subscription
                    ?? throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing returned an unreadable subscription."),
                token);

            _logger.LogInformation("Switched subscription {SubscriptionId} of user {UserId} to {Plan}", subscriptionId, shopper.Id, target);
            return ToDto(result);
        });

    public Task<SubscriptionDto> CancelAsync(Shopper shopper, int subscriptionId, CancellationToken ct) =>
        Run(true, ct, async token =>
        {
            await RequireOwnedAsync(shopper, subscriptionId, token);

            var result = await _converge.Once(
                $"cancel:{subscriptionId}",
                find: async t =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, t);
                    return s is not null && s.State == SubscriptionState.Canceled ? s : null;
                },
                write: async t => (await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
                {
                    SubscriptionId = subscriptionId,
                }, cancellationToken: t)).Subscription
                    ?? throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing returned an unreadable subscription."),
                token);

            _logger.LogInformation("Canceled subscription {SubscriptionId} of user {UserId}", subscriptionId, shopper.Id);
            return ToDto(result);
        });

    // ---- reads ------------------------------------------------------------------------------

    private async Task<PlanCatalog> LoadCatalogAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var truncated = true;
        for (var page = 1; page <= MaxPages; page++)
        {
            var products = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                Page = page,
                PerPage = PerPage,
            }, cancellationToken: ct);

            foreach (var p in products.Select(r => r.Product).Where(p => p is { Handle: not null, ArchivedAt: null }))
            {
                var cents = p!.PriceInCents ?? 0;
                plans.Add(new PlanDto(p.Handle!, p.Name ?? p.Handle!, p.Description, cents / 100m, cents, p.Interval, p.IntervalUnit?.ToString()));
            }
            if (products.Count < PerPage) { truncated = false; break; }
        }
        return new PlanCatalog(plans, truncated);
    }

    private async Task<string> RequireFamilyPlanAsync(string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(SubscriptionFailure.BadRequest, "planHandle is required.");
        var catalog = await LoadCatalogAsync(ct);
        if (Handles(catalog).Contains(planHandle)) return planHandle;
        if (catalog.Truncated)
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "Plan catalog could not be read completely; try again.");
        throw new SubscriptionException(SubscriptionFailure.BadRequest, $"'{planHandle}' is not an available plan.");
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            var customer = response.Customer;
            return customer.Reference == reference ? customer : null;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<Subscription?> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            return (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<(List<Subscription> Subscriptions, bool Truncated)> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var all = new List<Subscription>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _client.Subscriptions.ListSubscriptions(new ListSubscriptionsRequest
            {
                CustomerId = customerId,
                Page = page,
                PerPage = PerPage,
            }, cancellationToken: ct);
            all.AddRange(batch.Select(b => b.Subscription).OfType<Subscription>());
            if (batch.Count < PerPage) return (all, false);
        }
        return (all, true);
    }

    /// <summary>The subscription must exist, belong to the caller's Maxio customer and be on a plan of the family. Otherwise 404.</summary>
    private async Task<Subscription> RequireOwnedAsync(Shopper shopper, int subscriptionId, CancellationToken ct)
    {
        var notFound = new SubscriptionException(SubscriptionFailure.NotFound, "Subscription not found.");
        var customer = await FindCustomerAsync(CustomerKey(shopper), ct);
        if (customer?.Id is not int customerId) throw notFound;
        var subscription = await ReadSubscriptionAsync(subscriptionId, ct);
        if (subscription is null || subscription.Customer?.Id != customerId) throw notFound;

        var catalog = await LoadCatalogAsync(ct);
        if (subscription.Product?.Handle is not { } handle || !Handles(catalog).Contains(handle))
        {
            if (catalog.Truncated)
                throw new SubscriptionException(SubscriptionFailure.Unavailable, "Plan catalog could not be read completely; try again.");
            throw notFound;
        }
        return subscription;
    }

    // ---- helpers ----------------------------------------------------------------------------

    private static string CustomerKey(Shopper shopper) => "eshop-user:" + shopper.Id;

    private static string FirstName(Shopper shopper)
    {
        var name = shopper.UserName.Split('@')[0];
        return string.IsNullOrWhiteSpace(name) ? "Shopper" : name;
    }

    private static HashSet<string> Handles(PlanCatalog catalog) => catalog.Plans.Select(p => p.Handle).ToHashSet(StringComparer.Ordinal);

    private static bool IsLive(Subscription s) =>
        s.State is { } st && st != SubscriptionState.Canceled && st != SubscriptionState.Expired && st != SubscriptionState.FailedToCreate;

    private static SubscriptionDto ToDto(Subscription s) => new(
        s.Id ?? 0,
        s.State?.ToString() ?? "unknown",
        s.Product?.Handle,
        s.Product?.Name,
        s.ProductPriceInCents is { } c ? c / 100m : null,
        s.ProductPriceInCents,
        s.NextAssessmentAt,
        s.CanceledAt,
        s.CurrentPeriodEndsAt);

    // ---- boundary: total budget + one exception ladder ----------------------------------------

    private async Task<T> Run<T>(bool isWrite, CancellationToken caller, Func<CancellationToken, Task<T>> body)
    {
        // A write runs on the budget alone so a hang-up never cuts it after Maxio may have acted.
        using var cts = isWrite ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(caller);
        cts.CancelAfter(_settings.CallBudget);
        try
        {
            return await body(cts.Token);
        }
        catch (SubscriptionException) { throw; }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested || isWrite)
        {
            _logger.LogWarning("Billing call exceeded its {Budget} budget", _settings.CallBudget);
            throw new SubscriptionException(SubscriptionFailure.Timeout, "Billing did not answer in time.");
        }
        catch (ApiException ex)
        {
            throw Translate(ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "Maxio timed out");
            throw new SubscriptionException(SubscriptionFailure.Timeout, "Billing did not answer in time; the request may or may not have been applied.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio unreachable");
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or were not applied");
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing is unavailable.", ex);
        }
    }

    private SubscriptionException Translate(ApiException ex)
    {
        var status = (int)ex.StatusCode;
        var detail = ex switch
        {
            ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var m) => string.Join("; ", m.Errors),
            ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var m) => string.Join("; ", m.Errors),
            _ => null,
        };
        _logger.LogWarning(ex, "Maxio answered {Status} for {Method} {Uri}: {Detail}", status, ex.Method, ex.RequestUri?.AbsolutePath, detail);

        if (status is >= 200 and < 300)
            return new SubscriptionException(SubscriptionFailure.Unavailable, "Billing returned a response that could not be processed.", ex);
        if (status is 401 or 403 or 429 or >= 500)
            return new SubscriptionException(SubscriptionFailure.Unavailable, "Billing is temporarily unavailable.", ex);
        if (status == 404)
            return new SubscriptionException(SubscriptionFailure.NotFound, "Not found.", ex);
        return new SubscriptionException(SubscriptionFailure.Rejected, detail is { Length: > 0 } ? $"Billing rejected the request: {detail}" : "Billing rejected the request.", ex);
    }
}
