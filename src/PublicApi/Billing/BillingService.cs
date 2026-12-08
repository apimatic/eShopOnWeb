using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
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
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, string? Description, decimal Price, string? Brand, string? Currency);

public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(int Id, string? State, int? PlanId, string? PlanHandle, string? PlanName,
    decimal Balance, DateTimeOffset? CurrentPeriodEndsAt, bool? Paid);

public record UsageEntryDto(long? Id, DateTimeOffset? CreatedAt, decimal Quantity, string? Memo);

public record ComponentUsageDto(int ComponentId, string? ComponentHandle, string? Name, decimal TotalQuantity,
    IReadOnlyList<UsageEntryDto> Usages, bool Truncated);

public record UsageDto(int SubscriptionId, DateOnly Date, IReadOnlyList<ComponentUsageDto> Components, bool ComponentsMayBeIncomplete);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

/// <summary>
/// Subscription billing on top of Maxio. Maxio is the system of record; the only local state is the claim table.
/// </summary>
public class BillingService
{
    private const int PerPage = 200;
    private const int MaxPlanPages = 25;
    private const int MaxInvoicePages = 10;
    private const int MaxUsagePages = 10;
    private const int DefaultListSize = 20;

    private readonly MaxioGateway _gw;
    private readonly ClaimStore _claims;
    private readonly CatalogContext _catalog;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioGateway gateway, ClaimStore claims, CatalogContext catalog,
        UserManager<ApplicationUser> users, ILogger<BillingService> logger)
    {
        _gw = gateway;
        _claims = claims;
        _catalog = catalog;
        _users = users;
        _logger = logger;
    }

    // ------------------------------------------------------------------ plans

    public Task<PlanListDto> ListPlansAsync(CancellationToken ct) =>
        _gw.BoundedAsync(ct, async t =>
        {
            var (plans, truncated) = await OfferedPlansAsync(t);
            return new PlanListDto(plans.Select(ToDto).ToList(), truncated);
        });

    private async Task<(List<Product> Plans, bool Truncated)> OfferedPlansAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var batch = await _gw.CallRawAsync("ListProducts",
                t => _gw.Client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PerPage }, cancellationToken: t), ct);
            all.AddRange(batch.Select(b => b.Product).Where(p => p != null)!);
            if (batch.Count < PerPage)
                return (all.Where(IsOffered).ToList(), false);
        }
        return (all.Where(IsOffered).ToList(), true);
    }

    private static bool IsOffered(Product p) => p.ArchivedAt == null && !string.IsNullOrEmpty(p.Handle);

    private static PlanDto ToDto(Product p) => new(
        p.Id ?? 0, p.Handle ?? string.Empty, p.Name ?? string.Empty, p.Description,
        (p.PriceInCents ?? 0) / 100m, p.ProductFamily?.Name, null);

    private async Task<Product> RequireOfferedPlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "The plan handle is required.");
        var (plans, truncated) = await OfferedPlansAsync(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan != null) return plan;
        if (truncated)
            throw new BillingException(503, "Cannot determine whether the plan is offered right now.");
        throw new BillingException(404, $"Plan '{handle}' is not one of the plans on offer.");
    }

    // ------------------------------------------------------------ subscribing

    public Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, CancellationToken ct) =>
        _gw.BoundedAsync(ct, async t =>
        {
            var plan = await RequireOfferedPlanAsync(planHandle, t);
            var key = $"subscribe:{userName}:{plan.Handle}";
            await _claims.ClaimAsync(key, "A subscription to this plan is already being created for you.", t);
            try
            {
                var customerId = await EnsureCustomerAsync(userName, t);
                var reference = Guid.NewGuid().ToString("N");
                var body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customerId,
                        Reference = reference,
                        // no card details: the shopper is invoiced instead of charged to a stored card
                        PaymentCollectionMethod = CollectionMethod.Remittance,
                    },
                };
                var created = await _gw.CallAsync<SubscriptionResponse, MaxioAdvancedBilling.Errors.CreateSubscriptionError>(
                    "CreateSubscription",
                    c => _gw.Client.Subscriptions.CreateSubscription(
                        new CreateSubscriptionOperationRequest { Body = body }, MaxioGateway.NoRetry, c),
                    e => e.TryGetErrorListResponse1(out var l) ? MaxioGateway.Join(l.Errors) : RawText(e),
                    t,
                    reconcile: async c =>
                    {
                        var found = await FindByReferenceAsync(reference, c);
                        return found != null && found.Subscription?.Customer?.Reference == userName ? found : null;
                    },
                    markUnknown: () => _claims.SetStateAsync(key, ClaimStates.Unknown, reference));
                await _claims.ReleaseAsync(key);
                return ToDto(created.Subscription!, null);
            }
            catch (BillingException)
            {
                // an unknown outcome keeps its claim (state Unknown, expires by lease); a refusal releases it
                var row = await _catalog.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, CancellationToken.None);
                if (row == null || row.State != ClaimStates.Unknown) await _claims.ReleaseAsync(key);
                throw;
            }
        });

    private async Task<SubscriptionResponse?> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            return await _gw.CallAsync<SubscriptionResponse, MaxioAdvancedBilling.Errors.FindSubscriptionError>(
                "FindSubscription",
                c => _gw.Client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: c),
                e => RawText(e), ct);
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    private static string RawText(ApiError e) => e.TryGetRawError(out var raw) ? MaxioGateway.Describe(raw) : string.Empty;

    /// <summary>Finds the Maxio customer whose reference is the user name, creating it when absent.</summary>
    private async Task<int> EnsureCustomerAsync(string userName, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(userName, ct);
        if (existing != null) return existing.Value;

        var key = $"customer:{userName}";
        try
        {
            await _claims.ClaimAsync(key, "Your billing account is being created.", ct);
        }
        catch (BillingException ex) when (ex.StatusCode == 409)
        {
            // another request is creating it: wait for it instead of creating a second one
            for (var i = 0; i < 5; i++)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
                var made = await FindCustomerAsync(userName, ct);
                if (made != null) return made.Value;
            }
            throw;
        }

        try
        {
            var again = await FindCustomerAsync(userName, ct);
            if (again != null) return again.Value;

            var user = await _users.FindByNameAsync(userName);
            var email = user?.Email ?? (userName.Contains('@') ? userName : userName + "@example.com");
            var first = Regex.Replace(email.Split('@')[0], "[^A-Za-z0-9]", " ").Trim();
            if (first.Length == 0) first = "Shopper";
            var created = await _gw.CallAsync<CustomerResponse, MaxioAdvancedBilling.Errors.CreateCustomerError>(
                "CreateCustomer",
                c => _gw.Client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = first, LastName = "Shopper", Email = email, Reference = userName },
                    },
                }, MaxioGateway.NoRetry, c),
                e => e.TryGetCustomerErrorResponse1(out var b) ? MaxioGateway.Json(b) : RawText(e),
                ct,
                reconcile: async c =>
                {
                    var id = await FindCustomerAsync(userName, c);
                    return id == null ? null : new CustomerResponse { Customer = new Customer { Id = id, Reference = userName } };
                },
                markUnknown: () => _claims.SetStateAsync(key, ClaimStates.Unknown));
            await _claims.ReleaseAsync(key);
            return created.Customer?.Id ?? throw new BillingException(502, "Billing system error.");
        }
        catch (BillingException)
        {
            var row = await _catalog.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, CancellationToken.None);
            if (row == null || row.State != ClaimStates.Unknown) await _claims.ReleaseAsync(key);
            throw;
        }
    }

    private async Task<int?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _gw.CallRawAsync("ReadCustomerByReference",
                c => _gw.Client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: c), ct);
            return r.Customer?.Reference == reference ? r.Customer.Id : null;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    // --------------------------------------------------- reading / ownership

    private async Task<Subscription> OwnedAsync(string userName, int id, CancellationToken ct)
    {
        Subscription? sub;
        try
        {
            sub = (await _gw.CallRawAsync("ReadSubscription",
                c => _gw.Client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: c), ct)).Subscription;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw new BillingException(404, "Subscription not found.");
        }
        // someone else's subscription is answered exactly like a missing one
        if (sub == null || !string.Equals(sub.Customer?.Reference, userName, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private static SubscriptionDto ToDto(Subscription s, bool? paid) => new(
        s.Id ?? 0, s.State?.Value, s.Product?.Id, s.Product?.Handle, s.Product?.Name,
        (s.BalanceInCents ?? 0) / 100m, s.CurrentPeriodEndsAt, paid);

    public Task<SubscriptionDto> GetAsync(string userName, int id, CancellationToken ct) =>
        _gw.BoundedAsync(ct, async t =>
        {
            var sub = await OwnedAsync(userName, id, t);
            return ToDto(sub, await IsPaidAsync(sub, t));
        });

    /// <summary>true when the shopper owes nothing on the subscription.</summary>
    private async Task<bool> IsPaidAsync(Subscription sub, CancellationToken ct)
    {
        if (sub.BalanceInCents > 0) return false;
        if (sub.State == SubscriptionState.PastDue || sub.State == SubscriptionState.Unpaid ||
            sub.State == SubscriptionState.SoftFailure || sub.State == SubscriptionState.Suspended)
            return false;

        foreach (var status in new[] { InvoiceStatus.Open, InvoiceStatus.Processing })
        {
            var finished = false;
            for (var page = 1; page <= MaxInvoicePages && !finished; page++)
            {
                var res = await _gw.CallRawAsync("ListInvoices",
                    c => _gw.Client.Invoices.ListInvoices(new ListInvoicesRequest
                    {
                        SubscriptionId = sub.Id,
                        Status = status,
                        Page = page,
                        PerPage = PerPage,
                    }, cancellationToken: c), ct);
                var invoices = res.Invoices ?? Array.Empty<Invoice>();
                foreach (var inv in invoices)
                {
                    if (decimal.TryParse(inv.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var due) && due > 0)
                        return false;
                }
                finished = invoices.Count < PerPage;
                if (!finished && page == MaxInvoicePages)
                    throw new BillingException(503, "Cannot determine the paid status right now.");
            }
        }
        return true;
    }

    // ------------------------------------------------- state changes (4, 5)

    public Task<SubscriptionDto> PauseAsync(string userName, int id, CancellationToken ct) =>
        ChangeStateAsync(userName, id, "PauseSubscription", s => s.State != SubscriptionState.OnHold ? null : "The subscription is already paused.",
            (c) => _gw.CallAsync<SubscriptionResponse, MaxioAdvancedBilling.Errors.PauseSubscriptionError>("PauseSubscription",
                t => _gw.Client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id, Body = new PauseRequest() }, MaxioGateway.NoRetry, t),
                e => e.TryGetErrorListResponse1(out var l) ? MaxioGateway.Join(l.Errors) : RawText(e), c.Ct, c.Reconcile, c.MarkUnknown),
            s => s.State == SubscriptionState.OnHold, ct);

    public Task<SubscriptionDto> ResumeAsync(string userName, int id, CancellationToken ct) =>
        ChangeStateAsync(userName, id, "ResumeSubscription", s => s.State == SubscriptionState.OnHold ? null : "Only a paused subscription can be resumed.",
            (c) => _gw.CallAsync<SubscriptionResponse, MaxioAdvancedBilling.Errors.ResumeSubscriptionError>("ResumeSubscription",
                t => _gw.Client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, MaxioGateway.NoRetry, t),
                e => e.TryGetErrorListResponse1(out var l) ? MaxioGateway.Join(l.Errors) : RawText(e), c.Ct, c.Reconcile, c.MarkUnknown),
            s => s.State != SubscriptionState.OnHold, ct);

    public Task<SubscriptionDto> CancelAsync(string userName, int id, CancellationToken ct) =>
        ChangeStateAsync(userName, id, "CancelSubscription", s => s.State == SubscriptionState.Canceled ? "The subscription is already cancelled." : null,
            (c) => _gw.CallAsync<SubscriptionResponse, MaxioAdvancedBilling.Errors.CancelSubscriptionError>("CancelSubscription",
                t => _gw.Client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
                {
                    SubscriptionId = id,
                    Body = new CancellationRequest { Subscription = new CancellationOptions() },
                }, MaxioGateway.NoRetry, t),
                e => e.TryGetCancelSubscriptionErrorResponse(out var b)
                    ? (b.TryGetErrorListResponse1(out var l) ? MaxioGateway.Join(l.Errors) : MaxioGateway.Json(b))
                    : RawText(e), c.Ct, c.Reconcile, c.MarkUnknown),
            s => s.State == SubscriptionState.Canceled, ct);

    public Task<SubscriptionDto> RestartAsync(string userName, int id, CancellationToken ct) =>
        ChangeStateAsync(userName, id, "ReactivateSubscription",
            s => s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Unpaid || s.State == SubscriptionState.TrialEnded
                ? null : "Only a cancelled subscription can be restarted.",
            (c) => _gw.CallAsync<SubscriptionResponse, MaxioAdvancedBilling.Errors.ReactivateSubscriptionError>("ReactivateSubscription",
                t => _gw.Client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new ReactivateSubscriptionRequest { Resume = Resume.Bool(true) },
                }, MaxioGateway.NoRetry, t),
                e => e.TryGetErrorListResponse1(out var l) ? MaxioGateway.Join(l.Errors) : RawText(e), c.Ct, c.Reconcile, c.MarkUnknown),
            s => s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Unpaid && s.State != SubscriptionState.TrialEnded, ct);

    public sealed record CallContext(CancellationToken Ct, Func<CancellationToken, Task<SubscriptionResponse?>> Reconcile, Func<Task> MarkUnknown);

    /// <summary>
    /// own → check state → claim → SDK write → (re-read when unknown) → release.
    /// </summary>
    private Task<SubscriptionDto> ChangeStateAsync(string userName, int id, string operation,
        Func<Subscription, string?> precondition,
        Func<CallContext, Task<SubscriptionResponse>> write,
        Func<Subscription, bool> reached, CancellationToken ct) =>
        _gw.BoundedAsync(ct, async t =>
        {
            var sub = await OwnedAsync(userName, id, t);
            var refusal = precondition(sub);
            if (refusal != null) throw new BillingException(409, refusal);
            return await GuardedWriteAsync(id, operation, t, async key =>
            {
                var response = await write(new CallContext(t, c => ReReadIfAsync(id, reached, c), () => _claims.SetStateAsync(key, ClaimStates.Unknown)));
                return ToDto(response.Subscription!, null);
            });
        });

    private async Task<SubscriptionResponse?> ReReadIfAsync(int id, Func<Subscription, bool> reached, CancellationToken ct)
    {
        var r = await _gw.CallRawAsync("ReadSubscription",
            c => _gw.Client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: c), ct);
        return r.Subscription != null && reached(r.Subscription) ? new SubscriptionResponse { Subscription = r.Subscription } : null;
    }

    /// <summary>One in-flight change per subscription: claim, run, release (an unknown outcome keeps its claim).</summary>
    private async Task<T> GuardedWriteAsync<T>(int subscriptionId, string operation, CancellationToken ct, Func<string, Task<T>> run)
    {
        var key = $"status:{subscriptionId}";
        await _claims.ClaimAsync(key, "Another change to this subscription is in progress.", ct);
        try
        {
            var result = await run(key);
            await _claims.ReleaseAsync(key);
            return result;
        }
        catch (BillingException)
        {
            var row = await _catalog.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, CancellationToken.None);
            if (row == null || row.State != ClaimStates.Unknown) await _claims.ReleaseAsync(key);
            throw;
        }
        catch (Exception)
        {
            await _claims.ReleaseAsync(key);
            throw;
        }
    }

    // ------------------------------------------------------------ switching

    public Task<SubscriptionDto> SwitchAsync(string userName, int id, string? planHandle, CancellationToken ct) =>
        _gw.BoundedAsync(ct, async t =>
        {
            var sub = await OwnedAsync(userName, id, t);
            var plan = await RequireOfferedPlanAsync(planHandle, t);
            if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.Ordinal))
                throw new BillingException(409, "The subscription is already on that plan.");

            return await GuardedWriteAsync(id, "SwitchPlan", t, async key =>
            {
                Task<SubscriptionResponse?> Reconcile(CancellationToken c) => ReReadIfAsync(id,
                    s => string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal), c);
                Task MarkUnknown() => _claims.SetStateAsync(key, ClaimStates.Unknown);

                SubscriptionResponse response;
                if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing)
                {
                    response = await _gw.CallAsync<SubscriptionResponse, MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError>(
                        "MigrateSubscriptionProduct",
                        c => _gw.Client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle },
                            },
                        }, MaxioGateway.NoRetry, c),
                        e => e.TryGetErrorListResponse1(out var l) ? MaxioGateway.Join(l.Errors) : RawText(e), t, Reconcile, MarkUnknown);
                }
                else
                {
                    // migration only accepts active/trialing subscriptions (cancelled, on hold, past due ...)
                    response = await _gw.CallAsync<SubscriptionResponse, MaxioAdvancedBilling.Errors.UpdateSubscriptionError>(
                        "UpdateSubscription(product)",
                        c => _gw.Client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } },
                        }, MaxioGateway.NoRetry, c),
                        e => e.TryGetErrorListResponse1(out var l) ? MaxioGateway.Join(l.Errors) : RawText(e), t, Reconcile, MarkUnknown);
                }

                // confirm the shopper is on the new plan
                var confirmed = await ReReadIfAsync(id, s => string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal), t);
                if (confirmed == null)
                    throw new BillingException(502, "The billing system did not put the subscription on the new plan.");
                return ToDto(confirmed.Subscription!, null);
            });
        });

    // ---------------------------------------------------------------- usage

    public Task<UsageDto> UsageAsync(string userName, int id, DateOnly date, CancellationToken ct) =>
        _gw.BoundedAsync(ct, async t =>
        {
            await OwnedAsync(userName, id, t);

            var comps = await _gw.CallRawAsync("ListSubscriptionComponents",
                c => _gw.Client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: c), t);
            var metered = comps.Select(x => x.Component)
                .Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent).ToList();

            var result = new List<ComponentUsageDto>();
            // one component after the other: Maxio allows few concurrent calls per site
            foreach (var comp in metered)
            {
                var usages = new List<UsageEntryDto>();
                var truncated = false;
                var from = new DateTimeOffset(date.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                var until = new DateTimeOffset(date.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                for (var page = 1; ; page++)
                {
                    var batch = await _gw.CallRawAsync("ListUsages",
                        c => _gw.Client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                        {
                            SubscriptionIdOrReference = id,
                            ComponentId = comp!.ComponentId!.Value,
                            SinceDate = from,
                            UntilDate = until,
                            Page = page,
                            PerPage = PerPage,
                        }, cancellationToken: c), t);
                    foreach (var u in batch.Select(b => b.Usage).Where(u => u != null))
                    {
                        // the day is the shop's (Maxio site) calendar day: the offset Maxio returned
                        if (u!.CreatedAt != null && DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) == date)
                            usages.Add(new UsageEntryDto(u.Id, u.CreatedAt, QuantityOf(u.Quantity), u.Memo));
                    }
                    if (batch.Count < PerPage) break;
                    if (page >= MaxUsagePages) { truncated = true; break; }
                }
                result.Add(new ComponentUsageDto(comp!.ComponentId!.Value, comp.ComponentHandle, comp.Name,
                    usages.Sum(u => u.Quantity), usages, truncated));
            }
            return new UsageDto(id, date, result, comps.Count >= DefaultListSize);
        });

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ------------------------------------------------------------- staff: plans

    public Task<PlanDto> AddPlanAsync(string? name, decimal price, string? brand, CancellationToken ct) =>
        _gw.BoundedAsync(ct, async t =>
        {
            if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "The plan name is required.");
            var cents = ToCents(price);
            if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "The brand is required.");

            // the brand must be one of the shop's catalog brands (the catalog spelling is used)
            var brands = await _catalog.CatalogBrands.AsNoTracking().ToListAsync(t);
            var match = brands.FirstOrDefault(b => string.Equals(b.Brand, brand.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match == null)
                throw new BillingException(422, $"'{brand}' is not one of the catalog brands: {string.Join(", ", brands.Select(b => b.Brand))}.");

            var handle = Slug(name);
            if (handle.Length == 0) throw new BillingException(400, "The plan name must contain letters or digits.");
            var key = $"plan:{handle}";
            await _claims.ClaimAsync(key, $"A plan named '{name}' is already being created or exists.", t);
            try
            {
                var familyId = await EnsureFamilyAsync(match.Brand, t);
                var trimmed = name.Trim();
                var created = await _gw.CallAsync<ProductResponse, MaxioAdvancedBilling.Errors.CreateProductError>(
                    "CreateProduct",
                    c => _gw.Client.Products.CreateProduct(new CreateProductRequest
                    {
                        ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = trimmed,
                                Description = trimmed,
                                Handle = handle,
                                PriceInCents = cents,
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                                RequireCreditCard = false,
                            },
                        },
                    }, MaxioGateway.NoRetry, c),
                    e => e.TryGetErrorListResponse1(out var l) ? MaxioGateway.Join(l.Errors) : RawText(e),
                    t,
                    reconcile: async c =>
                    {
                        try
                        {
                            var found = await _gw.CallRawAsync("ReadProductByHandle",
                                x => _gw.Client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: x), c);
                            var p = found.Product;
                            return p != null && p.Name == trimmed && p.PriceInCents == cents ? found : null;
                        }
                        catch (BillingException ex) when (ex.StatusCode == 404) { return null; }
                    },
                    markUnknown: () => _claims.SetStateAsync(key, ClaimStates.Unknown));
                await _claims.SetStateAsync(key, ClaimStates.Done, handle);
                return ToDto(created.Product!);
            }
            catch (BillingException)
            {
                var row = await _catalog.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, CancellationToken.None);
                if (row == null || row.State != ClaimStates.Unknown) await _claims.ReleaseAsync(key);
                throw;
            }
        });

    private async Task<int> EnsureFamilyAsync(string brand, CancellationToken ct)
    {
        var handle = Slug(brand);
        var families = await _gw.CallRawAsync("ListProductFamilies",
            c => _gw.Client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: c), ct);
        var found = families.Select(f => f.ProductFamily)
            .FirstOrDefault(f => f != null && (string.Equals(f.Handle, handle, StringComparison.Ordinal) ||
                                               string.Equals(f.Name, brand, StringComparison.OrdinalIgnoreCase)));
        if (found?.Id != null) return found.Id.Value;
        if (families.Count >= DefaultListSize)
            throw new BillingException(503, "Cannot determine whether the brand already has a product family.");

        var created = await _gw.CallAsync<ProductFamilyResponse, MaxioAdvancedBilling.Errors.CreateProductFamilyError>(
            "CreateProductFamily",
            c => _gw.Client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand, Handle = handle } },
            }, MaxioGateway.NoRetry, c),
            e => e.TryGetErrorListResponse1(out var l) ? MaxioGateway.Join(l.Errors) : RawText(e),
            ct,
            reconcile: async c =>
            {
                var again = await _gw.CallRawAsync("ListProductFamilies",
                    x => _gw.Client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: x), c);
                return again.FirstOrDefault(f => f.ProductFamily?.Handle == handle);
            });
        return created.ProductFamily?.Id ?? throw new BillingException(502, "Billing system error.");
    }

    private static long ToCents(decimal price)
    {
        if (price <= 0) throw new BillingException(400, "The price must be greater than zero.");
        if (decimal.Round(price, 2) != price) throw new BillingException(400, "The price can have at most two decimals.");
        return (long)(price * 100m);
    }

    private static string Slug(string value) =>
        Regex.Replace(value.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    // ------------------------------------------------ staff: currency prices

    public Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, string? currency, decimal price, CancellationToken ct) =>
        _gw.BoundedAsync(ct, async t =>
        {
            if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
                throw new BillingException(400, "The currency must be a three-letter ISO 4217 code.");
            var code = currency.Trim().ToUpperInvariant();
            ToCents(price);

            var product = (await _gw.CallRawAsync("ReadProduct",
                c => _gw.Client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: c), t)).Product;
            if (product == null || !IsOffered(product) || product.DefaultProductPricePointId == null)
                throw new BillingException(404, $"Plan {planId} was not found.");
            var pricePointId = product.DefaultProductPricePointId.Value;

            var key = $"currency:{planId}:{code}";
            await _claims.ClaimAsync(key, "A price in this currency is already being set for this plan.", t);
            try
            {
                var existing = await ReadCurrencyPricesAsync(planId, pricePointId, t);
                var current = existing.FirstOrDefault(p => string.Equals(p.Currency, code, StringComparison.OrdinalIgnoreCase));
                var wanted = (double)price;

                if (current?.Id != null)
                {
                    await _gw.CallAsync<CurrencyPricesResponse, MaxioAdvancedBilling.Errors.UpdateProductCurrencyPricesError>(
                        "UpdateProductCurrencyPrices",
                        c => _gw.Client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = current.Id.Value, Price = wanted } },
                            },
                        }, MaxioGateway.NoRetry, c),
                        e => e.TryGetErrorArrayMapResponse1(out var m) ? MaxioGateway.FlatMap(m.Errors) : RawText(e), t,
                        reconcile: async c => PriceIs(await ReadCurrencyPricesAsync(planId, pricePointId, c), code, price)
                            ? new CurrencyPricesResponse { CurrencyPrices = new List<CurrencyPrice>() } : null,
                        markUnknown: () => _claims.SetStateAsync(key, ClaimStates.Unknown));
                }
                else
                {
                    await _gw.CallAsync<CurrencyPricesResponse, MaxioAdvancedBilling.Errors.CreateProductCurrencyPricesError>(
                        "CreateProductCurrencyPrices",
                        c => _gw.Client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = new[]
                                {
                                    new CreateProductCurrencyPrice { Currency = code, Price = (int)price, Role = CurrencyPriceRole.Baseline },
                                },
                            },
                        }, MaxioGateway.NoRetry, c),
                        e => e.TryGetErrorArrayMapResponse1(out var m) ? MaxioGateway.FlatMap(m.Errors) : RawText(e), t,
                        reconcile: async c => PriceIs(await ReadCurrencyPricesAsync(planId, pricePointId, c), code, price)
                            ? new CurrencyPricesResponse { CurrencyPrices = new List<CurrencyPrice>() } : null,
                        markUnknown: () => _claims.SetStateAsync(key, ClaimStates.Unknown));
                }

                // read back: the stored value is the truth (the create call takes a whole number)
                var stored = await ReadCurrencyPricesAsync(planId, pricePointId, t);
                var row = stored.FirstOrDefault(p => string.Equals(p.Currency, code, StringComparison.OrdinalIgnoreCase));
                if (row == null)
                    throw new BillingException(502, "The billing system did not store the currency price.");
                if (!PriceIs(stored, code, price) && row.Id != null)
                {
                    await _gw.CallAsync<CurrencyPricesResponse, MaxioAdvancedBilling.Errors.UpdateProductCurrencyPricesError>(
                        "UpdateProductCurrencyPrices",
                        c => _gw.Client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = row.Id.Value, Price = wanted } },
                            },
                        }, MaxioGateway.NoRetry, c),
                        e => e.TryGetErrorArrayMapResponse1(out var m) ? MaxioGateway.FlatMap(m.Errors) : RawText(e), t);
                    stored = await ReadCurrencyPricesAsync(planId, pricePointId, t);
                    if (!PriceIs(stored, code, price))
                        throw new BillingException(502, "The billing system stored a different price than requested.");
                }
                await _claims.ReleaseAsync(key);
                return new CurrencyPriceDto(planId, code, price);
            }
            catch (BillingException)
            {
                var row = await _catalog.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, CancellationToken.None);
                if (row == null || row.State != ClaimStates.Unknown) await _claims.ReleaseAsync(key);
                throw;
            }
        });

    private static bool PriceIs(IReadOnlyList<CurrencyPrice> prices, string code, decimal price) =>
        prices.Any(p => string.Equals(p.Currency, code, StringComparison.OrdinalIgnoreCase) &&
                        p.Price != null && Math.Abs((decimal)p.Price.Value - price) < 0.005m);

    private async Task<IReadOnlyList<CurrencyPrice>> ReadCurrencyPricesAsync(int productId, int pricePointId, CancellationToken ct)
    {
        var res = await _gw.CallRawAsync("ReadProductPricePoint",
            c => _gw.Client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = productId,
                PricePointId = pricePointId,
                CurrencyPrices = true,
            }, cancellationToken: c), ct);
        return res.PricePoint?.CurrencyPrices ?? Array.Empty<CurrencyPrice>();
    }

    // ------------------------------------------- staff: next billing date

    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct) =>
        _gw.BoundedAsync(ct, async t =>
        {
            if (string.IsNullOrWhiteSpace(date)) throw new BillingException(400, "The next billing date is required.");
            Subscription sub;
            try
            {
                sub = (await _gw.CallRawAsync("ReadSubscription",
                    c => _gw.Client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: c), t)).Subscription
                    ?? throw new BillingException(404, "Subscription not found.");
            }
            catch (BillingException ex) when (ex.StatusCode == 404)
            {
                throw new BillingException(404, "Subscription not found.");
            }
            if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing && sub.State != SubscriptionState.PastDue)
                throw new BillingException(409, $"A subscription that is {sub.State?.Value} is not billed, so it has no next billing date to set.");

            var wanted = ParseBillingDate(date.Trim(), sub);
            if (wanted <= DateTimeOffset.UtcNow)
                throw new BillingException(422, "The next billing date must be in the future.");

            return await GuardedWriteAsync(id, "SetNextBillingDate", t, async key =>
            {
                var response = await _gw.CallAsync<SubscriptionResponse, MaxioAdvancedBilling.Errors.UpdateSubscriptionError>(
                    "UpdateSubscription(next_billing_at)",
                    c => _gw.Client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = wanted } },
                    }, MaxioGateway.NoRetry, c),
                    e => e.TryGetErrorListResponse1(out var l) ? MaxioGateway.Join(l.Errors) : RawText(e), t,
                    reconcile: c => ReReadIfAsync(id, s => s.CurrentPeriodEndsAt == wanted, c),
                    markUnknown: () => _claims.SetStateAsync(key, ClaimStates.Unknown));

                // Maxio's answer has no next_billing_at: current_period_ends_at is where the new date shows
                var confirmed = await ReReadIfAsync(id, s => s.CurrentPeriodEndsAt == wanted, t);
                if (confirmed == null)
                    throw new BillingException(502, "The billing system did not move the next billing date.");
                return ToDto(confirmed.Subscription!, null);
            });
        });

    /// <summary>
    /// A full ISO-8601 timestamp is used as sent. A bare date (yyyy-MM-dd) means noon on that day in the Maxio
    /// site's time zone, whose offset is the one Maxio puts on the subscription's own timestamps.
    /// </summary>
    private static DateTimeOffset ParseBillingDate(string text, Subscription sub)
    {
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            var offset = sub.CurrentPeriodEndsAt?.Offset ?? sub.NextAssessmentAt?.Offset ?? TimeSpan.Zero;
            return new DateTimeOffset(d.ToDateTime(new TimeOnly(12, 0)), offset);
        }
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var full) && text.Contains('T'))
            return full;
        throw new BillingException(400, "The date must be yyyy-MM-dd or a full ISO-8601 timestamp with an offset.");
    }
}
