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
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Subscription capability backed by Maxio Advanced Billing (system of record).
/// The eShopOnWeb user is mapped to a Maxio customer through the customer's <c>reference</c>
/// (the ApplicationUser id), so no local persistence is needed.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    // Every write is sent exactly once: the SDK must never resend it.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    // Budget for one whole endpoint call (all SDK attempts, reads, write and reconciliation read).
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);
    private const int PerPage = 200;
    private const int MaxPages = 50;

    private static readonly HashSet<string> LiveStates = new(StringComparer.Ordinal)
    {
        SubscriptionState.Active.Value, SubscriptionState.Trialing.Value, SubscriptionState.Pending.Value,
        SubscriptionState.Assessing.Value, SubscriptionState.AwaitingSignup.Value, SubscriptionState.PastDue.Value,
        SubscriptionState.SoftFailure.Value,
    };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly Turns _turns;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        UserManager<ApplicationUser> userManager,
        Turns turns,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _userManager = userManager;
        _turns = turns;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken ct) =>
        Run(false, ct, async token =>
        {
            var products = await ListOfferedProductsAsync(token);
            return (IReadOnlyList<SubscriptionPlanDto>)products.Select(p => new SubscriptionPlanDto
            {
                Handle = p.Handle!,
                Name = p.Name ?? p.Handle!,
                PriceInCents = p.PriceInCents ?? 0,
                Interval = p.Interval,
                IntervalUnit = p.IntervalUnit?.Value,
            }).ToList();
        });

    /// <summary>The set of plans this application offers: non-archived products of the configured family.</summary>
    private async Task<List<Product>> ListOfferedProductsAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PerPage,
                },
                cancellationToken: ct);

            all.AddRange(items.Select(i => i.Product).Where(p => p is not null && !string.IsNullOrEmpty(p.Handle) && p.ArchivedAt is null)!);
            if (items.Count < PerPage)
                return all;
        }

        // A cut-short list must never be returned or used to validate a handle.
        throw new SubscriptionException(502, "The plan catalog could not be read completely.");
    }

    private async Task EnsurePlanOfferedAsync(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(422, "A plan handle is required.");
        var products = await ListOfferedProductsAsync(ct);
        if (!products.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal)))
            throw new SubscriptionException(422, $"Plan '{planHandle}' is not offered.");
    }

    // ------------------------------------------------------------ subscribe

    public async Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken ct)
    {
        var caller = await ResolveCallerAsync(userName);
        return await Run(true, ct, token => _turns.TakeAsync($"subscribe:{caller.Reference}", async () =>
        {
            await EnsurePlanOfferedAsync(planHandle, token);
            var customerId = await EnsureCustomerAsync(caller, token);

            // Repeat: a live subscription of this customer on this plan is the answer.
            var existing = await FindLiveSubscriptionAsync(customerId, planHandle, token);
            if (existing is not null)
            {
                _logger.LogInformation("Subscribe repeat: user {Reference} already on {Plan} (subscription {Id})", caller.Reference, planHandle, existing.Id);
                return ToDto(existing);
            }

            try
            {
                var created = await _client.Subscriptions.CreateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                // No card is captured in this flow: the customer is billed by invoice (remittance),
                                // so a paid plan can be subscribed without a payment profile.
                                PaymentCollectionMethod = CollectionMethod.Remittance,
                            },
                        },
                    },
                    requestOptions: SendOnce,
                    cancellationToken: token);

                var sub = created.Subscription ?? throw new SubscriptionException(502, "Billing returned an unreadable subscription.");
                _logger.LogInformation("Subscribed user {Reference} to {Plan}: subscription {Id} state {State}", caller.Reference, planHandle, sub.Id, sub.State?.Value);
                return ToDto(sub);
            }
            catch (ApiException<CreateSubscriptionError> ex)
            {
                // A refusal may mean it already exists / is in progress: look once more.
                var again = await FindLiveSubscriptionAsync(customerId, planHandle, token);
                if (again is not null)
                    return ToDto(again);
                throw new SubscriptionException(ex.StatusCode == HttpStatusCode.UnprocessableEntity ? 422 : MapProviderStatus((int)ex.StatusCode),
                    ex.Error.Match(
                        onErrorListResponseModel: m => string.Join("; ", m.Errors),
                        otherwise: raw => $"Billing refused the subscription (HTTP {(int)ex.StatusCode})."), ex);
            }
            catch (Exception ex) when (IsUnknownOutcome(ex))
            {
                var again = await FindLiveSubscriptionAsync(customerId, planHandle, token);
                if (again is not null)
                    return ToDto(again);
                throw new SubscriptionException(502, "The outcome of the subscribe request is unknown; check your subscriptions before retrying.", ex);
            }
        }, token));
    }

    private async Task<int> EnsureCustomerAsync(Caller caller, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(caller.Reference, ct);
        if (existing is not null)
            return existing.Value;

        try
        {
            var created = await _client.Customers.CreateCustomer(
                new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = caller.FirstName,
                            LastName = caller.LastName,
                            Email = caller.Email,
                            Reference = caller.Reference,
                        },
                    },
                },
                requestOptions: SendOnce,
                cancellationToken: ct);
            var id = created.Customer?.Id;
            if (id is not null)
            {
                _logger.LogInformation("Created Maxio customer {CustomerId} for user {Reference}", id, caller.Reference);
                return id.Value;
            }
        }
        catch (Exception ex) when (ex is ApiException<CreateCustomerError> || IsUnknownOutcome(ex))
        {
            // Refused (e.g. reference exists) or unknown outcome: the read proves whether it took effect.
            var again = await FindCustomerAsync(caller.Reference, ct);
            if (again is not null)
                return again.Value;
            if (ex is ApiException<CreateCustomerError> api)
                throw new SubscriptionException(api.StatusCode == HttpStatusCode.UnprocessableEntity ? 422 : MapProviderStatus((int)api.StatusCode),
                    "Billing refused to create the customer account.", ex);
            throw new SubscriptionException(502, "The outcome of creating the billing account is unknown; please retry.", ex);
        }

        throw new SubscriptionException(502, "Billing returned an unreadable customer.");
    }

    private async Task<int?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var resp = await _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct);
            return resp.Customer?.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Subscription?> FindLiveSubscriptionAsync(int customerId, string planHandle, CancellationToken ct)
    {
        var subs = await ListSubscriptionsAsync(customerId, ct);
        return subs.FirstOrDefault(s => IsLive(s) && string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal));
    }

    private async Task<List<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var resp = await _client.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: ct);
        return resp.Select(r => r.Subscription).Where(s => s is not null).ToList()!;
    }

    // ------------------------------------------------------------------ read

    public async Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken ct)
    {
        var caller = await ResolveCallerAsync(userName);
        return await Run(false, ct, async token =>
        {
            var customerId = await FindCustomerAsync(caller.Reference, token);
            if (customerId is null)
                return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();
            var subs = await ListSubscriptionsAsync(customerId.Value, token);
            return subs.OrderByDescending(s => IsLive(s)).ThenByDescending(s => s.Id).Select(ToDto).ToList();
        });
    }

    // ---------------------------------------------------------------- switch

    public async Task<SubscriptionDto> SwitchPlanAsync(string userName, int subscriptionId, string newPlanHandle, CancellationToken ct)
    {
        var caller = await ResolveCallerAsync(userName);
        return await Run(true, ct, token => _turns.TakeAsync($"sub:{subscriptionId}", async () =>
        {
            await EnsurePlanOfferedAsync(newPlanHandle, token);
            var sub = await ReadOwnedSubscriptionAsync(caller, subscriptionId, token);

            if (IsLive(sub) && string.Equals(sub.Product?.Handle, newPlanHandle, StringComparison.Ordinal))
                return ToDto(sub); // repeat: already on the target plan

            if (!IsLive(sub))
                throw new SubscriptionException(409, "The subscription is not active and cannot be switched.");

            try
            {
                var migrated = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration
                            {
                                ProductHandle = newPlanHandle,
                            },
                        },
                    },
                    requestOptions: SendOnce,
                    cancellationToken: token);
                var result = migrated.Subscription ?? throw new SubscriptionException(502, "Billing returned an unreadable subscription.");
                _logger.LogInformation("Switched subscription {Id} of {Reference} to {Plan}", subscriptionId, caller.Reference, newPlanHandle);
                return ToDto(result);
            }
            catch (ApiException<MigrateSubscriptionProductError> ex)
            {
                var again = await TryReadAsync(subscriptionId, token);
                if (again is not null && IsLive(again) && again.Product?.Handle == newPlanHandle)
                    return ToDto(again);
                throw new SubscriptionException(ex.StatusCode == HttpStatusCode.UnprocessableEntity ? 422 : MapProviderStatus((int)ex.StatusCode),
                    ex.Error.Match(
                        onErrorListResponseModel: m => string.Join("; ", m.Errors),
                        otherwise: raw => $"Billing refused the plan switch (HTTP {(int)ex.StatusCode})."), ex);
            }
            catch (Exception ex) when (IsUnknownOutcome(ex))
            {
                var again = await TryReadAsync(subscriptionId, token);
                if (again is not null && IsLive(again) && again.Product?.Handle == newPlanHandle)
                    return ToDto(again);
                throw new SubscriptionException(502, "The outcome of the plan switch is unknown; check your subscriptions before retrying.", ex);
            }
        }, token));
    }

    // ---------------------------------------------------------------- cancel

    public async Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        var caller = await ResolveCallerAsync(userName);
        return await Run(true, ct, token => _turns.TakeAsync($"sub:{subscriptionId}", async () =>
        {
            var sub = await ReadOwnedSubscriptionAsync(caller, subscriptionId, token);
            if (!IsLive(sub))
                return ToDto(sub); // repeat: already no longer active

            try
            {
                var canceled = await _client.SubscriptionStatus.CancelSubscription(
                    new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                    requestOptions: SendOnce,
                    cancellationToken: token);
                var result = canceled.Subscription ?? throw new SubscriptionException(502, "Billing returned an unreadable subscription.");
                _logger.LogInformation("Canceled subscription {Id} of {Reference}", subscriptionId, caller.Reference);
                return ToDto(result);
            }
            catch (ApiException<CancelSubscriptionError> ex)
            {
                var again = await TryReadAsync(subscriptionId, token);
                if (again is not null && !IsLive(again))
                    return ToDto(again);
                throw new SubscriptionException(ex.StatusCode == HttpStatusCode.UnprocessableEntity ? 422 : MapProviderStatus((int)ex.StatusCode),
                    $"Billing refused the cancellation (HTTP {(int)ex.StatusCode}).", ex);
            }
            catch (Exception ex) when (IsUnknownOutcome(ex))
            {
                var again = await TryReadAsync(subscriptionId, token);
                if (again is not null && !IsLive(again))
                    return ToDto(again);
                throw new SubscriptionException(502, "The outcome of the cancellation is unknown; check your subscriptions before retrying.", ex);
            }
        }, token));
    }

    // --------------------------------------------------------------- helpers

    /// <summary>Reads a subscription and proves it belongs to the caller. Otherwise: 404 (no leak).</summary>
    private async Task<Subscription> ReadOwnedSubscriptionAsync(Caller caller, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerAsync(caller.Reference, ct);
        var sub = customerId is null ? null : await TryReadAsync(subscriptionId, ct);
        if (sub is null || sub.Customer?.Id != customerId)
            throw new SubscriptionException(404, "Subscription not found.");
        return sub;
    }

    private async Task<Subscription?> TryReadAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            var resp = await _client.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: ct);
            return resp.Subscription;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private sealed record Caller(string Reference, string Email, string FirstName, string LastName);

    private async Task<Caller> ResolveCallerAsync(string userName)
    {
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _userManager.FindByNameAsync(userName);
        if (user is null)
            throw new SubscriptionException(401, "Unknown user.");

        var email = string.IsNullOrWhiteSpace(user.Email) ? userName : user.Email!;
        var local = email.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-' }, 2, StringSplitOptions.RemoveEmptyEntries);
        var first = parts.Length > 0 ? parts[0] : "Shopper";
        var last = parts.Length > 1 ? parts[1] : "Shopper";
        return new Caller(user.Id, email, first, last);
    }

    private static bool IsLive(Subscription s) => s.State is not null && LiveStates.Contains(s.State.Value);

    private static bool IsUnknownOutcome(Exception ex) =>
        ex is SdkConnectionException || (ex is ResponseDeserializationException rde && (int)rde.StatusCode < 300);

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        State = s.State?.Value,
        IsActive = IsLive(s),
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents,
        NextBillingAt = s.NextAssessmentAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };

    // Our credentials/quota problems are not the caller's fault; a caller-fixable refusal keeps its meaning.
    private static int MapProviderStatus(int status) => status switch
    {
        401 or 403 => 502,
        429 => 503,
        404 => 404,
        409 or 422 => status,
        >= 400 and < 500 => 422,
        _ => 502,
    };

    /// <summary>
    /// One boundary for every call: a total time budget and one failure ladder.
    /// A write runs on the budget alone (the caller hanging up must not cut it after the provider may have acted);
    /// a read also follows the caller's abort token.
    /// </summary>
    private async Task<T> Run<T>(bool isWrite, CancellationToken ct, Func<CancellationToken, Task<T>> work)
    {
        using var cts = isWrite ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ct);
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
            // ApiException<T> (typed/raw) and ResponseDeserializationException all carry the status.
            _logger.LogWarning("Billing answered HTTP {Status} on {Call}", (int)ex.StatusCode, $"{ex.Method} {ex.RequestUri?.AbsolutePath}");
            throw new SubscriptionException(MapProviderStatus((int)ex.StatusCode), "Billing could not process the request.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Billing did not answer in time");
            throw new SubscriptionException(504, "Billing did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Billing unreachable");
            throw new SubscriptionException(502, "Billing is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Billing credentials missing or rejected");
            throw new SubscriptionException(502, "Billing is unavailable.", ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested || isWrite)
        {
            _logger.LogError(ex, "Subscription call exceeded its {Budget} budget", CallBudget);
            throw new SubscriptionException(504, "The request took too long.", ex);
        }
    }
}
