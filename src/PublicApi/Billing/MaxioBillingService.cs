using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one place that talks to Maxio. Every public method runs inside one 30 s budget, every SDK failure
/// leaves through <see cref="BillingException"/>, and every write follows claim -> SDK call -> release.
/// </summary>
public class MaxioBillingService
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ClaimTtl = TimeSpan.FromMinutes(2);
    private const int MaxPages = 25;
    private const int PerPage = 200;
    private const string BrandFamilyPrefix = "eshop-brand-";
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _maxio;
    private readonly IRepository<MaxioWriteClaim> _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient maxio, IRepository<MaxioWriteClaim> claims,
        IReadRepository<CatalogBrand> brands, ILogger<MaxioBillingService> logger)
    {
        _maxio = maxio;
        _claims = claims;
        _brands = brands;
        _logger = logger;
    }

    // ------------------------------------------------------------------ boundary

    private async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> body, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time.");
        }
    }

    private static string? Joined(IReadOnlyList<string>? errors) => errors is { Count: > 0 } ? string.Join("; ", errors) : null;

    private static Func<ApiException, string?> Typed<TE>(Func<TE, string?> read) where TE : ApiError
        => ex => ex is ApiException<TE> t ? read(t.Error) : null;

    /// <summary>
    /// The one catch ladder. <paramref name="settle"/> (writes only) re-reads Maxio when the outcome of the write is unknown.
    /// </summary>
    private async Task<T> Run<T>(Func<Task<T>> call, Func<ApiException, string?>? describe = null, Func<Task<T?>>? settle = null) where T : class
    {
        try
        {
            return await call();
        }
        catch (ResponseDeserializationException ex)
        {
            if ((int)ex.StatusCode is >= 200 and < 300)
                return await Unknown(settle, ex);
            throw Refusal(ex, describe);
        }
        catch (ApiException ex)
        {
            throw Refusal(ex, describe);
        }
        catch (SdkConnectionException ex) // includes SdkTimeoutException
        {
            return await Unknown(settle, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Billing credentials are missing or not applied");
            throw new BillingException(502, "The billing system is unavailable.", null, ex);
        }
    }

    private async Task<T> Unknown<T>(Func<Task<T?>>? settle, Exception ex) where T : class
    {
        if (settle != null)
        {
            try
            {
                var settled = await settle();
                if (settled != null) return settled;
            }
            catch (Exception inner) when (inner is not OperationCanceledException)
            {
                _logger.LogError(inner, "Re-reading Maxio after an unknown outcome failed");
            }
            _logger.LogError(ex, "Outcome of a billing write is unknown");
            throw new BillingException(409, "The outcome of the request is unknown: the billing system did not confirm it. Check the subscription before trying again.", null, ex);
        }
        _logger.LogError(ex, "The billing system could not be reached");
        throw new BillingException(502, "The billing system could not be reached.", null, ex);
    }

    private BillingException Refusal(ApiException ex, Func<ApiException, string?>? describe)
    {
        string? reason = null;
        try
        {
            reason = describe?.Invoke(ex);
            if (reason == null && ex is ApiException<RawError> raw)
                reason = Clip(raw.Error.ReadAsString());
        }
        catch (Exception) { /* the body is only the detail */ }

        var status = (int)ex.StatusCode;
        _logger.LogWarning("Maxio answered {Status} for {Method} {Uri}: {Reason}", status, ex.Method, ex.RequestUri?.AbsolutePath, reason);
        reason ??= $"The billing system refused the request ({status}).";

        // our credentials / our quota are not the caller's fault
        int callerStatus = status switch
        {
            401 or 403 => 502,
            429 => 503,
            >= 400 and < 500 => status,
            _ => 502,
        };
        if (status is 401 or 403) reason = "The billing system is unavailable.";
        if (status == 429) reason = "The billing system is busy, try again shortly.";
        if (status >= 500) reason = "The billing system failed to process the request.";
        return new BillingException(callerStatus, reason, ex.StatusCode, ex);
    }

    private static string? Clip(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        return s.Length > 300 ? s[..300] : s;
    }

    // ------------------------------------------------------------------ claims

    private async Task<T> WithClaim<T>(string key, Func<Task<T>> work)
    {
        var existing = await _claims.GetByIdAsync(key);
        if (existing != null && existing.ClaimedAt < DateTimeOffset.UtcNow - ClaimTtl)
            await _claims.DeleteAsync(existing); // a claim nobody released: expire it

        var claim = new MaxioWriteClaim(key, DateTimeOffset.UtcNow);
        try
        {
            await _claims.AddAsync(claim);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            throw new DuplicateException("The same request is already being processed.");
        }

        try
        {
            return await work();
        }
        finally
        {
            try { await _claims.DeleteAsync(claim); }
            catch (Exception ex) { _logger.LogError(ex, "Could not release claim {Claim}", key); }
        }
    }

    // ------------------------------------------------------------------ reads

    private sealed record Offered(List<(Product Product, ProductFamily Family)> Items, bool Truncated);

    private async Task<Offered> OfferedAsync(CancellationToken ct)
    {
        var families = await Run(() => _maxio.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct));
        var items = new List<(Product, ProductFamily)>();
        var truncated = false;
        foreach (var f in families.Select(x => x.ProductFamily).Where(x => x?.Id != null && x.ArchivedAt == null))
        {
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) { truncated = true; break; }
                var list = await Run(() => _maxio.ProductFamilies.ListProductsForProductFamily(new Req.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = f!.Id!.Value.ToString(CultureInfo.InvariantCulture),
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct),
                Typed<ListProductsForProductFamilyError>(e => e.TryGetString(out var s) ? Clip(s) : null));
                foreach (var p in list.Select(x => x.Product).Where(x => x != null && x.ArchivedAt == null))
                    items.Add((p!, f!));
                if (list.Count < PerPage) break;
            }
        }
        return new Offered(items, truncated);
    }

    private async Task<PlanDto[]> MapPlans(IEnumerable<(Product Product, ProductFamily Family)> items, CancellationToken ct)
    {
        var brands = await _brands.ListAsync(ct);
        return items.Select(i =>
        {
            CatalogBrand? brand = null;
            var h = i.Family.Handle;
            if (h != null && h.StartsWith(BrandFamilyPrefix, StringComparison.Ordinal)
                && int.TryParse(h[BrandFamilyPrefix.Length..], out var bid))
                brand = brands.FirstOrDefault(b => b.Id == bid);
            return new PlanDto
            {
                Id = i.Product.Id ?? 0,
                Handle = i.Product.Handle,
                Name = i.Product.Name,
                BrandId = brand?.Id,
                Brand = brand?.Brand,
                MonthlyPrice = (i.Product.PriceInCents ?? 0) / 100m,
                Interval = i.Product.Interval,
                IntervalUnit = i.Product.IntervalUnit?.Value,
            };
        }).ToArray();
    }

    public Task<PlanListResponse> ListPlansAsync(CancellationToken ct) => Bounded(async t =>
    {
        var offered = await OfferedAsync(t);
        return new PlanListResponse { Plans = (await MapPlans(offered.Items, t)).ToList(), Truncated = offered.Truncated };
    }, ct);

    private async Task<(Product Product, ProductFamily Family)> RequireOfferedAsync(Func<Product, bool> match, string what, CancellationToken ct)
    {
        var offered = await OfferedAsync(ct);
        foreach (var i in offered.Items)
            if (match(i.Product)) return i;
        if (offered.Truncated)
            throw new BillingException(422, "The plan list is too long to be checked completely, so the plan could not be verified.");
        throw new BillingException(404, $"{what} is not a plan this shop offers.");
    }

    private async Task<Subscription> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        var r = await Run(() => _maxio.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
    }

    /// <summary>Reads the subscription and proves it belongs to the caller; anyone else's reads as not found.</summary>
    private async Task<Subscription> OwnedAsync(int id, string identity, CancellationToken ct)
    {
        Subscription sub;
        try { sub = await ReadSubscriptionAsync(id, ct); }
        catch (BillingException e) when (e.IsMaxioNotFound) { throw NotYours(); }
        if (!string.Equals(sub.Customer?.Reference, identity, StringComparison.Ordinal))
            throw NotYours();
        return sub;
    }

    private static BillingException NotYours() => new(404, "Subscription not found.");

    private static SubscriptionDto Dto(Subscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        State = s.State?.Value,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        BalanceInCents = s.BalanceInCents,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };

    private static bool Is(Subscription s, params SubscriptionState[] states) => s.State != null && states.Any(x => s.State == x);

    // ------------------------------------------------------------------ shopper features

    public Task<SubscriptionDto> GetSubscriptionAsync(string identity, int id, CancellationToken ct) => Bounded(async t =>
    {
        var sub = await OwnedAsync(id, identity, t);
        var dto = Dto(sub);

        var owed = (sub.BalanceInCents ?? 1) > 0
                   || Is(sub, SubscriptionState.PastDue, SubscriptionState.Unpaid, SubscriptionState.SoftFailure);
        var complete = true;
        for (var page = 1; !owed; page++)
        {
            if (page > MaxPages) { complete = false; break; }
            var p = page;
            var inv = await Run(() => _maxio.Invoices.ListInvoices(new Req.Invoices.ListInvoicesRequest
            {
                SubscriptionId = id,
                Page = p,
                PerPage = PerPage,
            }, cancellationToken: t));
            foreach (var i in inv.Invoices)
            {
                if ((i.Status == InvoiceStatus.Open || i.Status == InvoiceStatus.Processing)
                    && decimal.TryParse(i.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                    owed = true;
            }
            if (inv.Invoices.Count < PerPage) break;
        }
        dto.Paid = !owed && complete;
        dto.PaidComplete = complete;
        return dto;
    }, ct);

    public Task<SubscriptionDto> SubscribeAsync(string identity, string planHandle, CancellationToken ct) => Bounded(async t =>
    {
        var plan = await RequireOfferedAsync(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal), $"'{planHandle}'", t);
        return await WithClaim($"subscribe:{identity}:{plan.Product.Handle}", async () =>
        {
            await EnsureCustomerAsync(identity, t);
            var site = (await Run(() => _maxio.Sites.ReadSite(cancellationToken: t))).Site;
            // no card is collected: the shopper is invoiced rather than charged
            var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            var reference = "eshop-sub-" + Guid.NewGuid().ToString("N");

            var created = await Run(
                () => _maxio.Subscriptions.CreateSubscription(new Req.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Product.Handle,
                            CustomerReference = identity,
                            PaymentCollectionMethod = method,
                            Reference = reference,
                        },
                    },
                }, NoRetry, t),
                Typed<CreateSubscriptionError>(e => e.TryGetErrorListResponse1(out var b) ? Joined(b.Errors) : null),
                async () =>
                {
                    try { return await _maxio.Subscriptions.FindSubscription(new Req.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: t); }
                    catch (ApiException) { return null; }
                });
            return Dto(created.Subscription ?? throw new BillingException(502, "The billing system returned no subscription."));
        });
    }, ct);

    private async Task EnsureCustomerAsync(string identity, CancellationToken ct)
    {
        if (await FindCustomerAsync(identity, ct)) return;

        var at = identity.IndexOf('@');
        if (at < 1 || at == identity.Length - 1)
            throw new BillingException(422, "A billing account cannot be created for this user: the user name is not an email address.");
        var local = identity[..at];
        var first = local.Split('.', '_', '-', '+')[0];
        var rest = local.Length > first.Length ? local[(first.Length + 1)..] : "";
        if (rest.Length == 0) rest = first;

        try
        {
            await WithClaim($"customer:{identity}", () => Run(
                () => _maxio.Customers.CreateCustomer(new Req.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = first, LastName = rest, Email = identity, Reference = identity },
                    },
                }, NoRetry, ct),
                Typed<CreateCustomerError>(e => e.TryGetCustomerErrorResponse1(out var b) ? Clip(b.ToString()) : null),
                async () =>
                {
                    try { return await _maxio.Customers.ReadCustomerByReference(new Req.Customers.ReadCustomerByReferenceRequest { Reference = identity }, cancellationToken: ct); }
                    catch (ApiException) { return null; }
                }));
        }
        catch (DuplicateException)
        {
            // someone else is creating it right now: wait for theirs
            for (var i = 0; i < 5; i++)
            {
                await Task.Delay(500, ct);
                if (await FindCustomerAsync(identity, ct)) return;
            }
            throw;
        }
        catch (BillingException e) when (e.IsMaxioStateRefusal)
        {
            // refused because the customer already exists: use it
            if (await FindCustomerAsync(identity, ct)) return;
            throw;
        }
    }

    private async Task<bool> FindCustomerAsync(string identity, CancellationToken ct)
    {
        try
        {
            var c = await Run(() => _maxio.Customers.ReadCustomerByReference(new Req.Customers.ReadCustomerByReferenceRequest { Reference = identity }, cancellationToken: ct));
            return c.Customer != null;
        }
        catch (BillingException e) when (e.IsMaxioNotFound)
        {
            return false;
        }
    }

    public Task<SubscriptionDto> PauseAsync(string identity, int id, CancellationToken ct) => Bounded(async t =>
    {
        await OwnedAsync(id, identity, t);
        try
        {
            var r = await Run(() => _maxio.SubscriptionStatus.PauseSubscription(new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, t),
                Typed<PauseSubscriptionError>(e => e.TryGetErrorListResponse1(out var b) ? Joined(b.Errors) : null),
                () => SettleState(id, t, SubscriptionState.OnHold));
            return Dto(r.Subscription!);
        }
        catch (BillingException e) when (e.IsMaxioStateRefusal)
        {
            var s = await ReadSubscriptionAsync(id, t);
            if (Is(s, SubscriptionState.OnHold)) return Dto(s); // already paused
            throw;
        }
    }, ct);

    public Task<SubscriptionDto> ResumeAsync(string identity, int id, CancellationToken ct) => Bounded(async t =>
    {
        await OwnedAsync(id, identity, t);
        try
        {
            var r = await Run(() => _maxio.SubscriptionStatus.ResumeSubscription(new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, t),
                Typed<ResumeSubscriptionError>(e => e.TryGetErrorListResponse1(out var b) ? Joined(b.Errors) : null),
                () => SettleState(id, t, SubscriptionState.Active, SubscriptionState.Trialing));
            return Dto(r.Subscription!);
        }
        catch (BillingException e) when (e.IsMaxioStateRefusal)
        {
            var s = await ReadSubscriptionAsync(id, t);
            if (Is(s, SubscriptionState.Active, SubscriptionState.Trialing)) return Dto(s); // already running
            if (Is(s, SubscriptionState.Canceled))
                throw new BillingException(409, "The subscription is cancelled; restart it instead of resuming it.", e.MaxioStatus);
            throw;
        }
    }, ct);

    public Task<SubscriptionDto> CancelAsync(string identity, int id, CancellationToken ct) => Bounded(async t =>
    {
        await OwnedAsync(id, identity, t);
        try
        {
            var r = await Run(() => _maxio.SubscriptionStatus.CancelSubscription(new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, NoRetry, t),
                null,
                () => SettleState(id, t, SubscriptionState.Canceled));
            return Dto(r.Subscription!);
        }
        catch (BillingException e) when (e.IsMaxioStateRefusal)
        {
            var s = await ReadSubscriptionAsync(id, t);
            if (Is(s, SubscriptionState.Canceled)) return Dto(s); // already cancelled
            throw;
        }
    }, ct);

    public Task<SubscriptionDto> RestartAsync(string identity, int id, CancellationToken ct) => Bounded(async t =>
    {
        var current = await OwnedAsync(id, identity, t);
        if (Is(current, SubscriptionState.Active, SubscriptionState.Trialing)) return Dto(current);
        if (!Is(current, SubscriptionState.Canceled))
            throw new BillingException(409, $"Only a cancelled subscription can be restarted; this one is {current.State?.Value}.");
        return await ReactivateAsync(id, t);
    }, ct);

    private async Task<SubscriptionDto> ReactivateAsync(int id, CancellationToken t)
    {
        try
        {
            var r = await Run(() => _maxio.SubscriptionStatus.ReactivateSubscription(new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                // keep what the shopper owes; Maxio would otherwise clear the balance
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
            }, NoRetry, t),
                Typed<ReactivateSubscriptionError>(e => e.TryGetErrorListResponse1(out var b) ? Joined(b.Errors) : null),
                () => SettleState(id, t, SubscriptionState.Active, SubscriptionState.Trialing));
            return Dto(r.Subscription!);
        }
        catch (BillingException e) when (e.IsMaxioStateRefusal)
        {
            var s = await ReadSubscriptionAsync(id, t);
            if (Is(s, SubscriptionState.Active, SubscriptionState.Trialing)) return Dto(s); // already restarted
            if (Is(s, SubscriptionState.OnHold))
                throw new BillingException(409, "The subscription is on hold; resume it instead of restarting it.", e.MaxioStatus);
            throw;
        }
    }

    private async Task<SubscriptionResponse?> SettleState(int id, CancellationToken t, params SubscriptionState[] wanted)
    {
        var s = await ReadSubscriptionAsync(id, t);
        return Is(s, wanted) ? new SubscriptionResponse { Subscription = s } : null;
    }

    public Task<SubscriptionDto> SwitchPlanAsync(string identity, int id, string planHandle, CancellationToken ct) => Bounded(async t =>
    {
        await OwnedAsync(id, identity, t);
        var plan = await RequireOfferedAsync(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal), $"'{planHandle}'", t);
        var target = plan.Product.Handle!;

        async Task<SubscriptionResponse> Migrate() => await Run(
            () => _maxio.SubscriptionProducts.MigrateSubscriptionProduct(new Req.SubscriptionProducts.MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = target } },
            }, NoRetry, t),
            Typed<MigrateSubscriptionProductError>(e => e.TryGetErrorListResponse1(out var b) ? Joined(b.Errors) : null),
            async () =>
            {
                var s = await ReadSubscriptionAsync(id, t);
                return s.Product?.Handle == target ? new SubscriptionResponse { Subscription = s } : null;
            });

        SubscriptionResponse result;
        try
        {
            result = await Migrate();
        }
        catch (BillingException e) when (e.IsMaxioStateRefusal)
        {
            var s = await ReadSubscriptionAsync(id, t);
            if (Is(s, SubscriptionState.Active, SubscriptionState.Trialing) && s.Product?.Handle == target)
                return Dto(s); // already on the new plan
            if (Is(s, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded))
            {
                await ReactivateAsync(id, t); // bring it back so it can be moved
                result = await Migrate();
            }
            else if (Is(s, SubscriptionState.OnHold))
            {
                await Run(() => _maxio.SubscriptionStatus.ResumeSubscription(new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, t),
                    Typed<ResumeSubscriptionError>(x => x.TryGetErrorListResponse1(out var b) ? Joined(b.Errors) : null));
                result = await Migrate();
            }
            else throw;
        }

        var sub = result.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
        if (sub.Product?.Handle != target)
            throw new BillingException(409, "The billing system did not move the subscription to the new plan.");
        return Dto(sub);
    }, ct);

    public Task<UsageResponseDto> UsageAsync(string identity, int id, DateOnly date, CancellationToken ct) => Bounded(async t =>
    {
        var sub = await OwnedAsync(id, identity, t);
        var offset = sub.CreatedAt?.Offset ?? TimeSpan.Zero;
        var dayStart = new DateTimeOffset(date.Year, date.Month, date.Day, 0, 0, 0, offset);
        var dayEnd = dayStart.AddDays(1);

        var components = await Run(() => _maxio.SubscriptionComponents.ListSubscriptionComponents(new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t));
        var result = new UsageResponseDto { SubscriptionId = id, Date = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };

        foreach (var c in components.Select(x => x.Component).Where(x => x?.ComponentId != null && x.Kind == ComponentKind.MeteredComponent))
        {
            var comp = new UsageComponentDto { ComponentId = c!.ComponentId, ComponentHandle = c.ComponentHandle };
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) { result.Complete = false; break; }
                var p = page;
                var usages = await Run(() => _maxio.SubscriptionComponents.ListUsages(new Req.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = c.ComponentId!.Value,
                    SinceDate = dayStart,
                    UntilDate = dayEnd, // inclusive of midnight: the filter below drops the next day's first instant
                    Page = p,
                    PerPage = PerPage,
                }, cancellationToken: t));
                foreach (var u in usages.Select(x => x.Usage))
                {
                    if (u == null) continue;
                    var at = u.CreatedAt?.ToOffset(offset);
                    if (at != null && (at < dayStart || at >= dayEnd)) continue;
                    var q = QuantityOf(u.Quantity);
                    comp.TotalQuantity += q;
                    comp.Usages.Add(new UsageItemDto { Id = u.Id, RecordedAt = u.CreatedAt, Quantity = q, Memo = u.Memo });
                }
                if (usages.Count < PerPage) break;
            }
            result.Components.Add(comp);
        }
        return result;
    }, ct);

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ------------------------------------------------------------------ staff features

    private static string Slug(string name)
    {
        var s = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s.Length == 0 ? "plan" : s;
    }

    private static long ToCents(decimal price)
    {
        if (price <= 0) throw new BillingException(422, "The price must be more than zero.");
        var cents = price * 100m;
        if (cents != decimal.Truncate(cents)) throw new BillingException(422, "The price can have at most two decimals.");
        return (long)cents;
    }

    public Task<PlanDto> CreatePlanAsync(string? name, decimal monthlyPrice, int brandId, CancellationToken ct) => Bounded(async t =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(422, "A plan needs a name.");
        var cents = ToCents(monthlyPrice);
        var brand = await _brands.GetByIdAsync(brandId, t);
        if (brand == null) throw new BillingException(422, $"Brand {brandId} is not one of the brands in the catalog.");

        var family = await EnsureBrandFamilyAsync(brand, t);
        var handle = Slug(name);
        var product = await WithClaim($"plan:{handle}", () => Run(
            () => _maxio.Products.CreateProduct(new Req.Products.CreateProductRequest
            {
                ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name.Trim(),
                        Description = name.Trim(),
                        Handle = handle,
                        PriceInCents = cents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        RequireCreditCard = false,
                    },
                },
            }, NoRetry, t),
            Typed<CreateProductError>(e => e.TryGetErrorListResponse1(out var b) ? Joined(b.Errors) : null),
            async () =>
            {
                try { return await _maxio.Products.ReadProductByHandle(new Req.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t); }
                catch (ApiException) { return null; }
            }));

        return (await MapPlans(new[] { (product.Product!, family) }, t))[0];
    }, ct);

    private async Task<ProductFamily> EnsureBrandFamilyAsync(CatalogBrand brand, CancellationToken t)
    {
        var handle = BrandFamilyPrefix + brand.Id;
        async Task<ProductFamily?> Find()
        {
            var all = await Run(() => _maxio.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: t));
            return all.Select(x => x.ProductFamily).FirstOrDefault(f => f?.Handle == handle && f.Id != null);
        }

        var found = await Find();
        if (found != null) return found;
        try
        {
            var created = await WithClaim($"family:{brand.Id}", () => Run(
                () => _maxio.ProductFamilies.CreateProductFamily(new Req.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle },
                    },
                }, NoRetry, t),
                Typed<CreateProductFamilyError>(e => e.TryGetErrorListResponse1(out var b) ? Joined(b.Errors) : null),
                async () => (await Find()) is { } f ? new ProductFamilyResponse { ProductFamily = f } : null));
            return created.ProductFamily!;
        }
        catch (Exception e) when (e is DuplicateException || (e is BillingException be && be.IsMaxioStateRefusal))
        {
            // another request made the family just now (handle taken): use theirs
            return await Find() ?? throw e;
        }
    }

    public Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string? currency, decimal price, CancellationToken ct) => Bounded(async t =>
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(422, "A currency is required.");
        currency = currency.Trim().ToUpperInvariant();
        if (price <= 0) throw new BillingException(422, "The price must be more than zero.");
        if (price != decimal.Truncate(price))
            throw new BillingException(422, "The currency price must be a whole number of the currency's main unit.");

        var plan = await RequireOfferedAsync(p => p.Id == planId, $"Plan {planId}", t);
        var site = (await Run(() => _maxio.Sites.ReadSite(cancellationToken: t))).Site;
        if (!(site.NonPrimaryCurrencies ?? Array.Empty<string>()).Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(422, $"{currency} is not a currency this shop can price in.");
        var pricePointId = plan.Product.DefaultProductPricePointId
                           ?? throw new BillingException(422, "The plan has no default price point to price.");
        var cur = currency;

        CurrencyPrice? Existing(IEnumerable<CurrencyPrice>? l) => l?.FirstOrDefault(c => string.Equals(c.Currency, cur, StringComparison.OrdinalIgnoreCase));

        async Task<CurrencyPrice?> ReadExisting()
        {
            var pp = await Run(() => _maxio.ProductPricePoints.ReadProductPricePoint(new Req.ProductPricePoints.ReadProductPricePointRequest
            {
                ProductId = planId,
                PricePointId = pricePointId,
                CurrencyPrices = true,
            }, cancellationToken: t));
            return Existing(pp.PricePoint.CurrencyPrices);
        }

        return await WithClaim($"currency:{planId}:{cur}", async () =>
        {
            CurrencyPrice? stored = null;
            try
            {
                var created = await Run(() => _maxio.ProductPricePoints.CreateProductCurrencyPrices(new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new[] { new CreateProductCurrencyPrice { Currency = cur, Price = (int)price, Role = CurrencyPriceRole.Baseline } },
                    },
                }, NoRetry, t),
                Typed<CreateProductCurrencyPricesError>(e => e.TryGetErrorArrayMapResponse1(out var b) ? Clip(string.Join("; ", b.Errors?.Select(kv => $"{kv.Key}: {kv.Value}") ?? Array.Empty<string>())) : null),
                async () => await ReadExisting() is { } c ? new CurrencyPricesResponse { CurrencyPrices = new[] { c } } : null);
                stored = Existing(created.CurrencyPrices);
            }
            catch (BillingException e) when (e.IsMaxioStateRefusal)
            {
                // refused: the plan may already carry a price in that currency; change that one instead
                var existing = await ReadExisting();
                if (existing?.Id == null) throw;
                var updated = await Run(() => _maxio.ProductPricePoints.UpdateProductCurrencyPrices(new Req.ProductPricePoints.UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest { CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = existing.Id.Value, Price = (double)price } } },
                }, NoRetry, t),
                Typed<UpdateProductCurrencyPricesError>(x => x.TryGetErrorArrayMapResponse1(out var b) ? Clip(string.Join("; ", b.Errors?.Select(kv => $"{kv.Key}: {kv.Value}") ?? Array.Empty<string>())) : null));
                stored = Existing(updated.CurrencyPrices);
            }
            return new CurrencyPriceDto
            {
                PlanId = planId,
                Currency = stored?.Currency ?? cur,
                Price = (decimal)(stored?.Price ?? (double)price),
                FormattedPrice = stored?.FormattedPrice,
            };
        });
    }, ct);

    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, DateOnly date, CancellationToken ct) => Bounded(async t =>
    {
        var sub = await ReadSubscriptionAsync(id, t);
        if (!Is(sub, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue))
            throw new BillingException(409, $"The next billing date cannot be set while the subscription is {sub.State?.Value}.");

        var offset = sub.CurrentPeriodEndsAt?.Offset ?? sub.CreatedAt?.Offset ?? TimeSpan.Zero;
        var when = new DateTimeOffset(date.Year, date.Month, date.Day, 12, 0, 0, offset);
        if (when <= DateTimeOffset.UtcNow)
            throw new BillingException(422, "The next billing date must be in the future.");

        async Task<SubscriptionResponse?> Applied()
        {
            var s = await ReadSubscriptionAsync(id, t);
            return s.CurrentPeriodEndsAt?.ToOffset(offset).Date == when.Date ? new SubscriptionResponse { Subscription = s } : null;
        }

        await Run(() => _maxio.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = when } },
        }, NoRetry, t),
        Typed<UpdateSubscriptionError>(e => e.TryGetErrorListResponse1(out var b) ? Joined(b.Errors) : null),
        Applied);

        // the answer carries no next_billing_at: confirm by re-reading what Maxio will bill on
        var confirmed = await Applied();
        if (confirmed == null)
            throw new BillingException(409, "The billing system did not apply the new next billing date.");
        return Dto(confirmed.Subscription!);
    }, ct);
}
