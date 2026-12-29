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
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Subscription use cases on top of Maxio Advanced Billing. Maxio is the system of record: nothing is
/// stored locally; the Maxio customer is found by its reference (the eShop user name).
/// </summary>
public class SubscriptionService
{
    private const int PageSize = 200;
    private const int MaxPages = 25;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };
    private static readonly HashSet<string> TerminalStates = new() { "canceled", "expired", "failed_to_create", "trial_ended" };

    // Striped in-process locks serialising find-then-create per user (no per-user state is kept).
    private static readonly SemaphoreSlim[] Locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioOptions _options;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, MaxioOptions options,
        UserManager<ApplicationUser> userManager, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _options = options;
        _userManager = userManager;
        _logger = logger;
    }

    // ---------------------------------------------------------------- public use cases

    public Task<PlanCatalog> GetPlansAsync(CancellationToken requestAborted) =>
        Run(async c => await ReadCatalogAsync(c.Read), requestAborted);

    public Task<IReadOnlyList<SubscriptionInfo>> GetMySubscriptionsAsync(string? userName, CancellationToken requestAborted) =>
        Run<IReadOnlyList<SubscriptionInfo>>(async c =>
        {
            var reference = RequireUser(userName);
            var customer = await FindCustomerAsync(reference, c.Read);
            if (customer is null) return Array.Empty<SubscriptionInfo>();
            var subs = await ListFamilySubscriptionsAsync(customer.Id!.Value, c.Read);
            return subs.Select(Map).ToList();
        }, requestAborted);

    public Task<SubscriptionInfo> SubscribeAsync(string? userName, string? planHandle, CancellationToken requestAborted) =>
        Run(async c =>
        {
            var reference = RequireUser(userName);
            if (string.IsNullOrWhiteSpace(planHandle))
                throw new MaxioServiceException(400, "planHandle is required.");

            var plan = await RequirePlanAsync(planHandle, c.Read);
            if (plan.RequiresPaymentMethod)
                throw new MaxioServiceException(422, "This plan requires a payment method, which is not supported here.");

            var gate = Locks[(uint)reference.GetHashCode() % Locks.Length];
            await gate.WaitAsync(c.Write);
            try
            {
                var customer = await FindOrCreateCustomerAsync(reference, c);
                var customerId = customer.Id!.Value;

                var held = await FindLiveSubscriptionAsync(customerId, c.Write);
                if (held is not null)
                {
                    if (HandleOf(held) == plan.Handle)
                    {
                        Log("reused", reference, held.Id);
                        return Map(held);
                    }
                    throw new MaxioServiceException(409,
                        "You already have an active subscription to another plan; use the switch endpoint to change plans.");
                }

                var sub = await WriteSettledAsync(
                    async () => (await _client.Subscriptions.CreateSubscription(
                        new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = plan.Handle,
                                    CustomerId = customerId,
                                    // Plans here need no payment method: bill by invoice (remittance) instead of card.
                                    PaymentCollectionMethod = CollectionMethodFor(_options.PaymentCollectionMethod),
                                }
                            }
                        }, SendOnce, c.Write)).Subscription,
                    async () =>
                    {
                        var now = await FindLiveSubscriptionAsync(customerId, c.Write);
                        return now is not null && HandleOf(now) == plan.Handle ? now : null;
                    });
                Log("created", reference, sub.Id);
                return Map(sub);
            }
            finally
            {
                gate.Release();
            }
        }, requestAborted);

    public Task<SubscriptionInfo> SwitchAsync(string? userName, int subscriptionId, string? planHandle, CancellationToken requestAborted) =>
        Run(async c =>
        {
            var reference = RequireUser(userName);
            if (string.IsNullOrWhiteSpace(planHandle))
                throw new MaxioServiceException(400, "planHandle is required.");

            var sub = await RequireOwnedAsync(reference, subscriptionId, c.Read);
            var plan = await RequirePlanAsync(planHandle, c.Read);

            if (HandleOf(sub) == plan.Handle) { Log("already-on-plan", reference, sub.Id); return Map(sub); }
            var state = sub.State?.Value;
            if (state != "active" && state != "trialing")
                throw new MaxioServiceException(409, $"The subscription is {state ?? "not active"} and cannot be switched.");
            if (plan.RequiresPaymentMethod)
                throw new MaxioServiceException(422, "This plan requires a payment method, which is not supported here.");

            var switched = await WriteSettledAsync(
                async () => (await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                        }
                    }, SendOnce, c.Write)).Subscription,
                async () =>
                {
                    var now = await ReadSubscriptionAsync(subscriptionId, c.Write);
                    return now is not null && HandleOf(now) == plan.Handle ? now : null;
                });
            Log("switched", reference, switched.Id);
            return Map(switched);
        }, requestAborted);

    public Task<SubscriptionInfo> CancelAsync(string? userName, int subscriptionId, CancellationToken requestAborted) =>
        Run(async c =>
        {
            var reference = RequireUser(userName);
            var sub = await RequireOwnedAsync(reference, subscriptionId, c.Read);
            if (sub.State?.Value == "canceled") { Log("already-canceled", reference, sub.Id); return Map(sub); }

            var canceled = await WriteSettledAsync(
                async () => (await _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, SendOnce, c.Write)).Subscription,
                async () =>
                {
                    var now = await ReadSubscriptionAsync(subscriptionId, c.Write);
                    return now?.State?.Value == "canceled" ? now : null;
                });
            Log("canceled", reference, canceled.Id);
            return Map(canceled);
        }, requestAborted);

    // ---------------------------------------------------------------- Maxio helpers

    private async Task<PlanCatalog> ReadCatalogAsync(CancellationToken ct)
    {
        var plans = new List<PlanInfo>();
        var complete = false;
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _options.ProductFamilyHandle,
                    Page = page,
                    PerPage = PageSize,
                }, cancellationToken: ct);

            foreach (var p in items.Select(i => i.Product).Where(p => p is { Handle: not null, ArchivedAt: null }))
            {
                plans.Add(new PlanInfo(p!.Handle!, p.Name, p.Description, p.PriceInCents, p.Interval,
                    p.IntervalUnit?.Value, p.RequireCreditCard == true || p.RequestCreditCard == true));
            }

            if (items.Count < PageSize) { complete = true; break; }
        }
        return new PlanCatalog(plans, complete);
    }

    private async Task<PlanInfo> RequirePlanAsync(string handle, CancellationToken ct)
    {
        var catalog = await ReadCatalogAsync(ct);
        var plan = catalog.Plans.FirstOrDefault(p => p.Handle == handle);
        if (plan is not null) return plan;
        if (!catalog.IsComplete)
            throw new MaxioServiceException(503, "The plan catalog could not be read completely; try again later.");
        throw new MaxioServiceException(400, "Unknown plan handle.");
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return response.Customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> FindOrCreateCustomerAsync(string reference, OpContext c)
    {
        var existing = await FindCustomerAsync(reference, c.Write);
        if (existing is not null) return existing;

        var user = await _userManager.FindByNameAsync(reference);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email))
            throw new MaxioServiceException(422, "Your account has no email address, which billing requires.");

        return await WriteSettledAsync(
            async () => (await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = email.Split('@')[0],
                            LastName = "Customer",
                            Email = email,
                            Reference = reference,
                        }
                    }
                }, SendOnce, c.Write)).Customer,
            () => FindCustomerAsync(reference, c.Write));
    }

    private async Task<IReadOnlyList<Subscription>> ListFamilySubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return list.Select(r => r.Subscription)
            .Where(s => s is not null && s.Product?.ProductFamily?.Handle == _options.ProductFamilyHandle)
            .Select(s => s!).ToList();
    }

    private async Task<Subscription?> FindLiveSubscriptionAsync(int customerId, CancellationToken ct) =>
        (await ListFamilySubscriptionsAsync(customerId, ct))
            .FirstOrDefault(s => s.State?.Value is { } st && !TerminalStates.Contains(st));

    private async Task<Subscription?> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        try
        {
            return (await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>Returns the caller's own subscription or 404 (never reveals other users' subscriptions).</summary>
    private async Task<Subscription> RequireOwnedAsync(string reference, int subscriptionId, CancellationToken ct)
    {
        var notFound = new MaxioServiceException(404, "Subscription not found.");
        var customer = await FindCustomerAsync(reference, ct);
        if (customer is null) throw notFound;
        var sub = await ReadSubscriptionAsync(subscriptionId, ct);
        if (sub is null || sub.Customer?.Id != customer.Id ||
            sub.Product?.ProductFamily?.Handle != _options.ProductFamilyHandle)
            throw notFound;
        return sub;
    }

    /// <summary>
    /// Sends a write once. If it is refused or its outcome is unknown, reads what the provider holds:
    /// held => success. An unknown outcome that holds nothing is repeated once, then read again.
    /// </summary>
    private async Task<T> WriteSettledAsync<T>(Func<Task<T?>> write, Func<Task<T?>> settle) where T : class
    {
        try
        {
            return await write() ?? throw new MaxioServiceException(502, "Billing provider returned an empty response.");
        }
        catch (Exception first) when (first is not MaxioServiceException && first is not OperationCanceledException)
        {
            var held = await settle();
            if (held is not null) return held;
            if (!IsAmbiguous(first)) throw;

            try
            {
                return await write() ?? throw new MaxioServiceException(502, "Billing provider returned an empty response.");
            }
            catch (Exception second) when (second is not MaxioServiceException && second is not OperationCanceledException)
            {
                held = await settle();
                if (held is not null) return held;
                throw;
            }
        }
    }

    private static bool IsAmbiguous(Exception ex) => ex switch
    {
        SdkConnectionException => true, // includes SdkTimeoutException
        ResponseDeserializationException d => (int)d.StatusCode is >= 200 and < 300 or >= 500,
        ApiException a => (int)a.StatusCode >= 500,
        _ => false,
    };

    // ---------------------------------------------------------------- plumbing

    private sealed record OpContext(CancellationToken Read, CancellationToken Write);

    /// <summary>
    /// Whole-request budget. Reads also stop when the caller hangs up; writes run on the budget alone
    /// so a hang-up never cuts a write the provider may be carrying out.
    /// </summary>
    private async Task<T> Run<T>(Func<OpContext, Task<T>> body, CancellationToken requestAborted)
    {
        using var budget = new CancellationTokenSource(Budget);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, budget.Token);
        try
        {
            return await body(new OpContext(linked.Token, budget.Token));
        }
        catch (MaxioServiceException)
        {
            throw;
        }
        catch (OperationCanceledException) when (requestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw Translate(ex);
        }
    }

    private MaxioServiceException Translate(Exception ex)
    {
        switch (ex)
        {
            case OperationCanceledException:
            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio call timed out");
                return new MaxioServiceException(504, "The billing provider did not answer in time.", ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Maxio unreachable");
                return new MaxioServiceException(502, "The billing provider is unreachable.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials missing or not applied");
                return new MaxioServiceException(502, "Billing is temporarily unavailable.", ex);
            case ResponseDeserializationException d:
                _logger.LogError(ex, "Maxio returned an unreadable body (HTTP {Status})", (int)d.StatusCode);
                return new MaxioServiceException(502, "The billing provider returned a response that could not be processed.", ex);
            case ApiException a:
                var status = (int)a.StatusCode;
                var detail = a switch
                {
                    ApiException<RawError> raw => Truncate(raw.Error.ReadAsString()),
                    ApiException<CreateSubscriptionError> cs => cs.Error.TryGetErrorListResponseModel(out var l)
                        ? Truncate(string.Join("; ", l.Errors))
                        : cs.Error.TryGetRawError(out var cr) ? Truncate(cr.ReadAsString()) : null,
                    ApiException<MigrateSubscriptionProductError> mp => mp.Error.TryGetErrorListResponseModel(out var m)
                        ? Truncate(string.Join("; ", m.Errors))
                        : mp.Error.TryGetRawError(out var mr) ? Truncate(mr.ReadAsString()) : null,
                    _ => null,
                };
                if (status is >= 400 and < 500 && status is not (401 or 403 or 429))
                {
                    _logger.LogWarning("Maxio rejected a request with HTTP {Status}: {Detail}", status, detail);
                    return new MaxioServiceException(status == 404 ? 404 : 422,
                        status == 404 ? "Not found at the billing provider."
                            : "The billing provider rejected the request." + (detail is null ? "" : " " + detail), ex);
                }
                _logger.LogError("Maxio failure HTTP {Status}: {Detail}", status, detail);
                return new MaxioServiceException(status == 429 ? 503 : 502, "Billing is temporarily unavailable.", ex);
            default:
                _logger.LogError(ex, "Unexpected billing failure");
                return new MaxioServiceException(500, "Unexpected billing failure.", ex);
        }
    }

    private static string? Truncate(string? s) => s is { Length: > 300 } ? s[..300] : s;

    private static string RequireUser(string? userName) =>
        string.IsNullOrWhiteSpace(userName)
            ? throw new MaxioServiceException(401, "The token carries no user identity.")
            : userName;

    private static MaxioAdvancedBilling.Models.Enums.CollectionMethod CollectionMethodFor(string? configured) =>
        configured?.Trim().ToLowerInvariant() switch
        {
            "invoice" => MaxioAdvancedBilling.Models.Enums.CollectionMethod.Invoice,
            "prepaid" => MaxioAdvancedBilling.Models.Enums.CollectionMethod.Prepaid,
            "automatic" => MaxioAdvancedBilling.Models.Enums.CollectionMethod.Automatic,
            _ => MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance,
        };

    private static string? HandleOf(Subscription s) => s.Product?.Handle;

    private static SubscriptionInfo Map(Subscription s) => new(
        s.Id ?? 0, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents ?? s.Product?.PriceInCents,
        s.State?.Value, s.NextAssessmentAt, s.CanceledAt);

    private void Log(string outcome, string reference, int? subscriptionId)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(reference)))[..10];
        _logger.LogInformation("Subscription {Outcome}: user {UserHash}, subscription {SubscriptionId}", outcome, hash, subscriptionId);
    }
}
