using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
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
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing, with Maxio as the system of record. Every billing failure leaves this class as a
/// <see cref="BillingException"/> carrying an HTTP status and a reason.
/// </summary>
public partial class BillingService
{
    private const string FamilyPrefix = "eshop-brand-";
    private const int PerPage = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ClaimLease = TimeSpan.FromMinutes(5);
    // Writes are never resent by the SDK: our own re-read-then-decide logic is the only retry.
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _maxio;
    private readonly CatalogContext _db;
    private readonly IRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient maxio, CatalogContext db, IRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<BillingService> logger)
    {
        _maxio = maxio;
        _db = db;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- boundary: budget + error translation

    private async Task<T> Bounded<T>(string operation, Func<CancellationToken, Task<T>> body, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, $"Maxio did not answer in time ({operation}). Re-read the subscription before retrying: the change may have been applied.");
        }
        catch (BillingException) { throw; }
        catch (ApiException ex) { throw Translate(operation, ex); }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio timeout during {Operation}", operation);
            throw new BillingException(504, $"Maxio did not answer in time ({operation}). Re-read the subscription before retrying: the change may have been applied.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable during {Operation}", operation);
            throw new BillingException(502, $"Maxio could not be reached ({operation}). Re-read the subscription before retrying: the change may have been applied.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected during {Operation}", operation);
            throw new BillingException(502, "The billing provider is unavailable.", ex);
        }
    }

    private BillingException Translate(string operation, ApiException ex)
    {
        var status = (int)ex.StatusCode;
        if (ex is ResponseDeserializationException)
        {
            _logger.LogError(ex, "Unreadable Maxio response during {Operation}", operation);
            return new BillingException(502, $"Maxio returned a response that could not be processed ({operation}).", ex);
        }
        var reason = Reason(ex);
        if (status is 401 or 403)
        {
            _logger.LogError("Maxio rejected our credentials during {Operation}: HTTP {Status}", operation, status);
            return new BillingException(502, "The billing provider is unavailable.", ex);
        }
        if (status == 429)
            return new BillingException(503, "The billing provider is busy, try again shortly.", ex);
        if (status == 404)
            return new BillingException(404, $"Maxio could not find the requested resource ({operation}).", ex);
        if (status is 422 or 400)
        {
            _logger.LogWarning("Maxio refused {Operation}: {Reason}", operation, reason);
            return new BillingException(status, $"Maxio refused the request: {reason}", ex);
        }
        _logger.LogError(ex, "Maxio error during {Operation}: HTTP {Status}", operation, status);
        return new BillingException(502, $"The billing provider failed ({operation}, HTTP {status}).", ex);
    }

    private static string Reason(ApiException ex)
    {
        string? text = ex switch
        {
            ApiException<RawError> e => Shorten(e.Error.ReadAsString()),
            ApiException<CreateSubscriptionError> e => Join(e.Error.TryGetErrorListResponse1(out var b) ? b : null),
            ApiException<UpdateSubscriptionError> e => Join(e.Error.TryGetErrorListResponse1(out var b) ? b : null),
            ApiException<PauseSubscriptionError> e => Join(e.Error.TryGetErrorListResponse1(out var b) ? b : null),
            ApiException<ResumeSubscriptionError> e => Join(e.Error.TryGetErrorListResponse1(out var b) ? b : null),
            ApiException<ReactivateSubscriptionError> e => Join(e.Error.TryGetErrorListResponse1(out var b) ? b : null),
            ApiException<MigrateSubscriptionProductError> e => Join(e.Error.TryGetErrorListResponse1(out var b) ? b : null),
            ApiException<CreateProductError> e => Join(e.Error.TryGetErrorListResponse1(out var b) ? b : null),
            ApiException<CreateProductFamilyError> e => Join(e.Error.TryGetErrorListResponse1(out var b) ? b : null),
            _ => null,
        };
        return string.IsNullOrWhiteSpace(text) ? $"HTTP {(int)ex.StatusCode}" : text!;

        static string? Join(ErrorListResponse1? b) => b is null ? null : string.Join("; ", b.Errors);
        static string? Shorten(string? s) => s is { Length: > 300 } ? s[..300] : s;
    }

    // ---------------------------------------------------------------- claims (duplicate prevention)

    /// <summary>Claim -> (the SDK call) -> release. The store's primary key refuses a second claim.</summary>
    private async Task<T> Claimed<T>(string key, Func<Task<T>> sdkCall)
    {
        await ClaimAsync(key);
        try
        {
            return await sdkCall();
        }
        finally
        {
            await ReleaseAsync(key);
        }
    }

    private static string ClaimKey(string key) => key.Length > 256 ? key[..256] : key;

    private async Task ClaimAsync(string key)
    {
        key = ClaimKey(key);
        var stale = await _db.MaxioWriteClaims.FindAsync(key);
        if (stale is not null && DateTime.UtcNow - stale.CreatedUtc > ClaimLease)
        {
            _db.MaxioWriteClaims.Remove(stale);
            await _db.SaveChangesAsync();
        }
        _db.MaxioWriteClaims.Add(new MaxioWriteClaim { Key = key, CreatedUtc = DateTime.UtcNow });
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _db.ChangeTracker.Clear();
            throw new BillingException(409, "The same request is already in progress. Try again in a moment.");
        }
    }

    private async Task ReleaseAsync(string key)
    {
        key = ClaimKey(key);
        try
        {
            _db.ChangeTracker.Clear();
            var row = await _db.MaxioWriteClaims.FindAsync(key);
            if (row is not null)
            {
                _db.MaxioWriteClaims.Remove(row);
                await _db.SaveChangesAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release claim {Key}; it expires after the lease", key);
        }
    }

    // ---------------------------------------------------------------- site / offering

    private async Task<Site> ReadSiteAsync(CancellationToken ct)
        => (await _maxio.Sites.ReadSite(cancellationToken: ct)).Site;

    private sealed record Offered(Product Product, CatalogBrand Brand);

    private async Task<(List<Offered> Plans, bool Truncated)> ReadOfferingAsync(CancellationToken ct)
    {
        var result = new List<Offered>();
        var truncated = false;
        foreach (var brand in await _brands.ListAsync(ct))
        {
            var page = 1;
            while (true)
            {
                IReadOnlyList<ProductResponse> items;
                try
                {
                    items = await _maxio.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + FamilyPrefix + brand.Id,
                        Page = page,
                        PerPage = PerPage,
                    }, cancellationToken: ct);
                }
                catch (ApiException<ListProductsForProductFamilyError> ex) when ((int)ex.StatusCode == 404)
                {
                    break; // no plans for this brand yet
                }
                if (items.Count == 0) break;
                foreach (var item in items)
                {
                    var p = item.Product;
                    if (p.ArchivedAt is null && p.RequireCreditCard != true)
                        result.Add(new Offered(p, brand));
                }
                if (items.Count < PerPage) break;
                if (++page > MaxPages) { truncated = true; break; }
            }
        }
        return (result, truncated);
    }

    public Task<ListPlansResponse> ListPlansAsync(CancellationToken ct) => Bounded("list plans", async t =>
    {
        var (plans, truncated) = await ReadOfferingAsync(t);
        return new ListPlansResponse
        {
            Truncated = truncated,
            Plans = plans.Select(o => ToPlanDto(o.Product, o.Brand)).ToList(),
        };
    }, ct);

    private static PlanDto ToPlanDto(Product p, CatalogBrand b) =>
        new(p.Id ?? 0, p.Handle ?? string.Empty, p.Name ?? string.Empty, p.Description,
            (p.PriceInCents ?? 0) / 100m, p.Interval ?? 1, p.IntervalUnit?.Value ?? "month", b.Id, b.Brand);

    private async Task<Offered> RequireOfferedAsync(string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "planHandle is required.");
        var (plans, _) = await ReadOfferingAsync(ct);
        return plans.FirstOrDefault(o => string.Equals(o.Product.Handle, planHandle.Trim(), StringComparison.Ordinal))
            ?? throw new BillingException(422, $"'{planHandle}' is not a plan that can be subscribed to.");
    }

    // ---------------------------------------------------------------- subscriptions

    private async Task<Subscription> ReadOwnedAsync(string reference, int subscriptionId, CancellationToken ct)
    {
        var sub = await ReadSubscriptionAsync(subscriptionId, ct);
        if (!string.Equals(sub.Customer?.Reference, reference, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<Subscription> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            return (await _maxio.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct)).Subscription
                ?? throw new BillingException(404, "Subscription not found.");
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            throw new BillingException(404, "Subscription not found.");
        }
    }

    private async Task<SubscriptionDto> ToDtoAsync(Subscription sub, CancellationToken ct)
    {
        var balance = (sub.BalanceInCents ?? 0) / 100m;
        var owes = balance > 0;
        var truncated = false;
        var page = 1;
        while (!owes)
        {
            var invoices = (await _maxio.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = sub.Id,
                Status = InvoiceStatus.Open,
                Page = page,
                PerPage = PerPage,
            }, cancellationToken: ct)).Invoices ?? new List<Invoice>();
            if (invoices.Any(i => decimal.TryParse(i.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var d) && d > 0))
                owes = true;
            if (invoices.Count < PerPage) break;
            if (++page > MaxPages) { truncated = true; break; }
        }
        return new SubscriptionDto
        {
            SubscriptionId = sub.Id ?? 0,
            State = sub.State?.Value ?? "unknown",
            PlanHandle = sub.Product?.Handle,
            PlanName = sub.Product?.Name,
            Paid = !owes && !truncated,
            PaidCheckTruncated = truncated,
            BalanceDue = balance,
            CurrentPeriodEndsAt = sub.CurrentPeriodEndsAt,
            CanceledAt = sub.CanceledAt,
        };
    }

    public Task<SubscriptionDto> GetSubscriptionAsync(string reference, int subscriptionId, CancellationToken ct) =>
        Bounded("read subscription", async t => await ToDtoAsync(await ReadOwnedAsync(reference, subscriptionId, t), t), ct);

    public Task<SubscriptionDto> SubscribeAsync(string reference, string? planHandle, CancellationToken ct) =>
        Bounded("subscribe", async t =>
        {
            var plan = await RequireOfferedAsync(planHandle, t);
            var customer = await EnsureCustomerAsync(reference, t);

            var existing = await _maxio.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customer }, cancellationToken: t);
            if (existing.Any(s => s.Subscription?.Product?.Handle == plan.Product.Handle
                                  && s.Subscription.State != SubscriptionState.Canceled
                                  && s.Subscription.State != SubscriptionState.Expired))
                throw new BillingException(409, "You already have a subscription to this plan.");

            var site = await ReadSiteAsync(t);
            // No card details are given, so collect by invoice/remittance rather than automatically.
            var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            var started = DateTimeOffset.UtcNow;

            var sub = await Claimed($"subscribe:{reference}:{plan.Product.Handle}", async () =>
            {
                try
                {
                    return (await _maxio.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Product.Handle,
                                CustomerReference = reference,
                                PaymentCollectionMethod = method,
                            },
                        },
                    }, NoRetry, t)).Subscription;
                }
                catch (SdkConnectionException)
                {
                    // Unknown outcome: settle by re-reading the customer's subscriptions.
                    var after = await _maxio.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customer }, cancellationToken: t);
                    var found = after.Select(s => s.Subscription).FirstOrDefault(s => s?.Product?.Handle == plan.Product.Handle && s.CreatedAt >= started.AddMinutes(-1));
                    if (found is null) throw;
                    return found;
                }
            }) ?? throw new BillingException(502, "Maxio did not return the new subscription.");
            _logger.LogInformation("Subscribed {Reference} to {Plan}: subscription {Id}", reference, plan.Product.Handle, sub.Id);
            return await ToDtoAsync(sub, t);
        }, ct);

    private async Task<int> EnsureCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var c = (await _maxio.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct)).Customer;
            if (c?.Id is int id) return id;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404) { }

        var user = await _users.FindByNameAsync(reference);
        var email = user?.Email ?? (reference.Contains('@') ? reference : null)
            ?? throw new BillingException(422, "Your account has no email address, so a billing customer cannot be created.");
        var local = email.Split('@')[0];
        return await Claimed($"customer:{reference}", async () =>
        {
            try
            {
                var created = (await _maxio.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = email, Reference = reference },
                    },
                }, NoRetry, ct)).Customer;
                return created?.Id ?? throw new BillingException(502, "Maxio did not return the new customer.");
            }
            catch (SdkConnectionException)
            {
                var again = (await _maxio.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct)).Customer;
                return again?.Id ?? throw new BillingException(502, "Maxio could not be reached; try again.");
            }
        });
    }

    // ---------------------------------------------------------------- pause / resume / cancel / restart

    private static bool IsActiveLike(Subscription s) => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing;

    private static BillingException WrongState(Subscription s, string action) =>
        new(409, $"The subscription is {s.State?.Value ?? "in an unknown state"}, so it cannot be {action}.");

    public Task<SubscriptionDto> PauseAsync(string reference, int id, CancellationToken ct) =>
        Bounded("pause", async t =>
        {
            var sub = await ReadOwnedAsync(reference, id, t);
            if (sub.State == SubscriptionState.OnHold) return await ToDtoAsync(sub, t);
            await Settled(id, SubscriptionState.OnHold, t, async () =>
            {
                try
                {
                    await _maxio.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id, Body = new PauseRequest() }, NoRetry, t);
                }
                catch (ApiException<PauseSubscriptionError> ex) when ((int)ex.StatusCode == 422)
                {
                    throw new BillingException(409, $"The subscription cannot be paused now: {Reason(ex)}", ex);
                }
            });
            return await ToDtoAsync(await ReadSubscriptionAsync(id, t), t);
        }, ct);

    public Task<SubscriptionDto> ResumeAsync(string reference, int id, CancellationToken ct) =>
        Bounded("resume", async t =>
        {
            var sub = await ReadOwnedAsync(reference, id, t);
            if (sub.State != SubscriptionState.OnHold) throw WrongState(sub, "resumed");
            await ResumeCall(id, t);
            return await ToDtoAsync(await ReadSubscriptionAsync(id, t), t);
        }, ct);

    private async Task ResumeCall(int id, CancellationToken t)
    {
        try
        {
            await _maxio.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, t);
        }
        catch (ApiException<ResumeSubscriptionError> ex) when ((int)ex.StatusCode == 422)
        {
            throw new BillingException(409, $"The subscription cannot be resumed: {Reason(ex)}", ex);
        }
        catch (SdkConnectionException)
        {
            var now = await ReadSubscriptionAsync(id, t);
            if (now.State == SubscriptionState.OnHold) throw;
        }
    }

    public Task<SubscriptionDto> CancelAsync(string reference, int id, CancellationToken ct) =>
        Bounded("cancel", async t =>
        {
            var sub = await ReadOwnedAsync(reference, id, t);
            if (sub.State == SubscriptionState.Canceled) return await ToDtoAsync(sub, t);
            await Settled(id, SubscriptionState.Canceled, t, async () =>
            {
                try
                {
                    await _maxio.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, NoRetry, t);
                }
                catch (ApiException<CancelSubscriptionError> ex) when ((int)ex.StatusCode == 422)
                {
                    throw new BillingException(409, "The subscription cannot be cancelled in its current state.", ex);
                }
            });
            return await ToDtoAsync(await ReadSubscriptionAsync(id, t), t);
        }, ct);

    public Task<SubscriptionDto> RestartAsync(string reference, int id, CancellationToken ct) =>
        Bounded("restart", async t =>
        {
            var sub = await ReadOwnedAsync(reference, id, t);
            if (!IsRestartable(sub)) throw WrongState(sub, "restarted (only a cancelled subscription can be)");
            await ReactivateCall(id, t);
            return await ToDtoAsync(await ReadSubscriptionAsync(id, t), t);
        }, ct);

    private static bool IsRestartable(Subscription s) =>
        s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Unpaid || s.State == SubscriptionState.TrialEnded;

    private async Task ReactivateCall(int id, CancellationToken t)
    {
        try
        {
            await _maxio.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
            }, NoRetry, t);
        }
        catch (ApiException<ReactivateSubscriptionError> ex) when ((int)ex.StatusCode == 422)
        {
            throw new BillingException(409, $"The subscription cannot be restarted: {Reason(ex)}", ex);
        }
        catch (SdkConnectionException)
        {
            var now = await ReadSubscriptionAsync(id, t);
            if (IsRestartable(now)) throw;
        }
    }

    /// <summary>Runs a state-changing write; if its connection fails, re-reads and accepts the wanted state.</summary>
    private async Task Settled(int id, SubscriptionState wanted, CancellationToken t, Func<Task> write)
    {
        try
        {
            await write();
        }
        catch (SdkConnectionException)
        {
            var now = await ReadSubscriptionAsync(id, t);
            if (now.State != wanted) throw;
        }
    }

    // ---------------------------------------------------------------- switch plan

    public Task<SubscriptionDto> SwitchAsync(string reference, int id, string? planHandle, CancellationToken ct) =>
        Bounded("switch plan", async t =>
        {
            var target = await RequireOfferedAsync(planHandle, t);
            var sub = await ReadOwnedAsync(reference, id, t);
            if (sub.Product?.Handle == target.Product.Handle && sub.State != SubscriptionState.Canceled)
                throw new BillingException(409, "The subscription is already on that plan.");

            return await Claimed($"switch:{id}", async () =>
            {
                // REQUIRED STATES: Maxio migrates only active/trialing subscriptions.
                if (sub.State == SubscriptionState.OnHold) await ResumeCall(id, t);
                else if (IsRestartable(sub)) await ReactivateCall(id, t);
                var current = await ReadSubscriptionAsync(id, t);
                if (!IsActiveLike(current)) throw WrongState(current, "switched");

                if (current.Product?.Handle != target.Product.Handle)
                {
                    try
                    {
                        await Migrate(id, target.Product.Handle!, preservePeriod: true, t);
                    }
                    catch (BillingException ex) when (ex.StatusCode == 422 && ex.Message.Contains("prorat", StringComparison.OrdinalIgnoreCase))
                    {
                        await Migrate(id, target.Product.Handle!, preservePeriod: false, t);
                    }
                }
                var after = await ReadSubscriptionAsync(id, t);
                if (after.Product?.Handle != target.Product.Handle)
                    throw new BillingException(502, "Maxio did not move the subscription to the new plan.");
                return await ToDtoAsync(after, t);
            });
        }, ct);

    private async Task Migrate(int id, string handle, bool preservePeriod, CancellationToken t)
    {
        try
        {
            await _maxio.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = handle, PreservePeriod = preservePeriod },
                },
            }, NoRetry, t);
        }
        catch (ApiException<MigrateSubscriptionProductError> ex) when ((int)ex.StatusCode == 422)
        {
            throw new BillingException(422, $"Maxio refused the plan change: {Reason(ex)}", ex);
        }
        catch (SdkConnectionException)
        {
            var now = await ReadSubscriptionAsync(id, t);
            if (now.Product?.Handle != handle) throw;
        }
    }

    // ---------------------------------------------------------------- usage

    public Task<UsageResponse> UsageAsync(string reference, int id, DateOnly date, CancellationToken ct) =>
        Bounded("usage", async t =>
        {
            var sub = await ReadOwnedAsync(reference, id, t);
            var offset = sub.CreatedAt?.Offset ?? TimeSpan.Zero; // the site's offset, as Maxio stamps it
            var start = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), offset);
            var end = new DateTimeOffset(date.AddDays(1).ToDateTime(TimeOnly.MinValue), offset);

            var response = new UsageResponse { SubscriptionId = id, Date = date };
            var components = await _maxio.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t);
            foreach (var c in components.Select(x => x.Component).Where(x => x?.Kind == ComponentKind.MeteredComponent && x.ComponentId is not null))
            {
                var page = 1;
                while (true)
                {
                    var usages = await _maxio.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = c!.ComponentId!.Value,
                        SinceDate = start,
                        UntilDate = end,
                        Page = page,
                        PerPage = PerPage,
                    }, cancellationToken: t);
                    foreach (var u in usages.Select(x => x.Usage))
                    {
                        if (u.CreatedAt is null || u.CreatedAt < start || u.CreatedAt >= end) continue;
                        var qty = u.Quantity is null ? null
                            : u.Quantity.TryGetInt(out var qi) ? qi.ToString(CultureInfo.InvariantCulture)
                            : u.Quantity.TryGetString(out var qs) ? qs : null;
                        if (decimal.TryParse(qty, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) response.TotalQuantity += d;
                        response.Usage.Add(new UsageEntryDto
                        {
                            ComponentId = c.ComponentId!.Value,
                            ComponentName = c.Name,
                            UsageId = u.Id ?? 0,
                            Quantity = qty,
                            Memo = u.Memo,
                            RecordedAt = u.CreatedAt,
                        });
                    }
                    if (usages.Count < PerPage) break;
                    if (++page > MaxPages) { response.Truncated = true; break; }
                }
            }
            return response;
        }, ct);
}
