using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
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
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// All Maxio calls of the billing endpoints. Maxio is the billing system of record; the only state
/// kept here is the claim table that stops duplicate writes.
/// </summary>
public class MaxioBillingService
{
    private const int PAGE_SIZE = 200;
    private const int MAX_PAGES = 50;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(100);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly BillingClaimStore _claims;
    private readonly IRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, BillingClaimStore claims,
        IRepository<CatalogBrand> brands, UserManager<ApplicationUser> users, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _claims = claims;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    // ------------------------------------------------------------------ call plumbing

    /// <summary>One total budget per request, linked to the caller's own cancellation.</summary>
    private async Task<T> Bounded<T>(CancellationToken ct, Func<CancellationToken, Task<T>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "Billing did not answer in time.");
        }
    }

    /// <summary>
    /// Runs one SDK call and translates SDK failures into BillingException. When the connection fails
    /// on a write the outcome is unknown, so <paramref name="settle"/> re-reads Maxio before answering.
    /// </summary>
    private async Task<T> Call<T>(Func<Task<T>> call, Func<Task<T?>>? settle = null) where T : class
    {
        try
        {
            return await call();
        }
        catch (Exception ex) when (ex is SdkConnectionException && settle != null)
        {
            _logger.LogError(ex, "Maxio write outcome unknown, re-reading");
            T? found = null;
            try { found = await settle(); }
            catch (Exception reread) when (reread is SdkException or BillingException)
            {
                _logger.LogError(reread, "Maxio re-read after unknown outcome failed");
            }
            if (found != null) return found;
            throw new BillingException(502, "The outcome of the billing change is unknown; check the subscription before retrying.", ex);
        }
        catch (Exception ex) when (ex is ResponseDeserializationException rde)
        {
            _logger.LogError(ex, "Maxio response unreadable (HTTP {Status})", (int)rde.StatusCode);
            throw new BillingException(502, "The billing system returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            throw Translate(ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio timeout");
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(502, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new BillingException(502, "The billing system is unavailable.", ex);
        }
    }

    private BillingException Translate(ApiException ex)
    {
        var status = (int)ex.StatusCode;
        var reason = ReasonOf(ex);
        _logger.LogWarning("Maxio answered HTTP {Status}: {Reason}", status, reason);
        return status switch
        {
            404 => new BillingException(404, reason ?? "Not found in the billing system.", ex),
            422 => new BillingException(422, reason ?? "The billing system rejected the request.", ex),
            400 or 409 => new BillingException(422, reason ?? "The billing system rejected the request.", ex),
            401 or 403 => new BillingException(502, "The billing system is unavailable.", ex),
            429 => new BillingException(503, "The billing system is busy; try again later.", ex),
            _ => new BillingException(502, "The billing system failed to process the request.", ex),
        };
    }

    private static string? Join(IEnumerable<string>? errors)
    {
        var list = errors?.ToList();
        return list is { Count: > 0 } ? string.Join("; ", list) : null;
    }

    private static string? ReasonOf(ApiException ex)
    {
        switch (ex)
        {
            case ApiException<RawError> raw:
                return Trim(raw.Error.ReadAsString());
            case ApiException<CreateSubscriptionError> e:
                return e.Error.TryGetErrorListResponse1(out var a) ? Join(a.Errors) : null;
            case ApiException<UpdateSubscriptionError> e:
                return e.Error.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null;
            case ApiException<PauseSubscriptionError> e:
                return e.Error.TryGetErrorListResponse1(out var c) ? Join(c.Errors) : null;
            case ApiException<ResumeSubscriptionError> e:
                return e.Error.TryGetErrorListResponse1(out var d) ? Join(d.Errors) : null;
            case ApiException<ReactivateSubscriptionError> e:
                return e.Error.TryGetErrorListResponse1(out var f) ? Join(f.Errors) : null;
            case ApiException<MigrateSubscriptionProductError> e:
                return e.Error.TryGetErrorListResponse1(out var g) ? Join(g.Errors) : null;
            case ApiException<CreateProductError> e:
                return e.Error.TryGetErrorListResponse1(out var h) ? Join(h.Errors) : null;
            case ApiException<CreateProductFamilyError> e:
                return e.Error.TryGetErrorListResponse1(out var i) ? Join(i.Errors) : null;
            case ApiException<CreateProductCurrencyPricesError> e:
                return e.Error.TryGetErrorArrayMapResponse1(out var j) ? MapReason(j.Errors) : null;
            case ApiException<UpdateProductCurrencyPricesError> e:
                return e.Error.TryGetErrorArrayMapResponse1(out var k) ? MapReason(k.Errors) : null;
            default:
                return null;
        }
    }

    private static string? MapReason(IReadOnlyDictionary<string, System.Text.Json.JsonElement>? errors) =>
        errors == null || errors.Count == 0 ? null : Trim(string.Join("; ", errors.Select(kv => kv.Key + ": " + kv.Value.ToString())));

    private static string? Trim(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        return s.Length > 300 ? s[..300] : s;
    }

    // ------------------------------------------------------------------ helpers

    private static bool Is(object? openEnum, string wire) =>
        openEnum != null && string.Equals(WireValue(openEnum), wire, StringComparison.Ordinal);

    private static string? WireValue(object? openEnum) => openEnum?.ToString();

    private static BillingException NotFound() => new(404, "Subscription not found.");

    /// <summary>Reads the subscription and requires that it belongs to the caller.</summary>
    private async Task<MaxioAdvancedBilling.Models.Subscription> RequireOwned(string user, int subscriptionId, CancellationToken ct)
    {
        MaxioAdvancedBilling.Models.Subscription? sub;
        try
        {
            sub = (await Call(() => _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct))).Subscription;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw NotFound();
        }
        if (sub == null || !string.Equals(sub.Customer?.Reference, user, StringComparison.Ordinal))
            throw NotFound(); // do not disclose that someone else's subscription exists
        return sub;
    }

    private async Task<MaxioAdvancedBilling.Models.Subscription> ReadSubscriptionById(int id, CancellationToken ct)
    {
        var sub = (await Call(() => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct))).Subscription;
        return sub ?? throw new BillingException(502, "The billing system returned no subscription.");
    }

    private static SubscriptionDto ToDto(MaxioAdvancedBilling.Models.Subscription s, bool? paid = null) => new()
    {
        SubscriptionId = s.Id ?? 0,
        State = WireValue(s.State),
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        Paid = paid,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
    };

    private static PlanDto ToPlan(Product p) => new()
    {
        PlanId = p.Id ?? 0,
        Handle = p.Handle ?? string.Empty,
        Name = p.Name ?? string.Empty,
        Brand = p.ProductFamily?.Name,
        MonthlyPrice = (p.PriceInCents ?? 0) / 100m,
        Interval = p.Interval,
        IntervalUnit = WireValue(p.IntervalUnit),
    };

    private static bool IsLive(string? state) => state is not ("canceled" or "expired" or "failed_to_create");

    // ------------------------------------------------------------------ plans

    /// <summary>
    /// The one list of plans the app offers: unarchived products that do not need a card.
    /// </summary>
    private async Task<(List<Product> Plans, bool Truncated)> LoadPlans(CancellationToken ct)
    {
        var plans = new List<Product>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MAX_PAGES) { truncated = true; break; }
            var batch = await Call(() => _client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PAGE_SIZE }, cancellationToken: ct));
            foreach (var pr in batch)
                if (pr.Product != null && pr.Product.ArchivedAt == null && !string.IsNullOrWhiteSpace(pr.Product.Handle) && pr.Product.RequireCreditCard != true)
                    plans.Add(pr.Product);
            if (batch.Count < PAGE_SIZE) break;
        }
        return (plans, truncated);
    }

    /// <summary>Fails closed: a handle is only accepted when it is in the full offered list.</summary>
    private async Task<Product> EnsureSubscribable(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "planHandle is required.");
        var (plans, truncated) = await LoadPlans(ct);
        var match = plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match != null) return match;
        if (truncated)
            throw new BillingException(502, "The plan catalog is too large to verify the plan.");
        throw new BillingException(404, $"Plan '{handle}' is not available.");
    }

    public Task<ListPlansResponse> ListPlans(CancellationToken ct) => Bounded(ct, async t =>
    {
        var (plans, truncated) = await LoadPlans(t);
        return new ListPlansResponse { Plans = plans.Select(ToPlan).ToList(), Truncated = truncated };
    });

    // ------------------------------------------------------------------ subscribe

    public Task<SubscriptionDto> Subscribe(string user, string? planHandle, CancellationToken ct) => Bounded(ct, async t =>
    {
        var plan = await EnsureSubscribable(planHandle, t);
        var site = (await Call(() => _client.Sites.ReadSite(cancellationToken: t))).Site;
        // Without card details: no payment profile, collection by invoice/remittance.
        var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var customerId = await ResolveCustomer(user, t);

        var key = $"subscribe:{user}:{plan.Handle}".ToLowerInvariant();
        var reference = Guid.NewGuid().ToString("N");
        if (!await _claims.TryClaimAsync(key, $"{BillingClaimStore.PENDING}:{reference}", t))
        {
            // A claim is held. If it names a live subscription, or one in flight, refuse.
            var held = await _claims.GetAsync(key, t);
            if (held != null && int.TryParse(held, out var existingId))
            {
                var existing = await ReadSubscriptionById(existingId, t);
                if (IsLive(WireValue(existing.State)))
                    throw new BillingException(409, $"You already have subscription {existingId} to this plan.");
                // The earlier subscription ended: release and claim again.
                await _claims.ReleaseAsync(key, t);
                if (!await _claims.TryClaimAsync(key, $"{BillingClaimStore.PENDING}:{reference}", t))
                    throw new BillingException(409, "A subscription to this plan is already being created.");
            }
            else
            {
                throw new BillingException(409, "A subscription to this plan is already being created.");
            }
        }

        MaxioAdvancedBilling.Models.Subscription created;
        try
        {
            created = (await Call(
                () => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                            Reference = reference,
                        }
                    }
                }, cancellationToken: t),
                settle: async () => await FindByReference(reference, t))).Subscription
                ?? throw new BillingException(502, "The billing system returned no subscription.");
        }
        catch (BillingException)
        {
            // The claim stays when the outcome is unknown (the reference settles it later); otherwise release it.
            var settled = await FindByReferenceQuiet(reference, t);
            if (settled == null) await _claims.ReleaseAsync(key, t);
            else await _claims.CompleteAsync(key, (settled.Id ?? 0).ToString(CultureInfo.InvariantCulture), t);
            throw;
        }

        await _claims.CompleteAsync(key, (created.Id ?? 0).ToString(CultureInfo.InvariantCulture), t);
        _logger.LogInformation("Subscription {Id} created for {User} on {Plan}", created.Id, user, plan.Handle);
        return ToDto(created);
    });

    private async Task<SubscriptionResponse?> FindByReference(string reference, CancellationToken ct)
    {
        try
        {
            return await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
        }
        catch (ApiException<FindSubscriptionError>)
        {
            return null; // 404: nothing landed
        }
    }

    private async Task<MaxioAdvancedBilling.Models.Subscription?> FindByReferenceQuiet(string reference, CancellationToken ct)
    {
        try { return (await FindByReference(reference, ct))?.Subscription; }
        catch (Exception ex) when (ex is SdkException) { return null; }
    }

    private async Task<int> ResolveCustomer(string user, CancellationToken ct)
    {
        var found = await FindCustomer(user, ct);
        if (found != null) return found.Value;

        var key = "customer:" + user.ToLowerInvariant();
        if (!await _claims.TryClaimAsync(key, BillingClaimStore.PENDING, ct))
        {
            // Another caller is creating this customer: wait briefly for it to appear.
            for (var i = 0; i < 10; i++)
            {
                await Task.Delay(500, ct);
                found = await FindCustomer(user, ct);
                if (found != null) return found.Value;
            }
            throw new BillingException(409, "Your billing profile is being created; try again shortly.");
        }

        var identity = await _users.FindByNameAsync(user);
        var email = identity?.Email;
        if (string.IsNullOrWhiteSpace(email))
            email = user.Contains('@') ? user : user + "@eshop.invalid";
        var local = user.Contains('@') ? user[..user.IndexOf('@')] : user;
        try
        {
            var created = await Call(
                () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                            LastName = "Shopper",
                            Email = email,
                            Reference = user,
                        }
                    }
                }, cancellationToken: ct),
                settle: async () =>
                {
                    var id = await FindCustomerNoCatch(user, ct);
                    return id == null ? null : new CustomerResponse { Customer = new Customer { Id = id } };
                });
            var id = created.Customer?.Id ?? throw new BillingException(502, "The billing system returned no customer.");
            await _claims.CompleteAsync(key, id.ToString(CultureInfo.InvariantCulture), ct);
            return id;
        }
        catch (BillingException)
        {
            await _claims.ReleaseAsync(key, ct); // refused or unknown: the next caller re-reads by reference
            throw;
        }
    }

    private sealed record Box(int? Value);

    private async Task<int?> FindCustomer(string reference, CancellationToken ct) =>
        (await Call(async () => new Box(await FindCustomerNoCatch(reference, ct)))).Value;

    private async Task<int?> FindCustomerNoCatch(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return r.Customer?.Id;
        }
        catch (ApiException ex) when (ex is not ResponseDeserializationException && (int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ read subscription / paid

    public Task<SubscriptionDto> GetSubscription(string user, int subscriptionId, CancellationToken ct) => Bounded(ct, async t =>
    {
        var sub = await RequireOwned(user, subscriptionId, t);
        return ToDto(sub, await ComputePaid(sub, t));
    });

    /// <summary>
    /// Paid = the shopper owes nothing: no balance, not past due/unpaid, and no open invoice with an amount due.
    /// </summary>
    private async Task<bool> ComputePaid(MaxioAdvancedBilling.Models.Subscription sub, CancellationToken ct)
    {
        var state = WireValue(sub.State);
        if (state is "past_due" or "unpaid") return false;
        if ((sub.BalanceInCents ?? 0) > 0) return false;

        for (var page = 1; ; page++)
        {
            if (page > MAX_PAGES)
                throw new BillingException(502, "Could not determine payment status.");
            var resp = await Call(() => _client.Invoices.ListInvoices(
                new ListInvoicesRequest { SubscriptionId = sub.Id, Page = page, PerPage = PAGE_SIZE }, cancellationToken: ct));
            var invoices = resp.Invoices ?? new List<Invoice>();
            foreach (var inv in invoices)
            {
                var st = WireValue(inv.Status);
                if (st is "open" or "pending" or "processing" &&
                    decimal.TryParse(inv.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return false;
            }
            if (invoices.Count < PAGE_SIZE) return true;
        }
    }

    // ------------------------------------------------------------------ lifecycle

    public Task<SubscriptionDto> Pause(string user, int id, CancellationToken ct) => Bounded(ct, async t =>
    {
        var sub = await RequireOwned(user, id, t);
        var state = WireValue(sub.State);
        if (state == "on_hold") throw new BillingException(409, "The subscription is already paused.");
        if (state is not ("active" or "trialing"))
            throw new BillingException(409, $"A subscription in state '{state}' cannot be paused.");
        var r = await Call(() => _client.SubscriptionStatus.PauseSubscription(
                new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            settle: () => Settled(id, s => WireValue(s.State) == "on_hold", t));
        return ToDto(r.Subscription ?? await ReadSubscriptionById(id, t));
    });

    public Task<SubscriptionDto> Resume(string user, int id, CancellationToken ct) => Bounded(ct, async t =>
    {
        var sub = await RequireOwned(user, id, t);
        if (WireValue(sub.State) != "on_hold")
            throw new BillingException(409, "Only a paused subscription can be resumed.");
        var r = await Call(() => _client.SubscriptionStatus.ResumeSubscription(
                new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            settle: () => Settled(id, s => WireValue(s.State) != "on_hold", t));
        return ToDto(r.Subscription ?? await ReadSubscriptionById(id, t));
    });

    public Task<SubscriptionDto> Cancel(string user, int id, CancellationToken ct) => Bounded(ct, async t =>
    {
        var sub = await RequireOwned(user, id, t);
        if (WireValue(sub.State) == "canceled")
            throw new BillingException(409, "The subscription is already cancelled.");
        var r = await Call(() => _client.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest
                {
                    SubscriptionId = id,
                    Body = new CancellationRequest { Subscription = new CancellationOptions() },
                }, cancellationToken: t),
            settle: () => Settled(id, s => WireValue(s.State) == "canceled", t));
        return ToDto(r.Subscription ?? await ReadSubscriptionById(id, t));
    });

    public Task<SubscriptionDto> Restart(string user, int id, CancellationToken ct) => Bounded(ct, async t =>
    {
        var sub = await RequireOwned(user, id, t);
        if (WireValue(sub.State) != "canceled")
            throw new BillingException(409, "Only a cancelled subscription can be restarted.");
        var r = await Call(() => _client.SubscriptionStatus.ReactivateSubscription(
                new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: t),
            settle: () => Settled(id, s => WireValue(s.State) != "canceled", t));
        return ToDto(r.Subscription ?? await ReadSubscriptionById(id, t));
    });

    /// <summary>Re-reads the subscription after an unknown outcome; returns it only when it shows the intended change.</summary>
    private async Task<SubscriptionResponse?> Settled(int id, Func<MaxioAdvancedBilling.Models.Subscription, bool> intended, CancellationToken ct)
    {
        var r = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
        return r.Subscription != null && intended(r.Subscription) ? r : null;
    }

    // ------------------------------------------------------------------ switch plan

    public Task<SubscriptionDto> Switch(string user, int id, string? planHandle, CancellationToken ct) => Bounded(ct, async t =>
    {
        var sub = await RequireOwned(user, id, t);
        var plan = await EnsureSubscribable(planHandle, t);
        if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(409, "The subscription is already on this plan.");

        var state = WireValue(sub.State);
        SubscriptionResponse r;
        if (state is "active" or "trialing")
        {
            r = await Call(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle },
                        },
                    }, cancellationToken: t),
                settle: () => Settled(id, s => string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase), t));
        }
        else
        {
            // Cancelled, paused, past due...: change the product at once (never a delayed change).
            r = await Call(() => _client.Subscriptions.UpdateSubscription(
                    new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest
                        {
                            Subscription = new UpdateSubscription { ProductHandle = plan.Handle },
                        },
                    }, cancellationToken: t),
                settle: () => Settled(id, s => string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase), t));
        }

        var result = r.Subscription ?? await ReadSubscriptionById(id, t);
        if (!string.Equals(result.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
        {
            // A change that is only scheduled leaves the shopper on the old plan: do not claim success.
            result = await ReadSubscriptionById(id, t);
            if (!string.Equals(result.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
                throw new BillingException(502, "The billing system did not switch the plan.");
        }
        return ToDto(result);
    });

    // ------------------------------------------------------------------ usage

    public Task<UsageDayResponse> UsageForDay(string user, int id, DateOnly day, CancellationToken ct) => Bounded(ct, async t =>
    {
        await RequireOwned(user, id, t);
        var comps = await Call(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t));

        var result = new UsageDayResponse { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);

        foreach (var wrapper in comps)
        {
            var comp = wrapper.Component;
            if (comp?.ComponentId == null || !Is(comp.Kind, "metered_component")) continue;
            var dto = new UsageComponentDto
            {
                ComponentId = comp.ComponentId, Name = comp.Name, Handle = comp.ComponentHandle, UnitName = comp.UnitName,
            };
            for (var page = 1; ; page++)
            {
                if (page > MAX_PAGES) { dto.Truncated = true; break; }
                var usages = await Call(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = comp.ComponentId.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PAGE_SIZE,
                }, cancellationToken: t));
                foreach (var u in usages)
                {
                    var usage = u.Usage;
                    if (usage == null) continue;
                    // The upper bound is inclusive and the site time zone is not known: keep only the picked day.
                    if (usage.CreatedAt is { } created && DateOnly.FromDateTime(created.DateTime) != day) continue;
                    dto.Quantity += QuantityOf(usage.Quantity);
                    dto.Records++;
                }
                if (usages.Count < PAGE_SIZE) break;
            }
            result.Truncated |= dto.Truncated;
            result.Components.Add(dto);
        }
        return result;
    });

    private static decimal QuantityOf(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ------------------------------------------------------------------ staff: plans

    public Task<PlanDto> CreatePlan(string? name, decimal price, string? brand, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (Slug(name).Length == 0) throw new BillingException(400, "name must contain letters or digits.");
        if (price < 0) throw new BillingException(400, "monthlyPrice must not be negative.");
        if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "brand is required.");

        var catalogBrands = await _brands.ListAsync(t);
        var catalogBrand = catalogBrands.FirstOrDefault(b => string.Equals(b.Brand, brand.Trim(), StringComparison.OrdinalIgnoreCase));
        if (catalogBrand == null)
            throw new BillingException(422, $"Brand '{brand}' is not in the catalog. Valid brands: {string.Join(", ", catalogBrands.Select(b => b.Brand))}.");

        var familyId = await EnsureFamily(catalogBrand, t);

        var planKey = $"plan:{catalogBrand.Id}:{name.Trim().ToLowerInvariant()}";
        if (!await _claims.TryClaimAsync(planKey, BillingClaimStore.PENDING, t))
            throw new BillingException(409, $"A plan named '{name}' already exists for brand '{catalogBrand.Brand}'.");

        try
        {
            var created = await Call(
                () => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Description = name.Trim(),
                            Handle = $"eshop-{catalogBrand.Id}-{Slug(name)}",
                            PriceInCents = (long)Math.Round(price * 100m, MidpointRounding.AwayFromZero),
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false,
                        }
                    }
                }, cancellationToken: t),
                settle: async () => await FindProductByName(name.Trim(), familyId, t));
            var product = created.Product ?? throw new BillingException(502, "The billing system returned no plan.");
            await _claims.CompleteAsync(planKey, (product.Id ?? 0).ToString(CultureInfo.InvariantCulture), t);
            return ToPlan(product);
        }
        catch (BillingException)
        {
            await _claims.ReleaseAsync(planKey, t);
            throw;
        }
    });

    private static string Slug(string name)
    {
        var chars = name.Trim().ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray();
        return System.Text.RegularExpressions.Regex.Replace(new string(chars), "-+", "-").Trim('-');
    }

    private async Task<ProductResponse?> FindProductByName(string name, int familyId, CancellationToken ct)
    {
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var batch = await _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PAGE_SIZE }, cancellationToken: ct);
            var hit = batch.FirstOrDefault(p => p.Product?.ProductFamily?.Id == familyId &&
                                                string.Equals(p.Product.Name, name, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return hit;
            if (batch.Count < PAGE_SIZE) break;
        }
        return null;
    }

    /// <summary>A brand is realised as a Maxio product family of the same name.</summary>
    private async Task<int> EnsureFamily(CatalogBrand brand, CancellationToken ct)
    {
        var existing = await FindFamily(brand.Brand, ct);
        if (existing != null) return existing.Value;

        var key = "family:" + brand.Id;
        if (!await _claims.TryClaimAsync(key, BillingClaimStore.PENDING, ct))
        {
            for (var i = 0; i < 10; i++)
            {
                await Task.Delay(500, ct);
                existing = await FindFamily(brand.Brand, ct);
                if (existing != null) return existing.Value;
            }
            throw new BillingException(409, "The brand is being set up in billing; try again shortly.");
        }
        try
        {
            var created = await Call(
                () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand } },
                }, cancellationToken: ct),
                settle: async () =>
                {
                    var id = await FindFamilyNoCatch(brand.Brand, ct);
                    return id == null ? null : new ProductFamilyResponse { ProductFamily = new ProductFamily { Id = id } };
                });
            return created.ProductFamily?.Id ?? throw new BillingException(502, "The billing system returned no product family.");
        }
        finally
        {
            // Later calls find the family by name, so the claim is released either way.
            await _claims.ReleaseAsync(key, ct);
        }
    }

    private Task<int?> FindFamily(string name, CancellationToken ct) => FindFamilyCall(name, ct);

    private async Task<int?> FindFamilyCall(string name, CancellationToken ct)
    {
        var list = await Call(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
        return list.FirstOrDefault(f => string.Equals(f.ProductFamily?.Name, name, StringComparison.OrdinalIgnoreCase))?.ProductFamily?.Id;
    }

    private async Task<int?> FindFamilyNoCatch(string name, CancellationToken ct)
    {
        var list = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct);
        return list.FirstOrDefault(f => string.Equals(f.ProductFamily?.Name, name, StringComparison.OrdinalIgnoreCase))?.ProductFamily?.Id;
    }

    public Task<(int PlanId, string Currency, double Price)> SetCurrencyPrice(int planId, string? currency, decimal price, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "currency is required.");
        if (price < 0) throw new BillingException(400, "price must not be negative.");
        var code = currency.Trim().ToUpperInvariant();

        var (plans, truncated) = await LoadPlans(t);
        var plan = plans.FirstOrDefault(p => p.Id == planId);
        if (plan == null)
            throw truncated
                ? new BillingException(502, "The plan catalog is too large to verify the plan.")
                : new BillingException(404, $"Plan {planId} does not exist.");
        if (plan.DefaultProductPricePointId == null)
            throw new BillingException(422, "The plan has no default price point to price.");

        var site = (await Call(() => _client.Sites.ReadSite(cancellationToken: t))).Site;
        var allowed = site?.NonPrimaryCurrencies ?? new List<string>();
        // When the site lists its extra currencies, refuse others here; when it lists none, Maxio decides (its 422 is relayed).
        if (allowed.Count > 0 && !allowed.Contains(code, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(422, $"Currency '{code}' is not enabled for this site. Enabled: {string.Join(", ", allowed)}.");

        var pricePointId = plan.DefaultProductPricePointId.Value;
        var pp = (await Call(() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true,
        }, cancellationToken: t))).PricePoint;
        if (pp == null) throw new BillingException(502, "The billing system returned no price point.");
        if (pp.TrialPriceInCents != null || pp.InitialChargeInCents != null)
            throw new BillingException(422, "Plans with trial or initial prices cannot be priced in another currency here.");

        var existing = pp.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
        var claimKey = $"currency:{pricePointId}:{code}";
        if (!await _claims.TryClaimAsync(claimKey, BillingClaimStore.PENDING, t))
            throw new BillingException(409, "A price change for this currency is already in progress.");
        try
        {
            if (existing?.Id != null)
            {
                await Call(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<UpdateCurrencyPrice> { new() { Id = existing.Id.Value, Price = (double)price } },
                    },
                }, cancellationToken: t));
            }
            else
            {
                var whole = (int)Math.Round(price, MidpointRounding.AwayFromZero);
                await Call(() => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<CreateProductCurrencyPrice>
                        {
                            new() { Currency = code, Price = whole, Role = CurrencyPriceRole.Baseline },
                        },
                    },
                }, cancellationToken: t));
                if (whole != price)
                {
                    var created = (await Call(() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                    {
                        ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true,
                    }, cancellationToken: t))).PricePoint?.CurrencyPrices?
                        .FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
                    if (created?.Id != null)
                        await Call(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = new List<UpdateCurrencyPrice> { new() { Id = created.Id.Value, Price = (double)price } },
                            },
                        }, cancellationToken: t));
                }
            }

            // Settle from what Maxio holds.
            var stored = (await Call(() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true,
            }, cancellationToken: t))).PricePoint?.CurrencyPrices?
                .FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
            if (stored?.Price == null)
                throw new BillingException(502, "The currency price could not be confirmed in the billing system.");
            if (Math.Abs(stored.Price.Value - (double)price) > 0.0001)
                throw new BillingException(502, $"The billing system stored {stored.Price} for {code} instead of {price}.");
            return (planId, code, stored.Price.Value);
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey, t);
        }
    });

    // ------------------------------------------------------------------ staff: next billing date

    public Task<SubscriptionDto> SetNextBillingDate(int id, string? date, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required in the form YYYY-MM-DD.");
        if (day <= DateOnly.FromDateTime(DateTime.UtcNow))
            throw new BillingException(422, "The next billing date must be in the future.");

        MaxioAdvancedBilling.Models.Subscription sub;
        try { sub = await ReadSubscriptionById(id, t); }
        catch (BillingException ex) when (ex.StatusCode == 404) { throw NotFound(); }

        // Only a subscription that renews is billed on a date.
        var state = WireValue(sub.State);
        if (state is not ("active" or "trialing"))
            throw new BillingException(409, $"A subscription in state '{state}' is not billed on a date.");
        if (sub.CancelAtEndOfPeriod == true || sub.ScheduledCancellationAt != null || sub.DelayedCancelAt != null)
            throw new BillingException(409, "The subscription is set to cancel, so it will not be billed on that date.");
        if (sub.ExpiresAt != null && sub.ExpiresAt <= new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero))
            throw new BillingException(409, "The subscription expires before that date.");
        if (!string.IsNullOrEmpty(sub.SnapDay))
            throw new BillingException(422, "Calendar-billed subscriptions cannot be given a custom billing date.");

        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        var r = await Call(() => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
        }, cancellationToken: t),
            settle: () => Settled(id, s => s.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.UtcDateTime) == day, t));

        var after = r.Subscription ?? await ReadSubscriptionById(id, t);
        // The answer does not echo next_billing_at; the period end is where the new date shows.
        if (after.CurrentPeriodEndsAt is not { } ends || DateOnly.FromDateTime(ends.UtcDateTime) != day)
        {
            after = await ReadSubscriptionById(id, t);
            if (after.CurrentPeriodEndsAt is not { } ends2 || DateOnly.FromDateTime(ends2.UtcDateTime) != day)
                throw new BillingException(502, "The billing system did not apply the next billing date.");
        }
        return ToDto(after);
    });
}
