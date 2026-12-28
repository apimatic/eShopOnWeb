using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Maxio Advanced Billing is the system of record: nothing is stored locally.
/// Every write goes find -> write -> find-again through <see cref="Converge"/>.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 10;                                  // 2000 rows; beyond that the answer is flagged truncated
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30); // whole call, all SDK calls of one operation

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly string _familyHandle;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, Converge converge,
        IOptions<MaxioSettings> settings, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _converge = converge;
        _familyHandle = settings.Value.ProductFamilyHandle!.Trim();
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<Page<PlanView>> ListPlansAsync(CancellationToken ct) =>
        Guard(true, ct, async token =>
        {
            var (products, truncated) = await LoadProductsAsync(token);
            return new Page<PlanView>(products.Select(ToPlan).ToList(), truncated);
        });

    private async Task<(List<Product> Products, bool Truncated)> LoadProductsAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest { ProductFamilyId = "handle:" + _familyHandle, Page = page, PerPage = PerPage },
                cancellationToken: ct);
            all.AddRange(batch.Select(b => b.Product).Where(p => !string.IsNullOrEmpty(p.Handle)));
            if (batch.Count < PerPage) return (all, false);
        }
        return (all, true);
    }

    private async Task EnsureOfferedAsync(string planHandle, CancellationToken ct)
    {
        var (products, truncated) = await LoadProductsAsync(ct);
        if (products.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal))) return;
        if (truncated) throw new SubscriptionException(503, "The plan catalogue is too large to verify the requested plan right now.");
        throw new SubscriptionException(400, $"Plan '{planHandle}' is not offered.");
    }

    // ---------------------------------------------------------------- subscribe

    public Task<SubscriptionView> SubscribeAsync(SubscriberIdentity who, string planHandle, CancellationToken ct)
    {
        planHandle = (planHandle ?? string.Empty).Trim();
        if (planHandle.Length == 0) throw new SubscriptionException(400, "A plan handle is required.");

        return Guard(false, ct, async token =>
        {
            await EnsureOfferedAsync(planHandle, token);
            var customer = await EnsureCustomerAsync(who, token);
            var customerId = customer.Id ?? throw new SubscriptionException(502, "Billing returned a customer without an id.");
            var reference = ReferenceFor(who);

            var subscription = await _converge.Once<Subscription>($"subscribe:{reference}:{planHandle}",
                async c => (await ListCustomerSubscriptionsAsync(customerId, c, failIfTruncated: true))
                    .Items.FirstOrDefault(s => IsLive(s) && string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal)),
                async c =>
                {
                    var created = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                // no card is captured: Maxio invoices the shopper (createSubscription.19 / .40)
                                PaymentCollectionMethod = CollectionMethod.Remittance,
                            },
                        },
                    }, cancellationToken: c);
                    return created.Subscription ?? throw new SubscriptionException(502, "Billing returned no subscription.");
                }, token);

            _logger.LogInformation("Subscription {SubscriptionId} holds plan {Plan} state {State}",
                subscription.Id, planHandle, subscription.State?.Value);
            return ToView(subscription);
        });
    }

    // ---------------------------------------------------------------- my subscriptions

    public Task<Page<SubscriptionView>> ListMineAsync(SubscriberIdentity who, CancellationToken ct) =>
        Guard(true, ct, async token =>
        {
            var customer = await FindCustomerAsync(ReferenceFor(who), token);
            if (customer?.Id is not int id) return new Page<SubscriptionView>(Array.Empty<SubscriptionView>(), false);
            var (items, truncated) = await ListCustomerSubscriptionsAsync(id, token, failIfTruncated: false);
            return new Page<SubscriptionView>(items.Select(ToView).ToList(), truncated);
        });

    // ---------------------------------------------------------------- switch

    public Task<SubscriptionView> SwitchAsync(SubscriberIdentity who, int subscriptionId, string planHandle, CancellationToken ct)
    {
        planHandle = (planHandle ?? string.Empty).Trim();
        if (planHandle.Length == 0) throw new SubscriptionException(400, "A plan handle is required.");

        return Guard(false, ct, async token =>
        {
            var reference = ReferenceFor(who);
            var current = await ReadOwnedAsync(reference, subscriptionId, token);
            await EnsureOfferedAsync(planHandle, token);
            if (!IsLive(current))
                throw new SubscriptionException(409, "The subscription is not active and cannot be switched.");

            var result = await _converge.Once<Subscription>($"switch:{reference}:{subscriptionId}:{planHandle}",
                async c =>
                {
                    var now = await ReadSubscriptionAsync(subscriptionId, c);
                    return now is not null && IsLive(now) && string.Equals(now.Product?.Handle, planHandle, StringComparison.Ordinal) ? now : null;
                },
                async c =>
                {
                    var migrated = await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                        },
                    }, cancellationToken: c);
                    return migrated.Subscription ?? throw new SubscriptionException(502, "Billing returned no subscription.");
                }, token);

            _logger.LogInformation("Subscription {SubscriptionId} switched to plan {Plan}", subscriptionId, planHandle);
            return ToView(result);
        });
    }

    // ---------------------------------------------------------------- cancel

    public Task<SubscriptionView> CancelAsync(SubscriberIdentity who, int subscriptionId, CancellationToken ct) =>
        Guard(false, ct, async token =>
        {
            var reference = ReferenceFor(who);
            await ReadOwnedAsync(reference, subscriptionId, token);

            var result = await _converge.Once<Subscription>($"cancel:{reference}:{subscriptionId}",
                async c =>
                {
                    var now = await ReadSubscriptionAsync(subscriptionId, c);
                    return now is not null && now.State == SubscriptionState.Canceled ? now : null;
                },
                async c =>
                {
                    var canceled = await _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: c);
                    return canceled.Subscription
                           ?? await ReadSubscriptionAsync(subscriptionId, c)
                           ?? throw new SubscriptionException(502, "Billing returned no subscription.");
                }, token);

            _logger.LogInformation("Subscription {SubscriptionId} canceled (state {State})", subscriptionId, result.State?.Value);
            return ToView(result);
        });

    // ---------------------------------------------------------------- customer

    private async Task<Customer> EnsureCustomerAsync(SubscriberIdentity who, CancellationToken ct)
    {
        var reference = ReferenceFor(who);
        return await _converge.Once<Customer>($"customer:{reference}",
            c => FindCustomerAsync(reference, c),
            async c =>
            {
                var (first, last) = NameFor(who);
                var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = first, LastName = last, Email = who.Email, Reference = reference },
                    },
                }, cancellationToken: c);
                _logger.LogInformation("Created Maxio customer {CustomerId}", created.Customer.Id);
                return created.Customer;
            }, ct);
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var found = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return found.Customer;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    /// <summary>A stable reference derived from the identity; the email itself is not used as the lookup key.</summary>
    internal static string ReferenceFor(SubscriberIdentity who)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(who.UserName.Trim().ToLowerInvariant()));
        return "eshop-" + Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    private static (string First, string Last) NameFor(SubscriberIdentity who)
    {
        var local = who.Email.Split('@')[0];
        return (string.IsNullOrWhiteSpace(local) ? "eShop" : local, "Shopper");
    }

    // ---------------------------------------------------------------- subscription reads

    private async Task<Subscription?> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
            return r.Subscription;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    /// <summary>Reads a subscription and answers 404 unless it belongs to the caller's customer.</summary>
    private async Task<Subscription> ReadOwnedAsync(string reference, int subscriptionId, CancellationToken ct)
    {
        var s = await ReadSubscriptionAsync(subscriptionId, ct);
        if (s?.Customer?.Reference is not { } owner || !string.Equals(owner, reference, StringComparison.Ordinal))
            throw new SubscriptionException(404, "Subscription not found.");
        return s;
    }

    private async Task<(List<Subscription> Items, bool Truncated)> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct, bool failIfTruncated)
    {
        var all = new List<Subscription>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _client.Subscriptions.ListSubscriptions(
                new ListSubscriptionsRequest { CustomerId = customerId, Page = page, PerPage = PerPage }, cancellationToken: ct);
            all.AddRange(batch.Where(b => b.Subscription is not null).Select(b => b.Subscription!));
            if (batch.Count < PerPage) return (all, false);
        }
        if (failIfTruncated)
            throw new SubscriptionException(503, "Subscription history is too large to verify right now.");
        return (all, true);
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>Live = anything not definitively over. An unknown future state counts as live so a repeat never double-bills.</summary>
    private static bool IsLive(Subscription s) =>
        s.State is null || !(s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired || s.State == SubscriptionState.FailedToCreate);

    private static PlanView ToPlan(Product p) => new(
        p.Handle!, p.Name ?? p.Handle!, p.Description, (p.PriceInCents ?? 0) / 100m, "USD",
        p.Interval, p.IntervalUnit?.Value);

    private static SubscriptionView ToView(Subscription s) => new(
        s.Id ?? 0, s.State?.Value, s.Product?.Handle, s.Product?.Name,
        (s.ProductPriceInCents ?? s.Product?.PriceInCents) is { } cents ? cents / 100m : null,
        s.NextAssessmentAt, s.CurrentPeriodEndsAt);

    /// <summary>
    /// The one boundary: bounds the whole operation and converts every SDK failure kind into a
    /// <see cref="SubscriptionException"/> with a caller-safe message and a distinct status.
    /// Reads stop when the caller hangs up; writes run on the budget alone so a hang-up cannot cut
    /// a write the provider is already carrying out (the caller's retry then finds the record).
    /// </summary>
    private async Task<T> Guard<T>(bool isRead, CancellationToken callerToken, Func<CancellationToken, Task<T>> work)
    {
        using var cts = isRead ? CancellationTokenSource.CreateLinkedTokenSource(callerToken) : new CancellationTokenSource();
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (SubscriptionException) { throw; }
        catch (ApiException<CreateCustomerError> ex)
        {
            _logger.LogWarning("Maxio refused customer creation: HTTP {Status}", (int)ex.StatusCode);
            throw new SubscriptionException((int)ex.StatusCode == 422 ? 422 : 502, "Billing rejected the customer details.", null, ex);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            throw Refusal(ex, ex.Error.TryGetErrorListResponseModel(out var m) ? m.Errors : null, "subscribe");
        }
        catch (ApiException<MigrateSubscriptionProductError> ex)
        {
            throw Refusal(ex, ex.Error.TryGetErrorListResponseModel(out var m) ? m.Errors : null, "switch");
        }
        catch (ApiException<CancelSubscriptionError> ex)
        {
            throw Refusal(ex, null, "cancel");
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio answered with an unreadable body (HTTP {Status})", (int)ex.StatusCode);
            throw new SubscriptionException(502, "Billing returned a response that could not be processed.", null, ex);
        }
        catch (ApiException ex)
        {
            _logger.LogWarning("Maxio call failed: {Method} HTTP {Status}", ex.Method, (int)ex.StatusCode);
            throw new SubscriptionException(502, "Billing is unavailable.", null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning("Maxio did not answer within {Timeout}", ex.Timeout);
            throw new SubscriptionException(504, "Billing did not answer in time.", null, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio unreachable");
            throw new SubscriptionException(502, "Billing is unreachable.", null, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or rejected");
            throw new SubscriptionException(502, "Billing is unavailable.", null, ex);
        }
        catch (OperationCanceledException ex) when (!callerToken.IsCancellationRequested || !isRead)
        {
            // our own budget elapsed (not the caller hanging up)
            throw new SubscriptionException(504, "Billing did not answer in time.", null, ex);
        }
    }

    private SubscriptionException Refusal(ApiException ex, IReadOnlyList<string>? errors, string op)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Maxio refused {Operation}: HTTP {Status} {Errors}", op, status, errors is null ? "" : string.Join(" | ", errors));
        // 422/404-style refusals are about the caller's request; auth/quota failures are ours.
        return status == 422
            ? new SubscriptionException(422, $"Billing rejected the {op} request.", errors, ex)
            : status == 404
                ? new SubscriptionException(404, "Subscription not found.", null, ex)
                : new SubscriptionException(502, "Billing is unavailable.", null, ex);
    }
}
