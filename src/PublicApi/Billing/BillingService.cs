using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Mail;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio (the billing system of record).
/// Mapping: plan = Maxio product (monthly); brand = Maxio product family "eshop-brand-{CatalogBrand.Id}";
/// shopper = Maxio customer whose reference is the JWT user name.
/// </summary>
public partial class BillingService
{
    private const string FamilyPrefix = "eshop-brand-";
    private const int PerPage = 200;
    private const int MaxPlanPages = 25;
    private const int MaxUsagePages = 50;
    private const int MaxInvoicePages = 25;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(45);

    // Reads and idempotent PUT/DELETE: at most one SDK resend. POST writes: never resent by the SDK.
    private static readonly RequestOptions ReadOpts = new() { MaxRetries = 1 };
    private static readonly RequestOptions WriteOpts = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly BillingClaimStore _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, BillingClaimStore claims,
        IReadRepository<CatalogBrand> brands, ILogger<BillingService> logger)
    {
        _client = client;
        _claims = claims;
        _brands = brands;
        _logger = logger;
    }

    // ───────────────────────── error boundary ─────────────────────────

    private static string Describe(object? body)
    {
        try { return body == null ? "" : JsonSerializer.Serialize(body); } catch { return ""; }
    }

    private static string? ErrList(ErrorListResponse1? b) => b == null ? null : string.Join("; ", b.Errors);

    private static BillingException FromStatus(HttpStatusCode status, string detail)
    {
        var code = (int)status;
        var reason = string.IsNullOrWhiteSpace(detail)
            ? $"Maxio refused the request (HTTP {code})."
            : $"Maxio refused the request (HTTP {code}): {detail}";
        return code switch
        {
            401 or 403 => new BillingException(502, "The billing system is unavailable."),
            429 => new BillingException(503, "The billing system is busy, try again shortly."),
            404 => new BillingException(404, "Not found in the billing system."),
            >= 400 and < 500 => new BillingException(code == 409 ? 409 : 422, reason),
            _ => new BillingException(502, "The billing system failed to process the request."),
        };
    }

    /// <summary>Runs a Maxio call (typed error accessor supplied) and converts every SDK failure to a BillingException.</summary>
    private async Task<T> Call<T, TErr>(Func<Task<T>> call, Func<TErr, string?> describe) where TErr : ApiError
    {
        try { return await call(); }
        catch (ApiException<TErr> ex) { throw Log(FromStatus(ex.StatusCode, describe(ex.Error) ?? ""), ex); }
        catch (ApiException<RawError> ex) { throw Log(FromStatus(ex.StatusCode, ""), ex); }
        catch (ResponseDeserializationException ex) { throw Log(new BillingException(502, "The billing system returned a response that could not be processed."), ex); }
        catch (ApiException ex) { throw Log(FromStatus(ex.StatusCode, ""), ex); }
        catch (SdkTimeoutException ex) { throw Log(new BillingException(504, "The billing system did not answer in time."), ex); }
        catch (SdkConnectionException ex) { throw Log(new BillingException(503, "The billing system is unreachable."), ex); }
        catch (AuthSchemeException ex) { throw Log(new BillingException(502, "The billing system is unavailable."), ex); }
    }

    /// <summary>Case-B operations (raw errors only).</summary>
    private Task<T> Call<T>(Func<Task<T>> call) => Call<T, ApiError>(call, _ => null);

    private BillingException Log(BillingException be, Exception inner)
    {
        if (be.Status >= 500) _logger.LogError(inner, "Maxio call failed: {Type}", inner.GetType().Name);
        else _logger.LogWarning("Maxio call refused ({Status}): {Type}", be.Status, inner.GetType().Name);
        return new BillingException(be.Status, be.Message, inner);
    }

    private static CancellationTokenSource Budget(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        return cts;
    }

    private static bool Is(SubscriptionState? s, params SubscriptionState[] states) => s != null && states.Any(x => x == s);

    // ───────────────────────── identity & ownership ─────────────────────────

    private static string RequireUser(string? user)
    {
        if (string.IsNullOrWhiteSpace(user)) throw new BillingException(401, "Sign in to use subscriptions.");
        return user.Trim();
    }

    private async Task<Subscription> ReadRawAsync(int subscriptionId, RequestOptions? opts, CancellationToken ct)
    {
        try
        {
            var r = await Call(() => _client.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId }, opts ?? ReadOpts, ct));
            return r.Subscription ?? throw BillingException.NotFound("Subscription not found.");
        }
        catch (BillingException e) when (e.Status == 404)
        {
            throw BillingException.NotFound("Subscription not found.");
        }
    }

    /// <summary>Ownership gate: the subscription must belong to the caller's Maxio customer (reference = JWT name).</summary>
    private async Task<Subscription> OwnedAsync(string user, int subscriptionId, CancellationToken ct)
    {
        var sub = await ReadRawAsync(subscriptionId, null, ct);
        var reference = sub.Customer?.Reference;
        if (reference == null || !string.Equals(reference, user, StringComparison.OrdinalIgnoreCase))
            throw BillingException.NotFound("Subscription not found.");
        return sub;
    }

    // ───────────────────────── plan catalogue ─────────────────────────

    private record PlanEntry(Product Product, CatalogBrand Brand);
    private record SiteCache(bool RelationshipInvoicing, string? Currency, IReadOnlyList<string> NonPrimary);

    private SiteCache? _site;

    private async Task<SiteCache> SiteAsync(CancellationToken ct)
    {
        if (_site != null) return _site;
        var r = await Call(() => _client.Sites.ReadSite(ReadOpts, ct));
        var s = r.Site;
        _site = new SiteCache(s.RelationshipInvoicingEnabled == true, s.Currency, s.NonPrimaryCurrencies ?? Array.Empty<string>());
        return _site;
    }

    /// <summary>The plans this app offers: non-archived monthly products in a family of an existing catalog brand.</summary>
    private async Task<(List<PlanEntry> Plans, bool Truncated)> CatalogueAsync(CancellationToken ct)
    {
        var brands = await _brands.ListAsync(ct);
        var families = await Call(() => _client.ProductFamilies.ListProductFamilies(
            new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), ReadOpts, ct));
        var plans = new List<PlanEntry>();
        var truncated = false;
        foreach (var fr in families)
        {
            var fam = fr.ProductFamily;
            if (fam?.Handle == null || fam.Id == null || !fam.Handle.StartsWith(FamilyPrefix, StringComparison.Ordinal)) continue;
            if (!int.TryParse(fam.Handle.AsSpan(FamilyPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var brandId)) continue;
            var brand = brands.FirstOrDefault(b => b.Id == brandId);
            if (brand == null) continue;
            var familyId = fam.Id.Value.ToString(CultureInfo.InvariantCulture);

            for (var page = 1; ; page++)
            {
                var pageNo = page;
                var list = await Call<IReadOnlyList<ProductResponse>, ListProductsForProductFamilyError>(
                    () => _client.ProductFamilies.ListProductsForProductFamily(
                        new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                        { ProductFamilyId = familyId, Page = pageNo, PerPage = PerPage }, ReadOpts, ct),
                    e => null);
                foreach (var pr in list)
                {
                    var p = pr.Product;
                    if (p.ArchivedAt != null || p.Handle == null) continue;
                    if (p.Interval != 1 || p.IntervalUnit != IntervalUnit.Month) continue;
                    plans.Add(new PlanEntry(p, brand));
                }
                if (list.Count < PerPage) break;
                if (page >= MaxPlanPages) { truncated = true; break; }
            }
        }
        return (plans, truncated);
    }

    private static PlanDto ToDto(PlanEntry e, string? currency) => new()
    {
        Id = e.Product.Id ?? 0,
        Handle = e.Product.Handle ?? "",
        Name = e.Product.Name ?? "",
        Description = e.Product.Description,
        Brand = e.Brand.Brand,
        MonthlyPrice = (e.Product.PriceInCents ?? 0) / 100m,
        Currency = currency,
    };

    /// <summary>F1: the plans a shopper can subscribe to.</summary>
    public async Task<PlanListResponse> ListPlansAsync(CancellationToken ct)
    {
        using var cts = Budget(ct);
        var (plans, truncated) = await CatalogueAsync(cts.Token);
        var site = await SiteAsync(cts.Token);
        return new PlanListResponse { Plans = plans.Select(p => ToDto(p, site.Currency)).ToList(), Truncated = truncated };
    }

    private async Task<PlanEntry> OfferedPlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw BillingException.Invalid("A plan handle is required.");
        var (plans, _) = await CatalogueAsync(ct);
        return plans.FirstOrDefault(p => string.Equals(p.Product.Handle, handle.Trim(), StringComparison.Ordinal))
            ?? throw BillingException.Invalid($"'{handle}' is not a plan that can be subscribed to.");
    }

    // ───────────────────────── customers ─────────────────────────

    private async Task<int?> FindCustomerAsync(string user, CancellationToken ct)
    {
        try
        {
            var r = await Call(() => _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = user }, ReadOpts, ct));
            return r.Customer.Id;
        }
        catch (BillingException be) when (be.Status == 404) { return null; }
    }

    private async Task<int> ResolveCustomerAsync(string user, CancellationToken ct)
    {
        var found = await FindCustomerAsync(user, ct);
        if (found != null) return found.Value;

        if (!MailAddress.TryCreate(user, out var mail) || mail.Address != user)
            throw BillingException.Invalid("Your account name is not a valid email address, so a billing customer cannot be created.");

        var key = $"customer:{user.ToLowerInvariant()}";
        if (!await _claims.TryClaimAsync(key, ct))
        {
            // Somebody created (or is creating) it, or an old attempt left a claim behind.
            found = await FindCustomerAsync(user, ct);
            if (found != null) return found.Value;
            var existing = await _claims.GetAsync(key, ct);
            if (existing != null && DateTime.UtcNow - existing.CreatedUtc > TimeSpan.FromMinutes(5))
            {
                await _claims.ReleaseAsync(key);
                if (!await _claims.TryClaimAsync(key, ct)) throw BillingException.Conflict("Customer setup is in progress, retry shortly.");
            }
            else throw BillingException.Conflict("Customer setup is in progress, retry shortly.");
        }

        try
        {
            var created = await Call<CustomerResponse, CreateCustomerError>(
                () => _client.Customers.CreateCustomer(new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = mail.User,
                            LastName = "Shopper",
                            Email = user,
                            Reference = user,
                        },
                    },
                }, WriteOpts, ct),
                e => e.TryGetCustomerErrorResponse1(out var b) ? Describe(b) : null);
            var id = created.Customer.Id ?? throw new BillingException(502, "The billing system returned no customer id.");
            await _claims.CompleteAsync(key, id.ToString(CultureInfo.InvariantCulture), ct);
            return id;
        }
        catch (BillingException be) when (be.InnerException is SdkConnectionException)
        {
            // Unknown outcome: re-read by reference before deciding.
            try { found = await FindCustomerAsync(user, ct); }
            catch (BillingException) { throw new BillingException(504, "Customer setup outcome is unknown; retry shortly.", be); }
            if (found != null)
            {
                await _claims.CompleteAsync(key, found.Value.ToString(CultureInfo.InvariantCulture), ct);
                return found.Value;
            }
            await _claims.ReleaseAsync(key);
            throw;
        }
        catch (BillingException)
        {
            await _claims.ReleaseAsync(key);
            throw;
        }
    }

    // ───────────────────────── subscriptions ─────────────────────────

    private static string SubRef(string user, string handle) => $"eshop-sub:{user.ToLowerInvariant()}:{handle}";

    private static SubscriptionDto Summary(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        State = s.State?.Value,
        BalanceDue = (s.BalanceInCents ?? 0) / 100m,
        Currency = s.Currency,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };

    /// <summary>F2: subscribe without card details.</summary>
    public async Task<SubscriptionDto> SubscribeAsync(string? userName, string? planHandle, CancellationToken ct)
    {
        var user = RequireUser(userName);
        using var cts = Budget(ct);
        var token = cts.Token;
        var plan = await OfferedPlanAsync(planHandle, token);
        var handle = plan.Product.Handle!;
        var reference = SubRef(user, handle);
        var customerId = await ResolveCustomerAsync(user, token);
        var site = await SiteAsync(token);

        var key = $"sub:{user.ToLowerInvariant()}:{handle}";
        if (!await _claims.TryClaimAsync(key, token))
            throw BillingException.Conflict("You already have a subscription to this plan (or one is being created). Restart or switch it instead.");

        try
        {
            var response = await Call<SubscriptionResponse, CreateSubscriptionError>(
                () => _client.Subscriptions.CreateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = site.RelationshipInvoicing ? CollectionMethod.Remittance : CollectionMethod.Invoice,
                            Reference = reference,
                        },
                    },
                }, WriteOpts, token),
                e => e.TryGetErrorListResponse1(out var b) ? ErrList(b) : null);
            var sub = response.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
            await _claims.CompleteAsync(key, sub.Id?.ToString(CultureInfo.InvariantCulture), token);
            _logger.LogInformation("Subscribed {User} to {Plan}: subscription {Id}", user, handle, sub.Id);
            return Summary(sub);
        }
        catch (BillingException be) when (be.InnerException is SdkConnectionException)
        {
            // Unknown outcome: look the subscription up by the reference we sent.
            Subscription? found;
            try { found = await FindByReferenceAsync(reference, token); }
            catch (BillingException) { throw new BillingException(504, "The outcome of the subscription request is unknown; check your subscriptions before retrying.", be); }
            if (found != null)
            {
                await _claims.CompleteAsync(key, found.Id?.ToString(CultureInfo.InvariantCulture), token);
                return Summary(found);
            }
            await _claims.ReleaseAsync(key);
            throw;
        }
        catch (BillingException)
        {
            await _claims.ReleaseAsync(key);
            throw;
        }
    }

    private async Task<Subscription?> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await Call<SubscriptionResponse, FindSubscriptionError>(
                () => _client.Subscriptions.FindSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest { Reference = reference }, ReadOpts, ct),
                e => null);
            return r.Subscription;
        }
        catch (BillingException be) when (be.Status == 404) { return null; }
    }

    /// <summary>F3: one of the caller's subscriptions, with <c>paid</c>.</summary>
    public async Task<SubscriptionDto> GetSubscriptionAsync(string? userName, int subscriptionId, CancellationToken ct)
    {
        var user = RequireUser(userName);
        using var cts = Budget(ct);
        var sub = await OwnedAsync(user, subscriptionId, cts.Token);
        var dto = Summary(sub);
        dto.Paid = await IsPaidAsync(sub, cts.Token);
        return dto;
    }

    private async Task<bool> IsPaidAsync(Subscription sub, CancellationToken ct)
    {
        if (Is(sub.State, SubscriptionState.PastDue, SubscriptionState.Unpaid, SubscriptionState.SoftFailure, SubscriptionState.Suspended)) return false;
        if ((sub.BalanceInCents ?? 0) > 0) return false;

        for (var page = 1; page <= MaxInvoicePages; page++)
        {
            var pageNo = page;
            var r = await Call(() => _client.Invoices.ListInvoices(new MaxioAdvancedBilling.Requests.Invoices.ListInvoicesRequest
            { SubscriptionId = sub.Id, Page = pageNo, PerPage = PerPage }, ReadOpts, ct));
            foreach (var inv in r.Invoices)
            {
                if ((inv.Status == InvoiceStatus.Open || inv.Status == InvoiceStatus.Processing)
                    && decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return false;
            }
            if (r.Invoices.Count < PerPage) return true;
        }
        // Never report "paid" from a scan that was cut short.
        throw new BillingException(502, "The balance could not be fully checked.");
    }

    // ───────────────────────── lifecycle writes ─────────────────────────

    /// <summary>Runs a lifecycle write under an in-flight claim; settles an unknown outcome by re-reading the subscription.</summary>
    private async Task<SubscriptionDto> LifecycleAsync(string? userName, int subscriptionId, CancellationToken ct,
        Action<Subscription> precheck, Func<Subscription, CancellationToken, Task> write, Func<Subscription, bool> landed)
    {
        var user = RequireUser(userName);
        using var cts = Budget(ct);
        var token = cts.Token;
        var sub = await OwnedAsync(user, subscriptionId, token);
        precheck(sub);

        var key = $"op:{subscriptionId}";
        if (!await _claims.TryClaimAsync(key, token))
            throw BillingException.Conflict("Another change to this subscription is in progress.");
        try
        {
            try
            {
                await write(sub, token);
            }
            catch (BillingException be) when (be.InnerException is SdkConnectionException)
            {
                Subscription after;
                try { after = await ReadRawAsync(subscriptionId, WriteOpts, token); }
                catch (BillingException) { throw new BillingException(504, "The outcome of the change is unknown; check the subscription before retrying.", be); }
                if (!landed(after)) throw;
            }
            var fresh = await ReadRawAsync(subscriptionId, null, token);
            _logger.LogInformation("Subscription {Id} for {User} is now {State}", subscriptionId, user, fresh.State?.Value);
            return Summary(fresh);
        }
        finally
        {
            await _claims.ReleaseAsync(key);
        }
    }

    public Task<SubscriptionDto> PauseAsync(string? user, int id, CancellationToken ct) => LifecycleAsync(user, id, ct,
        s =>
        {
            if (!Is(s.State, SubscriptionState.Active, SubscriptionState.Trialing))
                throw BillingException.Conflict($"A subscription that is {s.State?.Value} cannot be paused.");
        },
        (s, t) => Call<SubscriptionResponse, PauseSubscriptionError>(
            () => _client.SubscriptionStatus.PauseSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, WriteOpts, t),
            e => e.TryGetErrorListResponse1(out var b) ? ErrList(b) : null),
        s => Is(s.State, SubscriptionState.OnHold, SubscriptionState.Paused));

    public Task<SubscriptionDto> ResumeAsync(string? user, int id, CancellationToken ct) => LifecycleAsync(user, id, ct,
        s =>
        {
            if (!Is(s.State, SubscriptionState.OnHold, SubscriptionState.Paused))
                throw BillingException.Conflict($"A subscription that is {s.State?.Value} cannot be resumed; only a paused one can.");
        },
        (s, t) => Call<SubscriptionResponse, ResumeSubscriptionError>(
            () => _client.SubscriptionStatus.ResumeSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, WriteOpts, t),
            e => e.TryGetErrorListResponse1(out var b) ? ErrList(b) : null),
        s => Is(s.State, SubscriptionState.Active, SubscriptionState.Trialing));

    public Task<SubscriptionDto> CancelAsync(string? user, int id, CancellationToken ct) => LifecycleAsync(user, id, ct,
        s =>
        {
            if (Is(s.State, SubscriptionState.Canceled)) throw BillingException.Conflict("The subscription is already cancelled.");
        },
        (s, t) => Call<SubscriptionResponse, CancelSubscriptionError>(
            () => _client.SubscriptionStatus.CancelSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, ReadOpts, t),
            e => e.TryGetCancelSubscriptionErrorResponse(out var b) ? Describe(b) : null),
        s => Is(s.State, SubscriptionState.Canceled));

    private static readonly SubscriptionState[] Restartable = { SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded };

    private Task<SubscriptionResponse> ReactivateAsync(int id, CancellationToken t) => Call<SubscriptionResponse, ReactivateSubscriptionError>(
        () => _client.SubscriptionStatus.ReactivateSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest
        { SubscriptionId = id, Body = new ReactivateSubscriptionRequest { PreserveBalance = true } }, ReadOpts, t),
        e => e.TryGetErrorListResponse1(out var b) ? ErrList(b) : null);

    public Task<SubscriptionDto> RestartAsync(string? user, int id, CancellationToken ct) => LifecycleAsync(user, id, ct,
        s =>
        {
            if (!Is(s.State, Restartable))
                throw BillingException.Conflict($"A subscription that is {s.State?.Value} cannot be restarted; only a cancelled one can.");
        },
        (s, t) => ReactivateAsync(id, t),
        s => !Is(s.State, Restartable));

    /// <summary>F6: switch to another plan at any time; the subscription ends up active on the new plan.</summary>
    public async Task<SubscriptionDto> SwitchAsync(string? userName, int id, string? planHandle, CancellationToken ct)
    {
        var user = RequireUser(userName);
        using var cts = Budget(ct);
        var plan = await OfferedPlanAsync(planHandle, cts.Token);
        var target = plan.Product.Handle!;
        string? warning = null;
        var dto = await LifecycleAsync(userName, id, cts.Token,
            s =>
            {
                if (string.Equals(s.Product?.Handle, target, StringComparison.Ordinal) && !Is(s.State, Restartable))
                    throw BillingException.Conflict("The subscription is already on that plan.");
                var from = s.Product?.ProductFamily?.Id;
                var to = plan.Product.ProductFamily?.Id;
                if (from != null && to != null && from != to)
                    warning = "Switching to a plan of another brand drops the subscription's components and coupons.";
            },
            async (s, t) =>
            {
                if (Is(s.State, SubscriptionState.Active, SubscriptionState.Trialing))
                {
                    await Call<SubscriptionResponse, MigrateSubscriptionProductError>(
                        () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = target } },
                        }, WriteOpts, t),
                        e => e.TryGetErrorListResponse1(out var b) ? ErrList(b) : null);
                    return;
                }

                // Not active: change the product first (no charge), then bring the subscription back on the NEW plan.
                if (!string.Equals(s.Product?.Handle, target, StringComparison.Ordinal))
                {
                    await Call<SubscriptionResponse, UpdateSubscriptionError>(
                        () => _client.Subscriptions.UpdateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = target } },
                        }, ReadOpts, t),
                        e => e.TryGetErrorListResponse1(out var b) ? ErrList(b) : null);
                }
                if (Is(s.State, Restartable)) await ReactivateAsync(id, t);
            },
            s => string.Equals(s.Product?.Handle, target, StringComparison.Ordinal));

        // Final check: the shopper must really be on the new plan.
        if (!string.Equals(dto.PlanHandle, target, StringComparison.Ordinal))
            throw new BillingException(502, $"The plan switch did not take effect (subscription is {dto.State} on '{dto.PlanHandle}').");
        dto.Warning = warning;
        _logger.LogInformation("Switched subscription {Id} of {User} to {Plan}", id, user, target);
        return dto;
    }
}
