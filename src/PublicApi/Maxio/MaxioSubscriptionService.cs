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
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Maxio Advanced Billing is the system of record; the eShop username is the Maxio customer reference.
/// Every write goes out once (retries off) and is settled by a read when a repeat or a dropped call is possible.
/// </summary>
public class MaxioSubscriptionService : ISubscriptionService
{
    private const int PageSize = 200;
    private const int MaxPlanPages = 10;

    // One shared retries-off options instance for every write.
    private static readonly RequestOptions WriteOnce = new() { MaxRetries = 0 };

    // Striped locks serialise a double click within one instance without keeping per-user state.
    private static readonly SemaphoreSlim[] Locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        UserManager<ApplicationUser> userManager, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _userManager = userManager;
        _logger = logger;
    }

    // ---- plans -------------------------------------------------------------------------------

    public Task<PlanCatalog> ListPlansAsync(CancellationToken ct) =>
        Guard(() => Bounded(c => ReadPlansAsync(c), ct, isRead: true));

    private async Task<PlanCatalog> ReadPlansAsync(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlanDto>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MaxPlanPages) { truncated = true; break; }
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PageSize,
                }, cancellationToken: ct);
            foreach (var p in batch.Select(b => b.Product))
            {
                if (p?.Handle is null || p.ArchivedAt is not null) continue;
                plans.Add(new SubscriptionPlanDto
                {
                    Handle = p.Handle,
                    Name = p.Name ?? p.Handle,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents ?? 0,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.ToString(),
                });
            }
            if (batch.Count < PageSize) break;
        }
        return new PlanCatalog(plans, truncated);
    }

    private async Task<SubscriptionPlanDto> RequireOfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new MaxioServiceException(HttpStatusCode.BadRequest, "A plan handle is required.");
        var catalog = await ReadPlansAsync(ct);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (catalog.Truncated)
            throw new MaxioServiceException(HttpStatusCode.ServiceUnavailable, "The plan list could not be fully loaded; try again later.");
        throw new MaxioServiceException(HttpStatusCode.BadRequest, $"Plan '{handle}' is not offered.");
    }

    // ---- subscribe ---------------------------------------------------------------------------

    public Task<SubscribeResult> SubscribeAsync(string username, string? planHandle, CancellationToken ct) =>
        Guard(() => Bounded(async c =>
        {
            planHandle = string.IsNullOrWhiteSpace(planHandle) ? _settings.DefaultPlanHandle : planHandle;
            await RequireOfferedPlan(planHandle, c);

            var gate = Locks[(uint)StringComparer.OrdinalIgnoreCase.GetHashCode(username) % (uint)Locks.Length];
            await gate.WaitAsync(c);
            try
            {
                var customerId = await EnsureCustomerAsync(username, c);

                var held = await FindHeldAsync(customerId, planHandle!, c);
                if (held is not null)
                {
                    _logger.LogInformation("Subscribe reused subscription {SubscriptionId} for {User}", held.Id, username);
                    return new SubscribeResult(held, false);
                }

                try
                {
                    var response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = ToCollectionMethod(_settings.PaymentCollectionMethod),
                            },
                        },
                    }, WriteOnce, c);
                    var created = response.Subscription is null ? null : Map(response.Subscription);
                    if (created is null)
                        throw new MaxioServiceException(HttpStatusCode.BadGateway, "The billing system returned an unreadable answer.");
                    _logger.LogInformation("Subscribed {User} to {Plan}: subscription {SubscriptionId}", username, planHandle, created.Id);
                    return new SubscribeResult(created, true);
                }
                catch (Exception ex) when (IsAmbiguousOrRefused(ex))
                {
                    // Dropped call, timeout or refusal: settle against what the user holds now.
                    var settled = await FindHeldAsync(customerId, planHandle!, c);
                    if (settled is not null) return new SubscribeResult(settled, false);
                    throw;
                }
            }
            finally
            {
                gate.Release();
            }
        }, ct, isRead: false));

    private async Task<SubscriptionDto?> FindHeldAsync(int customerId, string planHandle, CancellationToken ct)
    {
        var subs = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return subs.Select(s => s.Subscription)
            .Where(s => s?.Product?.Handle == planHandle && IsLive(s.State))
            .Select(s => Map(s!))
            .FirstOrDefault();
    }

    private static bool IsLive(SubscriptionState? state) => IsLive(state?.ToString());

    private static bool IsLive(string? state) =>
        !string.IsNullOrEmpty(state) && state != SubscriptionState.Canceled.ToString()
        && state != SubscriptionState.Expired.ToString() && state != SubscriptionState.FailedToCreate.ToString();

    // ---- customer ----------------------------------------------------------------------------

    private async Task<int> EnsureCustomerAsync(string username, CancellationToken ct)
    {
        var existing = await FindCustomerIdAsync(username, ct);
        if (existing is not null) return existing.Value;

        var user = await _userManager.FindByNameAsync(username);
        var email = user?.Email ?? username;
        var (first, last) = DeriveName(email);
        try
        {
            var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = first,
                        LastName = last,
                        Email = email,
                        Reference = username,
                    },
                },
            }, WriteOnce, ct);
            if (created.Customer.Id is int id) return id;
            throw new MaxioServiceException(HttpStatusCode.BadGateway, "The billing system returned an unreadable answer.");
        }
        catch (Exception ex) when (IsAmbiguousOrRefused(ex))
        {
            var settled = await FindCustomerIdAsync(username, ct);
            if (settled is not null) return settled.Value;
            throw;
        }
    }

    private async Task<int?> FindCustomerIdAsync(string username, CancellationToken ct)
    {
        try
        {
            var found = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = username }, cancellationToken: ct);
            return found.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    internal static CollectionMethod ToCollectionMethod(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "automatic" => CollectionMethod.Automatic,
            "prepaid" => CollectionMethod.Prepaid,
            "invoice" => CollectionMethod.Invoice,
            _ => CollectionMethod.Remittance,
        };

    private static (string First, string Last) DeriveName(string email)
    {
        var local = email.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        string Cap(string s) => char.ToUpperInvariant(s[0]) + s[1..];
        if (parts.Length == 0) return ("Shopper", "Customer");
        return parts.Length == 1 ? (Cap(parts[0]), "Customer") : (Cap(parts[0]), Cap(string.Join(' ', parts.Skip(1))));
    }

    // ---- list --------------------------------------------------------------------------------

    public Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string username, CancellationToken ct) =>
        Guard(() => Bounded<IReadOnlyList<SubscriptionDto>>(async c =>
        {
            var customerId = await FindCustomerIdAsync(username, c);
            if (customerId is null) return Array.Empty<SubscriptionDto>();
            var subs = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value }, cancellationToken: c);
            return subs.Where(s => s.Subscription is not null).Select(s => Map(s.Subscription!)).ToList();
        }, ct, isRead: true));

    // ---- switch / cancel ---------------------------------------------------------------------

    public Task<SubscriptionDto> SwitchAsync(string username, int subscriptionId, string planHandle, CancellationToken ct) =>
        Guard(() => Bounded(async c =>
        {
            var current = await ReadOwnedAsync(username, subscriptionId, c);
            await RequireOfferedPlan(planHandle, c);
            if (current.PlanHandle == planHandle && IsLive(current.State))
                return current;
            if (!IsLive(current.State))
                throw new MaxioServiceException(HttpStatusCode.Conflict, "The subscription is no longer active.");

            try
            {
                var response = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                        },
                    }, WriteOnce, c);
                var switched = response.Subscription is null ? null : Map(response.Subscription);
                _logger.LogInformation("Switched subscription {SubscriptionId} to {Plan}", subscriptionId, planHandle);
                return switched ?? await ReadOwnedAsync(username, subscriptionId, c);
            }
            catch (Exception ex) when (IsAmbiguousOrRefused(ex))
            {
                var settled = await ReadOwnedAsync(username, subscriptionId, c);
                if (settled.PlanHandle == planHandle) return settled;
                throw;
            }
        }, ct, isRead: false));

    public Task<SubscriptionDto> CancelAsync(string username, int subscriptionId, CancellationToken ct) =>
        Guard(() => Bounded(async c =>
        {
            var current = await ReadOwnedAsync(username, subscriptionId, c);
            if (current.State == SubscriptionState.Canceled.ToString()) return current;
            try
            {
                var response = await _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, WriteOnce, c);
                _logger.LogInformation("Canceled subscription {SubscriptionId}", subscriptionId);
                return response.Subscription is null ? await ReadOwnedAsync(username, subscriptionId, c) : Map(response.Subscription);
            }
            catch (Exception ex) when (IsAmbiguousOrRefused(ex))
            {
                var settled = await ReadOwnedAsync(username, subscriptionId, c);
                if (settled.State == SubscriptionState.Canceled.ToString()) return settled;
                throw;
            }
        }, ct, isRead: false));

    /// <summary>Reads a subscription; one the caller does not own is indistinguishable from an unknown id (404).</summary>
    private async Task<SubscriptionDto> ReadOwnedAsync(string username, int subscriptionId, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct);
            var sub = response.Subscription;
            if (sub is null || !string.Equals(sub.Customer?.Reference, username, StringComparison.OrdinalIgnoreCase))
                throw new MaxioServiceException(HttpStatusCode.NotFound, "Subscription not found.");
            return Map(sub);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new MaxioServiceException(HttpStatusCode.NotFound, "Subscription not found.", ex);
        }
    }

    // ---- helpers -----------------------------------------------------------------------------

    private static SubscriptionDto Map(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        PlanHandle = s.Product?.Handle ?? string.Empty,
        PlanName = s.Product?.Name ?? string.Empty,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
        State = s.State?.ToString() ?? string.Empty,
        NextBillingDate = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };

    /// <summary>Outcome unknown (dropped/timeout) or a refusal that may mean "already done": settle by reading.</summary>
    private static bool IsAmbiguousOrRefused(Exception ex) =>
        ex is SdkConnectionException || ex is ResponseDeserializationException
        || (ex is ApiException api && (int)api.StatusCode is 409 or 422);

    /// <summary>One total budget per operation. Writes ignore the caller's abort token so a hang-up never cuts them.</summary>
    private async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct, bool isRead)
    {
        using var cts = isRead ? CancellationTokenSource.CreateLinkedTokenSource(ct) : new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _settings.OperationBudgetSeconds)));
        try
        {
            return await call(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MaxioServiceException(HttpStatusCode.GatewayTimeout, "The billing system did not answer in time.");
        }
    }

    /// <summary>The single place SDK failures become caller-safe errors with distinct statuses.</summary>
    private async Task<T> Guard<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (MaxioServiceException)
        {
            throw;
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio returned an unreadable body (HTTP {Status})", (int)ex.StatusCode);
            throw new MaxioServiceException(HttpStatusCode.BadGateway, "The billing system returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            _logger.LogWarning(ex, "Maxio answered HTTP {Status}: {Detail}", status, Detail(ex));
            // 401/403/429 are our credentials/quota: not the caller's fault.
            var mapped = status is 401 or 403 or 429 ? HttpStatusCode.BadGateway
                : status == 404 ? HttpStatusCode.NotFound
                : status is 409 or 422 ? (HttpStatusCode)status
                : HttpStatusCode.BadGateway;
            var message = mapped switch
            {
                HttpStatusCode.NotFound => "Not found in the billing system.",
                (HttpStatusCode)409 or (HttpStatusCode)422 => "The billing system refused the request: " + Detail(ex),
                _ => "The billing system is unavailable.",
            };
            throw new MaxioServiceException(mapped, message, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new MaxioServiceException(HttpStatusCode.GatewayTimeout, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new MaxioServiceException(HttpStatusCode.BadGateway, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or not applicable");
            throw new MaxioServiceException(HttpStatusCode.BadGateway, "The billing system is unavailable.", ex);
        }
    }

    private static string Detail(ApiException ex)
    {
        try
        {
            var text = ex switch
            {
                ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponseModel(out var l) ? string.Join("; ", l.Errors) : null,
                ApiException<MigrateSubscriptionProductError> e => e.Error.TryGetErrorListResponseModel(out var l) ? string.Join("; ", l.Errors) : null,
                ApiException<RawError> e => e.Error.ReadAsString(),
                _ => null,
            };
            text ??= "HTTP " + (int)ex.StatusCode;
            return text.Length > 300 ? text[..300] : text;
        }
        catch
        {
            return "HTTP " + (int)ex.StatusCode;
        }
    }
}
