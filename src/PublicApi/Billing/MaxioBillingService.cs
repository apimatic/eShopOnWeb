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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public interface IMaxioBillingService
{
    Task<PlanCatalog> ListPlansAsync(CancellationToken ct);
    Task<SubscribeResult> SubscribeAsync(SubscriberIdentity user, string? planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListSubscriptionsAsync(SubscriberIdentity user, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(SubscriberIdentity user, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(SubscriberIdentity user, int subscriptionId, CancellationToken ct);
}

/// <summary>
/// The only place that talks to Maxio. Every failure leaves here as a <see cref="BillingException"/>.
/// </summary>
public class MaxioBillingService : IMaxioBillingService
{
    private const int PerPage = 200;
    private const int MaxPages = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);

    /// <summary>Shared by every write (non-GET) call: the SDK never resends it.</summary>
    private static readonly RequestOptions WriteOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly Turns _turns;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, Turns turns,
        ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _turns = turns;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<PlanCatalog> ListPlansAsync(CancellationToken ct) =>
        Run(false, ct, t => ReadCatalog(t));

    /// <summary>Walks every page of the configured family's plans; flags a cut-short walk.</summary>
    private async Task<PlanCatalog> ReadCatalog(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new Req.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct);

            foreach (var item in items)
            {
                var p = item.Product;
                if (p?.Handle is null || p.ArchivedAt is not null) continue;
                plans.Add(new PlanDto
                {
                    Handle = p.Handle,
                    Name = p.Name,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents,
                    Price = p.PriceInCents is long c ? c / 100m : null,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                });
            }
            if (items.Count < PerPage) return new PlanCatalog(plans, false);
        }
        return new PlanCatalog(plans, true);
    }

    private static async Task RequireOffered(Func<Task<PlanCatalog>> read, string handle)
    {
        var catalog = await read();
        if (catalog.Plans.Any(p => string.Equals(p.Handle, handle, StringComparison.Ordinal))) return;
        if (catalog.Truncated)
            throw new BillingException(HttpStatusCode.ServiceUnavailable,
                "The plan catalog could not be read completely; please retry.");
        throw new BillingException(HttpStatusCode.UnprocessableEntity, $"Plan '{handle}' is not offered.");
    }

    // ------------------------------------------------------------ subscribe

    public Task<SubscribeResult> SubscribeAsync(SubscriberIdentity user, string? planHandle, CancellationToken ct)
    {
        var plan = string.IsNullOrWhiteSpace(planHandle) ? _settings.DefaultPlanHandle : planHandle.Trim();
        if (string.IsNullOrWhiteSpace(plan))
            throw new BillingException(HttpStatusCode.UnprocessableEntity, "planHandle is required.");

        return Run(true, ct, t => _turns.Take($"sub|{user.UserId}|{plan}", async () =>
        {
            await RequireOffered(() => ReadCatalog(t), plan);
            var customerId = await EnsureCustomer(user, t);

            // A second request for the same plan is a repeat: the live subscription is the answer.
            var existing = await FindLive(customerId, plan, t);
            if (existing is not null) return new SubscribeResult(existing, false);

            try
            {
                var resp = await _client.Subscriptions.CreateSubscription(
                    new Req.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan,
                                CustomerId = customerId,
                                // No card capture: the shopper is billed by invoice (remittance collection).
                                PaymentCollectionMethod = CollectionMethod.Remittance,
                            },
                        },
                    }, WriteOnce, t);
                _logger.LogInformation("Maxio subscription created for customer {CustomerId} on plan {Plan}", customerId, plan);
                if (resp.Subscription is { } s) return new SubscribeResult(ToDto(s), true);
                throw Unreadable();
            }
            catch (Exception ex) when (IsAmbiguous(ex))
            {
                var match = await FindLive(customerId, plan, t);
                if (match is not null) return new SubscribeResult(match, true);
                throw;
            }
        }, t));
    }

    private async Task<SubscriptionDto?> FindLive(int customerId, string plan, CancellationToken ct)
    {
        var subs = await _client.Customers.ListCustomerSubscriptions(
            new Req.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return subs.Select(r => r.Subscription)
            .Where(s => s is not null && IsLive(s) && s.Product?.Handle == plan)
            .Select(s => ToDto(s!))
            .FirstOrDefault();
    }

    /// <summary>Looks up the caller's Maxio customer by reference; creates it only when absent.</summary>
    private async Task<int> EnsureCustomer(SubscriberIdentity user, CancellationToken ct)
    {
        var found = await ReadCustomer(user, ct);
        if (found is not null) return found.Value;

        var local = user.Email.Split('@')[0];
        try
        {
            var created = await _client.Customers.CreateCustomer(
                new Req.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                            LastName = "Shopper",
                            Email = user.Email,
                            Reference = user.UserId,
                        },
                    },
                }, WriteOnce, ct);
            return created.Customer.Id ?? throw Unreadable();
        }
        catch (Exception ex) when (IsAmbiguous(ex) || IsRefusal(ex))
        {
            // Dropped call, or a refusal saying the reference exists: read once more.
            var again = await ReadCustomer(user, ct);
            if (again is not null) return again.Value;
            throw;
        }
    }

    private async Task<int?> ReadCustomer(SubscriberIdentity user, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new Req.Customers.ReadCustomerByReferenceRequest { Reference = user.UserId }, cancellationToken: ct);
            return r.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    // ------------------------------------------------------ my subscriptions

    public Task<IReadOnlyList<SubscriptionDto>> ListSubscriptionsAsync(SubscriberIdentity user, CancellationToken ct) =>
        Run(false, ct, async t =>
        {
            var customerId = await ReadCustomer(user, t);
            if (customerId is null) return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();
            var subs = await _client.Customers.ListCustomerSubscriptions(
                new Req.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId.Value }, cancellationToken: t);
            return subs.Where(r => r.Subscription is not null).Select(r => ToDto(r.Subscription!)).ToList();
        });

    // --------------------------------------------------------- switch / cancel

    public Task<SubscriptionDto> SwitchAsync(SubscriberIdentity user, int subscriptionId, string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(HttpStatusCode.UnprocessableEntity, "planHandle is required.");
        var plan = planHandle.Trim();

        return Run(true, ct, t => _turns.Take($"sw|{subscriptionId}", async () =>
        {
            var current = await ReadOwned(user, subscriptionId, t);
            await RequireOffered(() => ReadCatalog(t), plan);
            if (IsEnded(current))
                throw new BillingException(HttpStatusCode.UnprocessableEntity, "The subscription is no longer active.");
            if (current.Product?.Handle == plan) return ToDto(current);   // already there: the answer

            return await WriteThenReconcile(
                async () => (await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new Req.SubscriptionProducts.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = plan },
                        },
                    }, WriteOnce, t)).Subscription,
                async () =>
                {
                    var s = (await _client.Subscriptions.ReadSubscription(
                        new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t)).Subscription;
                    return s is not null && s.Product?.Handle == plan && !IsEnded(s) ? s : null;
                });
        }, t));
    }

    public Task<SubscriptionDto> CancelAsync(SubscriberIdentity user, int subscriptionId, CancellationToken ct) =>
        Run(true, ct, t => _turns.Take($"sw|{subscriptionId}", async () =>
        {
            var current = await ReadOwned(user, subscriptionId, t);
            if (IsCanceled(current)) return ToDto(current);               // already there: the answer

            return await WriteThenReconcile(
                async () => (await _client.SubscriptionStatus.CancelSubscription(
                    new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = subscriptionId }, WriteOnce, t)).Subscription,
                async () =>
                {
                    var s = (await _client.Subscriptions.ReadSubscription(
                        new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t)).Subscription;
                    return s is not null && IsCanceled(s) ? s : null;
                });
        }, t));

    /// <summary>Sends the write once; after a dropped call or a 4xx refusal, one read decides.</summary>
    private async Task<SubscriptionDto> WriteThenReconcile(Func<Task<Subscription?>> write, Func<Task<Subscription?>> find)
    {
        try
        {
            var s = await write();
            return s is not null ? ToDto(s) : throw Unreadable();
        }
        catch (Exception ex) when (IsAmbiguous(ex) || IsRefusal(ex))
        {
            var match = await find();
            if (match is not null) return ToDto(match);
            throw;
        }
    }

    /// <summary>Reads the subscription and proves it belongs to the caller; otherwise 404 (never leaks existence).</summary>
    private async Task<Subscription> ReadOwned(SubscriberIdentity user, int subscriptionId, CancellationToken ct)
    {
        var notFound = new BillingException(HttpStatusCode.NotFound, "Subscription not found.");
        var customerId = await ReadCustomer(user, ct);
        if (customerId is null) throw notFound;
        Subscription? sub;
        try
        {
            sub = (await _client.Subscriptions.ReadSubscription(
                new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw notFound;
        }
        if (sub?.Customer?.Id != customerId) throw notFound;
        return sub;
    }

    // ------------------------------------------------------------- plumbing

    /// <summary>Runs a call on the total budget and translates every SDK failure at this one boundary.</summary>
    private async Task<T> Run<T>(bool write, CancellationToken ct, Func<CancellationToken, Task<T>> body)
    {
        // A read stops when the client hangs up; a write runs on the budget alone so a hang-up
        // never cuts it after Maxio may have acted.
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (BillingException) { throw; }
        catch (Exception ex) when (ex is not OperationCanceledException || cts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw Translate(ex, write);
        }
    }


    private BillingException Translate(Exception ex, bool write)
    {
        switch (ex)
        {
            case OperationCanceledException:
                _logger.LogError("Maxio call exceeded the total budget");
                return new BillingException(HttpStatusCode.GatewayTimeout,
                    write ? "The billing system did not answer in time; the outcome is unknown." : "The billing system did not answer in time.");
            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio call timed out");
                return new BillingException(HttpStatusCode.GatewayTimeout,
                    write ? "The billing system did not answer in time; the outcome is unknown." : "The billing system did not answer in time.");
            case SdkConnectionException:
                _logger.LogError(ex, "Maxio unreachable");
                return new BillingException(HttpStatusCode.ServiceUnavailable,
                    write ? "The billing system could not be reached; the outcome is unknown." : "The billing system could not be reached.");
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials missing or not applicable");
                return new BillingException(HttpStatusCode.BadGateway, "The billing system is unavailable.");
            case ResponseDeserializationException rd:
                _logger.LogError(ex, "Maxio returned an unreadable body (status {Status})", (int)rd.StatusCode);
                if ((int)rd.StatusCode is >= 200 and < 300)
                    return new BillingException(HttpStatusCode.BadGateway, "The billing system returned an unreadable answer; the outcome is unknown.");
                return FromStatus(rd.StatusCode, null);
            case ApiException<CreateCustomerError> e:
                return FromStatus(e.StatusCode, e.Error.TryGetCustomerErrorResponseModel(out var ce) ? ce.ToString() : null);
            case ApiException<CreateSubscriptionError> e:
                return FromStatus(e.StatusCode, e.Error.TryGetErrorListResponseModel(out var se) ? Join(se.Errors) : null);
            case ApiException<MigrateSubscriptionProductError> e:
                return FromStatus(e.StatusCode, e.Error.TryGetErrorListResponseModel(out var me) ? Join(me.Errors) : null);
            case ApiException<CancelSubscriptionError> e:
                return FromStatus(e.StatusCode,
                    e.Error.TryGetCancelSubscriptionErrorResponse(out var cu) && cu.TryGetErrorListResponseModel(out var cl) ? Join(cl.Errors) : null);
            case ApiException a:
                return FromStatus(a.StatusCode, null);
            default:
                _logger.LogError(ex, "Unexpected failure talking to Maxio");
                return new BillingException(HttpStatusCode.InternalServerError, "Unexpected error.");
        }
    }

    private BillingException FromStatus(HttpStatusCode status, string? detail)
    {
        var code = (int)status;
        if (code is 401 or 403) { _logger.LogError("Maxio refused our credentials ({Status})", code); return new BillingException(HttpStatusCode.BadGateway, "The billing system is unavailable."); }
        if (code == 429) { _logger.LogWarning("Maxio rate limit reached"); return new BillingException(HttpStatusCode.ServiceUnavailable, "The billing system is busy; please retry."); }
        if (code == 404) return new BillingException(HttpStatusCode.NotFound, "Not found.");
        if (code == 422)
        {
            _logger.LogWarning("Maxio refused the request: {Detail}", detail);
            return new BillingException(HttpStatusCode.UnprocessableEntity, detail ?? "The billing system refused the request.");
        }
        if (code is >= 400 and < 500)
        {
            _logger.LogError("Unexpected Maxio status {Status}", code);
            return new BillingException(HttpStatusCode.BadGateway, "The billing system rejected the request.");
        }
        _logger.LogError("Maxio server error {Status}", code);
        return new BillingException(HttpStatusCode.BadGateway, "The billing system is unavailable.");
    }

    private static string Join(IReadOnlyList<string> errors) => string.Join("; ", errors);

    /// <summary>The write may have landed: no usable answer, or a 2xx whose body could not be read.</summary>
    private static bool IsAmbiguous(Exception ex) =>
        ex is SdkConnectionException
        || ex is ResponseDeserializationException { StatusCode: >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices };

    private static bool IsRefusal(Exception ex) =>
        ex is ApiException a && a is not ResponseDeserializationException && (int)a.StatusCode is >= 400 and < 500
            && (int)a.StatusCode is not (401 or 403 or 429);

    private static Exception Unreadable() => new BillingException(HttpStatusCode.BadGateway,
        "The billing system returned an unreadable answer; the outcome is unknown.");

    private static bool IsCanceled(Subscription s) => s.State is { } st && st == SubscriptionState.Canceled;

    private static bool IsEnded(Subscription s) =>
        s.State is { } st && (st == SubscriptionState.Canceled || st == SubscriptionState.Expired
                              || st == SubscriptionState.FailedToCreate || st == SubscriptionState.TrialEnded);

    private static bool IsLive(Subscription s) => s.State is not null && !IsEnded(s);

    private static SubscriptionDto ToDto(Subscription s)
    {
        var cents = s.Product?.PriceInCents ?? s.ProductPriceInCents;
        return new SubscriptionDto
        {
            Id = s.Id ?? 0,
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            PriceInCents = cents,
            Price = cents is long c ? c / 100m : null,
            State = s.State?.Value,
            NextBillingDate = IsCanceled(s) ? null : s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
            CanceledAt = s.CanceledAt,
        };
    }
}
