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
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Everything the PublicApi does against Maxio. Every SDK call goes through <see cref="Call{T,TError}"/>,
/// which owns exception translation, and every handler runs inside <see cref="Bounded{T}"/>, which owns the
/// 60 s total budget. Writes are sent with MaxRetries = 0: this service owns the outcome of a write.
/// </summary>
public class MaxioBillingService
{
    private const int PerPage = 200;
    private const int MaxPlanPages = 25;
    private const int MaxOtherPages = 10;
    private static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(60);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly MaxioWriteClaims _claims;
    private readonly ILogger<MaxioBillingService> _log;

    public MaxioBillingService(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, MaxioWriteClaims claims, ILogger<MaxioBillingService> log)
    {
        _client = client;
        _brands = brands;
        _users = users;
        _claims = claims;
        _log = log;
    }

    // ------------------------------------------------------------------ plans

    public Task<PlansResult> ListPlansAsync(CancellationToken ct) =>
        Bounded(ct, async t => await LoadPlansAsync(t));

    public sealed record PlanEntry(Product Product, PlanDto Dto);

    private async Task<(List<PlanEntry> Plans, bool Complete)> LoadPlanEntriesAsync(CancellationToken ct)
    {
        var brands = (await _brands.ListAsync(ct)).Select(b => b.Brand).ToList();
        var plans = new List<PlanEntry>();
        var complete = false;
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var items = await Call<IReadOnlyList<ProductResponse>, RawError>(
                () => _client.Products.ListProducts(new Req.Products.ListProductsRequest { Page = page, PerPage = PerPage }, cancellationToken: ct),
                RawText);
            foreach (var p in items.Select(i => i.Product))
            {
                if (p == null || p.ArchivedAt != null) continue;
                if (p.RequireCreditCard == true) continue; // cannot be bought without card details (request_credit_card only asks)
                var family = p.ProductFamily?.Name;
                var brand = brands.FirstOrDefault(b => string.Equals(b, family, StringComparison.OrdinalIgnoreCase));
                if (brand == null || p.Id == null || string.IsNullOrEmpty(p.Handle)) continue;
                plans.Add(new PlanEntry(p, ToPlanDto(p, brand)));
            }
            if (items.Count < PerPage)
            {
                complete = true;
                break;
            }
        }
        return (plans, complete);
    }

    private async Task<PlansResult> LoadPlansAsync(CancellationToken ct)
    {
        var (plans, complete) = await LoadPlanEntriesAsync(ct);
        return new PlansResult(plans.Select(p => p.Dto).ToList(), complete);
    }

    /// <summary>Invariant I1/I3: a plan accepted by a write must be one the plans list returns.</summary>
    private async Task<PlanEntry> ResolveListedPlanAsync(string? handle, int? id, CancellationToken ct)
    {
        var (plans, complete) = await LoadPlanEntriesAsync(ct);
        var match = plans.FirstOrDefault(p => id != null
            ? p.Product.Id == id
            : string.Equals(p.Product.Handle, handle, StringComparison.Ordinal));
        if (match != null) return match;
        if (!complete) throw new BillingException(503, "The plan list is too large to verify the plan right now.");
        if (id != null) throw new BillingException(404, $"Plan {id} does not exist.");
        throw new BillingException(422, $"Plan '{handle}' is not available.");
    }

    private static PlanDto ToPlanDto(Product p, string brand) =>
        new(p.Id!.Value, p.Handle!, p.Name ?? p.Handle!, (p.PriceInCents ?? 0) / 100m, p.Interval, p.IntervalUnit?.ToString(), brand);

    // ---------------------------------------------------------------- subscribe

    public Task<SubscriptionDto> SubscribeAsync(string shopper, string? planHandle, CancellationToken ct) =>
        Bounded(ct, async t =>
        {
            if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
            var plan = await ResolveListedPlanAsync(planHandle.Trim(), null, t);

            await using var claim = await _claims.ClaimAsync($"subscribe:{shopper}", t);

            var customer = await FindCustomerAsync(shopper, t);
            var before = customer?.Id is int cid ? (await ListCustomerSubscriptionsAsync(cid, t)).Select(s => s.Id).ToHashSet() : new HashSet<int?>();

            var site = (await Call<SiteResponse, RawError>(() => _client.Sites.ReadSite(cancellationToken: t), RawText)).Site;
            var ri = site?.RelationshipInvoicingEnabled == true;

            var create = new CreateSubscription
            {
                ProductHandle = plan.Product.Handle,
                // No card details are taken: the shopper is invoiced.
                PaymentCollectionMethod = ri ? CollectionMethod.Remittance : CollectionMethod.Invoice,
            };
            if (customer != null)
            {
                create = create with { CustomerReference = shopper };
            }
            else
            {
                var user = await _users.FindByNameAsync(shopper);
                var email = user?.Email;
                if (string.IsNullOrWhiteSpace(email))
                    throw new BillingException(422, "Your account has no email address on file, so a billing customer cannot be created.");
                var local = (shopper.Contains('@') ? shopper[..shopper.IndexOf('@')] : shopper);
                create = create with
                {
                    CustomerAttributes = new CustomerAttributes
                    {
                        Reference = shopper,
                        Email = email,
                        FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                        LastName = "Shopper",
                    },
                };
            }

            Subscription created;
            try
            {
                created = (await Call<SubscriptionResponse, CreateSubscriptionError>(
                    () => _client.Subscriptions.CreateSubscription(
                        new Req.Subscriptions.CreateSubscriptionOperationRequest { Body = new CreateSubscriptionRequest { Subscription = create } },
                        NoRetry, t),
                    ListText<CreateSubscriptionError>(e => e.TryGetErrorListResponse1(out var v) ? v : null, e => e.TryGetRawError(out var r) ? r : null))).Subscription!;
            }
            catch (BillingUnavailableException)
            {
                // Settle the unknown outcome: look for a subscription that was not there before.
                created = await FindNewSubscriptionAsync(shopper, before, plan.Product.Handle!, t)
                    ?? throw new BillingUnavailableException("The billing system did not confirm the subscription. It may or may not have been created; check your subscriptions before retrying.", outcomeUnknown: true);
            }

            _log.LogInformation("Shopper {Shopper} subscribed to {Plan} as subscription {Id}", shopper, plan.Product.Handle, created.Id);
            return await DescribeAsync(created, t);
        });

    private async Task<Subscription?> FindNewSubscriptionAsync(string shopper, HashSet<int?> before, string handle, CancellationToken ct)
    {
        try
        {
            var customer = await FindCustomerAsync(shopper, ct);
            if (customer?.Id is not int id) return null;
            return (await ListCustomerSubscriptionsAsync(id, ct))
                .FirstOrDefault(s => !before.Contains(s.Id) && s.Product?.Handle == handle);
        }
        catch (BillingException)
        {
            return null;
        }
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            return (await Call<CustomerResponse, RawError>(
                () => _client.Customers.ReadCustomerByReference(new Req.Customers.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct),
                RawText)).Customer;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return null; // a genuine "no such customer" answer, never a parse failure
        }
    }

    private async Task<List<Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var list = await Call<IReadOnlyList<SubscriptionResponse>, RawError>(
            () => _client.Customers.ListCustomerSubscriptions(new Req.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct),
            RawText);
        return list.Select(s => s.Subscription).Where(s => s != null).Select(s => s!).ToList();
    }

    // -------------------------------------------------------------------- read

    public Task<SubscriptionDto> GetAsync(string shopper, int subscriptionId, CancellationToken ct) =>
        Bounded(ct, async t => await DescribeAsync(await LoadOwnedAsync(shopper, subscriptionId, t), t));

    private async Task<Subscription> ReadAsync(int id, CancellationToken ct) =>
        (await Call<SubscriptionResponse, RawError>(
            () => _client.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            RawText)).Subscription
        ?? throw new BillingException(502, "The billing system returned an empty subscription.");

    /// <summary>Invariant I5: the subscription must belong to the JWT caller; anything else is a 404.</summary>
    private async Task<Subscription> LoadOwnedAsync(string shopper, int id, CancellationToken ct)
    {
        Subscription sub;
        try
        {
            sub = await ReadAsync(id, ct);
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw NotFound(id);
        }
        if (!string.Equals(sub.Customer?.Reference, shopper, StringComparison.Ordinal)) throw NotFound(id);
        return sub;
    }

    private static BillingException NotFound(int id) => new(404, $"Subscription {id} was not found.");

    private async Task<SubscriptionDto> DescribeAsync(Subscription sub, CancellationToken ct)
    {
        if (sub.BalanceInCents == null)
            throw new BillingException(502, "The billing system did not report the subscription balance.");
        var paid = sub.BalanceInCents <= 0;
        if (paid && sub.Id is int id)
        {
            // On Relationship Invoicing sites what is owed lives on open invoices.
            var site = (await Call<SiteResponse, RawError>(() => _client.Sites.ReadSite(cancellationToken: ct), RawText)).Site;
            if (site?.RelationshipInvoicingEnabled == true) paid = !await HasOpenInvoiceDueAsync(id, ct);
        }
        return new SubscriptionDto(sub.Id ?? 0, sub.State?.ToString(), sub.Product?.Id, sub.Product?.Handle, sub.Product?.Name, paid,
            sub.BalanceInCents, sub.NextAssessmentAt, sub.CurrentPeriodEndsAt, sub.CanceledAt);
    }

    private async Task<bool> HasOpenInvoiceDueAsync(int subscriptionId, CancellationToken ct)
    {
        for (var page = 1; page <= MaxOtherPages; page++)
        {
            var response = await Call<ListInvoicesResponse, RawError>(
                () => _client.Invoices.ListInvoices(new Req.Invoices.ListInvoicesRequest
                {
                    SubscriptionId = subscriptionId,
                    Status = InvoiceStatus.Open,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct),
                RawText);
            var invoices = response.Invoices ?? [];
            if (invoices.Any(i => decimal.TryParse(i.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) ? due > 0 : true))
                return true;
            if (invoices.Count < PerPage) return false;
        }
        throw new BillingException(502, "Could not determine whether the subscription is paid.");
    }

    // ---------------------------------------------------------- state changes

    public Task<SubscriptionDto> PauseAsync(string shopper, int id, CancellationToken ct) =>
        StateChange(shopper, id, ct, "pause",
            sub =>
            {
                if (!(Is(sub, SubscriptionState.Active) || Is(sub, SubscriptionState.Trialing)))
                    throw new BillingException(409, $"A subscription in state '{sub.State}' cannot be paused.");
            },
            t => _client.SubscriptionStatus.PauseSubscription(new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, t),
            ListText<PauseSubscriptionError>(e => e.TryGetErrorListResponse1(out var v) ? v : null, e => e.TryGetRawError(out var r) ? r : null),
            sub => Is(sub, SubscriptionState.OnHold));

    public Task<SubscriptionDto> ResumeAsync(string shopper, int id, CancellationToken ct) =>
        StateChange(shopper, id, ct, "resume",
            sub =>
            {
                if (!Is(sub, SubscriptionState.OnHold))
                    throw new BillingException(409, $"Only a paused subscription can be resumed; this one is '{sub.State}'.");
            },
            t => _client.SubscriptionStatus.ResumeSubscription(new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, t),
            ListText<ResumeSubscriptionError>(e => e.TryGetErrorListResponse1(out var v) ? v : null, e => e.TryGetRawError(out var r) ? r : null),
            sub => !Is(sub, SubscriptionState.OnHold));

    public Task<SubscriptionDto> CancelAsync(string shopper, int id, CancellationToken ct) =>
        StateChange<CancelSubscriptionError>(shopper, id, ct, "cancel",
            sub =>
            {
                if (Is(sub, SubscriptionState.Canceled))
                    throw new BillingException(409, "The subscription is already cancelled.");
            },
            t => _client.SubscriptionStatus.CancelSubscription(new Req.SubscriptionStatus.CancelSubscriptionRequest
            {
                SubscriptionId = id,
                Body = new CancellationRequest { Subscription = new CancellationOptions() }, // immediate cancel
            }, NoRetry, t),
            e => e.TryGetCancelSubscriptionErrorResponse(out var c) ? c.ToString() : e.TryGetRawError(out var r) ? Trim(r.ReadAsString()) : null,
            sub => Is(sub, SubscriptionState.Canceled));

    public Task<SubscriptionDto> RestartAsync(string shopper, int id, CancellationToken ct) =>
        StateChange(shopper, id, ct, "restart",
            sub =>
            {
                if (!Is(sub, SubscriptionState.Canceled))
                    throw new BillingException(409, $"Only a cancelled subscription can be restarted; this one is '{sub.State}'.");
                if (sub.CancellationMethod == CancellationMethod.Dunning)
                    throw new BillingException(409, "This subscription was cancelled for non-payment, not by you, so it cannot be restarted here.");
            },
            t => ReactivateCall(id, t),
            ListText<ReactivateSubscriptionError>(e => e.TryGetErrorListResponse1(out var v) ? v : null, e => e.TryGetRawError(out var r) ? r : null),
            sub => !Is(sub, SubscriptionState.Canceled));

    private Task<SubscriptionResponse> ReactivateCall(int id, CancellationToken t) =>
        _client.SubscriptionStatus.ReactivateSubscription(new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            // continue the cancelled period when possible; a balance owed at cancellation stays owed
            Body = new ReactivateSubscriptionRequest { Resume = true, PreserveBalance = true },
        }, NoRetry, t);

    /// <summary>
    /// claim -> (owner check, state guard) -> write -> on a lost connection re-read and compare to the intended
    /// state -> re-read for the answer.
    /// </summary>
    private Task<SubscriptionDto> StateChange<TError>(string shopper, int id, CancellationToken ct, string action,
        Action<Subscription> guard, Func<CancellationToken, Task<SubscriptionResponse>> write,
        Func<TError, string?> detail, Func<Subscription, bool> landed) where TError : ApiError =>
        Bounded(ct, async t =>
        {
            var sub = await LoadOwnedAsync(shopper, id, t);
            guard(sub);
            await using var claim = await _claims.ClaimAsync($"sub:{id}", t);
            sub = await LoadOwnedAsync(shopper, id, t); // re-check under the claim
            guard(sub);
            var result = await WriteAndConfirm(id, () => write(t), detail, landed, t);
            _log.LogInformation("Shopper {Shopper} did '{Action}' on subscription {Id}: now {State}", shopper, action, id, result.State);
            return await DescribeAsync(result, t);
        });

    private async Task<Subscription> WriteAndConfirm<TError>(int id, Func<Task<SubscriptionResponse>> write,
        Func<TError, string?> detail, Func<Subscription, bool> landed, CancellationToken ct) where TError : ApiError
    {
        try
        {
            return (await Call(write, detail)).Subscription
                ?? throw new BillingException(502, "The billing system returned an empty subscription.");
        }
        catch (BillingUnavailableException)
        {
            var now = await ReadAsync(id, ct);
            if (landed(now)) return now;
            throw new BillingUnavailableException("The billing system did not confirm the change. It may or may not have been applied; check the subscription before retrying.", outcomeUnknown: true);
        }
    }

    // ------------------------------------------------------------------ switch

    public Task<SubscriptionDto> SwitchAsync(string shopper, int id, string? planHandle, CancellationToken ct) =>
        Bounded(ct, async t =>
        {
            if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
            await LoadOwnedAsync(shopper, id, t);
            var plan = await ResolveListedPlanAsync(planHandle.Trim(), null, t);
            var target = plan.Product.Handle!;

            await using var claim = await _claims.ClaimAsync($"sub:{id}", t);
            var sub = await LoadOwnedAsync(shopper, id, t);
            var sameProduct = sub.Product?.Handle == target;
            var running = Is(sub, SubscriptionState.Active) || Is(sub, SubscriptionState.Trialing);
            if (sameProduct && running) throw new BillingException(409, "The subscription is already on that plan.");

            // Migration only accepts an active or trialing subscription: bring the others back first.
            if (!running)
            {
                if (Is(sub, SubscriptionState.OnHold))
                {
                    sub = await WriteAndConfirm<ResumeSubscriptionError>(id,
                        () => _client.SubscriptionStatus.ResumeSubscription(new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, t),
                        ListText<ResumeSubscriptionError>(e => e.TryGetErrorListResponse1(out var v) ? v : null, e => e.TryGetRawError(out var r) ? r : null),
                        s => !Is(s, SubscriptionState.OnHold), t);
                }
                else if (Is(sub, SubscriptionState.Canceled) || Is(sub, SubscriptionState.Unpaid) || Is(sub, SubscriptionState.TrialEnded))
                {
                    sub = await WriteAndConfirm<ReactivateSubscriptionError>(id,
                        () => ReactivateCall(id, t),
                        ListText<ReactivateSubscriptionError>(e => e.TryGetErrorListResponse1(out var v) ? v : null, e => e.TryGetRawError(out var r) ? r : null),
                        s => !Is(s, SubscriptionState.Canceled), t);
                }
                else
                {
                    throw new BillingException(409, $"A subscription in state '{sub.State}' cannot be switched.");
                }
                sameProduct = sub.Product?.Handle == target;
            }

            if (!sameProduct)
            {
                try
                {
                    sub = await WriteAndConfirm<MigrateSubscriptionProductError>(id,
                        () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new Req.SubscriptionProducts.MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = target } },
                        }, NoRetry, t),
                        ListText<MigrateSubscriptionProductError>(e => e.TryGetErrorListResponse1(out var v) ? v : null, e => e.TryGetRawError(out var r) ? r : null),
                        s => s.Product?.Handle == target, t);
                }
                catch (BillingException ex) when (!running && ex is not BillingUnavailableException)
                {
                    throw new BillingException(ex.StatusCode,
                        $"The subscription was restarted on its current plan, but the switch failed: {ex.Message}", ex);
                }
            }

            var final = await ReadAsync(id, t);
            if (final.Product?.Handle != target || !(Is(final, SubscriptionState.Active) || Is(final, SubscriptionState.Trialing)))
                throw new BillingException(502, $"The subscription is '{final.State}' on plan '{final.Product?.Handle}' instead of active on '{target}'.");
            _log.LogInformation("Shopper {Shopper} switched subscription {Id} to {Plan}", shopper, id, target);
            return await DescribeAsync(final, t);
        });

    // ------------------------------------------------------------------- usage

    public Task<UsageDayDto> UsageAsync(string shopper, int id, string? dateText, CancellationToken ct) =>
        Bounded(ct, async t =>
        {
            if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw new BillingException(400, "date is required and must be a real date in the form YYYY-MM-DD.");
            var sub = await LoadOwnedAsync(shopper, id, t);
            var offset = (sub.CurrentPeriodEndsAt ?? sub.NextAssessmentAt)?.Offset ?? TimeSpan.Zero;
            var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), offset);
            var until = since.AddDays(1); // until_date is midnight: the day after the last day wanted

            var components = await Call<IReadOnlyList<SubscriptionComponentResponse>, RawError>(
                () => _client.SubscriptionComponents.ListSubscriptionComponents(new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t),
                RawText);
            var metered = components.Select(c => c.Component)
                .Where(c => c != null && c.Kind == ComponentKind.MeteredComponent && c.ArchivedAt == null && c.ComponentId != null)
                .Select(c => c!).ToList();

            var result = new List<UsageComponentDto>();
            var complete = true;
            foreach (var component in metered) // sequential: Maxio allows few concurrent calls per site
            {
                var entries = new List<UsageEntryDto>();
                var componentComplete = false;
                for (var page = 1; page <= MaxPlanPages; page++)
                {
                    var usages = await Call<IReadOnlyList<UsageResponse>, RawError>(
                        () => _client.SubscriptionComponents.ListUsages(new Req.SubscriptionComponents.ListUsagesRequest
                        {
                            SubscriptionIdOrReference = id,
                            ComponentId = component.ComponentId!.Value,
                            SinceDate = since,
                            UntilDate = until,
                            Page = page,
                            PerPage = PerPage,
                        }, cancellationToken: t),
                        RawText);
                    foreach (var u in usages.Select(x => x.Usage))
                    {
                        if (u?.CreatedAt is not DateTimeOffset created) continue;
                        if (DateOnly.FromDateTime(created.ToOffset(offset).DateTime) != day) continue;
                        var (text, number) = ReadQuantity(u.Quantity);
                        entries.Add(new UsageEntryDto(u.Id, text, number, u.Memo, created));
                    }
                    if (usages.Count < PerPage)
                    {
                        componentComplete = true;
                        break;
                    }
                }
                complete &= componentComplete;
                result.Add(new UsageComponentDto(component.ComponentId!.Value, component.Name, component.UnitName,
                    entries, entries.Where(e => e.Number != null).Sum(e => e.Number!.Value), entries.Any(e => e.Number == null),
                    componentComplete));
            }
            return new UsageDayDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, complete);
        });

    private static (string? Text, decimal? Number) ReadQuantity(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
    {
        if (q == null) return (null, null);
        if (q.TryGetInt(out var i)) return (i.ToString(CultureInfo.InvariantCulture), i);
        if (q.TryGetString(out var s))
            return (s, decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null);
        return (null, null);
    }

    // ------------------------------------------------------------- admin: plans

    public Task<PlanDto> CreatePlanAsync(string? name, decimal? monthlyPrice, string? brand, CancellationToken ct) =>
        Bounded(ct, async t =>
        {
            if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 100) throw new BillingException(400, "name is required (at most 100 characters).");
            if (monthlyPrice is null or <= 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice) throw new BillingException(400, "monthlyPrice must be positive with at most 2 decimals.");
            if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "brand is required.");

            // Invariant I2: the brand must be one of the shop's catalog brands.
            var catalogBrand = (await _brands.ListAsync(t)).Select(b => b.Brand)
                .FirstOrDefault(b => string.Equals(b, brand.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new BillingException(422, $"Brand '{brand.Trim()}' is not in the catalog.");
            var handle = Slug(catalogBrand) + "-" + Slug(name);
            if (handle.Length < 3 || handle.StartsWith('-')) throw new BillingException(400, "name must contain letters or digits.");

            await using var claim = await _claims.ClaimAsync($"plan:{catalogBrand.ToUpperInvariant()}", t);

            var families = await Call<IReadOnlyList<ProductFamilyResponse>, RawError>(
                () => _client.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: t), RawText);
            var family = families.Select(f => f.ProductFamily)
                .FirstOrDefault(f => f != null && f.ArchivedAt == null && string.Equals(f.Name, catalogBrand, StringComparison.OrdinalIgnoreCase));
            if (family?.Id == null)
            {
                family = (await Call<ProductFamilyResponse, CreateProductFamilyError>(
                    () => _client.ProductFamilies.CreateProductFamily(new Req.ProductFamilies.CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = catalogBrand } },
                    }, NoRetry, t),
                    ListText<CreateProductFamilyError>(e => e.TryGetErrorListResponse1(out var v) ? v : null, e => e.TryGetRawError(out var r) ? r : null))).ProductFamily;
            }
            if (family?.Id == null) throw new BillingException(502, "The billing system did not return the brand's product family.");

            var existing = await FindProductByHandleAsync(handle, t);
            if (existing != null) throw new BillingException(409, $"A plan named '{name.Trim()}' already exists for brand '{catalogBrand}'.");

            var create = new Req.Products.CreateProductRequest
            {
                ProductFamilyId = family.Id.Value.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name.Trim(),
                        Handle = handle,
                        Description = name.Trim(),
                        PriceInCents = (long)decimal.Round(monthlyPrice.Value * 100m),
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        RequireCreditCard = false,
                    },
                },
            };
            Product product;
            try
            {
                product = (await Call<ProductResponse, CreateProductError>(
                    () => _client.Products.CreateProduct(create, NoRetry, t),
                    ListText<CreateProductError>(e => e.TryGetErrorListResponse1(out var v) ? v : null, e => e.TryGetRawError(out var r) ? r : null))).Product
                    ?? throw new BillingException(502, "The billing system returned an empty plan.");
            }
            catch (BillingUnavailableException)
            {
                product = await FindProductByHandleAsync(handle, t)
                    ?? throw new BillingUnavailableException("The billing system did not confirm the plan. It may or may not have been created; list the plans before retrying.", outcomeUnknown: true);
            }
            _log.LogInformation("Created plan {Handle} (product {Id}) in brand {Brand}", product.Handle, product.Id, catalogBrand);
            return ToPlanDto(product, catalogBrand);
        });

    private async Task<Product?> FindProductByHandleAsync(string handle, CancellationToken ct)
    {
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var items = await Call<IReadOnlyList<ProductResponse>, RawError>(
                () => _client.Products.ListProducts(new Req.Products.ListProductsRequest { Page = page, PerPage = PerPage, IncludeArchived = true }, cancellationToken: ct), RawText);
            var hit = items.Select(i => i.Product).FirstOrDefault(p => p != null && string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return hit;
            if (items.Count < PerPage) return null;
        }
        throw new BillingException(503, "Too many plans to check for duplicates.");
    }

    public Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct) =>
        Bounded(ct, async t =>
        {
            if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$")) throw new BillingException(400, "currency must be a 3-letter code such as EUR.");
            if (price is null or <= 0) throw new BillingException(400, "price must be positive.");
            var code = currency.Trim().ToUpperInvariant();

            var plan = await ResolveListedPlanAsync(null, planId, t); // I3
            var site = (await Call<SiteResponse, RawError>(() => _client.Sites.ReadSite(cancellationToken: t), RawText)).Site;
            if (string.Equals(site?.Currency, code, StringComparison.OrdinalIgnoreCase))
                throw new BillingException(422, $"{code} is the site's own currency; the plan's monthly price already is the {code} price.");
            var allowed = site?.NonPrimaryCurrencies ?? [];
            if (!allowed.Contains(code, StringComparer.OrdinalIgnoreCase))
                throw new BillingException(422, $"Currency {code} is not enabled on the billing site. Enabled: {(allowed.Count == 0 ? "none" : string.Join(", ", allowed))}.");

            var defaultPricePointId = plan.Product.DefaultProductPricePointId
                ?? throw new BillingException(502, "The plan has no default price point.");

            await using var claim = await _claims.ClaimAsync($"currency:{planId}:{code}", t);

            CurrencyPrice? current = null;
            var found = false;
            for (var page = 1; page <= MaxOtherPages && !found; page++)
            {
                var points = await Call<ListProductPricePointsResponse, RawError>(
                    () => _client.ProductPricePoints.ListProductPricePoints(new Req.ProductPricePoints.ListProductPricePointsRequest
                    {
                        ProductId = planId,
                        CurrencyPrices = true,
                        Page = page,
                        PerPage = PerPage,
                    }, cancellationToken: t), RawText);
                var list = points.PricePoints;
                var point = list.FirstOrDefault(p => p.Id == defaultPricePointId);
                if (point != null)
                {
                    found = true;
                    current = point.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);
                }
                else if (list.Count < PerPage) break;
            }
            if (!found) throw new BillingException(502, "The plan's default price point was not found.");

            Func<Task<IReadOnlyList<CurrencyPrice>>> settle = async () =>
            {
                var points = await Call<ListProductPricePointsResponse, RawError>(
                    () => _client.ProductPricePoints.ListProductPricePoints(new Req.ProductPricePoints.ListProductPricePointsRequest
                    { ProductId = planId, CurrencyPrices = true, PerPage = PerPage }, cancellationToken: t), RawText);
                return points.PricePoints.FirstOrDefault(p => p.Id == defaultPricePointId)?.CurrencyPrices ?? [];
            };

            IReadOnlyList<CurrencyPrice> saved;
            try
            {
                if (current?.Id is int existingId)
                {
                    saved = (await Call<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                        () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new Req.ProductPricePoints.UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = defaultPricePointId,
                            Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = existingId, Price = (double)price.Value }] },
                        }, NoRetry, t),
                        CurrencyText<UpdateProductCurrencyPricesError>(e => e.TryGetErrorArrayMapResponse1(out var v) ? v.ToString() : null, e => e.TryGetRawError(out var r) ? r : null))).CurrencyPrices;
                }
                else
                {
                    saved = (await Call<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                        () => _client.ProductPricePoints.CreateProductCurrencyPrices(new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = defaultPricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = [new CreateProductCurrencyPrice { Currency = code, Price = (int)decimal.Round(price.Value), Role = CurrencyPriceRole.Baseline }],
                            },
                        }, NoRetry, t),
                        CurrencyText<CreateProductCurrencyPricesError>(e => e.TryGetErrorArrayMapResponse1(out var v) ? v.ToString() : null, e => e.TryGetRawError(out var r) ? r : null))).CurrencyPrices;
                    // The create record only takes a whole number: set the exact amount through the update call.
                    var made = saved.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
                    if (made?.Id is int madeId && decimal.Round(price.Value) != price.Value)
                    {
                        saved = (await Call<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                            () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new Req.ProductPricePoints.UpdateProductCurrencyPricesRequest
                            {
                                ProductPricePointId = defaultPricePointId,
                                Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = madeId, Price = (double)price.Value }] },
                            }, NoRetry, t),
                            CurrencyText<UpdateProductCurrencyPricesError>(e => e.TryGetErrorArrayMapResponse1(out var v) ? v.ToString() : null, e => e.TryGetRawError(out var r) ? r : null))).CurrencyPrices;
                    }
                }
            }
            catch (BillingUnavailableException)
            {
                saved = await settle();
                var hit = saved.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);
                if (hit?.Price != (double)price.Value)
                    throw new BillingUnavailableException("The billing system did not confirm the price. It may or may not have been saved; read the plan before retrying.", outcomeUnknown: true);
            }
            var result = saved.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase))
                ?? throw new BillingException(502, "The billing system did not return the saved price.");
            _log.LogInformation("Plan {PlanId} priced in {Currency}", planId, code);
            return new CurrencyPriceDto(planId, result.Currency ?? code, (decimal?)result.Price ?? price.Value);
        });

    // --------------------------------------------------- admin: next billing date

    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? dateText, CancellationToken ct) =>
        Bounded(ct, async t =>
        {
            if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw new BillingException(400, "date is required and must be a real date in the form YYYY-MM-DD.");

            Subscription sub;
            try { sub = await ReadAsync(id, t); }
            catch (BillingException ex) when (ex.StatusCode == 404) { throw NotFound(id); }
            if (!(Is(sub, SubscriptionState.Active) || Is(sub, SubscriptionState.Trialing)))
                throw new BillingException(409, $"The billing date of a subscription in state '{sub.State}' cannot be set.");
            var offset = (sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt)?.Offset ?? TimeSpan.Zero;
            var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
            if (day <= today) throw new BillingException(422, "The next billing date must be in the future.");

            await using var claim = await _claims.ClaimAsync($"sub:{id}", t);
            var when = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
            Subscription after;
            try
            {
                await Call<SubscriptionResponse, UpdateSubscriptionError>(
                    () => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = when } },
                    }, NoRetry, t),
                    ListText<UpdateSubscriptionError>(e => e.TryGetErrorListResponse1(out var v) ? v : null, e => e.TryGetRawError(out var r) ? r : null));
            }
            catch (BillingUnavailableException)
            {
                // settled by the re-read below
            }
            after = await ReadAsync(id, t);
            bool Landed(DateTimeOffset? d) => d != null && DateOnly.FromDateTime(d.Value.ToOffset(offset).DateTime) == day;
            if (!Landed(after.CurrentPeriodEndsAt) || (after.NextAssessmentAt != null && !Landed(after.NextAssessmentAt)))
                throw new BillingException(502, "The billing system did not move the billing date to the requested day.");
            _log.LogInformation("Subscription {Id} next billing date set to {Date}", id, day);
            return await DescribeAsync(after, t);
        });

    // ----------------------------------------------------------------- plumbing

    private static bool Is(Subscription s, SubscriptionState state) => s.State == state;

    private static string Slug(string s) =>
        Regex.Replace(s.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    private static string Trim(string s) => s.Length > 400 ? s[..400] : s;

    private static string? RawText(RawError e) => Trim(e.ReadAsString());

    private static Func<TError, string?> ListText<TError>(Func<TError, ErrorListResponse1?> list, Func<TError, RawError?> raw) =>
        e => list(e) is { } l ? string.Join("; ", l.Errors) : raw(e) is { } r ? Trim(r.ReadAsString()) : null;

    private static Func<TError, string?> CurrencyText<TError>(Func<TError, string?> typed, Func<TError, RawError?> raw) =>
        e => raw(e) is { } r ? Trim(r.ReadAsString()) : typed(e);

    private async Task<T> Bounded<T>(CancellationToken caller, Func<CancellationToken, Task<T>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(caller);
        cts.CancelAfter(TotalBudget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            throw new BillingUnavailableException("The billing system took too long to answer.", outcomeUnknown: false);
        }
    }

    private Task<T> Call<T, TError>(Func<Task<T>> call, Func<TError, string?> detail) => CallCore(call, detail);

    private async Task<T> CallCore<T, TError>(Func<Task<T>> call, Func<TError, string?> detail)
    {
        try
        {
            return await call();
        }
        catch (ApiException<TError> ex)
        {
            var text = detail(ex.Error);
            _log.LogWarning("Maxio answered {Status} for {Call}: {Text}", (int)ex.StatusCode, ex.RequestUri?.AbsolutePath, text);
            throw Translate((int)ex.StatusCode, text);
        }
        catch (ResponseDeserializationException ex)
        {
            _log.LogError(ex, "Maxio sent a body that could not be read (status {Status})", (int)ex.StatusCode);
            throw new BillingException(502, "The billing system sent a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            throw Translate((int)ex.StatusCode, null);
        }
        catch (SdkConnectionException ex)
        {
            _log.LogError(ex, "Maxio could not be reached or did not answer");
            throw new BillingUnavailableException("The billing system did not answer.", outcomeUnknown: false, ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials are missing or were refused");
            throw new BillingException(502, "The billing system is not available.", ex);
        }
    }

    private static BillingException Translate(int status, string? text)
    {
        var reason = string.IsNullOrWhiteSpace(text) ? null : text;
        return status switch
        {
            404 => new BillingException(404, "The billing system does not know that item."),
            401 or 403 => new BillingException(502, "The billing system is not available."),
            429 => new BillingException(503, "The billing system is busy. Try again shortly."),
            400 or 409 or 422 => new BillingException(status == 409 ? 409 : 422, reason ?? "The billing system rejected the request."),
            >= 400 and < 500 => new BillingException(422, reason ?? "The billing system rejected the request."),
            _ => new BillingException(502, "The billing system failed to handle the request."),
        };
    }
}

public sealed class BillingUnavailableException : BillingException
{
    public bool OutcomeUnknown { get; }

    public BillingUnavailableException(string message, bool outcomeUnknown, Exception? inner = null) : base(504, message, inner)
    {
        OutcomeUnknown = outcomeUnknown;
    }
}

public sealed record PlanDto(int Id, string Handle, string Name, decimal MonthlyPrice, int? Interval, string? IntervalUnit, string Brand);
public sealed record PlansResult(List<PlanDto> Plans, bool Complete);
public sealed record SubscriptionDto(int Id, string? State, int? PlanId, string? PlanHandle, string? PlanName, bool Paid,
    long? BalanceInCents, DateTimeOffset? NextBillingAt, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? CanceledAt);
public sealed record UsageEntryDto(long? Id, string? Quantity, decimal? Number, string? Memo, DateTimeOffset RecordedAt);
public sealed record UsageComponentDto(int ComponentId, string? Name, string? Unit, List<UsageEntryDto> Entries, decimal TotalQuantity, bool HasUnreadableQuantity, bool Complete);
public sealed record UsageDayDto(int SubscriptionId, string Date, List<UsageComponentDto> Components, bool Complete);
public sealed record CurrencyPriceDto(int PlanId, string Currency, decimal Price);
