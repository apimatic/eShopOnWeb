using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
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
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing backed by Maxio Advanced Billing (system of record).
/// Singleton: holds the shared Maxio client, the in-process <see cref="Converge"/> turns and the
/// per-site concurrency cap (Maxio allows a small number of concurrent calls per site).
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const int PER_PAGE = 200;
    private const int MAX_PAGES = 50;
    private const string REFERENCE_PREFIX = "eshop";

    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(45);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionService> _logger;
    private readonly Converge _converge = new();
    private readonly SemaphoreSlim _siteGate = new(4, 4);

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    // ---- public operations -------------------------------------------------------------------------

    public Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken ct) =>
        Run(write: false, ReadBudget, ct, async token =>
        {
            var plans = await LoadPlansAsync(token);
            return (IReadOnlyList<SubscriptionPlanDto>)plans.Select(ToPlanDto).ToList();
        });

    public Task<SubscriptionDto> SubscribeAsync(string user, string email, string? planHandle, CancellationToken ct) =>
        Run(write: true, WriteBudget, ct, async token =>
        {
            var plans = await LoadPlansAsync(token);

            // Invariant: the plan must be one the configured family offers. No handle => the family's most
            // expensive plan (the premium default); the default is always taken from the family list.
            Product plan;
            if (string.IsNullOrWhiteSpace(planHandle))
            {
                plan = plans.OrderByDescending(p => p.PriceInCents ?? 0).FirstOrDefault()
                    ?? throw new BillingException(BillingFailure.InvalidRequest, "No subscription plans are available.");
            }
            else
            {
                plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal))
                    ?? throw new BillingException(BillingFailure.InvalidRequest, $"'{planHandle}' is not an available subscription plan.");
            }

            var customer = await EnsureCustomerAsync(user, email, token);
            var customerId = customer.Id ?? throw new BillingException(BillingFailure.Unavailable, "Billing system returned an unreadable customer.");

            var sub = await _converge.Once($"subscribe:{user}:{plan.Handle}",
                find: async t => (await ListCustomerSubscriptionsAsync(customerId, t))
                    .FirstOrDefault(s => IsLive(s) && string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal)),
                write: async t =>
                {
                    var existing = await ListCustomerSubscriptionsAsync(customerId, t);
                    var prefix = $"{REFERENCE_PREFIX}:{user}:{plan.Handle}:";
                    var generation = existing.Count(s => s.Reference != null && s.Reference.StartsWith(prefix, StringComparison.Ordinal)) + 1;
                    var response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                Reference = prefix + generation,
                                PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance
                            }
                        }
                    }, cancellationToken: t);
                    return response.Subscription ?? throw new BillingException(BillingFailure.Unavailable, "Billing system returned an unreadable subscription.");
                }, token);

            _logger.LogInformation("Subscribe: user {User} holds subscription {SubscriptionId} on plan {Plan} (state {State})",
                user, sub.Id, plan.Handle, sub.State?.Value);
            return ToDto(sub);
        });

    public Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string user, CancellationToken ct) =>
        Run(write: false, ReadBudget, ct, async token =>
        {
            var customer = await FindCustomerAsync(user, token);
            if (customer?.Id is not { } customerId)
                return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();
            var subs = await ListCustomerSubscriptionsAsync(customerId, token);
            return subs.Select(ToDto).ToList();
        });

    public Task<SubscriptionDto> SwitchAsync(string user, int subscriptionId, string planHandle, CancellationToken ct) =>
        Run(write: true, WriteBudget, ct, async token =>
        {
            var current = await ReadOwnedAsync(user, subscriptionId, token);

            var plans = await LoadPlansAsync(token);
            if (string.IsNullOrWhiteSpace(planHandle) ||
                plans.All(p => !string.Equals(p.Handle, planHandle, StringComparison.Ordinal)))
                throw new BillingException(BillingFailure.InvalidRequest, $"'{planHandle}' is not an available subscription plan.");

            if (!IsLive(current))
                throw new BillingException(BillingFailure.Rejected, "The subscription is not active and cannot be switched.");

            var sub = await _converge.Once($"switch:{subscriptionId}:{planHandle}",
                find: async t =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, t);
                    return s != null && IsLive(s) && string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal) ? s : null;
                },
                write: async t =>
                {
                    var response = await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = planHandle }
                        }
                    }, cancellationToken: t);
                    return response.Subscription ?? throw new BillingException(BillingFailure.Unavailable, "Billing system returned an unreadable subscription.");
                }, token);

            _logger.LogInformation("Switch: subscription {SubscriptionId} is on plan {Plan}", subscriptionId, planHandle);
            return ToDto(sub);
        });

    public Task<SubscriptionDto> CancelAsync(string user, int subscriptionId, CancellationToken ct) =>
        Run(write: true, WriteBudget, ct, async token =>
        {
            await ReadOwnedAsync(user, subscriptionId, token);

            var sub = await _converge.Once($"cancel:{subscriptionId}",
                find: async t =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, t);
                    return s != null && IsCanceled(s) ? s : null;
                },
                write: async t =>
                {
                    var response = await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new CancellationRequest { Subscription = new CancellationOptions() }
                    }, cancellationToken: t);
                    return response.Subscription ?? throw new BillingException(BillingFailure.Unavailable, "Billing system returned an unreadable subscription.");
                }, token);

            _logger.LogInformation("Cancel: subscription {SubscriptionId} is {State}", subscriptionId, sub.State?.Value);
            return ToDto(sub);
        });

    // ---- Maxio reads -------------------------------------------------------------------------------

    /// <summary>The plans the configured family offers (archived excluded). Fails rather than truncating.</summary>
    private async Task<IReadOnlyList<Product>> LoadPlansAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                Page = page,
                PerPage = PER_PAGE
            }, cancellationToken: ct);

            all.AddRange(batch.Select(b => b.Product).Where(p => p.Handle != null && p.ArchivedAt == null));
            if (batch.Count < PER_PAGE) return all;
        }
        throw new BillingException(BillingFailure.Unavailable, "The plan catalogue could not be read completely.");
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return string.Equals(response.Customer.Reference, reference, StringComparison.Ordinal) ? response.Customer : null;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private Task<Customer> EnsureCustomerAsync(string user, string email, CancellationToken ct) =>
        _converge.Once($"customer:{user}",
            find: t => FindCustomerAsync(user, t),
            write: async t =>
            {
                var response = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = user,
                            LastName = "eShopOnWeb",
                            Email = email,
                            Reference = user
                        }
                    }
                }, cancellationToken: t);
                return response.Customer;
            }, ct);

    private async Task<IReadOnlyList<Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var response = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return response.Select(r => r.Subscription).OfType<Subscription>().ToList();
    }

    private async Task<Subscription?> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct);
            return response.Subscription;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>Invariant: a subscription id the caller names must be one of their own; otherwise 404.</summary>
    private async Task<Subscription> ReadOwnedAsync(string user, int subscriptionId, CancellationToken ct)
    {
        var sub = await ReadSubscriptionAsync(subscriptionId, ct);
        if (sub?.Customer?.Reference is not { } owner || !string.Equals(owner, user, StringComparison.Ordinal))
            throw new BillingException(BillingFailure.NotFound, "Subscription not found.");
        return sub;
    }

    // ---- helpers -----------------------------------------------------------------------------------

    private static bool IsCanceled(Subscription s) => s.State == SubscriptionState.Canceled;

    private static bool IsLive(Subscription s) =>
        !(s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired || s.State == SubscriptionState.FailedToCreate);

    private static SubscriptionPlanDto ToPlanDto(Product p) => new()
    {
        Handle = p.Handle!,
        Name = p.Name ?? p.Handle!,
        Description = p.Description,
        PriceInCents = p.PriceInCents ?? 0,
        Price = (p.PriceInCents ?? 0) / 100m,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value
    };

    private static SubscriptionDto ToDto(Subscription s)
    {
        var cents = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0;
        return new SubscriptionDto
        {
            SubscriptionId = s.Id ?? 0,
            PlanHandle = s.Product?.Handle ?? "",
            PlanName = s.Product?.Name ?? s.Product?.Handle ?? "",
            PriceInCents = cents,
            Price = cents / 100m,
            State = s.State?.Value ?? "unknown",
            NextBillingDate = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
            CanceledAt = s.CanceledAt,
            Reference = s.Reference
        };
    }

    /// <summary>
    /// One boundary for every Maxio call: concurrency cap, total time budget (writes ignore the caller's
    /// abort so a hang-up never cuts a write the provider is carrying out) and one failure mapping.
    /// </summary>
    private async Task<T> Run<T>(bool write, TimeSpan budget, CancellationToken callerCt, Func<CancellationToken, Task<T>> body)
    {
        using var cts = write
            ? new CancellationTokenSource()
            : CancellationTokenSource.CreateLinkedTokenSource(callerCt);
        cts.CancelAfter(budget);

        try
        {
            await _siteGate.WaitAsync(cts.Token);
        }
        catch (OperationCanceledException) when (!callerCt.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Timeout, "The billing system did not answer in time.");
        }

        try
        {
            return await body(cts.Token);
        }
        catch (BillingException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!callerCt.IsCancellationRequested || write)
        {
            _logger.LogWarning("Maxio call exceeded its {Budget}s budget", budget.TotalSeconds);
            throw new BillingException(BillingFailure.Timeout, "The billing system did not answer in time.");
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "Maxio call timed out");
            throw new BillingException(BillingFailure.Timeout, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio unreachable");
            throw new BillingException(BillingFailure.Unavailable, "The billing system is unavailable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or could not be applied");
            throw new BillingException(BillingFailure.Unavailable, "The billing system is unavailable.", ex);
        }
        catch (ApiException ex)
        {
            _logger.LogWarning(ex, "Maxio answered {Status}", (int)ex.StatusCode);
            throw Map(ex, Detail(ex));
        }
        finally
        {
            _siteGate.Release();
        }
    }

    private static string? Detail(ApiException ex)
    {
        string? text = null;
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var m):
                text = string.Join("; ", m.Errors); break;
            case ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var m):
                text = string.Join("; ", m.Errors); break;
            case ApiException<CreateCustomerError> e when e.Error.TryGetCustomerErrorResponseModel(out var m):
                text = "customer data was rejected"; break;
        }
        return text is { Length: > 300 } ? text[..300] : text;
    }

    private static BillingException Map(ApiException ex, string? detail)
    {
        var status = (int)ex.StatusCode;
        return status switch
        {
            404 => new BillingException(BillingFailure.NotFound, "Not found.", ex),
            401 or 403 => new BillingException(BillingFailure.Unavailable, "The billing system is unavailable.", ex),
            429 => new BillingException(BillingFailure.Overloaded, "The billing system is busy, try again shortly.", ex),
            408 => new BillingException(BillingFailure.Timeout, "The billing system did not answer in time.", ex),
            >= 400 and < 500 when ex is not ResponseDeserializationException =>
                new BillingException(BillingFailure.Rejected, detail is null ? "The billing system rejected the request." : "The billing system rejected the request: " + detail, ex),
            _ => new BillingException(BillingFailure.Unavailable, "The billing system returned an unexpected response.", ex)
        };
    }
}
