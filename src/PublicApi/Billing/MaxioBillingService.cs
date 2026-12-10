using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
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
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, decimal MonthlyPrice, int? BrandId, string? BrandName);

public record SubscriptionDto(int Id, string State, string PlanHandle, string PlanName, bool Paid,
    DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CanceledAt);

public record UsageEntryDto(long? Id, DateTimeOffset? RecordedAt, string? Quantity, string? Memo);

public record ComponentUsageDto(int ComponentId, string? ComponentName, string? Unit, decimal TotalQuantity,
    bool Truncated, IReadOnlyList<UsageEntryDto> Usages);

/// <summary>
/// All Maxio calls of the billing endpoints. Maxio is the system of record: nothing is cached or stored locally.
/// Every refusal is a <see cref="BillingException"/> carrying a 4xx/5xx status and a reason.
/// </summary>
public class MaxioBillingService
{
    private const string BRAND_MARKER = "brand:";
    private const int PAGE_SIZE = 200;
    private const int MAX_PLAN_PAGES = 10;
    private const int MAX_USAGE_PAGES = 10;
    private const int MAX_INVOICE_PAGES = 5;
    private static readonly TimeSpan WholeCallBudget = TimeSpan.FromSeconds(60);

    // In-process claims: one in-flight write per key.
    private static readonly ConcurrentDictionary<string, byte> Claims = new();

    // Writes the SDK would otherwise resend (PUT/DELETE): the app owns write retries.
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    public static string NormalizeUser(string? userName)
    {
        var n = userName?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(n)) throw new BillingException(401, "The caller's identity is missing from the token.");
        return n;
    }

    // ---------------------------------------------------------------- plans

    public async Task<IReadOnlyList<PlanDto>> ListPlansAsync(CancellationToken ct)
    {
        var (plans, truncated) = await ReadPlanSetAsync(ct);
        if (truncated) _logger.LogWarning("Plan catalog exceeds the page cap; list is partial");
        return plans;
    }

    public async Task<PlanDto> CreatePlanAsync(string? name, decimal monthlyPrice, int brandId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "A plan needs a name.");
        var cents = ToCents(monthlyPrice);
        var brand = await _brands.GetByIdAsync(brandId, ct);
        if (brand == null) throw new BillingException(400, $"Brand {brandId} is not a brand in the catalog.");

        var handle = Slug(name);
        if (handle.Length == 0) throw new BillingException(400, "The plan name must contain letters or digits.");

        using var claim = Claim($"plan:{handle}", "A plan with this name is already being created.");
        return await Guard(async t =>
        {
            var family = await ResolveFamilyAsync(t);

            // A plan with this handle already there (also settles an earlier ambiguous create).
            try
            {
                var existing = await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t);
                if (existing.Product != null)
                    throw new BillingException(409, $"A plan with handle '{handle}' already exists.");
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }

            var created = await Guard2<MaxioAdvancedBilling.Errors.CreateProductError, ProductResponse>(() =>
                _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = family.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Handle = handle,
                            Description = name.Trim(),
                            AccountingCode = BRAND_MARKER + brand.Id.ToString(CultureInfo.InvariantCulture),
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false,
                        }
                    }
                }, cancellationToken: t),
                e => ErrorList(e.TryGetErrorListResponse1));

            return ToPlan(created.Product!, new Dictionary<int, string> { [brand.Id] = brand.Brand });
        }, ct);
    }

    public async Task<IReadOnlyList<CurrencyPrice>> AddCurrencyPriceAsync(int planId, string? currency, decimal price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3 || !currency.Trim().All(char.IsLetter))
            throw new BillingException(400, "currency must be a three-letter ISO 4217 code.");
        currency = currency.Trim().ToUpperInvariant();
        if (price <= 0) throw new BillingException(400, "price must be greater than zero.");

        using var claim = Claim($"currency:{planId}:{currency}", "This plan currency price is already being created.");
        return await Guard(async t =>
        {
            var (plans, truncated) = await ReadPlanSetAsync(t);
            var plan = plans.FirstOrDefault(p => p.Id == planId);
            if (plan == null)
                throw new BillingException(truncated ? 503 : 404, truncated ? "The plan catalog is too large to validate the plan." : $"Plan {planId} does not exist.");

            var product = (await _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: t)).Product!;
            if (product.DefaultProductPricePointId is not int pricePointId)
                throw new BillingException(409, "The plan has no default price point to attach a currency price to.");

            var point = (await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = planId,
                PricePointId = pricePointId,
                CurrencyPrices = true,
            }, cancellationToken: t)).PricePoint!;

            if ((point.TrialPriceInCents ?? 0) > 0 || (point.InitialChargeInCents ?? 0) > 0)
                throw new BillingException(409, "The plan has a trial or setup price; it cannot be priced in another currency here.");
            if (point.CurrencyPrices?.Any(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase)) == true)
                throw new BillingException(409, $"The plan is already priced in {currency}.");

            if (price != decimal.Truncate(price))
                throw new BillingException(400, "price must be a whole number of currency units.");

            var created = await Guard2<MaxioAdvancedBilling.Errors.CreateProductCurrencyPricesError, CurrencyPricesResponse>(() =>
                _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<CreateProductCurrencyPrice>
                        {
                            new() { Currency = currency, Price = (int)price, Role = CurrencyPriceRole.Baseline }
                        }
                    }
                }, cancellationToken: t),
                e => e.TryGetErrorArrayMapResponse1(out var b) && b.Errors != null ? FlattenErrors(b.Errors) : null);
            return created.CurrencyPrices;
        }, ct);
    }

    // ---------------------------------------------------------------- subscriptions

    public async Task<SubscriptionDto> SubscribeAsync(string user, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        planHandle = planHandle.Trim();

        using var claim = Claim($"sub:{user}:{planHandle}", "A subscription to this plan is already being created.");
        return await Guard(async t =>
        {
            var plan = await RequirePlanAsync(planHandle, t);
            var customerId = await EnsureCustomerAsync(user, t);

            var created = await Guard2<MaxioAdvancedBilling.Errors.CreateSubscriptionError, SubscriptionResponse>(() =>
                _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = CollectionMethod.Remittance,
                            Reference = Guid.NewGuid().ToString("N"),
                        }
                    }
                }, cancellationToken: t),
                e => ErrorList(e.TryGetErrorListResponse1));
            return await ToSubscriptionDtoAsync(created.Subscription!, t);
        }, ct);
    }

    public Task<SubscriptionDto> GetAsync(string user, int subscriptionId, CancellationToken ct) =>
        Guard(async t => await ToSubscriptionDtoAsync(await OwnedAsync(user, subscriptionId, t), t), ct);

    public Task<SubscriptionDto> PauseAsync(string user, int id, CancellationToken ct) =>
        Mutate(user, id, "pause", async (sub, t) =>
        {
            if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
                throw new BillingException(409, $"Only an active or trialing subscription can be paused; this one is {StateName(sub)}.");
            return (await Guard2<MaxioAdvancedBilling.Errors.PauseSubscriptionError, SubscriptionResponse>(() =>
                _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
                e => ErrorList(e.TryGetErrorListResponse1))).Subscription!;
        }, ct);

    public Task<SubscriptionDto> ResumeAsync(string user, int id, CancellationToken ct) =>
        Mutate(user, id, "resume", async (sub, t) =>
        {
            if (sub.State != SubscriptionState.OnHold)
                throw new BillingException(409, $"Only a paused (on hold) subscription can be resumed; this one is {StateName(sub)}.");
            return (await Guard2<MaxioAdvancedBilling.Errors.ResumeSubscriptionError, SubscriptionResponse>(() =>
                _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
                e => ErrorList(e.TryGetErrorListResponse1))).Subscription!;
        }, ct);

    public Task<SubscriptionDto> CancelAsync(string user, int id, CancellationToken ct) =>
        Mutate(user, id, "cancel", async (sub, t) =>
        {
            if (sub.State == SubscriptionState.Canceled)
                throw new BillingException(409, "The subscription is already canceled.");
            return (await Guard2<MaxioAdvancedBilling.Errors.CancelSubscriptionError, SubscriptionResponse>(() =>
                _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, NoRetry, t), null)).Subscription!;
        }, ct);

    public Task<SubscriptionDto> RestartAsync(string user, int id, CancellationToken ct) =>
        Mutate(user, id, "restart", async (sub, t) =>
        {
            if (sub.State != SubscriptionState.Canceled)
                throw new BillingException(409, $"Only a canceled subscription can be restarted; this one is {StateName(sub)}.");
            return (await Guard2<MaxioAdvancedBilling.Errors.ReactivateSubscriptionError, SubscriptionResponse>(() =>
                _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    // keep what the shopper owes: reactivating must not wipe the balance `paid` reports
                    Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
                }, NoRetry, t),
                e => ErrorList(e.TryGetErrorListResponse1))).Subscription!;
        }, ct);

    public Task<SubscriptionDto> SwitchAsync(string user, int id, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        var handle = planHandle.Trim();
        return Mutate(user, id, "switch", async (sub, t) =>
        {
            var plan = await RequirePlanAsync(handle, t);
            if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
                throw new BillingException(409, "The subscription is already on that plan.");

            Subscription? result;
            if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing)
            {
                result = (await Guard2<MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError, SubscriptionResponse>(() =>
                    _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                        }
                    }, cancellationToken: t),
                    e => ErrorList(e.TryGetErrorListResponse1))).Subscription;
            }
            else
            {
                // canceled / on hold / other: an immediate product change (no renewal to wait for)
                result = (await Guard2<MaxioAdvancedBilling.Errors.UpdateSubscriptionError, SubscriptionResponse>(() =>
                    _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest
                        {
                            Subscription = new UpdateSubscription { ProductHandle = plan.Handle }
                        }
                    }, NoRetry, t),
                    e => ErrorList(e.TryGetErrorListResponse1))).Subscription;
            }

            // Verify: switching puts the shopper on the new plan.
            var after = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription ?? result!;
            if (!string.Equals(after.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
                throw new BillingException(409, "Billing did not move the subscription to the requested plan (it may be scheduled for the next renewal).");
            return after;
        }, ct);
    }

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, DateOnly date, CancellationToken ct)
    {
        using var claim = Claim($"subwrite:{id}", "Another change to this subscription is in progress.");
        return await Guard(async t =>
        {
            var sub = await ReadSubscriptionAsync(id, t);
            if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
                throw new BillingException(409, $"The next billing date can only be set on an active or trialing subscription; this one is {StateName(sub)}.");
            if (sub.CancelAtEndOfPeriod == true)
                throw new BillingException(409, "The subscription is set to cancel at the end of the period.");
            var offset = (sub.CurrentPeriodEndsAt ?? sub.NextAssessmentAt ?? sub.CreatedAt)?.Offset
                ?? throw new BillingException(409, "The subscription has no billing timestamps to derive the site time zone from.");
            var local = new DateTimeOffset(date.Year, date.Month, date.Day, 12, 0, 0, offset);
            if (local <= DateTimeOffset.UtcNow)
                throw new BillingException(400, "The next billing date must be in the future.");
            if (sub.ExpiresAt is DateTimeOffset exp && local > exp)
                throw new BillingException(400, "The next billing date is after the subscription's expiry.");

            await Guard2<MaxioAdvancedBilling.Errors.UpdateSubscriptionError, SubscriptionResponse>(() =>
                _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = local } }
                }, NoRetry, t),
                e => ErrorList(e.TryGetErrorListResponse1));
            return await ToSubscriptionDtoAsync(await ReadSubscriptionAsync(id, t), t);
        }, ct);
    }

    public Task<IReadOnlyList<ComponentUsageDto>> GetUsageAsync(string user, int id, DateOnly day, CancellationToken ct)
    {
        return Guard(async t =>
        {
            await OwnedAsync(user, id, t);
            var components = await _client.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t);
            var result = new List<ComponentUsageDto>();
            foreach (var wrapper in components)
            {
                var c = wrapper.Component;
                if (c?.ComponentId is not int componentId) continue;
                if (c.Kind != ComponentKind.MeteredComponent || c.ArchivedAt != null) continue;

                var entries = new List<UsageEntryDto>();
                decimal total = 0;
                bool truncated = false;
                var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                var until = new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                for (int page = 1; ; page++)
                {
                    if (page > MAX_USAGE_PAGES) { truncated = true; break; }
                    var usages = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = componentId,
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PAGE_SIZE,
                    }, cancellationToken: t);
                    foreach (var u in usages.Select(x => x.Usage).Where(x => x?.CreatedAt != null))
                    {
                        // the day as Maxio reports it (site time zone offset)
                        if (DateOnly.FromDateTime(u!.CreatedAt!.Value.DateTime) != day) continue;
                        var q = QuantityOf(u);
                        total += q ?? 0;
                        entries.Add(new UsageEntryDto(u.Id, u.CreatedAt, q?.ToString(CultureInfo.InvariantCulture), u.Memo));
                    }
                    if (usages.Count < PAGE_SIZE) break;
                }
                result.Add(new ComponentUsageDto(componentId, c.Name, c.UnitName, total, truncated, entries));
            }
            return (IReadOnlyList<ComponentUsageDto>)result;
        }, ct);
    }

    // ---------------------------------------------------------------- helpers

    private async Task<SubscriptionDto> Mutate(string user, int id, string operation,
        Func<Subscription, CancellationToken, Task<Subscription>> write, CancellationToken ct)
    {
        using var claim = Claim($"subwrite:{id}", "Another change to this subscription is in progress.");
        return await Guard(async t =>
        {
            var sub = await OwnedAsync(user, id, t);
            var changed = await write(sub, t);
            _logger.LogInformation("Billing {Operation} on subscription {SubscriptionId} by {User}", operation, id, user);
            // read back so the answer reflects Maxio's state
            var fresh = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription ?? changed;
            return await ToSubscriptionDtoAsync(fresh, t);
        }, ct);
    }

    private async Task<Subscription> ReadSubscriptionAsync(int id, CancellationToken t)
    {
        try
        {
            var r = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t);
            return r.Subscription ?? throw new BillingException(404, $"Subscription {id} does not exist.");
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new BillingException(404, $"Subscription {id} does not exist.");
        }
    }

    /// <summary>Reads a subscription and requires it to belong to the caller (unknown and foreign ids look the same).</summary>
    private async Task<Subscription> OwnedAsync(string user, int id, CancellationToken t)
    {
        var sub = await ReadSubscriptionAsync(id, t);
        if (!string.Equals(sub.Customer?.Reference, user, StringComparison.Ordinal))
            throw new BillingException(404, $"Subscription {id} does not exist.");
        return sub;
    }

    private async Task<SubscriptionDto> ToSubscriptionDtoAsync(Subscription sub, CancellationToken t)
    {
        var paid = await IsPaidAsync(sub, t);
        return new SubscriptionDto(sub.Id ?? 0, StateName(sub), sub.Product?.Handle ?? "", sub.Product?.Name ?? "", paid,
            sub.CurrentPeriodEndsAt, sub.NextAssessmentAt, sub.CanceledAt);
    }

    /// <summary>paid = nothing owed: no balance and no open invoice with an amount due.</summary>
    private async Task<bool> IsPaidAsync(Subscription sub, CancellationToken t)
    {
        if (sub.BalanceInCents is null)
            throw new BillingException(502, "Billing did not report the subscription balance.");
        if (sub.BalanceInCents > 0) return false;
        if (sub.Id is not int id) return true;

        for (int page = 1; page <= MAX_INVOICE_PAGES; page++)
        {
            var list = await _client.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = id,
                Status = InvoiceStatus.Open,
                Page = page,
                PerPage = PAGE_SIZE,
            }, cancellationToken: t);
            foreach (var inv in list.Invoices)
            {
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return false;
            }
            if (list.Invoices.Count < PAGE_SIZE) return true;
        }
        throw new BillingException(502, "Payment status could not be established.");
    }

    private async Task<int> EnsureCustomerAsync(string user, CancellationToken t)
    {
        try
        {
            var found = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: t);
            if (found.Customer?.Id is int existing) return existing;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }

        var (first, last, email) = await IdentityOfAsync(user);
        try
        {
            var created = await Guard2<MaxioAdvancedBilling.Errors.CreateCustomerError, CustomerResponse>(() =>
                _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = first, LastName = last, Email = email, Reference = user }
                    }
                }, cancellationToken: t), null);
            return created.Customer?.Id ?? throw new BillingException(502, "Billing did not return the new customer.");
        }
        catch (SdkConnectionException)
        {
            // ambiguous outcome: settle by re-reading the customer by its reference
            var again = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: t);
            return again.Customer?.Id ?? throw new BillingException(503, "Billing is unavailable.");
        }
    }

    private async Task<(string First, string Last, string Email)> IdentityOfAsync(string user)
    {
        var appUser = await _users.FindByNameAsync(user);
        var email = appUser?.Email;
        if (string.IsNullOrWhiteSpace(email))
            email = user.Contains('@') ? user : $"{new string(user.Where(char.IsLetterOrDigit).ToArray())}@example.com";
        var local = email.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
        var first = parts.Length > 0 ? parts[0] : local;
        var last = parts.Length > 1 ? string.Join(' ', parts.Skip(1)) : "Shopper";
        return (first, last, email);
    }

    private async Task<PlanDto> RequirePlanAsync(string handle, CancellationToken t)
    {
        var (plans, truncated) = await ReadPlanSetAsync(t);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase));
        if (plan != null) return plan;
        if (truncated) throw new BillingException(503, "The plan catalog is too large to validate the plan.");
        throw new BillingException(404, $"'{handle}' is not a plan that can be subscribed to.");
    }

    private Task<(IReadOnlyList<PlanDto> Plans, bool Truncated)> ReadPlanSetAsync(CancellationToken ct)
    {
        return Guard(async t =>
        {
            var brandNames = (await _brands.ListAsync(t)).ToDictionary(b => b.Id, b => b.Brand);
            var families = (await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t))
                .Select(f => f.ProductFamily).Where(f => f?.Id != null && f.ArchivedAt == null).ToList();
            var plans = new List<PlanDto>();
            bool truncated = false;
            foreach (var family in families)
            {
                for (int page = 1; ; page++)
                {
                    if (page > MAX_PLAN_PAGES) { truncated = true; break; }
                    var products = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = family!.Id!.Value.ToString(CultureInfo.InvariantCulture),
                        Page = page,
                        PerPage = PAGE_SIZE,
                    }, cancellationToken: t);
                    foreach (var p in products.Select(x => x.Product))
                    {
                        if (p?.Id == null || string.IsNullOrEmpty(p.Handle) || p.ArchivedAt != null) continue;
                        if (p.RequireCreditCard == true) continue; // a shopper without card details cannot take it
                        plans.Add(ToPlan(p, brandNames));
                    }
                    if (products.Count < PAGE_SIZE) break;
                }
            }
            return ((IReadOnlyList<PlanDto>)plans, truncated);
        }, ct);
    }

    private async Task<int> ResolveFamilyAsync(CancellationToken t)
    {
        var families = (await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t))
            .Select(f => f.ProductFamily).Where(f => f?.Id != null && f.ArchivedAt == null).OrderBy(f => f!.Id).ToList();
        if (families.Count == 0)
            throw new BillingException(409, "The billing site has no product family to hold plans.");
        return families[0]!.Id!.Value;
    }

    private static PlanDto ToPlan(Product p, IReadOnlyDictionary<int, string> brandNames)
    {
        int? brandId = null;
        string? brandName = null;
        var code = p.AccountingCode;
        if (code != null && code.StartsWith(BRAND_MARKER, StringComparison.Ordinal)
            && int.TryParse(code.AsSpan(BRAND_MARKER.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var b)
            && brandNames.TryGetValue(b, out var bn))
        {
            brandId = b;
            brandName = bn;
        }
        return new PlanDto(p.Id!.Value, p.Handle!, p.Name ?? p.Handle!, (p.PriceInCents ?? 0) / 100m, brandId, brandName);
    }

    private static decimal? QuantityOf(Usage u)
    {
        if (u.Quantity == null) return null;
        if (u.Quantity.TryGetInt(out var i)) return i;
        if (u.Quantity.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return null;
    }

    private static long ToCents(decimal price)
    {
        if (price <= 0) throw new BillingException(400, "monthlyPrice must be greater than zero.");
        var cents = price * 100m;
        if (cents != decimal.Truncate(cents)) throw new BillingException(400, "monthlyPrice has more than two decimal places.");
        return (long)cents;
    }

    private static string Slug(string name)
    {
        var chars = name.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) && c < 128 ? c : '-').ToArray();
        return string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    private static string FlattenErrors(IReadOnlyDictionary<string, JsonElement> errors)
    {
        var messages = errors.SelectMany(kv => kv.Value.ValueKind == JsonValueKind.Array
                ? kv.Value.EnumerateArray().Select(x => $"{kv.Key}: {x}")
                : new[] { $"{kv.Key}: {kv.Value}" })
            .Distinct();
        return string.Join("; ", messages);
    }

    private static string StateName(Subscription s) => s.State?.ToString() ?? "unknown";

    private delegate bool TryGetList(out ErrorListResponse1? value);

    private static string? ErrorList(TryGetList get) => get(out var b) && b != null ? string.Join("; ", b.Errors) : null;

    private static IDisposable Claim(string key, string conflictReason)
    {
        if (!Claims.TryAdd(key, 0)) throw new BillingException(409, conflictReason);
        return new ClaimRelease(key);
    }

    private sealed class ClaimRelease : IDisposable
    {
        private readonly string _key;
        public ClaimRelease(string key) => _key = key;
        public void Dispose() => Claims.TryRemove(_key, out _);
    }

    /// <summary>Runs a Maxio sequence under the whole-call budget and turns every SDK failure into a BillingException.</summary>
    private async Task<T> Guard<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(WholeCallBudget);
        try
        {
            return await work(budget.Token);
        }
        catch (BillingException) { throw; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "Billing did not answer in time.");
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Unreadable Maxio response ({Status})", (int)ex.StatusCode);
            throw new BillingException(502, "Billing returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            throw Translate((int)ex.StatusCode, null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio timeout");
            throw new BillingException(504, "Billing did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(503, "Billing is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new BillingException(502, "Billing credentials are missing or were rejected.", ex);
        }
    }

    /// <summary>Calls one Case-A operation, turning its typed 4xx body into the caller's reason.</summary>
    private async Task<TResponse> Guard2<TError, TResponse>(Func<Task<TResponse>> call, Func<TError, string?>? reason)
        where TError : ApiError
    {
        try
        {
            return await call();
        }
        catch (ApiException<TError> ex)
        {
            string? text = null;
            if (reason != null) text = reason(ex.Error);
            if (text == null && ex.Error.TryGetRawError(out var raw))
            {
                var s = raw.ReadAsString();
                text = s.Length > 300 ? s[..300] : s;
            }
            throw Translate((int)ex.StatusCode, text, ex);
        }
    }

    private BillingException Translate(int status, string? reason, Exception ex)
    {
        _logger.LogWarning("Maxio answered {Status}: {Reason}", status, reason);
        return status switch
        {
            404 => new BillingException(404, reason ?? "Billing could not find the requested item.", ex),
            401 or 403 => new BillingException(502, "Billing credentials were rejected.", ex),
            429 => new BillingException(503, "Billing is temporarily busy; try again later.", ex),
            >= 400 and < 500 => new BillingException(422, reason ?? "Billing refused the request.", ex),
            _ => new BillingException(502, "Billing is unavailable.", ex),
        };
    }
}
