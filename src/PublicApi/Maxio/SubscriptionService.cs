using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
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

/// <summary>
/// The one class that fronts the Maxio SDK. Maxio is the system of record: nothing is stored locally;
/// the eShop user is linked to a Maxio customer through the customer's <c>reference</c>.
/// </summary>
public class SubscriptionService
{
    private const int PER_PAGE = 200;
    private const int MAX_PAGES = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly Converge _converge;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, Converge converge,
        UserManager<ApplicationUser> users, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _converge = converge;
        _users = users;
        _logger = logger;
    }

    // ---------- public operations ----------

    public Task<PlanListDto> ListPlansAsync(CancellationToken abort) =>
        Guard("list-plans", abort, async (rd, wr) =>
        {
            var (plans, complete) = await FetchPlansAsync(rd);
            return new PlanListDto(plans.Select(ToDto).ToList(), complete);
        });

    public Task<SubscriptionDto> SubscribeAsync(string? userName, string? planHandle, CancellationToken abort) =>
        Guard("subscribe", abort, async (rd, wr) =>
        {
            var plan = await RequirePlanAsync(planHandle, rd);
            var user = await ResolveUserAsync(userName);
            var custRef = CustomerReference(user);

            var customer = await _converge.Once("cust:" + custRef,
                async ct => await FindCustomerAsync(custRef, ct),
                async ct => (await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = FirstNameFor(user),
                            LastName = "Customer",
                            Email = user.Email ?? $"{user.UserName}@eshop.invalid",
                            Reference = custRef,
                        }
                    }
                }, NoRetry, ct)).Customer,
                wr);

            if (customer.Id is not int customerId)
                throw new SubscriptionException(502, "Billing provider returned an unexpected response.");

            var sub = await _converge.Once("sub:" + custRef + ":" + plan.Handle,
                async ct => (await ListSubscriptionsAsync(customerId, ct))
                    .FirstOrDefault(s => string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal) && !IsTerminal(s)),
                async ct => (await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription { ProductHandle = plan.Handle, CustomerId = customerId, PaymentCollectionMethod = CollectionMethod.TryGetKnownValue(_settings.PaymentCollectionMethod, out var cm) ? cm : CollectionMethod.Remittance }
                    }
                }, NoRetry, ct)).Subscription!,
                wr);

            _logger.LogInformation("Maxio subscribe ok user={User} plan={Plan} subscription={Sub}", UserKey(user), plan.Handle, sub.Id);
            return ToDto(sub);
        });

    public Task<List<SubscriptionDto>> MySubscriptionsAsync(string? userName, CancellationToken abort) =>
        Guard("my-subscriptions", abort, async (rd, wr) =>
        {
            var user = await ResolveUserAsync(userName);
            var customer = await FindCustomerAsync(CustomerReference(user), rd);
            if (customer?.Id is not int id) return new List<SubscriptionDto>();
            return (await ListSubscriptionsAsync(id, rd)).Select(ToDto).ToList();
        });

    public Task<SubscriptionDto> SwitchAsync(string? userName, int subscriptionId, string? planHandle, CancellationToken abort) =>
        Guard("switch", abort, async (rd, wr) =>
        {
            var plan = await RequirePlanAsync(planHandle, rd);
            var user = await ResolveUserAsync(userName);
            await RequireOwnedAsync(user, subscriptionId, rd);

            var sub = await _converge.Once($"switch:{subscriptionId}:{plan.Handle}",
                async ct =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, ct);
                    return string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal) ? s : null;
                },
                async ct => (await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                    }
                }, NoRetry, ct)).Subscription!,
                wr);

            _logger.LogInformation("Maxio switch ok user={User} subscription={Sub} plan={Plan}", UserKey(user), subscriptionId, plan.Handle);
            return ToDto(sub);
        });

    public Task<SubscriptionDto> CancelAsync(string? userName, int subscriptionId, CancellationToken abort) =>
        Guard("cancel", abort, async (rd, wr) =>
        {
            var user = await ResolveUserAsync(userName);
            await RequireOwnedAsync(user, subscriptionId, rd);

            var sub = await _converge.Once($"cancel:{subscriptionId}",
                async ct =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, ct);
                    return s.State == SubscriptionState.Canceled ? s : null;
                },
                async ct => (await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
                {
                    SubscriptionId = subscriptionId
                }, NoRetry, ct)).Subscription!,
                wr);

            _logger.LogInformation("Maxio cancel ok user={User} subscription={Sub}", UserKey(user), subscriptionId);
            return ToDto(sub);
        });

    // ---------- helpers ----------

    private async Task<(List<Product> Plans, bool Complete)> FetchPlansAsync(CancellationToken ct)
    {
        var plans = new List<Product>();
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                Page = page,
                PerPage = PER_PAGE,
            }, cancellationToken: ct);
            plans.AddRange(batch.Select(b => b.Product).Where(p => p.ArchivedAt is null));
            if (batch.Count < PER_PAGE) return (plans, true);
        }
        return (plans, false);
    }

    // Invariant I1: a plan handle supplied by a caller must be one the configured family lists.
    private async Task<Product> RequirePlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new SubscriptionException(400, "planHandle is required.");
        var (plans, complete) = await FetchPlansAsync(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (!complete) throw new SubscriptionException(503, "The plan catalog is temporarily unavailable.");
        throw new SubscriptionException(400, "Unknown plan.");
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var c = (await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct)).Customer;
            return string.Equals(c.Reference, reference, StringComparison.Ordinal) ? c : null;
        }
        catch (ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: ct);
        return list.Select(r => r.Subscription).Where(s => s is not null).Select(s => s!).ToList();
    }

    private async Task<Subscription> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        var r = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
        return r.Subscription ?? throw new SubscriptionException(404, "Subscription not found.");
    }

    // Invariant I2: a subscription id from the caller must belong to the caller's customer reference.
    private async Task RequireOwnedAsync(ApplicationUser user, int subscriptionId, CancellationToken ct)
    {
        Subscription sub;
        try { sub = await ReadSubscriptionAsync(subscriptionId, ct); }
        catch (ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new SubscriptionException(404, "Subscription not found.");
        }
        if (!string.Equals(sub.Customer?.Reference, CustomerReference(user), StringComparison.Ordinal))
            throw new SubscriptionException(404, "Subscription not found.");
    }

    private async Task<ApplicationUser> ResolveUserAsync(string? userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
            throw new SubscriptionException(401, "Unauthenticated.");
        return await _users.FindByNameAsync(userName)
               ?? throw new SubscriptionException(401, "Unknown user.");
    }

    private static string CustomerReference(ApplicationUser user) => "eshop-user:" + user.Id;
    private static string UserKey(ApplicationUser user) => user.Id;

    private static string FirstNameFor(ApplicationUser user)
    {
        var local = (user.Email ?? user.UserName ?? "eShop").Split('@')[0];
        return string.IsNullOrWhiteSpace(local) ? "eShop" : local;
    }

    private static bool IsTerminal(Subscription s) =>
        s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired || s.State == SubscriptionState.FailedToCreate;

    private static PlanDto ToDto(Product p) => new(p.Handle, p.Name, p.Description, p.PriceInCents, p.Interval,
        p.IntervalUnit?.Value, p.RequireCreditCard);

    private static SubscriptionDto ToDto(Subscription s) => new(s.Id, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents,
        s.State?.Value, s.NextAssessmentAt, s.CanceledAt);

    /// <summary>
    /// One total budget per handler (reads are also cut by the caller hanging up; writes are not),
    /// and one place where SDK failures become caller-safe SubscriptionExceptions.
    /// </summary>
    private async Task<T> Guard<T>(string op, CancellationToken abort, Func<CancellationToken, CancellationToken, Task<T>> body)
    {
        using var budget = new CancellationTokenSource(Budget);
        using var read = CancellationTokenSource.CreateLinkedTokenSource(budget.Token, abort);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            return await body(read.Token, budget.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || budget.IsCancellationRequested)
        {
            var mapped = Translate(op, ex);
            throw mapped;
        }
        finally
        {
            _logger.LogDebug("Maxio op={Op} durationMs={Ms}", op, sw.ElapsedMilliseconds);
        }
    }

    private SubscriptionException Translate(string op, Exception ex)
    {
        switch (ex)
        {
            case SubscriptionException se:
                return se;
            case ApiException<CreateSubscriptionError> t when t.Error.TryGetErrorListResponseModel(out var m):
                _logger.LogWarning("Maxio {Op} refused {Status}: {Errors}", op, (int)t.StatusCode, string.Join("; ", m.Errors));
                return new SubscriptionException(422, "The billing provider declined the request.", ex);
            case ApiException<MigrateSubscriptionProductError> t when t.Error.TryGetErrorListResponseModel(out var m):
                _logger.LogWarning("Maxio {Op} refused {Status}: {Errors}", op, (int)t.StatusCode, string.Join("; ", m.Errors));
                return new SubscriptionException(422, "The billing provider declined the request.", ex);
            case ResponseDeserializationException rd:
                _logger.LogError(rd, "Maxio {Op} returned an unreadable body (status {Status})", op, (int)rd.StatusCode);
                return new SubscriptionException(502, "The billing provider returned a response that could not be processed.", ex);
            case ApiException api:
                var status = (int)api.StatusCode;
                var correlation = api.Headers.TryGetValues("X-Request-Id", out var ids) ? string.Join(",", ids) : null;
                _logger.LogWarning("Maxio {Op} failed with {Status} (request-id {RequestId})", op, status, correlation);
                return status switch
                {
                    404 => new SubscriptionException(404, "Not found.", ex),
                    400 or 409 or 422 => new SubscriptionException(422, "The billing provider declined the request.", ex),
                    429 => new SubscriptionException(503, "Billing is temporarily unavailable.", ex),
                    _ => new SubscriptionException(502, "Billing provider error.", ex),
                };
            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio {Op} timed out", op);
                return new SubscriptionException(504, "The billing provider did not answer in time.", ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Maxio {Op} unreachable", op);
                return new SubscriptionException(503, "The billing provider is unreachable.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio {Op}: credentials missing or rejected", op);
                return new SubscriptionException(502, "Billing is misconfigured.", ex);
            case OperationCanceledException:
                _logger.LogError("Maxio {Op} exceeded its total budget", op);
                return new SubscriptionException(504, "The billing provider did not answer in time.", ex);
            default:
                _logger.LogError(ex, "Maxio {Op} unexpected failure", op);
                return new SubscriptionException(500, "Unexpected error.", ex);
        }
    }
}
