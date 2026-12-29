using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Maxio Advanced Billing is the system of record: nothing is stored locally. The Maxio customer
/// "reference" is the eShop user name; repeats are settled by re-reading Maxio (see <see cref="Converge"/>).
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int PlanPageSize = 200;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly Converge _converge;
    private readonly MaxioGate _gate;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, Converge converge,
        MaxioGate gate, UserManager<ApplicationUser> userManager, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _converge = converge;
        _gate = gate;
        _userManager = userManager;
        _logger = logger;
    }

    // ---------- public operations ----------

    public Task<(IReadOnlyList<PlanDto>, bool)> ListPlansAsync(CancellationToken ct) =>
        Guard("list-plans", write: false, ct, async token =>
        {
            var (products, truncated) = await OfferedProductsAsync(token);
            IReadOnlyList<PlanDto> plans = products.Select(ToPlan).ToList();
            return (plans, truncated);
        });

    public Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken ct) =>
        Guard("subscribe", write: true, ct, async token =>
        {
            var plan = await RequireOfferedPlanAsync(planHandle, token);
            var reference = Reference(userName);
            var customerId = await EnsureCustomerAsync(userName, reference, token);

            var subscription = await _converge.Once<Subscription>($"sub:{reference}:{plan.Handle}",
                find: async t => (await ListSubscriptionsAsync(customerId, t))
                    .FirstOrDefault(s => IsLive(s) && SamePlan(s, plan.Handle!)),
                write: async t =>
                {
                    var created = await _gate.Run(() => _client.Subscriptions.CreateSubscription(
                        new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = plan.Handle,
                                    CustomerId = customerId,
                                    // Plans take no card at signup: bill by invoice (remittance) instead of
                                    // automatic card capture, which Maxio refuses with no payment method on file.
                                    PaymentCollectionMethod = CollectionMethod.Remittance
                                }
                            }
                        }, cancellationToken: t), t);
                    return created.Subscription ?? throw new SubscriptionException(502, "Billing provider returned no subscription.");
                }, token);

            _logger.LogInformation("Subscription {SubscriptionId} is on plan {Plan} (subscribe)", subscription.Id, plan.Handle);
            return ToDto(subscription);
        });

    public Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userName, CancellationToken ct) =>
        Guard("my-subscriptions", write: false, ct, async token =>
        {
            var customerId = await FindCustomerIdAsync(Reference(userName), token);
            if (customerId is null) return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();
            var subs = await ListSubscriptionsAsync(customerId.Value, token);
            return subs.Select(ToDto).ToList();
        });

    public Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string newPlanHandle, CancellationToken ct) =>
        Guard("switch", write: true, ct, async token =>
        {
            var owned = await RequireOwnedAsync(userName, subscriptionId, token);
            var plan = await RequireOfferedPlanAsync(newPlanHandle, token);

            var result = await _converge.Once<Subscription>($"sub-id:{subscriptionId}",
                find: async t => (await ListSubscriptionsAsync(owned.CustomerId, t))
                    .FirstOrDefault(s => s.Id == subscriptionId && SamePlan(s, plan.Handle!)),
                write: async t =>
                {
                    var migrated = await _gate.Run(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                            }
                        }, cancellationToken: t), t);
                    return migrated.Subscription ?? throw new SubscriptionException(502, "Billing provider returned no subscription.");
                }, token);

            _logger.LogInformation("Subscription {SubscriptionId} switched to plan {Plan}", subscriptionId, plan.Handle);
            return ToDto(result);
        });

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct) =>
        Guard("cancel", write: true, ct, async token =>
        {
            var owned = await RequireOwnedAsync(userName, subscriptionId, token);

            var result = await _converge.Once<Subscription>($"sub-id:{subscriptionId}",
                find: async t => (await ListSubscriptionsAsync(owned.CustomerId, t))
                    .FirstOrDefault(s => s.Id == subscriptionId && !IsLive(s)),
                write: async t =>
                {
                    var canceled = await _gate.Run(() => _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t), t);
                    return canceled.Subscription ?? throw new SubscriptionException(502, "Billing provider returned no subscription.");
                }, token);

            _logger.LogInformation("Subscription {SubscriptionId} canceled", subscriptionId);
            return ToDto(result);
        });

    // ---------- Maxio reads ----------

    private async Task<(List<Product> Products, bool Truncated)> OfferedProductsAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= _settings.MaxPlanPages; page++)
        {
            var current = page;
            var batch = await _gate.Run(() => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = current,
                    PerPage = PlanPageSize
                }, cancellationToken: ct), ct);
            all.AddRange(batch.Select(b => b.Product).Where(p => p is { ArchivedAt: null } && !string.IsNullOrEmpty(p.Handle))!);
            if (batch.Count < PlanPageSize) return (all, false);
        }
        return (all, true); // hit the page cap while pages were still full
    }

    private async Task<Product> RequireOfferedPlanAsync(string handle, CancellationToken ct)
    {
        var (products, _) = await OfferedProductsAsync(ct);
        return products.FirstOrDefault(p => string.Equals(p.Handle, handle?.Trim(), StringComparison.OrdinalIgnoreCase))
               ?? throw new SubscriptionException(400, $"'{handle}' is not an available subscription plan.");
    }

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _gate.Run(() => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct), ct);
            var customer = response.Customer;
            return customer is { Id: not null } && string.Equals(customer.Reference, reference, StringComparison.Ordinal)
                ? customer.Id
                : null;
        }
        catch (ApiException ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomerAsync(string userName, string reference, CancellationToken ct)
    {
        var customer = await _converge.Once<Customer>($"customer:{reference}",
            find: async t => await FindCustomerIdAsync(reference, t) is { } id
                ? new Customer { Id = id, Reference = reference }
                : null,
            write: async t =>
            {
                var (first, last, email) = await IdentityDetailsAsync(userName);
                var created = await _gate.Run(() => _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = first,
                                LastName = last,
                                Email = email,
                                Reference = reference
                            }
                        }
                    }, cancellationToken: t), t);
                return created.Customer ?? throw new SubscriptionException(502, "Billing provider returned no customer.");
            }, ct);
        return customer.Id ?? throw new SubscriptionException(502, "Billing provider returned a customer without an id.");
    }

    private async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var list = await _gate.Run(() => _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct), ct);
        return list.Select(s => s.Subscription).Where(s => s is { Id: not null }).Select(s => s!).ToList();
    }

    /// <summary>Only an id in the caller's own subscription list is acted on; anything else is a 404.</summary>
    private async Task<(int CustomerId, Subscription Subscription)> RequireOwnedAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerIdAsync(Reference(userName), ct);
        if (customerId is not null)
        {
            var mine = (await ListSubscriptionsAsync(customerId.Value, ct)).FirstOrDefault(s => s.Id == subscriptionId);
            if (mine is not null) return (customerId.Value, mine);
        }
        throw new SubscriptionException(404, "Subscription not found.");
    }

    // ---------- identity / mapping ----------

    private static string Reference(string userName) => userName.Trim().ToLowerInvariant();

    private async Task<(string First, string Last, string Email)> IdentityDetailsAsync(string userName)
    {
        var user = await _userManager.FindByNameAsync(userName);
        var email = !string.IsNullOrWhiteSpace(user?.Email) ? user!.Email!
            : userName.Contains('@') ? userName : null;
        if (email is null)
            throw new SubscriptionException(422, "The account has no email address, which billing requires.");
        var local = email.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        var first = parts.Length > 0 ? parts[0] : "Shopper";
        var last = parts.Length > 1 ? string.Join(' ', parts.Skip(1)) : "Customer";
        return (first, last, email);
    }

    private static bool IsLive(Subscription s) =>
        s.State is not null && s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired
        && s.State != SubscriptionState.FailedToCreate;

    private static bool SamePlan(Subscription s, string handle) =>
        string.Equals(s.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase);

    private static PlanDto ToPlan(Product p) => new()
    {
        Handle = p.Handle,
        Name = p.Name,
        Description = p.Description,
        PriceInCents = p.PriceInCents,
        Price = p.PriceInCents / 100m,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value
    };

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents,
        Price = s.ProductPriceInCents / 100m,
        State = s.State?.Value,
        IsActive = IsLive(s),
        NextBillingDate = s.NextAssessmentAt
    };

    // ---------- error boundary: one ladder for every call ----------

    private async Task<T> Guard<T>(string operation, bool write, CancellationToken ct, Func<CancellationToken, Task<T>> body)
    {
        using var cts = _gate.Budgeted(ct, write);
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
            // covers ApiException<TError> and ResponseDeserializationException (status kept)
            var status = (int)ex.StatusCode;
            var detail = Detail(ex);
            if (status is 401 or 403)
            {
                _logger.LogError(ex, "Maxio {Operation}: credentials rejected (HTTP {Status})", operation, status);
                throw new SubscriptionException(502, "Billing provider unavailable.", ex);
            }
            if (status == 429 || status >= 500 || ex is ResponseDeserializationException && status is >= 200 and < 300)
            {
                _logger.LogError(ex, "Maxio {Operation}: provider failure (HTTP {Status})", operation, status);
                throw new SubscriptionException(status == 429 ? 503 : 502, "Billing provider temporarily unavailable.", ex);
            }
            _logger.LogWarning("Maxio {Operation}: request refused (HTTP {Status}) {Detail}", operation, status, detail);
            throw new SubscriptionException(status == 404 ? 404 : 422,
                detail ?? $"The billing provider refused the request (HTTP {status}).", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio {Operation}: timed out", operation);
            throw new SubscriptionException(504, "Billing provider did not answer in time; check my-subscriptions before retrying.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio {Operation}: unreachable", operation);
            throw new SubscriptionException(503, "Billing provider unreachable; check my-subscriptions before retrying.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio {Operation}: credentials missing or unusable", operation);
            throw new SubscriptionException(502, "Billing provider unavailable.", ex);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            _logger.LogError("Maxio {Operation}: call budget of {Budget} exceeded", operation, _gate.Budget);
            throw new SubscriptionException(504, "The operation took too long; check my-subscriptions before retrying.");
        }
    }

    private static string? Detail(ApiException ex) => ex switch
    {
        ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponseModel(out var m) ? string.Join("; ", m.Errors) : null,
        ApiException<MigrateSubscriptionProductError> e => e.Error.TryGetErrorListResponseModel(out var m) ? string.Join("; ", m.Errors) : null,
        _ => null
    };
}
