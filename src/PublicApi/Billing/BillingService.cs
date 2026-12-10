using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing logic for shoppers. Maxio is the system of record; the local store only holds the claims
/// (one per plan / one per shopper+plan) and each plan's catalog brand. Staff features are in the other half of
/// this partial class.
/// </summary>
public partial class BillingService
{
    private const string FamilyHandle = "eshoponweb-plans";
    private const int PageSize = 200;
    private const int MaxPlanPages = 10;
    private const int MaxUsagePages = 25;
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioCaller _maxio;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, MaxioCaller maxio, CatalogContext db,
        UserManager<ApplicationUser> users, ILogger<BillingService> logger)
    {
        _client = client;
        _maxio = maxio;
        _db = db;
        _users = users;
        _logger = logger;
    }

    private static CancellationTokenSource Budget(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(MaxioCaller.Budget);
        return cts;
    }

    private static string Json<T>(T body)
    {
        var text = System.Text.Json.JsonSerializer.Serialize(body);
        return text.Length > 300 ? text[..300] : text;
    }

    private static string? Errors(ErrorListResponse1? e) => e is null ? null : string.Join("; ", e.Errors);

    // ------------------------------------------------------------------ plans

    private record OfferedPlan(Product Product, PlanClaim Claim);

    /// <summary>The plans this shop offers: non-archived products of the app family that have a local plan row.</summary>
    private async Task<(List<OfferedPlan> Plans, bool Truncated)> GetOfferedPlansAsync(CancellationToken ct)
    {
        var claims = await _db.PlanClaims.AsNoTracking().ToDictionaryAsync(c => c.Handle, StringComparer.Ordinal, ct);
        var plans = new List<OfferedPlan>();
        if (claims.Count == 0)
        {
            return (plans, false);
        }

        for (var page = 1; page <= MaxPlanPages; page++)
        {
            IReadOnlyList<ProductResponse> products;
            try
            {
                var currentPage = page;
                products = await _maxio.Typed<IReadOnlyList<ProductResponse>, ListProductsForProductFamilyError>(
                    () => _client.ProductFamilies.ListProductsForProductFamily(
                        new ListProductsForProductFamilyRequest
                        {
                            ProductFamilyId = "handle:" + FamilyHandle,
                            Page = currentPage,
                            PerPage = PageSize,
                        }, cancellationToken: ct),
                    "list plans", _ => null);
            }
            catch (BillingException ex) when (ex.StatusCode == 404 && page == 1)
            {
                return (plans, false); // the family does not exist yet: nothing is offered
            }

            foreach (var item in products)
            {
                var product = item.Product;
                if (product?.Handle is { } handle && product.ArchivedAt is null && claims.TryGetValue(handle, out var claim))
                {
                    plans.Add(new OfferedPlan(product, claim));
                }
            }

            if (products.Count < PageSize)
            {
                return (plans, false);
            }
        }

        return (plans, true);
    }

    public async Task<ListPlansResponse> ListPlansAsync(CancellationToken requestCt)
    {
        using var cts = Budget(requestCt);
        var ct = cts.Token;
        var (plans, truncated) = await GetOfferedPlansAsync(ct);
        if (plans.Count == 0)
        {
            return new ListPlansResponse([], truncated);
        }

        var site = await ReadSiteAsync(ct);
        var brands = await _db.CatalogBrands.AsNoTracking().ToDictionaryAsync(b => b.Id, b => b.Brand, ct);
        var dtos = plans.Select(p => new PlanDto(
            p.Product.Id ?? 0,
            p.Product.Handle!,
            p.Product.Name ?? p.Product.Handle!,
            (p.Product.PriceInCents ?? 0) / 100m,
            site.Currency,
            p.Claim.BrandId,
            brands.GetValueOrDefault(p.Claim.BrandId))).ToList();
        return new ListPlansResponse(dtos, truncated);
    }

    private async Task<Site> ReadSiteAsync(CancellationToken ct)
    {
        var response = await _maxio.Raw(() => _client.Sites.ReadSite(cancellationToken: ct), "read site");
        return response.Site;
    }

    private async Task<OfferedPlan> RequireOfferedPlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
        {
            throw new BillingException(400, "planHandle is required.");
        }

        var (plans, truncated) = await GetOfferedPlansAsync(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Product.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan is not null)
        {
            return plan;
        }

        if (truncated)
        {
            throw new BillingException(503, "The plan catalog is too large to verify this plan right now.");
        }

        throw new BillingException(404, $"'{handle}' is not a plan that can be subscribed to.");
    }

    // ------------------------------------------------------------------ subscribe

    private async Task<int> EnsureCustomerAsync(string shopper, CancellationToken ct)
    {
        Task<CustomerResponse> Read() => _maxio.Raw(
            () => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = shopper }, cancellationToken: ct),
            "read customer");

        try
        {
            var existing = await Read();
            if (existing.Customer.Id is { } id)
            {
                return id;
            }
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            // first subscription of this shopper: create the customer below
        }

        var user = await _users.FindByNameAsync(shopper);
        var email = !string.IsNullOrWhiteSpace(user?.Email) ? user!.Email! : shopper.Contains('@') ? shopper : null;
        if (email is null)
        {
            throw new BillingException(422, "The shopper has no e-mail address on file, which billing requires.");
        }

        var local = email.Split('@')[0];
        CustomerResponse created;
        try
        {
            created = await _maxio.Typed<CustomerResponse, CreateCustomerError>(
                () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = email, Reference = shopper },
                    },
                }, cancellationToken: ct),
                "create customer",
                e => e.TryGetCustomerErrorResponse1(out var b) ? Json(b) : null,
                settle: async () => await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = shopper }, cancellationToken: ct));
        }
        catch (BillingException ex) when (ex.StatusCode == 422)
        {
            // a concurrent first subscription may have created the customer already
            created = await Read();
        }

        return created.Customer.Id ?? throw new BillingException(502, "The billing system returned a customer without an id.");
    }

    public async Task<SubscriptionDto> SubscribeAsync(string shopper, string? planHandle, CancellationToken requestCt)
    {
        using var cts = Budget(requestCt);
        var ct = cts.Token;
        var plan = await RequireOfferedPlanAsync(planHandle, ct);
        var handle = plan.Product.Handle!;
        var customerId = await EnsureCustomerAsync(shopper, ct);

        var site = await ReadSiteAsync(ct);
        var method = site.RelationshipInvoicingEnabled switch
        {
            true => CollectionMethod.Remittance,
            false => CollectionMethod.Invoice,
            _ => throw new BillingException(502, "The billing site's invoicing architecture could not be determined."),
        };

        // claim first (one subscription per shopper and plan), then the SDK call
        var claim = new SubscriptionClaim { Shopper = shopper, PlanHandle = handle, SubscriptionReference = Guid.NewGuid().ToString("N") };
        try
        {
            _db.SubscriptionClaims.Add(claim);
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(409, $"You already have a subscription to '{handle}'. Restart it if it was cancelled, or switch plans.", ex);
        }

        SubscriptionResponse created;
        try
        {
            created = await _maxio.Typed<SubscriptionResponse, CreateSubscriptionError>(
                () => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                            Reference = claim.SubscriptionReference,
                        },
                    },
                }, cancellationToken: ct),
                "create subscription",
                e => e.TryGetErrorListResponse1(out var b) ? Errors(b) : null,
                settle: async () =>
                {
                    try
                    {
                        return await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = claim.SubscriptionReference }, cancellationToken: ct);
                    }
                    catch (MaxioAdvancedBilling.Core.Exceptions.ApiException ex) when ((int)ex.StatusCode == 404)
                    {
                        return null;
                    }
                });
        }
        catch (BillingException ex) when (ex.StatusCode is >= 400 and < 500 or 500)
        {
            // Maxio refused: release the claim so the shopper can try again
            _db.SubscriptionClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }

        var subscription = created.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
        claim.MaxioSubscriptionId = subscription.Id;
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Subscribed a shopper to {Plan} (subscription {Id})", handle, subscription.Id);
        return ToDto(subscription);
    }

    // ------------------------------------------------------------------ read / ownership

    private static SubscriptionDto ToDto(Subscription s)
    {
        if (s.BalanceInCents is not { } balance)
        {
            throw new BillingException(502, "The billing system did not report the subscription's balance.");
        }

        return new SubscriptionDto(
            s.Id ?? 0,
            s.State?.Value,
            s.Product?.Handle,
            s.Product?.Name,
            balance <= 0,
            balance,
            s.CurrentPeriodEndsAt,
            s.NextAssessmentAt,
            s.CanceledAt);
    }

    private async Task<Subscription> ReadAsync(int id, CancellationToken ct)
    {
        var response = await _maxio.Raw(
            () => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            "read subscription");
        return response.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
    }

    /// <summary>Reads the subscription and answers 404 unless it belongs to the caller.</summary>
    private async Task<Subscription> RequireOwnedAsync(string shopper, int id, CancellationToken ct)
    {
        Subscription subscription;
        try
        {
            subscription = await ReadAsync(id, ct);
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw new BillingException(404, "Subscription not found.", ex);
        }

        if (!string.Equals(subscription.Customer?.Reference, shopper, StringComparison.Ordinal))
        {
            throw new BillingException(404, "Subscription not found.");
        }

        return subscription;
    }

    public async Task<SubscriptionDto> GetAsync(string shopper, int id, CancellationToken requestCt)
    {
        using var cts = Budget(requestCt);
        return ToDto(await RequireOwnedAsync(shopper, id, cts.Token));
    }

    private static bool Is(SubscriptionState? state, params SubscriptionState[] allowed) =>
        state is not null && allowed.Any(a => state == a);

    private static BillingException Conflict(string action, Subscription s) =>
        new(409, $"A subscription that is {s.State?.Value ?? "in an unknown state"} cannot be {action}.");

    // ------------------------------------------------------------------ pause / resume / cancel / restart

    public async Task<SubscriptionDto> PauseAsync(string shopper, int id, CancellationToken requestCt)
    {
        using var cts = Budget(requestCt);
        var ct = cts.Token;
        var current = await RequireOwnedAsync(shopper, id, ct);
        if (!Is(current.State, SubscriptionState.Active, SubscriptionState.Trialing))
        {
            throw Conflict("paused", current);
        }

        var response = await _maxio.Typed<SubscriptionResponse, PauseSubscriptionError>(
            () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            "pause subscription", e => e.TryGetErrorListResponse1(out var b) ? Errors(b) : null,
            settle: () => SettleAsync(id, s => s.State == SubscriptionState.OnHold, ct));
        return ToDto(response.Subscription ?? await ReadAsync(id, ct));
    }

    public async Task<SubscriptionDto> ResumeAsync(string shopper, int id, CancellationToken requestCt)
    {
        using var cts = Budget(requestCt);
        var ct = cts.Token;
        var current = await RequireOwnedAsync(shopper, id, ct);
        if (!Is(current.State, SubscriptionState.OnHold))
        {
            throw Conflict("resumed", current);
        }

        var response = await _maxio.Typed<SubscriptionResponse, ResumeSubscriptionError>(
            () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            "resume subscription", e => e.TryGetErrorListResponse1(out var b) ? Errors(b) : null,
            settle: () => SettleAsync(id, s => s.State != SubscriptionState.OnHold, ct));
        return ToDto(response.Subscription ?? await ReadAsync(id, ct));
    }

    public async Task<SubscriptionDto> CancelAsync(string shopper, int id, CancellationToken requestCt)
    {
        using var cts = Budget(requestCt);
        var ct = cts.Token;
        var current = await RequireOwnedAsync(shopper, id, ct);
        if (Is(current.State, SubscriptionState.Canceled))
        {
            throw Conflict("cancelled again", current);
        }

        // retries are off: a resend after a lost success would be refused as "already cancelled" and mask it
        var response = await _maxio.Typed<SubscriptionResponse, CancelSubscriptionError>(
            () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, NoRetry, ct),
            "cancel subscription",
            e => e.TryGetCancelSubscriptionErrorResponse(out var b) ? Json(b) : null,
            settle: () => SettleAsync(id, s => s.State == SubscriptionState.Canceled, ct));
        return ToDto(response.Subscription ?? await ReadAsync(id, ct));
    }

    public async Task<SubscriptionDto> RestartAsync(string shopper, int id, CancellationToken requestCt)
    {
        using var cts = Budget(requestCt);
        var ct = cts.Token;
        var current = await RequireOwnedAsync(shopper, id, ct);
        if (!Is(current.State, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded))
        {
            throw Conflict("restarted", current);
        }

        var response = await _maxio.Typed<SubscriptionResponse, ReactivateSubscriptionError>(
            () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
            }, NoRetry, ct),
            "restart subscription", e => e.TryGetErrorListResponse1(out var b) ? Errors(b) : null,
            settle: () => SettleAsync(id, s => Is(s.State, SubscriptionState.Active, SubscriptionState.Trialing) && s.CanceledAt is null, ct));
        return ToDto(response.Subscription ?? await ReadAsync(id, ct));
    }

    /// <summary>Re-reads the subscription after a lost connection; null when the write did not land.</summary>
    private async Task<SubscriptionResponse?> SettleAsync(int id, Func<Subscription, bool> landed, CancellationToken ct)
    {
        var response = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
        return response.Subscription is { } s && landed(s) ? response : null;
    }

    // ------------------------------------------------------------------ switch plan

    public async Task<SubscriptionDto> SwitchAsync(string shopper, int id, string? planHandle, CancellationToken requestCt)
    {
        using var cts = Budget(requestCt);
        var ct = cts.Token;
        var plan = await RequireOfferedPlanAsync(planHandle, ct);
        var handle = plan.Product.Handle!;
        var current = await RequireOwnedAsync(shopper, id, ct);
        if (string.Equals(current.Product?.Handle, handle, StringComparison.Ordinal))
        {
            throw new BillingException(409, $"The subscription is already on '{handle}'.");
        }

        SubscriptionResponse response;
        if (Is(current.State, SubscriptionState.Active, SubscriptionState.Trialing))
        {
            response = await _maxio.Typed<SubscriptionResponse, MigrateSubscriptionProductError>(
                () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = handle, PreservePeriod = true },
                    },
                }, cancellationToken: ct),
                "switch plan", e => e.TryGetErrorListResponse1(out var b) ? Errors(b) : null,
                settle: () => SettleAsync(id, s => s.Product?.Handle == handle, ct));
        }
        else if (Is(current.State, SubscriptionState.Canceled))
        {
            response = await _maxio.Typed<SubscriptionResponse, UpdateSubscriptionError>(
                () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } },
                }, cancellationToken: ct),
                "switch plan", e => e.TryGetErrorListResponse1(out var b) ? Errors(b) : null,
                settle: () => SettleAsync(id, s => s.Product?.Handle == handle, ct));
        }
        else
        {
            throw Conflict("switched to another plan", current);
        }

        var result = response.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
        if (!string.Equals(result.Product?.Handle, handle, StringComparison.Ordinal))
        {
            result = await ReadAsync(id, ct);
            if (!string.Equals(result.Product?.Handle, handle, StringComparison.Ordinal))
            {
                throw new BillingException(502, "The billing system accepted the switch but the subscription is not on the new plan.");
            }
        }

        return ToDto(result);
    }

    // ------------------------------------------------------------------ usage for a day

    public async Task<UsageDto> UsageAsync(string shopper, int id, string? date, CancellationToken requestCt)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            throw new BillingException(400, "date is required and must be a real calendar date formatted YYYY-MM-DD.");
        }

        using var cts = Budget(requestCt);
        var ct = cts.Token;
        await RequireOwnedAsync(shopper, id, ct);

        var components = await _maxio.Raw(
            () => _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct),
            "list components");

        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var lines = new List<UsageLineDto>();
        var truncated = false;

        foreach (var wrapper in components)
        {
            var component = wrapper.Component;
            if (component?.ComponentId is not { } componentId || component.Kind != ComponentKind.MeteredComponent)
            {
                continue;
            }

            decimal total = 0;
            for (var page = 1; ; page++)
            {
                var currentPage = page;
                var usages = await _maxio.Raw(
                    () => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = componentId,
                        SinceDate = since,
                        UntilDate = until,
                        Page = currentPage,
                        PerPage = PageSize,
                    }, cancellationToken: ct),
                    "list usages");

                foreach (var item in usages)
                {
                    var usage = item.Usage;
                    if (usage.CreatedAt is { } created && DateOnly.FromDateTime(created.DateTime) == day)
                    {
                        total += QuantityOf(usage.Quantity);
                    }
                }

                if (usages.Count < PageSize)
                {
                    break;
                }

                if (page >= MaxUsagePages)
                {
                    truncated = true;
                    break;
                }
            }

            lines.Add(new UsageLineDto(componentId, component.Name, component.UnitName, total));
        }

        return new UsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), lines, truncated);
    }

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q is null)
        {
            return 0;
        }

        if (q.TryGetInt(out var i))
        {
            return i;
        }

        return q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : 0;
    }
}
