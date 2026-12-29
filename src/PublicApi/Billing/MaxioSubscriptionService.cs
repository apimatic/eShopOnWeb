using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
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

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Maxio Advanced Billing is the system of record; nothing is persisted locally.
/// The Maxio customer <c>reference</c> is the Identity user's Id.
/// </summary>
public sealed class MaxioSubscriptionService : IMaxioSubscriptionService
{
    private const int PageSize = 200;
    private const int MaxPages = 10;
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);

    // Reads keep the SDK's retries; every write is sent exactly once.
    private static readonly RequestOptions ReadOptions = new() { Timeout = AttemptTimeout };
    private static readonly RequestOptions WriteOptions = new() { Timeout = AttemptTimeout, MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly KeyedTurns _turns;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        UserManager<ApplicationUser> userManager,
        KeyedTurns turns,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _userManager = userManager;
        _turns = turns;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<PlanListResult> ListPlansAsync(CancellationToken ct) =>
        Guard(true, ct, token => ReadPlansAsync(token));

    private async Task<PlanListResult> ReadPlansAsync(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlanDto>();
        var truncated = false;
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PageSize,
                },
                ReadOptions, ct);

            foreach (var item in items)
            {
                var p = item.Product;
                if (string.IsNullOrEmpty(p.Handle) || p.ArchivedAt is not null)
                {
                    continue;
                }
                plans.Add(new SubscriptionPlanDto
                {
                    Handle = p.Handle,
                    Name = p.Name,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents,
                    Price = p.PriceInCents / 100m,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                });
            }

            if (items.Count < PageSize)
            {
                break;
            }
            if (page == MaxPages)
            {
                truncated = true;
            }
        }
        return new PlanListResult(plans, truncated);
    }

    /// <summary>Invariant: a handle is accepted only if the family offers it.</summary>
    private async Task EnsurePlanOfferedAsync(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionException(400, "planHandle is required.");
        }
        var offered = await ReadPlansAsync(ct);
        if (offered.Plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal)))
        {
            return;
        }
        if (offered.Truncated)
        {
            throw new SubscriptionException(503, "The plan catalog is too large to verify the requested plan right now.");
        }
        throw new SubscriptionException(422, $"Plan '{planHandle}' is not offered.");
    }

    // ------------------------------------------------------------ subscribe

    public Task<SubscribeResult> SubscribeAsync(ClaimsPrincipal caller, string planHandle, CancellationToken ct) =>
        Guard(false, ct, async token =>
        {
            var user = await ResolveUserAsync(caller);
            await EnsurePlanOfferedAsync(planHandle, token);

            return await _turns.TakeAsync(user.Id, async () =>
            {
                var customerId = await EnsureCustomerAsync(user, token);

                // Repeat: the user already holds a live subscription on this plan.
                var existing = (await ListSubscriptionsAsync(customerId, token))
                    .FirstOrDefault(s => IsLive(s) && s.Product?.Handle == planHandle);
                if (existing is not null)
                {
                    _logger.LogInformation("Subscribe repeat for user {Reference}: subscription {SubscriptionId} already live on {Plan}", user.Id, existing.Id, planHandle);
                    return new SubscribeResult(ToDto(existing), false);
                }

                SubscriptionResponse created;
                try
                {
                    created = await _client.Subscriptions.CreateSubscription(
                        new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = planHandle,
                                    CustomerId = customerId,
                                    // No card is captured: balances are invoiced rather than charged automatically.
                                    PaymentCollectionMethod = CollectionMethod.Remittance,
                                },
                            },
                        },
                        WriteOptions, token);
                }
                catch (ApiException<CreateSubscriptionError> ex)
                {
                    throw Refusal(ex.StatusCode, ex.Error.Match(
                        onErrorListResponseModel: list => list.Errors,
                        otherwise: raw => new[] { Truncate(raw.ReadAsString()) }), ex);
                }

                var sub = created.Subscription
                    ?? throw new SubscriptionException(502, "Billing provider returned an unreadable response; the outcome is unknown. Retrying is safe.");
                _logger.LogInformation("Subscribed user {Reference} to {Plan}: subscription {SubscriptionId}", user.Id, planHandle, sub.Id);
                return new SubscribeResult(ToDto(sub), true);
            }, token);
        });

    private async Task<int> EnsureCustomerAsync(ApplicationUser user, CancellationToken ct)
    {
        var existing = await FindCustomerIdAsync(user.Id, ct);
        if (existing is not null)
        {
            return existing.Value;
        }

        var email = user.Email;
        if (string.IsNullOrWhiteSpace(email) && user.UserName?.Contains('@') == true)
        {
            email = user.UserName;
        }
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new SubscriptionException(422, "The account has no email address; one is required to subscribe.");
        }
        var local = email.Split('@')[0];

        var created = await _client.Customers.CreateCustomer(
            new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = string.IsNullOrWhiteSpace(local) ? "eShop" : local,
                        LastName = "Customer",
                        Email = email,
                        Reference = user.Id,
                    },
                },
            },
            WriteOptions, ct);

        var id = created.Customer.Id
            ?? throw new SubscriptionException(502, "Billing provider returned an unreadable response; the outcome is unknown. Retrying is safe.");
        _logger.LogInformation("Created Maxio customer {CustomerId} for user {Reference}", id, user.Id);
        return id;
    }

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var found = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, ReadOptions, ct);
            return found.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var rows = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, ReadOptions, ct);
        return rows.Select(r => r.Subscription).Where(s => s is not null).Select(s => s!).ToList();
    }

    // ------------------------------------------------------- my-subscriptions

    public Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(ClaimsPrincipal caller, CancellationToken ct) =>
        Guard(true, ct, async token =>
        {
            var user = await ResolveUserAsync(caller);
            var customerId = await FindCustomerIdAsync(user.Id, token);
            if (customerId is null)
            {
                return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();
            }
            return (IReadOnlyList<SubscriptionDto>)(await ListSubscriptionsAsync(customerId.Value, token)).Select(ToDto).ToList();
        });

    // --------------------------------------------------------------- switch

    public Task<SubscriptionDto> SwitchPlanAsync(ClaimsPrincipal caller, int subscriptionId, string planHandle, CancellationToken ct) =>
        Guard(false, ct, async token =>
        {
            var user = await ResolveUserAsync(caller);
            await EnsurePlanOfferedAsync(planHandle, token);

            return await _turns.TakeAsync(user.Id, async () =>
            {
                var current = await ReadOwnedAsync(user, subscriptionId, token);

                // Repeat: already live on the requested plan.
                if (IsLive(current) && current.Product?.Handle == planHandle)
                {
                    return ToDto(current);
                }
                if (!IsActive(current))
                {
                    throw new SubscriptionException(409, $"Subscription is {current.State?.Value ?? "in an unknown state"} and cannot be moved to another plan.");
                }

                SubscriptionResponse migrated;
                try
                {
                    migrated = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                            },
                        },
                        WriteOptions, token);
                }
                catch (ApiException<MigrateSubscriptionProductError> ex)
                {
                    throw Refusal(ex.StatusCode, ex.Error.Match(
                        onErrorListResponseModel: list => list.Errors,
                        otherwise: raw => new[] { Truncate(raw.ReadAsString()) }), ex);
                }

                var sub = migrated.Subscription
                    ?? throw new SubscriptionException(502, "Billing provider returned an unreadable response; the outcome is unknown. Retrying is safe.");
                _logger.LogInformation("User {Reference} moved subscription {SubscriptionId} to {Plan}", user.Id, subscriptionId, planHandle);
                return ToDto(sub);
            }, token);
        });

    // --------------------------------------------------------------- cancel

    public Task<SubscriptionDto> CancelAsync(ClaimsPrincipal caller, int subscriptionId, CancellationToken ct) =>
        Guard(false, ct, async token =>
        {
            var user = await ResolveUserAsync(caller);
            return await _turns.TakeAsync(user.Id, async () =>
            {
                var current = await ReadOwnedAsync(user, subscriptionId, token);

                // Repeat: already not live.
                if (!IsLive(current))
                {
                    return ToDto(current);
                }

                var cancelled = await _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                    WriteOptions, token);

                var sub = cancelled.Subscription
                    ?? throw new SubscriptionException(502, "Billing provider returned an unreadable response; the outcome is unknown. Retrying is safe.");
                _logger.LogInformation("User {Reference} cancelled subscription {SubscriptionId}", user.Id, subscriptionId);
                return ToDto(sub);
            }, token);
        });

    // -------------------------------------------------------------- helpers

    private static string Truncate(string? text) => text is { Length: > 300 } ? text[..300] : text ?? string.Empty;

    /// <summary>A provider refusal that carries its own error list: pass the reasons on with the caller's own 4xx.</summary>
    private SubscriptionException Refusal(HttpStatusCode status, IReadOnlyList<string> errors, Exception inner)
    {
        var code = (int)status;
        _logger.LogWarning("Maxio refused the request with {Status}: {Errors}", code, string.Join("; ", errors));
        if (code is >= 400 and < 500 and not (401 or 403 or 429))
        {
            return new SubscriptionException(code == 422 ? 422 : 400, "The billing provider refused the request: " + string.Join("; ", errors), inner);
        }
        return new SubscriptionException(502, "The billing provider could not complete the request; the outcome is unknown. Retrying is safe.", inner);
    }

    /// <summary>Invariant: a subscription acted on must belong to the caller's Maxio customer. Foreign or unknown => 404.</summary>
    private async Task<Subscription> ReadOwnedAsync(ApplicationUser user, int subscriptionId, CancellationToken ct)
    {
        var notFound = new SubscriptionException(404, "Subscription not found.");
        var customerId = await FindCustomerIdAsync(user.Id, ct) ?? throw notFound;
        try
        {
            var read = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, ReadOptions, ct);
            var sub = read.Subscription;
            if (sub?.Customer?.Id != customerId)
            {
                throw notFound;
            }
            return sub;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw notFound;
        }
    }

    private async Task<ApplicationUser> ResolveUserAsync(ClaimsPrincipal caller)
    {
        var name = caller.Identity?.Name;
        var user = string.IsNullOrEmpty(name) ? null : await _userManager.FindByNameAsync(name);
        return user ?? throw new SubscriptionException(401, "Unknown user.");
    }

    // Live: anything that has not ended.
    private static bool IsLive(Subscription s) =>
        !(s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired
          || s.State == SubscriptionState.FailedToCreate || s.State == SubscriptionState.TrialEnded);

    private static bool IsActive(Subscription s) =>
        s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing;

    private static SubscriptionDto ToDto(Subscription s)
    {
        var price = s.ProductPriceInCents ?? s.Product?.PriceInCents;
        return new SubscriptionDto
        {
            Id = s.Id ?? 0,
            State = s.State?.Value,
            IsActive = IsActive(s),
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            PriceInCents = price,
            Price = price / 100m,
            NextBillingDate = s.NextAssessmentAt,
            CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
            CanceledAt = s.CanceledAt,
        };
    }

    /// <summary>
    /// The single boundary: one total budget per request, and one mapping of SDK failures to caller-safe statuses.
    /// Reads are cancelled with the client; writes run on the budget alone so a hang-up never cuts one short.
    /// </summary>
    private async Task<T> Guard<T>(bool linkAbort, CancellationToken requestAborted, Func<CancellationToken, Task<T>> work)
    {
        using var cts = linkAbort
            ? CancellationTokenSource.CreateLinkedTokenSource(requestAborted)
            : new CancellationTokenSource();
        cts.CancelAfter(CallBudget);
        try
        {
            return await work(cts.Token);
        }
        catch (SubscriptionException)
        {
            throw;
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            _logger.LogWarning("Maxio answered {Status} for {Method} {Uri}", status, ex.Method, ex.RequestUri?.AbsolutePath);
            if (status is 401 or 403 or 429 || status >= 500 || status < 400)
            {
                // Our credentials/quota or provider trouble (or an unreadable 2xx): the caller cannot fix it,
                // and for a write the outcome is unknown.
                throw new SubscriptionException(status == 429 ? 503 : 502,
                    "The billing provider could not complete the request; the outcome is unknown. Retrying is safe.", ex);
            }
            throw new SubscriptionException(status == 404 ? 404 : status == 422 ? 422 : 400,
                $"The billing provider refused the request (HTTP {status}).", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new SubscriptionException(504, "The billing provider did not answer in time; the outcome is unknown. Retrying is safe.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new SubscriptionException(502, "The billing provider is unreachable; the outcome is unknown. Retrying is safe.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials unusable");
            throw new SubscriptionException(502, "The billing provider is not available.", ex);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !requestAborted.IsCancellationRequested)
        {
            throw new SubscriptionException(504, "The request exceeded its time budget; the outcome is unknown. Retrying is safe.");
        }
    }
}
