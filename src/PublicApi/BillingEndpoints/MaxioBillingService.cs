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
using MaxioAdvancedBilling.Errors;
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
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>An error the endpoint answers with: a 4xx/5xx status and a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }
    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

public record PlanDto(int Id, string Handle, string Name, string? Description, decimal MonthlyPrice, string? Brand);
public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int Id, string? PlanHandle, string? PlanName, string State, bool Paid, bool PaidVerified,
    long? BalanceInCents, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextBillingAt);
public record UsageItemDto(long? Id, DateTimeOffset? CreatedAt, string? Quantity, string? Memo);
public record UsageComponentDto(int ComponentId, string? Name, string? UnitName, IReadOnlyList<UsageItemDto> Usages, decimal? Total, bool Truncated);
public record UsageDto(int SubscriptionId, string Date, IReadOnlyList<UsageComponentDto> Components, bool Truncated);
public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

/// <summary>
/// All Maxio calls for the billing endpoints. Maxio is the system of record: nothing about subscriptions
/// is stored locally. A shopper's Maxio customer reference is their JWT user name.
/// </summary>
public class MaxioBillingService
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private const int PerPage = 200;
    private const int MaxPlanPages = 50;
    private const int MaxInvoicePages = 20;
    private const int MaxUsagePages = 50;

    // Process-local serialisation of check-then-create sequences (no durable claim store exists in this app).
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _brands = brands;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<PlanListDto> ListPlans(CancellationToken ct) => Guard(ct, async t =>
    {
        var (plans, truncated) = await LoadPlans(t);
        return new PlanListDto(plans.Select(ToPlanDto).ToList(), truncated);
    });

    public Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, string? brand, CancellationToken ct) => Guard(ct, async t =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "brand is required.");
        if (monthlyPrice is null || monthlyPrice <= 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice.Value)
            throw new BillingException(400, "monthlyPrice must be greater than zero with at most 2 decimals.");

        var brandNames = (await _brands.ListAsync(t)).Select(b => b.Brand).ToList();
        var canonical = brandNames.FirstOrDefault(b => string.Equals(b, brand.Trim(), StringComparison.OrdinalIgnoreCase));
        if (canonical is null)
            throw new BillingException(400, $"brand '{brand}' is not one of the catalog brands: {string.Join(", ", brandNames)}.");

        var handle = Slug(name);
        if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");

        using var _ = await Lock("plan|" + handle, t);

        try
        {
            await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t);
            throw new BillingException(409, $"A plan with handle '{handle}' already exists.");
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }

        var familyId = await EnsureFamily(canonical, t);
        ProductResponse created;
        try
        {
            created = await _client.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name.Trim(),
                        Handle = handle,
                        Description = name.Trim(),
                        PriceInCents = (long)(monthlyPrice.Value * 100m),
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        RequireCreditCard = false,
                    },
                },
            }, cancellationToken: t);
        }
        catch (SdkConnectionException)
        {
            // Unknown outcome: settle by re-reading the handle we sent.
            created = await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t);
        }
        return ToPlanDto(created);
    });

    private async Task<int> EnsureFamily(string brand, CancellationToken t)
    {
        var families = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t);
        var existing = families.Select(f => f.ProductFamily)
            .FirstOrDefault(f => f?.Id is not null && f.ArchivedAt is null && string.Equals(f.Name, brand, StringComparison.OrdinalIgnoreCase));
        if (existing?.Id is int id) return id;

        try
        {
            var created = await _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand, Handle = Slug(brand) } },
            }, cancellationToken: t);
            return created.ProductFamily?.Id ?? throw new BillingException(502, "Maxio did not return the new product family id.");
        }
        catch (SdkConnectionException)
        {
            families = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t);
            var found = families.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Id is not null && string.Equals(f.Name, brand, StringComparison.OrdinalIgnoreCase));
            return found?.Id ?? throw new BillingException(504, "Creating the brand's product family timed out; its outcome is unknown. Retry shortly.");
        }
    }

    public Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct) => Guard(ct, async t =>
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "currency is required.");
        if (price is null || price <= 0) throw new BillingException(400, "price must be greater than zero.");
        currency = currency.Trim().ToUpperInvariant();

        var (plans, _) = await LoadPlans(t);
        var plan = plans.FirstOrDefault(p => p.Product.Id == planId)
            ?? throw new BillingException(404, $"Plan {planId} is not a plan this shop offers.");

        var site = (await _client.Sites.ReadSite(cancellationToken: t)).Site;
        var allowed = site.NonPrimaryCurrencies ?? new List<string>();
        if (!allowed.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(400, allowed.Count == 0
                ? $"currency '{currency}' cannot be used: the billing site has no additional currencies enabled."
                : $"currency '{currency}' is not enabled on the billing site. Enabled: {string.Join(", ", allowed)}.");

        var pricePointId = plan.Product.ProductPricePointId ?? plan.Product.DefaultProductPricePointId
            ?? throw new BillingException(502, "Maxio did not report the plan's price point.");

        async Task<ProductPricePointResponse> ReadPoint() => await _client.ProductPricePoints.ReadProductPricePoint(
            new ReadProductPricePointRequest { ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true }, cancellationToken: t);

        var point = await ReadPoint();
        if (point.PricePoint.Type == PricePointType.Custom)
            throw new BillingException(400, "Custom price points cannot carry currency prices.");

        var existing = point.PricePoint.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        var whole = price.Value == decimal.Truncate(price.Value);

        if (existing?.Id is int existingId)
        {
            await _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
            {
                ProductPricePointId = pricePointId,
                Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = existingId, Price = (double)price.Value }] },
            }, cancellationToken: t);
        }
        else
        {
            var created = await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = pricePointId,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = [new CreateProductCurrencyPrice
                    {
                        Currency = currency,
                        Price = (int)Math.Ceiling(price.Value),
                        Role = CurrencyPriceRole.Baseline,
                    }],
                },
            }, cancellationToken: t);
            if (!whole)
            {
                var id = created.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase))?.Id
                    ?? throw new BillingException(502, "Maxio did not return the new currency price id.");
                await _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = id, Price = (double)price.Value }] },
                }, cancellationToken: t);
            }
        }

        var after = (await ReadPoint()).PricePoint.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        if (after?.Price is not double saved || Math.Abs(saved - (double)price.Value) > 0.0001)
            throw new BillingException(502, "Maxio did not store the requested price for that currency (the price point may use the site exchange rate).");
        return new CurrencyPriceDto(planId, currency, (decimal)saved);
    });

    // -------------------------------------------------------- subscriptions

    public Task<SubscriptionDto> Subscribe(string? user, string? planHandle, CancellationToken ct) => Guard(ct, async t =>
    {
        user = RequireUser(user);
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        var plan = await FindPlan(planHandle, t);

        using var _ = await Lock($"sub|{user}|{plan.Product.Handle}", t);
        var customerId = await EnsureCustomer(user, t);

        var existing = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: t);
        if (existing.Any(s => s.Subscription?.Product?.Handle == plan.Product.Handle && IsLive(s.Subscription.State)))
            throw new BillingException(409, $"You already have a live subscription to plan '{plan.Product.Handle}'.");

        var site = (await _client.Sites.ReadSite(cancellationToken: t)).Site;
        var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var started = DateTimeOffset.UtcNow.AddMinutes(-1);

        Subscription sub;
        try
        {
            sub = (await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Product.Handle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = method,
                    },
                },
            }, cancellationToken: t)).Subscription;
        }
        catch (SdkConnectionException)
        {
            var again = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: t);
            sub = again.Select(s => s.Subscription).FirstOrDefault(s => s?.Product?.Handle == plan.Product.Handle && IsLive(s.State) && s.CreatedAt >= started)
                ?? throw new BillingException(504, "Creating the subscription timed out and its outcome is unknown. Check your subscriptions before retrying.");
        }
        return await ToDto(sub, t);
    });

    public Task<SubscriptionDto> GetSubscription(string? user, int id, CancellationToken ct) => Guard(ct, async t =>
    {
        var sub = await ReadOwned(RequireUser(user), id, t);
        return await ToDto(sub, t);
    });

    public Task<SubscriptionDto> Pause(string? user, int id, CancellationToken ct) => Transition(user, id, ct,
        s => IsState(s, SubscriptionState.Active) || IsState(s, SubscriptionState.Trialing)
            ? null : "Only an active or trialing subscription can be paused.",
        t => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, new RequestOptions { MaxRetries = 0 }, t),
        s => IsState(s, SubscriptionState.OnHold));

    public Task<SubscriptionDto> Resume(string? user, int id, CancellationToken ct) => Transition(user, id, ct,
        s => IsState(s, SubscriptionState.OnHold) ? null : "Only a paused (on hold) subscription can be resumed.",
        t => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, new RequestOptions { MaxRetries = 0 }, t),
        s => !IsState(s, SubscriptionState.OnHold));

    public Task<SubscriptionDto> Cancel(string? user, int id, CancellationToken ct) => Transition(user, id, ct,
        s => IsState(s, SubscriptionState.Canceled) || IsState(s, SubscriptionState.Expired)
            ? "The subscription is already cancelled or expired." : null,
        t => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
        {
            SubscriptionId = id,
            Body = new CancellationRequest { Subscription = new CancellationOptions() },
        }, new RequestOptions { MaxRetries = 0 }, t),
        s => IsState(s, SubscriptionState.Canceled));

    public Task<SubscriptionDto> Restart(string? user, int id, CancellationToken ct) => Transition(user, id, ct,
        s => IsState(s, SubscriptionState.Canceled) ? null : "Only a cancelled subscription can be restarted.",
        t => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new ReactivateSubscriptionRequest { Resume = true, PreserveBalance = true, IncludeTrial = false },
        }, new RequestOptions { MaxRetries = 0 }, t),
        s => !IsState(s, SubscriptionState.Canceled));

    private Task<SubscriptionDto> Transition(string? user, int id, CancellationToken ct, Func<Subscription, string?> precondition,
        Func<CancellationToken, Task<SubscriptionResponse>> action, Func<Subscription, bool> settled) => Guard(ct, async t =>
    {
        var current = await ReadOwned(RequireUser(user), id, t);
        if (precondition(current) is string refusal) throw new BillingException(409, refusal);

        Subscription result;
        try
        {
            result = (await action(t)).Subscription;
        }
        catch (SdkConnectionException)
        {
            // Unknown outcome: settle by re-reading the subscription.
            result = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription;
            if (!settled(result))
                throw new BillingException(504, "The billing system did not answer and the change did not take effect. Try again.");
        }
        return await ToDto(result, t);
    });

    public Task<SubscriptionDto> Switch(string? user, int id, string? planHandle, CancellationToken ct) => Guard(ct, async t =>
    {
        user = RequireUser(user);
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        var current = await ReadOwned(user, id, t);
        var plan = await FindPlan(planHandle, t);
        var handle = plan.Product.Handle!;
        if (current.Product?.Handle == handle && !IsState(current, SubscriptionState.Canceled))
            throw new BillingException(409, "The subscription is already on that plan.");

        var noRetry = new RequestOptions { MaxRetries = 0 };
        try
        {
            if (IsState(current, SubscriptionState.Active) || IsState(current, SubscriptionState.Trialing)
                || IsState(current, SubscriptionState.PastDue) || IsState(current, SubscriptionState.SoftFailure))
            {
                await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = handle } },
                }, noRetry, t);
            }
            else
            {
                await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle, ProductChangeDelayed = false } },
                }, noRetry, t);
            }
        }
        catch (SdkConnectionException) { /* settled by the re-read below */ }

        var after = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription;
        if (after.Product?.Handle != handle)
            throw new BillingException(502, "The billing system did not move the subscription to the new plan.");
        return await ToDto(after, t);
    });

    public Task<UsageDto> Usage(string? user, int id, string? date, CancellationToken ct) => Guard(ct, async t =>
    {
        user = RequireUser(user);
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required in the form YYYY-MM-DD.");
        await ReadOwned(user, id, t);

        var components = await _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t);
        var since = new DateTimeOffset(day, TimeSpan.Zero);
        var result = new List<UsageComponentDto>();
        var anyTruncated = false;

        foreach (var c in components.Select(x => x.Component).Where(c => c?.ComponentId is not null && c.Kind == ComponentKind.MeteredComponent))
        {
            var usages = new List<UsageItemDto>();
            var truncated = false;
            decimal? total = 0;
            for (var page = 1; ; page++)
            {
                if (page > MaxUsagePages) { truncated = true; break; }
                var batch = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = c!.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = since.AddDays(1),
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: t);
                foreach (var u in batch.Select(b => b.Usage))
                {
                    // until_date is inclusive: keep only usage stamped on the requested calendar day.
                    if (u.CreatedAt is not DateTimeOffset at || at.Date != day.Date) continue;
                    var q = QuantityText(u.Quantity);
                    if (q is not null && decimal.TryParse(q, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) total += n; else total = null;
                    usages.Add(new UsageItemDto(u.Id, u.CreatedAt, q, u.Memo));
                }
                if (batch.Count < PerPage) break;
            }
            anyTruncated |= truncated;
            result.Add(new UsageComponentDto(c!.ComponentId!.Value, c.Name, c.UnitName, usages, usages.Count == 0 ? 0 : total, truncated));
        }
        return new UsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, anyTruncated);
    });

    public Task<SubscriptionDto> SetNextBillingDate(int id, string? value, CancellationToken ct) => Guard(ct, async t =>
    {
        if (string.IsNullOrWhiteSpace(value)) throw new BillingException(400, "nextBillingDate is required.");
        DateTimeOffset target;
        var dateOnly = DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d);
        if (dateOnly) target = new DateTimeOffset(d.Year, d.Month, d.Day, 12, 0, 0, TimeSpan.Zero);
        else if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out target))
            throw new BillingException(400, "nextBillingDate must be a date (YYYY-MM-DD) or an ISO-8601 timestamp.");
        if (target <= DateTimeOffset.UtcNow) throw new BillingException(400, "nextBillingDate must be in the future.");

        var current = await ReadSubscriptionRaw(id, t);
        if (!(IsState(current, SubscriptionState.Active) || IsState(current, SubscriptionState.Trialing)
              || IsState(current, SubscriptionState.PastDue) || IsState(current, SubscriptionState.SoftFailure)))
            throw new BillingException(409, "Only a subscription that renews (active, trialing, past due) can be given a next billing date.");
        if (!string.IsNullOrEmpty(current.SnapDay))
            throw new BillingException(409, "The subscription bills on a snap day, which would override a custom next billing date.");

        try
        {
            await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } },
            }, new RequestOptions { MaxRetries = 0 }, t);
        }
        catch (SdkConnectionException) { /* settled by the re-read below */ }

        var after = await ReadSubscriptionRaw(id, t);
        var ok = (after.NextAssessmentAt ?? after.CurrentPeriodEndsAt) is DateTimeOffset end
            && (dateOnly ? end.Date == target.Date : Math.Abs((end - target).TotalSeconds) < 2);
        if (!ok)
            throw new BillingException(502, "The billing system did not confirm the new next billing date.");
        return await ToDto(after, t);
    });

    // ---------------------------------------------------------------- helpers

    private static string RequireUser(string? user) =>
        string.IsNullOrWhiteSpace(user) ? throw new BillingException(401, "The token carries no user identity.") : user;

    private static bool IsState(Subscription s, SubscriptionState state) => s.State == state;
    private static bool IsLive(SubscriptionState? s) => s is not null && s != SubscriptionState.Canceled && s != SubscriptionState.Expired;

    private async Task<Subscription> ReadSubscriptionRaw(int id, CancellationToken t)
    {
        try
        {
            return (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new BillingException(404, $"Subscription {id} was not found.");
        }
    }

    /// <summary>Reads a subscription and requires it to belong to the caller; others get the same 404 as a missing one.</summary>
    private async Task<Subscription> ReadOwned(string user, int id, CancellationToken t)
    {
        var sub = await ReadSubscriptionRaw(id, t);
        if (sub.Customer?.Reference is not string reference || !string.Equals(reference, user, StringComparison.Ordinal))
            throw new BillingException(404, $"Subscription {id} was not found.");
        return sub;
    }

    private async Task<int> EnsureCustomer(string user, CancellationToken t)
    {
        using var _ = await Lock("customer|" + user, t);
        try
        {
            var found = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: t);
            if (found.Customer.Id is int fid) return fid;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }

        var local = user.Contains('@') ? user.Substring(0, user.IndexOf('@')) : user;
        try
        {
            var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = local.Length == 0 ? "Shopper" : local,
                        LastName = "Shopper",
                        Email = user.Contains('@') ? user : user + "@eshoponweb.invalid",
                        Reference = user,
                    },
                },
            }, cancellationToken: t);
            return created.Customer.Id ?? throw new BillingException(502, "Maxio did not return the new customer id.");
        }
        catch (SdkConnectionException)
        {
            var again = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: t);
            return again.Customer.Id ?? throw new BillingException(504, "Creating the customer timed out; its outcome is unknown.");
        }
    }

    private async Task<(List<ProductResponse> Plans, bool Truncated)> LoadPlans(CancellationToken t)
    {
        var brands = (await _brands.ListAsync(t)).Select(b => b.Brand).ToList();
        var plans = new List<ProductResponse>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MaxPlanPages) { truncated = true; break; }
            var batch = await _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PerPage }, cancellationToken: t);
            plans.AddRange(batch.Where(p => p.Product.ArchivedAt is null && p.Product.Id is not null && p.Product.Handle is not null
                && p.Product.ProductFamily?.Name is string fam && brands.Any(b => string.Equals(b, fam, StringComparison.OrdinalIgnoreCase))));
            if (batch.Count < PerPage) break;
        }
        return (plans, truncated);
    }

    /// <summary>A plan handle is valid only if GET /api/plans offers it.</summary>
    private async Task<ProductResponse> FindPlan(string handle, CancellationToken t)
    {
        var (plans, truncated) = await LoadPlans(t);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Product.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (truncated) throw new BillingException(503, "The plan catalog is too large to verify that plan.");
        throw new BillingException(404, $"'{handle}' is not a plan you can subscribe to.");
    }

    private static PlanDto ToPlanDto(ProductResponse r) => ToPlanDto(r.Product);

    private static PlanDto ToPlanDto(Product p) =>
        new(p.Id!.Value, p.Handle!, p.Name ?? p.Handle!, p.Description,
            (p.PriceInCents ?? 0) / 100m, p.ProductFamily?.Name);

    private async Task<SubscriptionDto> ToDto(Subscription s, CancellationToken t)
    {
        var (paid, verified) = await ComputePaid(s, t);
        return new SubscriptionDto(s.Id ?? 0, s.Product?.Handle, s.Product?.Name, s.State?.Value ?? "unknown", paid, verified,
            s.BalanceInCents, s.CurrentPeriodEndsAt, s.NextAssessmentAt ?? s.CurrentPeriodEndsAt);
    }

    /// <summary>paid = the balance is not above zero AND no open invoice has an amount due.</summary>
    private async Task<(bool Paid, bool Verified)> ComputePaid(Subscription s, CancellationToken t)
    {
        if (s.BalanceInCents is not long balance || balance > 0) return (false, true);
        if (s.Id is not int id) return (false, false);
        for (var page = 1; page <= MaxInvoicePages; page++)
        {
            var batch = await _client.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = id, Status = InvoiceStatus.Open, Page = page, PerPage = PerPage,
            }, cancellationToken: t);
            foreach (var inv in batch.Invoices)
            {
                if (inv.DueAmount is null || !decimal.TryParse(inv.DueAmount, NumberStyles.Float, CultureInfo.InvariantCulture, out var due) || due > 0)
                    return (false, true);
            }
            if (batch.Invoices.Count < PerPage) return (true, true);
        }
        return (false, false);
    }

    private static string? QuantityText(Quantity1? q)
    {
        if (q is null) return null;
        if (q.TryGetString(out var s)) return s;
        if (q.TryGetInt(out var i)) return i.ToString(CultureInfo.InvariantCulture);
        return null;
    }

    private static string Slug(string text)
    {
        var chars = text.Trim().ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray();
        return string.Join("-", new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    private static async Task<IDisposable> Lock(string key, CancellationToken t)
    {
        var sem = Locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await sem.WaitAsync(t);
        return new Releaser(sem);
    }

    private sealed class Releaser(SemaphoreSlim sem) : IDisposable
    {
        public void Dispose() => sem.Release();
    }

    // ------------------------------------------------- failure translation

    /// <summary>Runs a call under the 30 s whole-call budget and turns every SDK failure into a BillingException.</summary>
    private async Task<T> Guard<T>(CancellationToken ct, Func<CancellationToken, Task<T>> body)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (BillingException) { throw; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time.");
        }
        catch (ApiException ex)
        {
            var reason = Reason(ex);
            _logger.LogWarning("Maxio answered {Status} for {Method} {Uri}: {Reason}", (int)ex.StatusCode, ex.Method, ex.RequestUri, reason);
            var status = (int)ex.StatusCode;
            if (ex is ResponseDeserializationException) throw new BillingException(502, "The billing system returned a response that could not be processed.", ex);
            if (status == 404) throw new BillingException(404, "Not found at the billing system: " + reason, ex);
            if (status is 401 or 403) throw new BillingException(502, "The billing system is unavailable.", ex);
            if (status == 429) throw new BillingException(503, "The billing system is busy. Try again shortly.", ex);
            if (status is >= 400 and < 500) throw new BillingException(status == 400 ? 422 : status, "The billing system refused the request: " + reason, ex);
            throw new BillingException(502, "The billing system failed to process the request.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio timed out");
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(502, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or unusable");
            throw new BillingException(502, "The billing system is unavailable.", ex);
        }
    }

    private static string Join(ErrorListResponse1 e) => string.Join("; ", e.Errors);

    private static string Reason(ApiException ex)
    {
        string text = ex switch
        {
            ApiException<RawError> e => e.Error.ReadAsString(),
            ApiException<CreateProductFamilyError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b) : Raw(e.Error),
            ApiException<CreateProductError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b) : Raw(e.Error),
            ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b) : Raw(e.Error),
            ApiException<UpdateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b) : Raw(e.Error),
            ApiException<PauseSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b) : Raw(e.Error),
            ApiException<ResumeSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b) : Raw(e.Error),
            ApiException<ReactivateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b) : Raw(e.Error),
            ApiException<MigrateSubscriptionProductError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b) : Raw(e.Error),
            ApiException<CancelSubscriptionError> e => e.Error.TryGetCancelSubscriptionErrorResponse(out var b)
                ? (b.TryGetErrorListResponse1(out var l) ? Join(l) : "cancellation refused") : Raw(e.Error),
            ApiException<CreateCustomerError> e => e.Error.TryGetCustomerErrorResponse1(out var b)
                ? JsonSerializer.Serialize(b.Errors) : Raw(e.Error),
            ApiException<CreateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var b)
                ? JsonSerializer.Serialize(b.Errors) : Raw(e.Error),
            ApiException<UpdateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var b)
                ? JsonSerializer.Serialize(b.Errors) : Raw(e.Error),
            _ => string.Empty,
        };
        text = text.Trim();
        if (text.Length == 0) text = "HTTP " + (int)ex.StatusCode;
        return text.Length > 300 ? text.Substring(0, 300) : text;
    }

    private static string Raw(ApiError e) => e.TryGetRawError(out var raw) ? raw.ReadAsString() : string.Empty;
}
