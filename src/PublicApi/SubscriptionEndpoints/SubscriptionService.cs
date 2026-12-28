using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionException : Exception
{
    public int Status { get; }
    public SubscriptionException(int status, string message) : base(message) => Status = status;
}

public interface ISubscriptionService
{
    Task<(IReadOnlyList<PlanDto> Plans, bool Truncated)> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userName, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string? planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct);
}

public sealed class SubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 20;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioOptions _options;
    private readonly UserManager<ApplicationUser> _users;
    private readonly Converge _converge;
    private readonly MaxioGate _gate;
    private readonly ILogger<SubscriptionService> _log;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioOptions> options,
        UserManager<ApplicationUser> users, Converge converge, MaxioGate gate, ILogger<SubscriptionService> log)
    {
        _client = client; _options = options.Value; _users = users; _converge = converge; _gate = gate; _log = log;
    }

    // ---------- public operations ----------

    public Task<(IReadOnlyList<PlanDto> Plans, bool Truncated)> ListPlansAsync(CancellationToken ct) =>
        Execute(write: false, ct, async t =>
        {
            var (products, truncated) = await ReadOfferedAsync(t);
            return ((IReadOnlyList<PlanDto>)products.Select(ToPlan).ToList(), truncated);
        });

    public Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, CancellationToken ct) =>
        Execute(write: true, ct, async t =>
        {
            if (string.IsNullOrWhiteSpace(planHandle)) throw new SubscriptionException(400, "planHandle is required.");
            var offered = await OfferedOrThrowAsync(t);
            if (!offered.ContainsKey(planHandle)) throw new SubscriptionException(400, $"'{planHandle}' is not an offered plan.");

            var (user, reference) = await ResolveUserAsync(userName);
            var customer = await EnsureCustomerAsync(user, reference, t);
            var customerId = customer.Id!.Value;

            var sub = await _converge.Once($"sub:{reference}:{planHandle}",
                find: c => FindLiveSubscriptionAsync(customerId, planHandle, c),
                write: c => _gate.Run(async () =>
                {
                    try
                    {
                        var r = await _client.Subscriptions.CreateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = planHandle,
                                    CustomerId = customerId,
                                    // Plans take no card: bill by invoice (remittance) so no payment profile is required.
                                    PaymentCollectionMethod = CollectionMethod.Remittance,
                                },
                            },
                        }, cancellationToken: c);
                        return r.Subscription ?? throw new ProviderRefusalException(502, "Empty subscription response.");
                    }
                    catch (ApiException<CreateSubscriptionError> ex)
                    {
                        throw new ProviderRefusalException((int)ex.StatusCode, ex.Error.TryGetErrorListResponseModel(out var m) ? string.Join("; ", m!.Errors) : "", ex);
                    }
                }, c), t);

            _log.LogInformation("Subscribe: user {UserId} plan {Plan} subscription {SubscriptionId} state {State}", user.Id, planHandle, sub.Id, sub.State);
            if (sub.State != SubscriptionState.Active)
                throw new SubscriptionException(409, $"Subscription {sub.Id} exists but is in state '{sub.State}'.");
            return ToDto(sub);
        });

    public Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userName, CancellationToken ct) =>
        Execute(write: false, ct, async t =>
        {
            var (_, reference) = await ResolveUserAsync(userName);
            var customer = await FindCustomerAsync(reference, t);
            if (customer?.Id is null) return (IReadOnlyList<SubscriptionDto>)new List<SubscriptionDto>();
            var offered = await OfferedOrThrowAsync(t);
            var subs = await ListSubscriptionsAsync(customer.Id.Value, t);
            return subs.Where(s => s.Product?.Handle is { } h && offered.ContainsKey(h)).Select(ToDto).ToList();
        });

    public Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string? planHandle, CancellationToken ct) =>
        Execute(write: true, ct, async t =>
        {
            if (string.IsNullOrWhiteSpace(planHandle)) throw new SubscriptionException(400, "planHandle is required.");
            var offered = await OfferedOrThrowAsync(t);
            if (!offered.ContainsKey(planHandle)) throw new SubscriptionException(400, $"'{planHandle}' is not an offered plan.");
            var (_, reference) = await ResolveUserAsync(userName);
            var current = await OwnedAsync(reference, subscriptionId, offered, t);
            if (current.Product?.Handle != planHandle
                && current.State != SubscriptionState.Active && current.State != SubscriptionState.Trialing)
                throw new SubscriptionException(409, $"Subscription is in state '{current.State}' and cannot be switched.");

            var result = await _converge.Once($"switch:{subscriptionId}",
                find: async c =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, c);
                    return s?.Product?.Handle == planHandle && IsLive(s) ? s : null;
                },
                write: c => _gate.Run(async () =>
                {
                    try
                    {
                        var r = await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                            },
                        }, cancellationToken: c);
                        return r.Subscription ?? throw new ProviderRefusalException(502, "Empty migration response.");
                    }
                    catch (ApiException<MigrateSubscriptionProductError> ex)
                    {
                        throw new ProviderRefusalException((int)ex.StatusCode, ex.Error.TryGetErrorListResponseModel(out var m) ? string.Join("; ", m!.Errors) : "", ex);
                    }
                }, c), t);
            _log.LogInformation("Switch: subscription {SubscriptionId} now on {Plan}", subscriptionId, planHandle);
            return ToDto(result);
        });

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct) =>
        Execute(write: true, ct, async t =>
        {
            var offered = await OfferedOrThrowAsync(t);
            var (_, reference) = await ResolveUserAsync(userName);
            await OwnedAsync(reference, subscriptionId, offered, t);

            var result = await _converge.Once($"cancel:{subscriptionId}",
                find: async c =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, c);
                    return s?.State == SubscriptionState.Canceled ? s : null;
                },
                write: c => _gate.Run(async () =>
                {
                    try
                    {
                        var r = await _client.SubscriptionStatus.CancelSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest
                        {
                            SubscriptionId = subscriptionId,
                        }, cancellationToken: c);
                        return r.Subscription ?? throw new ProviderRefusalException(502, "Empty cancel response.");
                    }
                    catch (ApiException<CancelSubscriptionError> ex)
                    {
                        throw new ProviderRefusalException((int)ex.StatusCode, "", ex);
                    }
                }, c), t);
            _log.LogInformation("Cancel: subscription {SubscriptionId} state {State}", subscriptionId, result.State);
            return ToDto(result);
        });

    // ---------- helpers ----------

    private async Task<T> Execute<T>(bool write, CancellationToken ct, Func<CancellationToken, Task<T>> body)
    {
        // Writes run on the budget alone: a caller hanging up must not cut a write the provider may be carrying out.
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try { return await body(cts.Token); }
        catch (SubscriptionException) { throw; }
        catch (OperationCanceledException) when (!write && ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { throw new SubscriptionException(504, "Billing provider did not answer in time."); }
        catch (Exception ex) when (ex is ProviderRefusalException or SdkException) { throw Map(ex); }
    }

    private SubscriptionException Map(Exception ex)
    {
        switch (ex)
        {
            case ProviderRefusalException p:
                _log.LogWarning("Maxio refused: {Status} {Detail}", p.Status, p.Message);
                return FromStatus(p.Status, p.Message);
            case ResponseDeserializationException d:
                _log.LogError(d, "Maxio response unreadable ({Status})", (int)d.StatusCode);
                return new SubscriptionException(502, "Billing provider returned a response that could not be processed.");
            case ApiException a:
                _log.LogWarning("Maxio error {Status}: {Message}", (int)a.StatusCode, a.Message);
                return FromStatus((int)a.StatusCode, "");
            case SdkTimeoutException:
                _log.LogError(ex, "Maxio timeout");
                return new SubscriptionException(504, "Billing provider did not answer in time.");
            default:
                _log.LogError(ex, "Maxio call failed");
                return new SubscriptionException(502, "Billing provider unavailable.");
        }
    }

    private static SubscriptionException FromStatus(int status, string detail)
    {
        if (status is 401 or 403) return new SubscriptionException(502, "Billing provider unavailable.");
        if (status == 429) return new SubscriptionException(503, "Billing temporarily unavailable.");
        if (status is >= 400 and < 500)
            return new SubscriptionException(422, string.IsNullOrWhiteSpace(detail) ? "Billing provider rejected the request." : detail);
        return new SubscriptionException(502, "Billing provider unavailable.");
    }

    private async Task<(ApplicationUser User, string Reference)> ResolveUserAsync(string userName)
    {
        var user = await _users.FindByNameAsync(userName) ?? throw new SubscriptionException(401, "Unknown user.");
        return (user, $"eshop-user:{user.Id}");
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _gate.Run(() => _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct), ct);
            return r.Customer is { Reference: { } rf } c && rf == reference ? c : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private Task<Customer> EnsureCustomerAsync(ApplicationUser user, string reference, CancellationToken ct) =>
        _converge.Once($"customer:{reference}",
            find: async c => (await FindCustomerAsync(reference, c)) is { Id: not null } f ? f : null,
            write: c => _gate.Run(async () =>
            {
                var email = user.Email ?? (user.UserName?.Contains('@') == true ? user.UserName : null)
                    ?? throw new SubscriptionException(422, "The account has no email address.");
                var local = email.Split('@')[0];
                try
                {
                    var r = await _client.Customers.CreateCustomer(new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer { FirstName = local, LastName = "eShopOnWeb", Email = email, Reference = reference },
                        },
                    }, cancellationToken: c);
                    return r.Customer is { Id: not null } cu ? cu : throw new ProviderRefusalException(502, "Empty customer response.");
                }
                catch (ApiException<CreateCustomerError> ex)
                {
                    throw new ProviderRefusalException((int)ex.StatusCode, "", ex);
                }
            }, c), ct);

    private async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var r = await _gate.Run(() => _client.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct), ct);
        return r.Select(x => x.Subscription).Where(s => s is not null).Select(s => s!).ToList();
    }

    private async Task<Subscription?> FindLiveSubscriptionAsync(int customerId, string planHandle, CancellationToken ct)
    {
        var subs = await ListSubscriptionsAsync(customerId, ct);
        return subs.FirstOrDefault(s => s.Product?.Handle == planHandle && s.Customer?.Id == customerId && IsLive(s));
    }

    private async Task<Subscription?> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        try
        {
            var r = await _gate.Run(() => _client.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct), ct);
            return r.Subscription;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    /// <summary>Ownership + offered-plan invariant; a miss is a 404 so other users' ids are not revealed.</summary>
    private async Task<Subscription> OwnedAsync(string reference, int id, IReadOnlyDictionary<string, Product> offered, CancellationToken ct)
    {
        var s = await ReadSubscriptionAsync(id, ct);
        if (s is null || s.Customer?.Reference != reference || s.Product?.Handle is not { } h || !offered.ContainsKey(h))
            throw new SubscriptionException(404, "Subscription not found.");
        return s;
    }

    private static bool IsLive(Subscription s) =>
        s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired
        && s.State != SubscriptionState.FailedToCreate && s.State != SubscriptionState.TrialEnded;

    private async Task<(List<Product> Products, bool Truncated)> ReadOfferedAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await _gate.Run(() => _client.ProductFamilies.ListProductsForProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _options.ProductFamilyHandle,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct), ct);
            all.AddRange(items.Select(i => i.Product).Where(p => p?.Handle is not null && p.ArchivedAt is null).Select(p => p!));
            if (items.Count < PerPage) return (all, false);
        }
        return (all, true);
    }

    private async Task<IReadOnlyDictionary<string, Product>> OfferedOrThrowAsync(CancellationToken ct)
    {
        var (products, truncated) = await ReadOfferedAsync(ct);
        if (truncated) throw new SubscriptionException(502, "Plan catalog too large to validate.");
        return products.GroupBy(p => p.Handle!).ToDictionary(g => g.Key, g => g.First());
    }

    private static PlanDto ToPlan(Product p) => new()
    {
        Handle = p.Handle!, Name = p.Name, Description = p.Description, PriceInCents = p.PriceInCents ?? 0,
        Interval = p.Interval, IntervalUnit = p.IntervalUnit?.ToString(),
    };

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        State = s.State?.ToString(),
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
        NextBillingAt = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };
}
