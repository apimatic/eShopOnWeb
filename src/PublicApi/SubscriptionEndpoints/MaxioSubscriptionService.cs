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
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public interface IMaxioSubscriptionService
{
    Task<(List<PlanDto> Plans, bool Complete)> ListPlansAsync(CancellationToken ct);
    Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(string userName, string? planHandle, CancellationToken ct);
    Task<List<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string? planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct);
}

/// <summary>
/// Maxio is the system of record: nothing is persisted locally. The Maxio customer
/// `reference` is the eShop user id; every state answer is derived from Maxio.
/// </summary>
public class MaxioSubscriptionService : IMaxioSubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    // Every write passes this: sent once, never resent by the SDK.
    private static readonly RequestOptions WriteOnce = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(15) };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioOptions _options;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly UserTurns _turns;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioOptions> options,
        UserManager<ApplicationUser> userManager, UserTurns turns, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _options = options.Value;
        _userManager = userManager;
        _turns = turns;
        _logger = logger;
    }

    // ---- liveness helpers ----
    private static bool IsLive(Subscription s) =>
        s.State is not null && s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired
        && s.State != SubscriptionState.FailedToCreate;

    private static bool IsSwitchable(Subscription s) => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing;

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

    // ---- plans ----
    public async Task<(List<PlanDto> Plans, bool Complete)> ListPlansAsync(CancellationToken ct)
    {
        using var budget = Linked(ct);
        try
        {
            var (products, complete) = await OfferedAsync(budget.Token);
            return (products.Select(p => new PlanDto
            {
                Handle = p.Handle!,
                Name = p.Name,
                Description = p.Description,
                PriceInCents = p.PriceInCents ?? 0,
                Interval = p.Interval is null ? null : (int?)p.Interval,
                IntervalUnit = p.IntervalUnit?.Value,
            }).ToList(), complete);
        }
        catch (Exception ex) when (ex is not SubscriptionException && ex is not OperationCanceledException)
        {
            throw Translate(ex, "list plans");
        }
    }

    private async Task<(List<Product> Products, bool Complete)> OfferedAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _options.ProductFamilyHandle!.Trim(),
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct);
            all.AddRange(batch.Select(b => b.Product).Where(p => !string.IsNullOrEmpty(p.Handle)));
            if (batch.Count < PerPage) return (all, true);
        }
        return (all, false);
    }

    private async Task<Product> RequireOfferedAsync(string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "planHandle is required.");
        var (offered, complete) = await OfferedAsync(ct);
        var plan = offered.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (!complete)
            throw new SubscriptionException(502, "Unable to determine the offered plans right now.");
        throw new SubscriptionException(400, $"Plan '{planHandle}' is not offered.");
    }

    // ---- identity ----
    private async Task<(string Id, string Email, string? Name)> ResolveUserAsync(string userName)
    {
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _userManager.FindByNameAsync(userName);
        if (user is null) throw new SubscriptionException(401, "Unknown user.");
        if (string.IsNullOrWhiteSpace(user.Email))
            throw new SubscriptionException(422, "The user account has no email address.");
        return (user.Id, user.Email!, user.UserName);
    }

    private static bool IsNotFound(Exception ex) =>
        ex is ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError> a && a.StatusCode == HttpStatusCode.NotFound;

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return r.Customer;
        }
        catch (Exception ex) when (IsNotFound(ex))
        {
            return null;
        }
    }

    private async Task<List<Subscription>> SubscriptionsOfAsync(int customerId, CancellationToken ct)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return list.Select(l => l.Subscription).Where(s => s is not null && s.Id is not null).Select(s => s!).ToList();
    }

    private async Task<Customer> EnsureCustomerAsync(string reference, string email, CancellationToken readCt, CancellationToken writeCt)
    {
        var existing = await FindCustomerAsync(reference, readCt);
        if (existing?.Id is not null) return existing;

        var local = email.Split('@')[0];
        var first = string.IsNullOrWhiteSpace(local) ? "Shopper" : local;
        try
        {
            var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = first,
                        LastName = "eShop",
                        Email = email,
                        Reference = reference,
                    }
                }
            }, requestOptions: WriteOnce, cancellationToken: writeCt);
            if (created.Customer.Id is null) throw new SubscriptionException(502, "Billing provider returned an unreadable customer.");
            return created.Customer;
        }
        catch (Exception ex) when (IsAmbiguous(ex) || IsRefusal(ex))
        {
            var found = await FindCustomerAsync(reference, writeCt);
            if (found?.Id is not null) return found;
            throw IsAmbiguous(ex) ? Unknown(ex, "create customer") : Translate(ex, "create customer");
        }
    }

    // ---- subscribe ----
    public async Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(string userName, string? planHandle, CancellationToken ct)
    {
        try
        {
            using var read = Linked(ct);
            var user = await ResolveUserAsync(userName);
            var plan = await RequireOfferedAsync(planHandle, read.Token);
            var handle = plan.Handle!;

            // Writes run on the call budget alone: a hang-up never cuts one after Maxio may have acted.
            using var write = new CancellationTokenSource(Budget);
            return await _turns.Take(user.Id, async () =>
            {
                var customer = await EnsureCustomerAsync(user.Id, user.Email, write.Token, write.Token);
                var customerId = customer.Id!.Value;

                Subscription? Match(IEnumerable<Subscription> subs) =>
                    subs.FirstOrDefault(s => IsLive(s) && string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal));

                var existing = Match(await SubscriptionsOfAsync(customerId, write.Token));
                if (existing is not null)
                {
                    _logger.LogInformation("Subscribe: user {UserId} already holds live subscription {SubscriptionId} on {Plan}", user.Id, existing.Id, handle);
                    return (ToDto(existing), false);
                }

                Subscription result;
                try
                {
                    var r = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = handle,
                                CustomerId = customerId,
                                // The plans require no payment method: bill by invoice (remittance) so no card is needed.
                                PaymentCollectionMethod = CollectionMethod.Remittance,
                            }
                        }
                    }, requestOptions: WriteOnce, cancellationToken: write.Token);
                    result = r.Subscription ?? throw new SubscriptionException(502, "Billing provider returned an unreadable subscription.");
                }
                catch (Exception ex) when (IsAmbiguous(ex) || IsRefusal(ex))
                {
                    var found = Match(await SubscriptionsOfAsync(customerId, write.Token));
                    if (found is not null) return (ToDto(found), false);
                    throw IsAmbiguous(ex) ? Unknown(ex, "create subscription") : Translate(ex, "create subscription");
                }

                if (!IsLive(result))
                    throw new SubscriptionException(502, $"Subscription was created but is not active (state: {result.State?.Value}).");
                _logger.LogInformation("Subscribe: user {UserId} subscribed to {Plan} as {SubscriptionId}", user.Id, handle, result.Id);
                return (ToDto(result), true);
            }, write.Token);
        }
        catch (Exception ex) when (ex is not SubscriptionException && ex is not OperationCanceledException)
        {
            throw Translate(ex, "subscribe");
        }
    }

    // ---- list mine ----
    public async Task<List<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken ct)
    {
        try
        {
            using var read = Linked(ct);
            var user = await ResolveUserAsync(userName);
            var customer = await FindCustomerAsync(user.Id, read.Token);
            if (customer?.Id is null) return new List<SubscriptionDto>();
            var (offered, _) = await OfferedAsync(read.Token);
            var handles = offered.Select(p => p.Handle).ToHashSet(StringComparer.Ordinal);
            return (await SubscriptionsOfAsync(customer.Id.Value, read.Token))
                .Where(s => s.Product?.Handle is not null && handles.Contains(s.Product.Handle))
                .Select(ToDto).ToList();
        }
        catch (Exception ex) when (ex is not SubscriptionException && ex is not OperationCanceledException)
        {
            throw Translate(ex, "list subscriptions");
        }
    }

    private async Task<(Customer Customer, List<Subscription> Subs, Subscription Own)> OwnAsync(
        string userId, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(userId, ct);
        if (customer?.Id is null) throw new SubscriptionException(404, "Subscription not found.");
        var subs = await SubscriptionsOfAsync(customer.Id.Value, ct);
        var own = subs.FirstOrDefault(s => s.Id == subscriptionId);
        if (own is null) throw new SubscriptionException(404, "Subscription not found.");
        return (customer, subs, own);
    }

    // ---- switch ----
    public async Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string? planHandle, CancellationToken ct)
    {
        try
        {
            using var read = Linked(ct);
            var user = await ResolveUserAsync(userName);
            var plan = await RequireOfferedAsync(planHandle, read.Token);
            var target = plan.Handle!;

            using var write = new CancellationTokenSource(Budget);
            return await _turns.Take(user.Id, async () =>
            {
                var (customer, subs, own) = await OwnAsync(user.Id, subscriptionId, write.Token);
                var (offered, _) = await OfferedAsync(write.Token);
                if (!offered.Any(p => p.Handle == own.Product?.Handle))
                    throw new SubscriptionException(404, "Subscription not found.");

                bool OnTarget(Subscription s) => s.Id == subscriptionId && IsLive(s) && s.Product?.Handle == target;
                if (OnTarget(own)) return ToDto(own);
                if (!IsSwitchable(own))
                    throw new SubscriptionException(409, $"Subscription is {own.State?.Value ?? "not active"} and cannot be switched.");
                if (subs.Any(s => s.Id != subscriptionId && IsLive(s) && s.Product?.Handle == target))
                    throw new SubscriptionException(409, "You already hold a live subscription to that plan.");

                try
                {
                    var r = await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = target }
                        }
                    }, requestOptions: WriteOnce, cancellationToken: write.Token);
                    var result = r.Subscription ?? throw new SubscriptionException(502, "Billing provider returned an unreadable subscription.");
                    _logger.LogInformation("Switch: user {UserId} moved {SubscriptionId} to {Plan}", user.Id, subscriptionId, target);
                    return ToDto(result);
                }
                catch (Exception ex) when (IsAmbiguous(ex) || IsRefusal(ex))
                {
                    var found = (await SubscriptionsOfAsync(customer.Id!.Value, write.Token)).FirstOrDefault(OnTarget);
                    if (found is not null) return ToDto(found);
                    throw IsAmbiguous(ex) ? Unknown(ex, "switch plan") : Translate(ex, "switch plan");
                }
            }, write.Token);
        }
        catch (Exception ex) when (ex is not SubscriptionException && ex is not OperationCanceledException)
        {
            throw Translate(ex, "switch plan");
        }
    }

    // ---- cancel ----
    public async Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        try
        {
            var user = await ResolveUserAsync(userName);
            using var write = new CancellationTokenSource(Budget);
            return await _turns.Take(user.Id, async () =>
            {
                var (customer, _, own) = await OwnAsync(user.Id, subscriptionId, write.Token);
                var (offered, _) = await OfferedAsync(write.Token);
                if (!offered.Any(p => p.Handle == own.Product?.Handle))
                    throw new SubscriptionException(404, "Subscription not found.");
                if (own.State == SubscriptionState.Canceled) return ToDto(own);

                try
                {
                    // No body: cancel immediately.
                    var r = await _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                        requestOptions: WriteOnce, cancellationToken: write.Token);
                    var result = r.Subscription ?? throw new SubscriptionException(502, "Billing provider returned an unreadable subscription.");
                    _logger.LogInformation("Cancel: user {UserId} canceled {SubscriptionId}", user.Id, subscriptionId);
                    return ToDto(result);
                }
                catch (Exception ex) when (IsAmbiguous(ex) || IsRefusal(ex))
                {
                    var found = (await SubscriptionsOfAsync(customer.Id!.Value, write.Token))
                        .FirstOrDefault(s => s.Id == subscriptionId && s.State == SubscriptionState.Canceled);
                    if (found is not null) return ToDto(found);
                    throw IsAmbiguous(ex) ? Unknown(ex, "cancel") : Translate(ex, "cancel");
                }
            }, write.Token);
        }
        catch (Exception ex) when (ex is not SubscriptionException && ex is not OperationCanceledException)
        {
            throw Translate(ex, "cancel");
        }
    }

    // ---- error boundary ----
    private static CancellationTokenSource Linked(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }

    private static bool IsAmbiguous(Exception ex) => ex is SdkConnectionException; // includes SdkTimeoutException
    private static bool IsRefusal(Exception ex) => ex is ApiException a && a.StatusCode == HttpStatusCode.UnprocessableEntity;

    private SubscriptionException Unknown(Exception ex, string op)
    {
        _logger.LogError(ex, "Maxio {Operation}: outcome unknown", op);
        return new SubscriptionException(502, $"The outcome of '{op}' is unknown; check my-subscriptions before retrying.", ex);
    }

    private static string? Detail(Exception ex) => ex switch
    {
        ApiException<CreateSubscriptionError> a => a.Error.Match(onErrorListResponseModel: m => string.Join("; ", m.Errors), otherwise: _ => null),
        ApiException<MigrateSubscriptionProductError> a => a.Error.Match(onErrorListResponseModel: m => string.Join("; ", m.Errors), otherwise: _ => null),
        ApiException<CancelSubscriptionError> a => a.Error.Match(
            onCancelSubscriptionErrorResponse: r => r.TryGetErrorListResponseModel(out var l) ? string.Join("; ", l.Errors)
                : r.TryGetSingleErrorResponseModel(out var s) ? s.Error : null,
            onNoContent: _ => null,
            otherwise: _ => null),
        _ => null,
    };

    private SubscriptionException Translate(Exception ex, string op)
    {
        switch (ex)
        {
            case SubscriptionException se:
                return se;
            case SdkTimeoutException:
            case SdkConnectionException:
                _logger.LogError(ex, "Maxio {Operation}: provider unreachable", op);
                return new SubscriptionException(502, "Billing provider is unreachable.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio {Operation}: credentials not usable", op);
                return new SubscriptionException(502, "Billing provider is unavailable.", ex);
            case ApiException api:
                var status = (int)api.StatusCode;
                _logger.LogWarning("Maxio {Operation}: provider answered {Status} ({Type})", op, status, api.GetType().Name);
                if (api is ResponseDeserializationException && status is >= 200 and < 300)
                    return new SubscriptionException(502, "Billing provider returned a response that could not be processed.", ex);
                if (status is 401 or 403) return new SubscriptionException(502, "Billing provider is unavailable.", ex);
                if (status == 429) return new SubscriptionException(503, "Billing provider is busy; try again shortly.", ex);
                if (status == 404) return new SubscriptionException(502, "Billing provider could not find the requested resource.", ex);
                if (status is >= 400 and < 500)
                {
                    var d = Detail(ex);
                    return new SubscriptionException(status, "Billing provider rejected the request" + (string.IsNullOrEmpty(d) ? "." : ": " + d), ex);
                }
                return new SubscriptionException(502, "Billing provider failed to process the request.", ex);
            default:
                _logger.LogError(ex, "Maxio {Operation}: unexpected failure", op);
                return new SubscriptionException(500, "Unexpected error.", ex);
        }
    }
}
