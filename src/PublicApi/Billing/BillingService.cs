using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using E = MaxioAdvancedBilling.Models.Enums;
using Err = MaxioAdvancedBilling.Errors;
using M = MaxioAdvancedBilling.Models;
using R = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio. Every shopper operation re-reads the subscription and checks that
/// it belongs to the caller (Maxio customer reference = the JWT username) before anything else happens.
/// </summary>
public class BillingService
{
    public const string FamilyPrefix = "eshop-brand-";
    private const int MaxPlanPages = 10;
    private const int MaxUsagePages = 25;
    private const int MaxInvoicePages = 5;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioCalls _calls;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, MaxioCalls calls, IReadRepository<CatalogBrand> brands, ILogger<BillingService> logger)
    {
        _client = client;
        _calls = calls;
        _brands = brands;
        _logger = logger;
    }

    private static string Key(string user) => user.Trim().ToLowerInvariant();

    private static bool StateIs(M.Subscription sub, params string[] states) =>
        sub.State != null && states.Contains(sub.State.Value);

    // =====================================================================================================
    // 1. Plans
    // =====================================================================================================

    private record Offered(M.Product Product, int BrandId, string? Brand);

    /// <summary>
    /// The one definition of "a plan a shopper can subscribe to": a live product in the family of a brand that is
    /// still in the shop's catalog, that does not demand card details.
    /// </summary>
    private async Task<(List<Offered> Plans, bool Truncated)> OfferedPlans(CancellationToken ct)
    {
        var brands = (await _brands.ListAsync(ct)).ToDictionary(b => b.Id, b => b.Brand);
        var families = await _calls.Raw(() => _client.ProductFamilies.ListProductFamilies(
            new R.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct));

        var plans = new List<Offered>();
        var truncated = false;
        foreach (var fam in families.Select(f => f.ProductFamily).Where(f => f?.Id != null && f.ArchivedAt == null))
        {
            var handle = fam!.Handle ?? string.Empty;
            if (!handle.StartsWith(FamilyPrefix, StringComparison.Ordinal)
                || !int.TryParse(handle.AsSpan(FamilyPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var brandId)
                || !brands.TryGetValue(brandId, out var brandName))
                continue;

            for (var page = 1; page <= MaxPlanPages; page++)
            {
                var products = await _calls.Typed<IReadOnlyList<M.ProductResponse>, Err.ListProductsForProductFamilyError>(
                    () => _client.ProductFamilies.ListProductsForProductFamily(
                        new R.ProductFamilies.ListProductsForProductFamilyRequest
                        {
                            ProductFamilyId = fam.Id!.Value.ToString(CultureInfo.InvariantCulture),
                            Page = page,
                            PerPage = 200,
                        }, cancellationToken: ct),
                    e => e.TryGetString(out var s) ? s : MaxioCalls.Raw(e));

                foreach (var p in products.Select(x => x.Product).Where(p => p?.Id != null))
                {
                    if (p!.ArchivedAt != null || p.RequireCreditCard == true) continue;
                    plans.Add(new Offered(p, brandId, brandName));
                }
                if (products.Count < 200) break;
                if (page == MaxPlanPages) truncated = true;
            }
        }
        return (plans, truncated);
    }

    private static PlanDto ToPlanDto(Offered o) => new(
        o.Product.Id!.Value,
        o.Product.Handle ?? string.Empty,
        o.Product.Name ?? string.Empty,
        o.Product.PriceInCents ?? 0,
        (o.Product.PriceInCents ?? 0) / 100m,
        o.BrandId,
        o.Brand,
        "month");

    public async Task<ListPlansResponse> ListPlans(CancellationToken ct)
    {
        var (plans, truncated) = await OfferedPlans(ct);
        return new ListPlansResponse(plans.Select(ToPlanDto).ToList(), truncated);
    }

    // =====================================================================================================
    // Ownership + subscription view
    // =====================================================================================================

    private async Task<M.Subscription> ReadSubscription(int id, CancellationToken ct)
    {
        try
        {
            var resp = await _calls.Raw(() => _client.Subscriptions.ReadSubscription(
                new R.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
            return resp.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
        }
        catch (BillingException e) when (e.MaxioStatus == 404)
        {
            throw BillingException.NotFound("Subscription not found.");
        }
    }

    /// <summary>The caller's own subscription; a stranger's and a missing one are both "not found".</summary>
    private async Task<M.Subscription> LoadOwned(string user, int id, CancellationToken ct)
    {
        var sub = await ReadSubscription(id, ct);
        var reference = sub.Customer?.Reference;
        if (reference == null || !string.Equals(reference, Key(user), StringComparison.OrdinalIgnoreCase))
            throw BillingException.NotFound("Subscription not found.");
        return sub;
    }

    private async Task<bool> IsPaid(M.Subscription sub, CancellationToken ct)
    {
        if ((sub.BalanceInCents ?? 0) > 0) return false;
        for (var page = 1; page <= MaxInvoicePages; page++)
        {
            var resp = await _calls.Raw(() => _client.Invoices.ListInvoices(new R.Invoices.ListInvoicesRequest
            {
                SubscriptionId = sub.Id,
                Status = E.InvoiceStatus.Open,
                Page = page,
                PerPage = 200,
            }, cancellationToken: ct));
            var invoices = resp.Invoices ?? [];
            foreach (var inv in invoices)
            {
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return false;
            }
            if (invoices.Count < 200) return true;
        }
        throw new BillingException(502, "Could not determine whether the subscription is paid.");
    }

    private async Task<SubscriptionDto> ToDto(M.Subscription sub, CancellationToken ct) => new(
        sub.Id ?? 0,
        sub.State?.Value ?? "unknown",
        sub.Product?.Id,
        sub.Product?.Handle,
        sub.Product?.Name,
        sub.BalanceInCents,
        await IsPaid(sub, ct),
        sub.CurrentPeriodEndsAt,
        sub.NextAssessmentAt,
        sub.CanceledAt);

    public async Task<SubscriptionDto> GetSubscription(string user, int id, CancellationToken ct) =>
        await ToDto(await LoadOwned(user, id, ct), ct);

    /// <summary>Claim → body → release. A connection failure inside the body keeps the claim as Unknown.</summary>
    private async Task<T> Exclusive<T>(string key, string? reference, CancellationToken ct, Func<Task<T>> body)
    {
        var claim = await _calls.Claim(key, reference, ct);
        try
        {
            var result = await body();
            await claim.Release();
            return result;
        }
        catch (BillingException e) when (e.OutcomeUnknown)
        {
            await claim.Unknown();
            throw;
        }
        catch
        {
            await claim.Release();
            throw;
        }
    }

    /// <summary>
    /// Settles a write whose connection failed after Maxio may have acted: re-read and, when the state is the
    /// one the write was after, answer with it.
    /// </summary>
    private async Task<T> Settle<T>(Func<Task<T>> write, Func<Task<T?>> reread) where T : class
    {
        try
        {
            return await write();
        }
        catch (BillingException e) when (e.OutcomeUnknown)
        {
            T? found = null;
            var reread_ok = true;
            try { found = await reread(); }
            catch (BillingException) { reread_ok = false; }
            if (found != null) return found;
            throw new BillingException(
                reread_ok ? 502 : 504,
                reread_ok
                    ? "The billing system did not apply the change."
                    : "The outcome of the change could not be confirmed; check the subscription before trying again.",
                0, e) { OutcomeUnknown = !reread_ok };
        }
    }

    // =====================================================================================================
    // 2. Subscribe
    // =====================================================================================================

    private static readonly Regex EmailLike = new(@"^[^@\s]+@[^@\s]+$", RegexOptions.Compiled);

    private async Task<int> EnsureCustomer(string user, CancellationToken ct)
    {
        var reference = Key(user);
        async Task<int?> Find()
        {
            try
            {
                var c = await _calls.Raw(() => _client.Customers.ReadCustomerByReference(
                    new R.Customers.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct));
                return c.Customer?.Id;
            }
            catch (BillingException e) when (e.MaxioStatus == 404) { return null; }
        }

        var existing = await Find();
        if (existing != null) return existing.Value;

        var local = reference[..reference.IndexOf('@')];
        try
        {
            var created = await _calls.Typed<M.CustomerResponse, Err.CreateCustomerError>(
                () => _client.Customers.CreateCustomer(new R.Customers.CreateCustomerOperationRequest
                {
                    Body = new M.CreateCustomerRequest
                    {
                        Customer = new M.CreateCustomer
                        {
                            FirstName = local,
                            LastName = local,
                            Email = reference,
                            Reference = reference,
                        },
                    },
                }, cancellationToken: ct),
                e => e.TryGetCustomerErrorResponse1(out var v) ? MaxioCalls.J(v) : MaxioCalls.Raw(e));
            return created.Customer?.Id ?? throw new BillingException(502, "The billing system returned no customer.");
        }
        catch (BillingException e) when (e.MaxioStatus == 422 || e.OutcomeUnknown)
        {
            // REMEDY: the customer already exists (made a moment ago by another request, or by the write that
            // lost its connection): answer with the one found by the reference we sent.
            var again = await Find();
            if (again != null) return again.Value;
            throw;
        }
    }

    public async Task<SubscriptionDto> Subscribe(string user, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw BillingException.BadRequest("planHandle is required.");
        if (!EmailLike.IsMatch(user.Trim())) throw BillingException.Invalid("The account's user name is not an email address, so it cannot be billed.");

        // Cross-operation invariant: the handle must be one GET /api/plans offers.
        var (offered, _) = await OfferedPlans(ct);
        var plan = offered.FirstOrDefault(o => string.Equals(o.Product.Handle, planHandle, StringComparison.Ordinal))
            ?? throw BillingException.Invalid($"'{planHandle}' is not a plan that can be subscribed to.");

        var reference = Guid.NewGuid().ToString("N");
        return await Exclusive($"subscribe:{Key(user)}:{plan.Product.Handle}", reference, ct, async () =>
        {
            var site = await _calls.Raw(() => _client.Sites.ReadSite(cancellationToken: ct));
            var method = site.Site?.RelationshipInvoicingEnabled == true ? E.CollectionMethod.Remittance : E.CollectionMethod.Invoice;

            var customerId = await EnsureCustomer(user, ct);

            Task<M.SubscriptionResponse> Send(int cid) => _calls.Typed<M.SubscriptionResponse, Err.CreateSubscriptionError>(
                () => _client.Subscriptions.CreateSubscription(new R.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new M.CreateSubscriptionRequest
                    {
                        Subscription = new M.CreateSubscription
                        {
                            ProductHandle = plan.Product.Handle,
                            CustomerId = cid,
                            PaymentCollectionMethod = method,
                            Reference = reference,
                        },
                    },
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var v) ? MaxioCalls.J(v) : MaxioCalls.Raw(e));

            async Task<M.SubscriptionResponse?> Reread()
            {
                try
                {
                    return await _calls.Typed<M.SubscriptionResponse, Err.FindSubscriptionError>(
                        () => _client.Subscriptions.FindSubscription(
                            new R.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: ct),
                        e => e.TryGetNoContent(out var raw) ? MaxioCalls.SafeString(raw) : MaxioCalls.Raw(e));
                }
                catch (BillingException e) when (e.MaxioStatus == 404) { return null; }
            }

            M.SubscriptionResponse created;
            try
            {
                created = await Settle(() => Send(customerId), Reread);
            }
            catch (BillingException e) when (e.MaxioStatus is 404 or 422
                && e.Reason.Contains("customer", StringComparison.OrdinalIgnoreCase))
            {
                // REMEDY: the customer the write depends on is missing (or was just removed): create it
                // (or re-read it) and send the write once more.
                var cid = await EnsureCustomer(user, ct);
                created = await Settle(() => Send(cid), Reread);
            }

            var sub = created.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
            return await ToDto(await ReadSubscription(sub.Id!.Value, ct), ct);
        });
    }

    // =====================================================================================================
    // 4. Pause / resume
    // =====================================================================================================

    public Task<SubscriptionDto> Pause(string user, int id, CancellationToken ct) =>
        Exclusive($"sub:{id}", null, ct, async () =>
        {
            var sub = await LoadOwned(user, id, ct);
            if (StateIs(sub, "on_hold")) return await ToDto(sub, ct);
            if (!StateIs(sub, "active", "trialing"))
                throw BillingException.Conflict($"A subscription that is {sub.State?.Value} cannot be paused.");

            try
            {
                await Settle(() => _calls.Typed<M.SubscriptionResponse, Err.PauseSubscriptionError>(
                    () => _client.SubscriptionStatus.PauseSubscription(
                        new R.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
                    e => e.TryGetErrorListResponse1(out var v) ? MaxioCalls.J(v) : MaxioCalls.Raw(e)),
                    async () => await OnHoldOrNull(id, ct));
            }
            catch (BillingException e) when (e.MaxioStatus == 422)
            {
                // REMEDY: already on hold (another request paused it first): answer with what the re-read found.
                var again = await ReadSubscription(id, ct);
                if (!StateIs(again, "on_hold")) throw BillingException.Conflict(e.Reason);
            }
            return await ToDto(await LoadOwned(user, id, ct), ct);
        });

    public Task<SubscriptionDto> Resume(string user, int id, CancellationToken ct) =>
        Exclusive($"sub:{id}", null, ct, async () =>
        {
            var sub = await LoadOwned(user, id, ct);
            if (StateIs(sub, "active", "trialing")) return await ToDto(sub, ct);
            if (!StateIs(sub, "on_hold"))
                throw BillingException.Conflict($"A subscription that is {sub.State?.Value} cannot be resumed.");

            try
            {
                await Settle(() => _calls.Typed<M.SubscriptionResponse, Err.ResumeSubscriptionError>(
                    () => _client.SubscriptionStatus.ResumeSubscription(
                        new R.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
                    e => e.TryGetErrorListResponse1(out var v) ? MaxioCalls.J(v) : MaxioCalls.Raw(e)),
                    async () => await ActiveOrNull(id, ct));
            }
            catch (BillingException e) when (e.MaxioStatus == 422)
            {
                // REMEDY: not on hold any more (another request resumed it): answer with what the re-read found.
                var again = await ReadSubscription(id, ct);
                if (!StateIs(again, "active", "trialing")) throw BillingException.Conflict(e.Reason);
            }
            return await ToDto(await LoadOwned(user, id, ct), ct);
        });

    private async Task<M.SubscriptionResponse?> OnHoldOrNull(int id, CancellationToken ct)
    {
        var s = await ReadSubscription(id, ct);
        return StateIs(s, "on_hold") ? new M.SubscriptionResponse { Subscription = s } : null;
    }

    private async Task<M.SubscriptionResponse?> ActiveOrNull(int id, CancellationToken ct)
    {
        var s = await ReadSubscription(id, ct);
        return StateIs(s, "active", "trialing") ? new M.SubscriptionResponse { Subscription = s } : null;
    }

    // =====================================================================================================
    // 5. Cancel / restart
    // =====================================================================================================

    public Task<SubscriptionDto> Cancel(string user, int id, CancellationToken ct) =>
        Exclusive($"sub:{id}", null, ct, async () =>
        {
            var sub = await LoadOwned(user, id, ct);
            if (StateIs(sub, "canceled")) return await ToDto(sub, ct);

            try
            {
                await Settle(() => _calls.Typed<M.SubscriptionResponse, Err.CancelSubscriptionError>(
                    () => _client.SubscriptionStatus.CancelSubscription(new R.SubscriptionStatus.CancelSubscriptionRequest
                    {
                        SubscriptionId = id,
                        Body = new M.CancellationRequest { Subscription = new M.CancellationOptions() },
                    }, cancellationToken: ct),
                    e => e.TryGetNoContent(out var nc) ? MaxioCalls.SafeString(nc)
                        : e.TryGetCancelSubscriptionErrorResponse(out var v) ? MaxioCalls.J(v) : MaxioCalls.Raw(e)),
                    async () =>
                    {
                        var s = await ReadSubscription(id, ct);
                        return StateIs(s, "canceled") ? new M.SubscriptionResponse { Subscription = s } : null;
                    });
            }
            catch (BillingException e) when (e.MaxioStatus == 422)
            {
                // REMEDY: already canceled: answer with what the re-read found.
                var again = await ReadSubscription(id, ct);
                if (!StateIs(again, "canceled")) throw;
            }
            return await ToDto(await LoadOwned(user, id, ct), ct);
        });

    public Task<SubscriptionDto> Restart(string user, int id, CancellationToken ct) =>
        Exclusive($"sub:{id}", null, ct, async () =>
        {
            var sub = await LoadOwned(user, id, ct);
            if (StateIs(sub, "active", "trialing")) return await ToDto(sub, ct);
            if (!StateIs(sub, "canceled"))
                throw BillingException.Conflict($"Only a cancelled subscription can be restarted; this one is {sub.State?.Value}.");

            try
            {
                await Settle(() => _calls.Typed<M.SubscriptionResponse, Err.ReactivateSubscriptionError>(
                    () => _client.SubscriptionStatus.ReactivateSubscription(new R.SubscriptionStatus.ReactivateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new M.ReactivateSubscriptionRequest { Resume = true, PreserveBalance = true },
                    }, cancellationToken: ct),
                    e => e.TryGetErrorListResponse1(out var v) ? MaxioCalls.J(v) : MaxioCalls.Raw(e)),
                    async () => await ActiveOrNull(id, ct));
            }
            catch (BillingException e) when (e.MaxioStatus == 422)
            {
                // REMEDY: already reactivated by another request: answer with what the re-read found.
                var again = await ReadSubscription(id, ct);
                if (!StateIs(again, "active", "trialing")) throw;
            }
            return await ToDto(await LoadOwned(user, id, ct), ct);
        });

    // =====================================================================================================
    // 6. Switch plan
    // =====================================================================================================

    public Task<SubscriptionDto> Switch(string user, int id, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw BillingException.BadRequest("planHandle is required.");
        return Exclusive($"sub:{id}", null, ct, async () =>
        {
            var sub = await LoadOwned(user, id, ct);
            var (offered, _) = await OfferedPlans(ct);
            var target = offered.FirstOrDefault(o => string.Equals(o.Product.Handle, planHandle, StringComparison.Ordinal))
                ?? throw BillingException.Invalid($"'{planHandle}' is not a plan that can be subscribed to.");
            if (sub.Product?.Id == target.Product.Id)
                throw BillingException.Conflict("The subscription is already on that plan.");

            async Task<M.SubscriptionResponse?> OnTarget()
            {
                var s = await ReadSubscription(id, ct);
                return s.Product?.Id == target.Product.Id ? new M.SubscriptionResponse { Subscription = s } : null;
            }

            Task<M.SubscriptionResponse> UpdateProduct() => _calls.Typed<M.SubscriptionResponse, Err.UpdateSubscriptionError>(
                () => _client.Subscriptions.UpdateSubscription(new R.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new M.UpdateSubscriptionRequest { Subscription = new M.UpdateSubscription { ProductHandle = target.Product.Handle } },
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var v) ? MaxioCalls.J(v) : MaxioCalls.Raw(e));

            Task<M.SubscriptionResponse> Migrate(bool preservePeriod) => _calls.Typed<M.SubscriptionResponse, Err.MigrateSubscriptionProductError>(
                () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new R.SubscriptionProducts.MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new M.SubscriptionProductMigrationRequest
                    {
                        Migration = new M.SubscriptionProductMigration
                        {
                            ProductHandle = target.Product.Handle,
                            PreservePeriod = preservePeriod,
                        },
                    },
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var v) ? MaxioCalls.J(v) : MaxioCalls.Raw(e));

            if (StateIs(sub, "active", "trialing"))
            {
                try
                {
                    try
                    {
                        await Settle(() => Migrate(true), OnTarget);
                    }
                    catch (BillingException e) when (e.MaxioStatus == 422
                        && e.Reason.Contains("prorated", StringComparison.OrdinalIgnoreCase))
                    {
                        // REMEDY: not eligible for a period-preserving migration: send it once more without it.
                        await Settle(() => Migrate(false), OnTarget);
                    }
                }
                catch (BillingException e) when (e.MaxioStatus == 422)
                {
                    // REMEDY: the subscription changed state meanwhile (cancelled): switch it the way a cancelled
                    // subscription is switched.
                    var again = await ReadSubscription(id, ct);
                    if (StateIs(again, "active", "trialing") || again.Product?.Id == target.Product.Id)
                    {
                        if (again.Product?.Id != target.Product.Id) throw;
                    }
                    else
                    {
                        await Settle(UpdateProduct, OnTarget);
                    }
                }
            }
            else
            {
                // Migration only accepts active/trialing subscriptions; a cancelled (or held, unpaid …) one is
                // moved by updating its product.
                await Settle(UpdateProduct, OnTarget);
            }
            return await ToDto(await LoadOwned(user, id, ct), ct);
        });
    }

    // =====================================================================================================
    // 7. Usage for a day
    // =====================================================================================================

    public async Task<UsageResponse> GetUsage(string user, int id, string? dateText, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw BillingException.BadRequest("date is required and must be a real calendar date in the form YYYY-MM-DD.");

        await LoadOwned(user, id, ct);

        var components = await _calls.Raw(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new R.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));

        var since = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        var result = new List<ComponentUsageDto>();
        var truncated = false;

        foreach (var c in components.Select(x => x.Component)
                     .Where(c => c?.ComponentId != null && c.Kind == E.ComponentKind.MeteredComponent))
        {
            var entries = new List<UsageEntryDto>();
            for (var page = 1; page <= MaxUsagePages; page++)
            {
                var usages = await _calls.Raw(() => _client.SubscriptionComponents.ListUsages(
                    new R.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = c!.ComponentId!.Value,
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = 200,
                    }, cancellationToken: ct));

                foreach (var u in usages.Select(x => x.Usage).Where(u => u != null))
                {
                    // Timestamps carry the site's own offset: the day is the one in that offset.
                    if (u!.CreatedAt is { } created && DateOnly.FromDateTime(created.DateTime) != date) continue;
                    entries.Add(new UsageEntryDto(u.Id, u.CreatedAt, QuantityOf(u), u.Memo));
                }
                if (usages.Count < 200) break;
                if (page == MaxUsagePages) truncated = true;
            }
            result.Add(new ComponentUsageDto(c!.ComponentId!.Value, c.Name, c.UnitName, entries.Sum(e => e.Quantity), entries));
        }
        return new UsageResponse(id, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
    }

    private static decimal QuantityOf(M.Usage u)
    {
        if (u.Quantity == null) return 0;
        if (u.Quantity.TryGetInt(out var i)) return i;
        if (u.Quantity.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // =====================================================================================================
    // 8. New plans (staff)
    // =====================================================================================================

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
            sb.Append(ch is >= 'a' and <= 'z' or >= '0' and <= '9' ? ch : '-');
        var slug = Regex.Replace(sb.ToString(), "-+", "-").Trim('-');
        return slug.Length == 0 ? "plan" : slug;
    }

    private async Task<int> EnsureBrandFamily(CatalogBrand brand, CancellationToken ct)
    {
        var handle = FamilyPrefix + brand.Id.ToString(CultureInfo.InvariantCulture);

        async Task<int?> Find()
        {
            var families = await _calls.Raw(() => _client.ProductFamilies.ListProductFamilies(
                new R.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct));
            return families.Select(f => f.ProductFamily)
                .FirstOrDefault(f => f != null && f.ArchivedAt == null && string.Equals(f.Handle, handle, StringComparison.Ordinal))?.Id;
        }

        var existing = await Find();
        if (existing != null) return existing.Value;

        try
        {
            var created = await _calls.Typed<M.ProductFamilyResponse, Err.CreateProductFamilyError>(
                () => _client.ProductFamilies.CreateProductFamily(new R.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new M.CreateProductFamilyRequest
                    {
                        ProductFamily = new M.CreateProductFamily { Name = brand.Brand, Handle = handle },
                    },
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var v) ? MaxioCalls.J(v) : MaxioCalls.Raw(e));
            return created.ProductFamily?.Id ?? throw new BillingException(502, "The billing system returned no product family.");
        }
        catch (BillingException e) when (e.MaxioStatus == 422 || e.OutcomeUnknown)
        {
            // REMEDY: the family's handle is taken (another request just made it, or this write's lost
            // connection did): answer with the family the re-read found.
            var again = await Find();
            if (again != null) return again.Value;
            throw;
        }
    }

    public async Task<PlanDto> CreatePlan(CreatePlanRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name)) throw BillingException.BadRequest("name is required.");
        if (request.Name.Length > 100) throw BillingException.BadRequest("name must be at most 100 characters.");
        if (request.MonthlyPrice is null) throw BillingException.BadRequest("monthlyPrice is required.");
        var price = request.MonthlyPrice.Value;
        if (price < 0 || decimal.Round(price, 2) != price)
            throw BillingException.Invalid("monthlyPrice must be zero or more with at most two decimal places.");

        // Cross-operation invariant: the brand must be one in the shop's catalog.
        var brands = await _brands.ListAsync(ct);
        CatalogBrand? brand = null;
        if (request.BrandId != null) brand = brands.FirstOrDefault(b => b.Id == request.BrandId);
        else if (!string.IsNullOrWhiteSpace(request.Brand))
            brand = brands.FirstOrDefault(b => string.Equals(b.Brand, request.Brand.Trim(), StringComparison.OrdinalIgnoreCase));
        else throw BillingException.BadRequest("brandId (or brand) is required.");
        if (brand == null) throw BillingException.Invalid("That brand is not in the shop's catalog.");

        var cents = (long)decimal.Round(price * 100m, 0);
        var handle = $"eshop-{brand.Id}-{Slug(request.Name)}";
        if (handle.Length > 80) handle = handle[..80].TrimEnd('-');
        var name = request.Name.Trim();

        return await Exclusive($"plan:{handle}", null, ct, async () =>
        {
            var familyId = await EnsureBrandFamily(brand, ct);

            Task<M.ProductResponse> Send(int fid) => _calls.Typed<M.ProductResponse, Err.CreateProductError>(
                () => _client.Products.CreateProduct(new R.Products.CreateProductRequest
                {
                    ProductFamilyId = fid.ToString(CultureInfo.InvariantCulture),
                    Body = new M.CreateOrUpdateProductRequest
                    {
                        Product = new M.CreateOrUpdateProduct
                        {
                            Name = name,
                            Handle = handle,
                            Description = $"{name} ({brand.Brand})",
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = E.IntervalUnit.Month,
                            RequireCreditCard = false,
                        },
                    },
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var v) ? MaxioCalls.J(v) : MaxioCalls.Raw(e));

            async Task<M.ProductResponse?> ByHandle()
            {
                try
                {
                    return await _calls.Raw(() => _client.Products.ReadProductByHandle(
                        new R.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct));
                }
                catch (BillingException e) when (e.MaxioStatus == 404) { return null; }
            }

            M.ProductResponse created;
            try
            {
                try
                {
                    created = await Settle(() => Send(familyId), ByHandle);
                }
                catch (BillingException e) when (e.MaxioStatus is 404 or 422
                    && e.Reason.Contains("family", StringComparison.OrdinalIgnoreCase))
                {
                    // REMEDY: the product family it depends on is missing: create (or re-read) it, send once more.
                    var fid = await EnsureBrandFamily(brand, ct);
                    created = await Settle(() => Send(fid), ByHandle);
                }
            }
            catch (BillingException e) when (e.MaxioStatus == 422
                && e.Reason.Contains("handle", StringComparison.OrdinalIgnoreCase))
            {
                // REMEDY: the plan already exists (an earlier identical request): answer with it when it is the
                // same plan, otherwise say the handle belongs to a different one.
                var existing = (await ByHandle())?.Product;
                if (existing != null && existing.PriceInCents == cents
                    && string.Equals(existing.Name, name, StringComparison.Ordinal)
                    && existing.ProductFamily?.Id == familyId)
                    created = new M.ProductResponse { Product = existing };
                else
                    throw BillingException.Conflict($"A different plan already uses the handle '{handle}'.");
            }

            var p = created.Product ?? throw new BillingException(502, "The billing system returned no plan.");
            return ToPlanDto(new Offered(p, brand.Id, brand.Brand));
        });
    }

    // =====================================================================================================
    // 9. Price in another currency (staff)
    // =====================================================================================================

    public async Task<CurrencyPriceDto> SetCurrencyPrice(int planId, CurrencyPriceRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Currency)) throw BillingException.BadRequest("currency is required.");
        if (request.Price is null) throw BillingException.BadRequest("price is required.");
        var currency = request.Currency.Trim().ToUpperInvariant();
        var price = request.Price.Value;
        if (price < 0 || decimal.Round(price, 2) != price)
            throw BillingException.Invalid("price must be zero or more with at most two decimal places.");

        // Cross-operation invariants: the plan is one this app offers; the currency is one the site has set up.
        var (offered, _) = await OfferedPlans(ct);
        var plan = offered.FirstOrDefault(o => o.Product.Id == planId) ?? throw BillingException.NotFound("Plan not found.");

        var site = (await _calls.Raw(() => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        var allowed = (site?.NonPrimaryCurrencies ?? []).Select(c => c.ToUpperInvariant()).ToList();
        if (string.Equals(site?.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw BillingException.Invalid($"{currency} is the plan's own currency.");
        if (!allowed.Contains(currency))
            throw BillingException.Invalid($"{currency} is not a currency the site is set up for. {(allowed.Count == 0 ? "The site has no additional currencies configured." : "Available: " + string.Join(", ", allowed) + ".")}");

        var pricePointId = plan.Product.DefaultProductPricePointId
            ?? throw new BillingException(502, "The plan has no default price point.");

        return await Exclusive($"plan-currency:{planId}:{currency}", null, ct, async () =>
        {
            async Task<M.CurrencyPrice?> FindExisting()
            {
                for (var page = 1; page <= 3; page++)
                {
                    var resp = await _calls.Raw(() => _client.ProductPricePoints.ListProductPricePoints(
                        new R.ProductPricePoints.ListProductPricePointsRequest
                        {
                            ProductId = planId,
                            CurrencyPrices = true,
                            Page = page,
                            PerPage = 200,
                        }, cancellationToken: ct));
                    var points = resp.PricePoints ?? [];
                    var hit = points.Where(pp => pp.Id == pricePointId)
                        .SelectMany(pp => pp.CurrencyPrices ?? [])
                        .FirstOrDefault(cp => string.Equals(cp.Currency, currency, StringComparison.OrdinalIgnoreCase));
                    if (hit != null) return hit;
                    if (points.Count < 200) return null;
                }
                throw new BillingException(502, "Could not find the plan's price point.");
            }

            Task<M.CurrencyPricesResponse> Update(int currencyPriceId) => _calls.Typed<M.CurrencyPricesResponse, Err.UpdateProductCurrencyPricesError>(
                () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new R.ProductPricePoints.UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new M.UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = [new M.UpdateCurrencyPrice { Id = currencyPriceId, Price = (double)price }],
                    },
                }, cancellationToken: ct),
                e => e.TryGetErrorArrayMapResponse1(out var v) ? MaxioCalls.J(v) : MaxioCalls.Raw(e));

            Task<M.CurrencyPricesResponse> Create() => _calls.Typed<M.CurrencyPricesResponse, Err.CreateProductCurrencyPricesError>(
                () => _client.ProductPricePoints.CreateProductCurrencyPrices(new R.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new M.CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices =
                        [
                            new M.CreateProductCurrencyPrice
                            {
                                Currency = currency,
                                Price = (int)decimal.Round(price, 0),
                                Role = E.CurrencyPriceRole.Baseline,
                            },
                        ],
                    },
                }, cancellationToken: ct),
                e => e.TryGetErrorArrayMapResponse1(out var v) ? MaxioCalls.J(v) : MaxioCalls.Raw(e));

            M.CurrencyPrice? existing = await FindExisting();
            if (existing?.Id != null)
            {
                await Update(existing.Id.Value);
            }
            else
            {
                try
                {
                    await Settle(Create, async () => await FindExisting() is { } ? new M.CurrencyPricesResponse { CurrencyPrices = [] } : null);
                }
                catch (BillingException e) when (e.MaxioStatus == 422)
                {
                    // REMEDY: a price in that currency already exists (made by another request): update it.
                    existing = await FindExisting();
                    if (existing?.Id == null) throw;
                    await Update(existing.Id.Value);
                }
                // The create model carries whole numbers only: set the exact price with an update.
                if (decimal.Round(price, 0) != price)
                {
                    existing = await FindExisting();
                    if (existing?.Id != null) await Update(existing.Id.Value);
                }
            }
            return new CurrencyPriceDto(planId, currency, price);
        });
    }

    // =====================================================================================================
    // 10. Next billing date (staff)
    // =====================================================================================================

    public async Task<SubscriptionDto> SetNextBillingDate(int id, string? text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text)) throw BillingException.BadRequest("nextBillingDate is required.");
        DateTimeOffset when;
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            when = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        else if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out when))
            throw BillingException.BadRequest("nextBillingDate must be a date (YYYY-MM-DD) or a timestamp.");
        if (when <= DateTimeOffset.UtcNow.AddMinutes(1))
            throw BillingException.Invalid("nextBillingDate must be in the future.");

        return await Exclusive($"sub:{id}", null, ct, async () =>
        {
            var sub = await ReadSubscription(id, ct);
            if (!await IsAppSubscription(sub, ct)) throw BillingException.NotFound("Subscription not found.");
            if (!StateIs(sub, "active", "trialing"))
                throw BillingException.Conflict($"A subscription that is {sub.State?.Value} is not billed on a date.");
            if (sub.CancelAtEndOfPeriod == true || sub.DelayedCancelAt != null)
                throw BillingException.Conflict("The subscription is set to cancel, so it will not be billed.");

            async Task<M.SubscriptionResponse?> Applied()
            {
                var s = await ReadSubscription(id, ct);
                return s.NextAssessmentAt is { } n && Math.Abs((n - when).TotalMinutes) < 1
                    ? new M.SubscriptionResponse { Subscription = s } : null;
            }

            await Settle(() => _calls.Typed<M.SubscriptionResponse, Err.UpdateSubscriptionError>(
                () => _client.Subscriptions.UpdateSubscription(new R.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new M.UpdateSubscriptionRequest { Subscription = new M.UpdateSubscription { NextBillingAt = when } },
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var v) ? MaxioCalls.J(v) : MaxioCalls.Raw(e)), Applied);

            return await ToDto(await ReadSubscription(id, ct), ct);
        });
    }

    private async Task<bool> IsAppSubscription(M.Subscription sub, CancellationToken ct)
    {
        var handle = sub.Product?.ProductFamily?.Handle;
        if (handle == null && sub.Product?.Id is { } pid)
        {
            var p = await _calls.Raw(() => _client.Products.ReadProduct(
                new R.Products.ReadProductRequest { ProductId = pid }, cancellationToken: ct));
            handle = p.Product?.ProductFamily?.Handle;
        }
        return sub.Customer?.Reference != null && handle != null && handle.StartsWith(FamilyPrefix, StringComparison.Ordinal);
    }
}
