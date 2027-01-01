using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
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
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Subscription billing against Maxio Advanced Billing (system of record). Holds no state of its own:
/// the eShop user is tied to a Maxio customer by the customer's <c>reference</c>, and every write is
/// settled against Maxio's own records (see <see cref="Converge"/>).
/// </summary>
public class MaxioSubscriptionService : ISubscriptionService
{
    private const string CustomerReferencePrefix = "eshop-user:";
    private const int PlanPageSize = 200;
    private const int PlanPageCap = 20;

    // Writes are never resent by the SDK: Converge owns recovery.
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, Converge converge,
        IOptions<MaxioSettings> settings, UserManager<ApplicationUser> users, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _converge = converge;
        _settings = settings.Value;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- public operations

    public Task<PlanCatalog> ListPlansAsync(CancellationToken ct) =>
        Bounded(ct, linkCaller: true, token => LoadPlansAsync(token));

    public Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userName, CancellationToken ct) =>
        Bounded<IReadOnlyList<SubscriptionDto>>(ct, linkCaller: true, async token =>
        {
            var customer = await FindCustomerAsync(CustomerReference(userName), token);
            if (customer?.Id is not int customerId) return Array.Empty<SubscriptionDto>();
            var subs = await ListSubscriptionsAsync(customerId, token);
            return subs.Select(ToDto).ToList();
        });

    public Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken ct) =>
        Bounded(ct, linkCaller: false, async token =>
        {
            var plan = await RequirePlanAsync(planHandle, token);
            var reference = CustomerReference(userName);

            var customer = await _converge.Once("customer:" + reference,
                t => FindCustomerAsync(reference, t),
                t => CreateCustomerAsync(userName, reference, t), token);
            var customerId = customer.Id ?? throw new SubscriptionException(
                SubscriptionFailure.ProviderUnavailable, "Billing provider returned a customer without an id.");

            var sub = await _converge.Once($"subscription:{customerId}:{plan.Handle}",
                async t => (await ListSubscriptionsAsync(customerId, t))
                    .FirstOrDefault(s => s.Product?.Handle == plan.Handle && IsLive(s)),
                async t => (await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            Reference = $"{reference}:{plan.Handle}",
                            PaymentCollectionMethod = CollectionMethod.TryGetKnownValue(_settings.PaymentCollectionMethod.Trim().ToLowerInvariant(), out var cm) ? cm : CollectionMethod.Remittance,
                        }
                    }
                }, NoRetry, t)).Subscription ?? throw Unreadable(), token);

            _logger.LogInformation("Subscribe ok: customer {CustomerId} subscription {SubscriptionId} plan {Plan}",
                customerId, sub.Id, plan.Handle);
            return ToDto(sub);
        });

    public Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string newPlanHandle, CancellationToken ct) =>
        Bounded(ct, linkCaller: false, async token =>
        {
            var (customerId, current) = await RequireOwnedAsync(userName, subscriptionId, token);
            var plan = await RequirePlanAsync(newPlanHandle, token);

            var moved = await _converge.Once($"switch:{subscriptionId}:{plan.Handle}",
                async t => (await ListSubscriptionsAsync(customerId, t))
                    .FirstOrDefault(s => s.Id == subscriptionId && s.Product?.Handle == plan.Handle && IsLive(s)),
                async t => (await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                    }
                }, NoRetry, t)).Subscription ?? throw Unreadable(), token);

            _logger.LogInformation("Switch ok: subscription {SubscriptionId} {From} -> {To}",
                subscriptionId, current.Product?.Handle, plan.Handle);
            return ToDto(moved);
        });

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct) =>
        Bounded(ct, linkCaller: false, async token =>
        {
            var (customerId, _) = await RequireOwnedAsync(userName, subscriptionId, token);

            var canceled = await _converge.Once($"cancel:{subscriptionId}",
                async t => (await ListSubscriptionsAsync(customerId, t))
                    .FirstOrDefault(s => s.Id == subscriptionId && s.State == SubscriptionState.Canceled),
                async t => (await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
                {
                    SubscriptionId = subscriptionId,
                }, NoRetry, t)).Subscription ?? throw Unreadable(), token);

            _logger.LogInformation("Cancel ok: subscription {SubscriptionId}", subscriptionId);
            return ToDto(canceled);
        });

    // ---------------------------------------------------------------- building blocks

    private static string CustomerReference(string userName) =>
        CustomerReferencePrefix + userName.Trim().ToLowerInvariant();

    private static bool IsLive(Subscription s) =>
        s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired && s.State != SubscriptionState.FailedToCreate;

    private static SubscriptionException Unreadable() =>
        new(SubscriptionFailure.ProviderUnavailable, "The billing provider returned a response that could not be processed.");

    private async Task<PlanCatalog> LoadPlansAsync(CancellationToken ct)
    {
        var catalog = new PlanCatalog();
        var page = 1;
        while (true)
        {
            var products = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                Page = page,
                PerPage = PlanPageSize,
            }, cancellationToken: ct);

            foreach (var p in products.Select(r => r.Product).Where(p => p is { Handle: not null, ArchivedAt: null }))
            {
                catalog.Plans.Add(new PlanDto
                {
                    Handle = p!.Handle!,
                    Name = p.Name,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents ?? 0,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                });
            }

            if (products.Count < PlanPageSize) break;
            if (++page > PlanPageCap)
            {
                catalog.Truncated = true;
                _logger.LogWarning("Plan listing stopped at the {Cap}-page cap", PlanPageCap);
                break;
            }
        }
        return catalog;
    }

    /// <summary>The plan handle must be one the configured family's listing returned (never trust the caller's string).</summary>
    private async Task<PlanDto> RequirePlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new SubscriptionException(SubscriptionFailure.BadRequest, "A plan handle is required.");
        var catalog = await LoadPlansAsync(ct);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (catalog.Truncated)
            throw new SubscriptionException(SubscriptionFailure.ProviderUnavailable, "The plan list could not be read completely.");
        throw new SubscriptionException(SubscriptionFailure.BadRequest, $"'{handle}' is not an available subscription plan.");
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var resp = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            var customer = resp.Customer;
            return customer is not null && customer.Reference == reference ? customer : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // a genuine miss (never an unreadable body)
        }
    }

    private async Task<Customer> CreateCustomerAsync(string userName, string reference, CancellationToken ct)
    {
        var user = await _users.FindByNameAsync(userName);
        var email = string.IsNullOrWhiteSpace(user?.Email) ? userName : user!.Email!;
        var resp = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = userName,
                    LastName = userName,
                    Email = email,
                    Reference = reference,
                }
            }
        }, NoRetry, ct);
        return resp.Customer ?? throw Unreadable();
    }

    private async Task<List<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var resp = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return resp.Select(r => r.Subscription).Where(s => s is not null).Select(s => s!).ToList();
    }

    /// <summary>Ownership: the id must be in the caller's own customer's subscriptions; otherwise it is simply not found.</summary>
    private async Task<(int CustomerId, Subscription Subscription)> RequireOwnedAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(CustomerReference(userName), ct);
        if (customer?.Id is int customerId)
        {
            var sub = (await ListSubscriptionsAsync(customerId, ct)).FirstOrDefault(s => s.Id == subscriptionId);
            if (sub is not null) return (customerId, sub);
        }
        throw new SubscriptionException(SubscriptionFailure.NotFound, "Subscription not found.");
    }

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
        State = s.State?.Value,
        NextBillingDate = s.NextAssessmentAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };

    // ---------------------------------------------------------------- one budget, one failure boundary

    /// <summary>
    /// Runs a flow under the request budget and translates every SDK failure into <see cref="SubscriptionException"/>.
    /// Reads also stop when the caller hangs up; writes run on the budget alone so a hang-up never cuts a
    /// write the provider may already be carrying out (the caller's retry then finds the record).
    /// </summary>
    private async Task<T> Bounded<T>(CancellationToken callerToken, bool linkCaller, Func<CancellationToken, Task<T>> flow)
    {
        using var cts = linkCaller
            ? CancellationTokenSource.CreateLinkedTokenSource(callerToken)
            : new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromSeconds(_settings.RequestBudgetSeconds));
        try
        {
            return await flow(cts.Token);
        }
        catch (SubscriptionException)
        {
            throw;
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested && linkCaller)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogError(ex, "Billing request budget exceeded");
            throw new SubscriptionException(SubscriptionFailure.ProviderTimeout, "The billing provider did not answer in time.", ex);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            throw Rejected(ex, ex.Error.Match(e => string.Join("; ", e.Errors), raw => null));
        }
        catch (ApiException<MigrateSubscriptionProductError> ex)
        {
            throw Rejected(ex, ex.Error.Match(e => string.Join("; ", e.Errors), raw => null));
        }
        catch (ApiException ex)
        {
            throw Rejected(ex, null);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Billing provider timed out");
            throw new SubscriptionException(SubscriptionFailure.ProviderTimeout, "The billing provider did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Billing provider unreachable");
            throw new SubscriptionException(SubscriptionFailure.ProviderUnavailable, "The billing provider is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Billing provider credentials missing or not applicable");
            throw new SubscriptionException(SubscriptionFailure.ProviderUnavailable, "Billing is temporarily unavailable.", ex);
        }
    }

    private SubscriptionException Rejected(ApiException ex, string? detail)
    {
        var status = (int)ex.StatusCode;
        if (ex is ResponseDeserializationException)
        {
            _logger.LogError(ex, "Unreadable billing response (HTTP {Status})", status);
            return new SubscriptionException(SubscriptionFailure.ProviderUnavailable,
                "The billing provider returned a response that could not be processed.", ex);
        }
        // Our credentials / our quota are not the caller's fault.
        if (status is 401 or 403 or 429 || status >= 500)
        {
            _logger.LogError(ex, "Billing provider failure (HTTP {Status})", status);
            return new SubscriptionException(SubscriptionFailure.ProviderUnavailable, "Billing is temporarily unavailable.", ex);
        }
        _logger.LogWarning("Billing provider refused the request (HTTP {Status}): {Detail}", status, detail);
        return new SubscriptionException(SubscriptionFailure.Rejected,
            string.IsNullOrWhiteSpace(detail) ? "The billing provider rejected the request." : detail, ex);
    }
}
