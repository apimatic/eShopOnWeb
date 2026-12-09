using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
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
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one class that fronts the Maxio SDK. It owns the total time budget of a request, the translation
/// of provider failures into the caller's 4xx/5xx, the claims that stop duplicate writes, and the
/// re-read that settles a write whose connection failed.
/// </summary>
public class MaxioBillingService
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ClaimTtl = TimeSpan.FromMinutes(2);
    private const int PageSize = 200;
    private const int MaxPages = 25;
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private static bool? _relationshipInvoicing; // site setting, cached for the process

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly IRepository<CatalogBrand> _brands;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, CatalogContext db,
        IRepository<CatalogBrand> brands, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _db = db;
        _brands = brands;
        _logger = logger;
    }

    // ------------------------------------------------------------------ plans

    public async Task<ListPlansResponse> ListPlansAsync(CancellationToken requestAborted)
    {
        using var cts = Bounded(requestAborted);
        var ct = cts.Token;
        var response = new ListPlansResponse();
        for (var page = 1; ; page++)
        {
            if (page > MaxPages)
            {
                response.Truncated = true;
                break;
            }

            var batch = await Read(() => _client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: ct));
            foreach (var item in batch)
            {
                var p = item.Product;
                response.Plans.Add(new PlanDto
                {
                    Id = p.Id,
                    Handle = p.Handle,
                    Name = p.Name,
                    PriceInCents = p.PriceInCents,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                    Brand = p.ProductFamily?.Name,
                });
            }

            if (batch.Count < PageSize) break;
        }

        return response;
    }

    // ---------------------------------------------------------- subscriptions

    public async Task<SubscriptionDto> SubscribeAsync(string callerRef, string planHandle, CancellationToken requestAborted)
    {
        using var cts = Bounded(requestAborted);
        var ct = cts.Token;
        var key = $"sub:{callerRef}:{planHandle.Trim().ToLowerInvariant()}";
        return await WithClaim(key, "a subscription to this plan is already being created", async () =>
        {
            var customer = await EnsureCustomer(callerRef, ct);
            var collection = await CollectionMethodFor(ct);
            var attemptReference = Guid.NewGuid().ToString("N");
            var body = new MaxioAdvancedBilling.Models.CreateSubscriptionRequest
            {
                Subscription = new MaxioAdvancedBilling.Models.CreateSubscription
                {
                    ProductHandle = planHandle.Trim(),
                    CustomerReference = customer.Reference ?? callerRef,
                    PaymentCollectionMethod = collection,
                    Reference = attemptReference,
                },
            };
            var created = await Send<SubscriptionResponse, CreateSubscriptionError>(
                () => _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest { Body = body }, NoRetry, ct),
                e => e.TryGetErrorListResponse1(out var l) ? Reasons.Join(l.Errors) : null,
                settle: () => FindByReference(attemptReference, ct));
            return ToDto(RequireSubscription(created));
        }, ct);
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(string callerRef, int id, CancellationToken requestAborted)
    {
        using var cts = Bounded(requestAborted);
        return ToDto(await ReadOwned(id, callerRef, cts.Token));
    }

    public async Task<SubscriptionDto> PauseAsync(string callerRef, int id, CancellationToken requestAborted)
    {
        using var cts = Bounded(requestAborted);
        var ct = cts.Token;
        await ReadOwned(id, callerRef, ct);
        var r = await Send<SubscriptionResponse, PauseSubscriptionError>(
            () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, ct),
            e => e.TryGetErrorListResponse1(out var l) ? Reasons.Join(l.Errors) : null,
            settle: () => ReadIf(id, s => s.State?.Is("on_hold") == true, ct));
        return ToDto(RequireSubscription(r));
    }

    public async Task<SubscriptionDto> ResumeAsync(string callerRef, int id, CancellationToken requestAborted)
    {
        using var cts = Bounded(requestAborted);
        var ct = cts.Token;
        await ReadOwned(id, callerRef, ct);
        var r = await Send<SubscriptionResponse, ResumeSubscriptionError>(
            () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, ct),
            e => e.TryGetErrorListResponse1(out var l) ? Reasons.Join(l.Errors) : null,
            settle: () => ReadIf(id, s => s.State?.Is("on_hold") != true, ct));
        return ToDto(RequireSubscription(r));
    }

    public async Task<SubscriptionDto> CancelAsync(string callerRef, int id, CancellationToken requestAborted)
    {
        using var cts = Bounded(requestAborted);
        var ct = cts.Token;
        await ReadOwned(id, callerRef, ct);
        var r = await Send<SubscriptionResponse, CancelSubscriptionError>(
            () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, NoRetry, ct),
            e => e.TryGetCancelSubscriptionErrorResponse(out var m)
                ? (m.TryGetErrorListResponse1(out var l) ? Reasons.Join(l.Errors)
                    : m.TryGetSingleErrorResponse1(out var s) ? s.Error : null)
                : null,
            settle: () => ReadIf(id, s => s.State?.Is("canceled") == true, ct));
        return ToDto(RequireSubscription(r));
    }

    public async Task<SubscriptionDto> RestartAsync(string callerRef, int id, CancellationToken requestAborted)
    {
        using var cts = Bounded(requestAborted);
        var ct = cts.Token;
        await ReadOwned(id, callerRef, ct);
        var r = await Send<SubscriptionResponse, ReactivateSubscriptionError>(
            () => _client.SubscriptionStatus.ReactivateSubscription(
                new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, NoRetry, ct),
            e => e.TryGetErrorListResponse1(out var l) ? Reasons.Join(l.Errors) : null,
            settle: () => ReadIf(id, s => s.State?.Is("canceled") != true, ct));
        return ToDto(RequireSubscription(r));
    }

    public async Task<SubscriptionDto> SwitchPlanAsync(string callerRef, int id, string planHandle, CancellationToken requestAborted)
    {
        using var cts = Bounded(requestAborted);
        var ct = cts.Token;
        var handle = planHandle.Trim();
        await ReadOwned(id, callerRef, ct);
        var body = new UpdateSubscriptionRequest
        {
            Subscription = new MaxioAdvancedBilling.Models.UpdateSubscription { ProductHandle = handle },
        };
        var r = await Send<SubscriptionResponse, UpdateSubscriptionError>(
            () => _client.Subscriptions.UpdateSubscription(
                new UpdateSubscriptionOperationRequest { SubscriptionId = id, Body = body }, NoRetry, ct),
            e => e.TryGetErrorListResponse1(out var l) ? Reasons.Join(l.Errors) : null,
            settle: () => ReadIf(id, s => SameHandle(s.Product?.Handle, handle), ct));
        var sub = RequireSubscription(r);
        if (!SameHandle(sub.Product?.Handle, handle))
        {
            throw new BillingException(409, "Maxio did not move the subscription to the requested plan.");
        }

        return ToDto(sub);
    }

    // ----------------------------------------------------------------- usage

    public async Task<SubscriptionUsageResponse> UsageForDayAsync(string callerRef, int id, DateOnly day, CancellationToken requestAborted)
    {
        using var cts = Bounded(requestAborted);
        var ct = cts.Token;
        await ReadOwned(id, callerRef, ct);

        var components = await Read(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));

        var response = new SubscriptionUsageResponse { Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        // The provider filters by date in a zone of its own while each row carries the site's offset: ask for
        // a window a day either side and keep the rows whose own local date is the day asked for.
        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        foreach (var item in components.Select(c => c.Component).Where(c => c?.ComponentId != null
                     && c.Kind?.Is("metered_component") == true))
        {
            var componentId = item!.ComponentId!.Value;
            var dto = new ComponentUsageDto { ComponentId = componentId, ComponentHandle = item.ComponentHandle, Name = item.Name };
            for (var page = 1; ; page++)
            {
                if (page > MaxPages)
                {
                    dto.Truncated = true;
                    response.Truncated = true;
                    break;
                }

                var batch = await Read(() => _client.SubscriptionComponents.ListUsages(
                    new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = componentId,
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PageSize,
                    }, cancellationToken: ct));
                foreach (var u in batch.Select(b => b.Usage))
                {
                    // the day is the calendar day the row itself carries
                    if (u.CreatedAt is { } created && DateOnly.FromDateTime(created.DateTime) != day) continue;
                    dto.Usages.Add(new UsageDto
                    {
                        Id = u.Id,
                        Quantity = u.Quantity is { } q
                            ? (q.TryGetString(out var qs) ? qs : q.TryGetInt(out var qi) ? qi.ToString(CultureInfo.InvariantCulture) : null)
                            : null,
                        Memo = u.Memo,
                        CreatedAt = u.CreatedAt,
                    });
                }

                if (batch.Count < PageSize) break;
            }

            response.Components.Add(dto);
        }

        return response;
    }

    // ----------------------------------------------------------------- staff

    public async Task<PlanDto> CreatePlanAsync(string name, decimal monthlyPrice, string brand, CancellationToken requestAborted)
    {
        using var cts = Bounded(requestAborted);
        var ct = cts.Token;

        var brandName = brand.Trim();
        var catalogBrands = await _brands.ListAsync(ct);
        var match = catalogBrands.FirstOrDefault(b => string.Equals(b.Brand, brandName, StringComparison.OrdinalIgnoreCase));
        if (match == null)
        {
            throw new BillingException(422, "The brand is not in the shop's catalog.");
        }

        var family = await EnsureFamily(match.Brand, ct);
        var handle = Slug(match.Brand) + "-" + Slug(name);
        var request = new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
        {
            ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture),
            Body = new CreateOrUpdateProductRequest
            {
                Product = new CreateOrUpdateProduct
                {
                    Name = name.Trim(),
                    Handle = handle,
                    Description = name.Trim(),
                    PriceInCents = (long)decimal.Round(monthlyPrice * 100m),
                    Interval = 1,
                    IntervalUnit = IntervalUnit.Month,
                    RequireCreditCard = false,
                },
            },
        };

        var created = await WithClaim($"plan:{handle}", "a plan with this name is already being created", () =>
            Send<ProductResponse, CreateProductError>(
                () => _client.Products.CreateProduct(request, NoRetry, ct),
                e => e.TryGetErrorListResponse1(out var l) ? Reasons.Join(l.Errors) : null,
                settle: () => ReadProductByHandleOrNull(handle, ct)), ct);

        var p = created.Product;
        return new PlanDto
        {
            Id = p.Id,
            Handle = p.Handle,
            Name = p.Name,
            PriceInCents = p.PriceInCents,
            Interval = p.Interval,
            IntervalUnit = p.IntervalUnit?.Value,
            Brand = p.ProductFamily?.Name ?? match.Brand,
        };
    }

    public async Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, string currency, int price, CancellationToken requestAborted)
    {
        using var cts = Bounded(requestAborted);
        var ct = cts.Token;
        var product = (await Read(() => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: ct))).Product;
        if (product.DefaultProductPricePointId is not { } pricePointId)
        {
            throw new BillingException(422, "The plan has no default price point to price in another currency.");
        }

        var code = currency.Trim().ToUpperInvariant();
        var request = new CreateProductCurrencyPricesOperationRequest
        {
            ProductPricePointId = pricePointId,
            Body = new CreateProductCurrencyPricesRequest
            {
                CurrencyPrices = new[]
                {
                    new CreateProductCurrencyPrice { Currency = code, Price = price, Role = CurrencyPriceRole.Baseline },
                },
            },
        };

        var result = await WithClaim($"cur:{pricePointId}:{code}", "this currency price is already being created", () =>
            Send<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                () => _client.ProductPricePoints.CreateProductCurrencyPrices(request, NoRetry, ct),
                e => e.TryGetErrorArrayMapResponse1(out var m) ? Reasons.Join(m.Errors) : null,
                settle: () => CurrencyPriceOrNull(planId, pricePointId, code, ct)), ct);

        var created = result.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase))
                      ?? result.CurrencyPrices.FirstOrDefault();
        return new CurrencyPriceDto
        {
            PlanId = planId,
            Currency = created?.Currency ?? code,
            Price = created?.Price,
            FormattedPrice = created?.FormattedPrice,
        };
    }

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, DateOnly date, CancellationToken requestAborted)
    {
        using var cts = Bounded(requestAborted);
        var ct = cts.Token;
        // date-only values mean noon site time; send noon UTC on the date and confirm the result below
        var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        var body = new UpdateSubscriptionRequest
        {
            Subscription = new MaxioAdvancedBilling.Models.UpdateSubscription { NextBillingAt = at },
        };
        var r = await Send<SubscriptionResponse, UpdateSubscriptionError>(
            () => _client.Subscriptions.UpdateSubscription(
                new UpdateSubscriptionOperationRequest { SubscriptionId = id, Body = body }, NoRetry, ct),
            e => e.TryGetErrorListResponse1(out var l) ? Reasons.Join(l.Errors) : null,
            settle: () => ReadIf(id, s => BillsOn(s, date), ct));
        var sub = RequireSubscription(r);
        if (!BillsOn(sub, date))
        {
            throw new BillingException(409, "The billing date was not applied (the subscription may be on calendar billing).");
        }

        return ToDto(sub);
    }

    // --------------------------------------------------------------- helpers

    private static bool BillsOn(MaxioAdvancedBilling.Models.Subscription s, DateOnly date) =>
        s.CurrentPeriodEndsAt is { } end && DateOnly.FromDateTime(end.DateTime) == date;

    private static bool SameHandle(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static CancellationTokenSource Bounded(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        return cts;
    }

    private static string Slug(string s)
    {
        var chars = s.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray();
        var slug = string.Join("-", new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        return slug.Length == 0 ? "plan" : slug;
    }

    private static MaxioAdvancedBilling.Models.Subscription RequireSubscription(SubscriptionResponse r) =>
        r.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");

    private static SubscriptionDto ToDto(MaxioAdvancedBilling.Models.Subscription s)
    {
        if (s.BalanceInCents is not { } balance)
        {
            throw new BillingException(502, "Maxio did not return a balance for the subscription.");
        }

        return new SubscriptionDto
        {
            Id = s.Id,
            State = s.State?.Value,
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            BalanceInCents = balance,
            Paid = balance <= 0,
            CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
            CanceledAt = s.CanceledAt,
        };
    }

    private async Task<MaxioAdvancedBilling.Models.Subscription> ReadOwned(int id, string callerRef, CancellationToken ct)
    {
        var r = await Read(() => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        var sub = r.Subscription;
        var owner = sub?.Customer?.Reference?.Trim().ToLowerInvariant();
        if (sub == null || owner == null || owner != callerRef)
        {
            throw new BillingException(404, "Subscription not found.");
        }

        return sub;
    }

    private async Task<SubscriptionResponse?> ReadIf(int id, Func<MaxioAdvancedBilling.Models.Subscription, bool> predicate, CancellationToken ct)
    {
        var r = await Read(() => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return r.Subscription != null && predicate(r.Subscription) ? r : null;
    }

    private async Task<SubscriptionResponse?> FindByReference(string reference, CancellationToken ct)
    {
        try
        {
            return await Send<SubscriptionResponse, FindSubscriptionError>(
                () => _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct),
                _ => null);
        }
        catch (BillingException e) when (e.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<ProductResponse?> ReadProductByHandleOrNull(string handle, CancellationToken ct)
    {
        try
        {
            return await Read(() => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct));
        }
        catch (BillingException e) when (e.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<CurrencyPricesResponse?> CurrencyPriceOrNull(int planId, int pricePointId, string code, CancellationToken ct)
    {
        var r = await Read(() => _client.ProductPricePoints.ReadProductPricePoint(
            new ReadProductPricePointRequest { ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true }, cancellationToken: ct));
        var found = r.PricePoint.CurrencyPrices?.Where(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase)).ToList();
        return found is { Count: > 0 } ? new CurrencyPricesResponse { CurrencyPrices = found } : null;
    }

    private async Task<bool> CollectionIsRemittance(CancellationToken ct)
    {
        if (_relationshipInvoicing is { } cached) return cached;
        var site = (await Read(() => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        _relationshipInvoicing = site.RelationshipInvoicingEnabled == true;
        return _relationshipInvoicing.Value;
    }

    private async Task<CollectionMethod> CollectionMethodFor(CancellationToken ct) =>
        await CollectionIsRemittance(ct) ? CollectionMethod.Remittance : CollectionMethod.Invoice;

    private async Task<MaxioAdvancedBilling.Models.Customer> EnsureCustomer(string callerRef, CancellationToken ct)
    {
        try
        {
            return (await Read(() => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = callerRef }, cancellationToken: ct))).Customer;
        }
        catch (BillingException e) when (e.StatusCode == 404)
        {
            // not a customer yet: create one below
        }

        try
        {
            var at = callerRef.IndexOf('@');
            var first = at > 0 ? callerRef[..at] : callerRef;
            var body = new MaxioAdvancedBilling.Models.CreateCustomerRequest
            {
                Customer = new MaxioAdvancedBilling.Models.CreateCustomer
                {
                    FirstName = first,
                    LastName = "eShop",
                    Email = callerRef,
                    Reference = callerRef,
                },
            };
            return (await WithClaim($"cust:{callerRef}", "the customer is already being created", () =>
                Send<CustomerResponse, CreateCustomerError>(
                    () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest { Body = body }, NoRetry, ct),
                    e => e.TryGetCustomerErrorResponse1(out _) ? "Maxio rejected the customer details." : null,
                    settle: () => CustomerOrNull(callerRef, ct)), ct)).Customer;
        }
        catch (BillingException e) when (e.StatusCode is 409 or 422)
        {
            // another request created it (claim refused, or the provider refused a duplicate reference): use theirs
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var found = await CustomerOrNull(callerRef, ct);
                if (found != null) return found.Customer;
                await Task.Delay(300, ct);
            }

            throw;
        }
    }

    private async Task<CustomerResponse?> CustomerOrNull(string callerRef, CancellationToken ct)
    {
        try
        {
            return await Read(() => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = callerRef }, cancellationToken: ct));
        }
        catch (BillingException e) when (e.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<ProductFamily> EnsureFamily(string brandName, CancellationToken ct)
    {
        async Task<ProductFamily?> Find() =>
            (await Read(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct)))
            .Select(f => f.ProductFamily)
            .FirstOrDefault(f => f != null && string.Equals(f.Name, brandName, StringComparison.OrdinalIgnoreCase));

        var existing = await Find();
        if (existing?.Id != null) return existing;

        try
        {
            var created = await WithClaim($"fam:{Slug(brandName)}", "the brand's product family is already being created", () =>
                Send<ProductFamilyResponse, CreateProductFamilyError>(
                    () => _client.ProductFamilies.CreateProductFamily(
                        new CreateProductFamilyOperationRequest
                        {
                            Body = new MaxioAdvancedBilling.Models.CreateProductFamilyRequest
                            {
                                ProductFamily = new MaxioAdvancedBilling.Models.CreateProductFamily { Name = brandName, Handle = Slug(brandName) },
                            },
                        }, NoRetry, ct),
                    e => e.TryGetErrorListResponse1(out var l) ? Reasons.Join(l.Errors) : null,
                    settle: async () => (await Find()) is { } f ? new ProductFamilyResponse { ProductFamily = f } : null), ct);
            if (created.ProductFamily?.Id != null) return created.ProductFamily;
        }
        catch (BillingException e) when (e.StatusCode is 409 or 422)
        {
            var again = await Find();
            if (again?.Id != null) return again;
            throw;
        }

        throw new BillingException(502, "Maxio returned no product family.");
    }

    // ----------------------------------------------------------------- claims

    private async Task<T> WithClaim<T>(string key, string conflictMessage, Func<Task<T>> action, CancellationToken ct)
    {
        var claim = await TakeClaim(key, conflictMessage);
        try
        {
            return await action();
        }
        finally
        {
            await ReleaseClaim(claim);
        }
    }

    private async Task<BillingClaim> TakeClaim(string key, string conflictMessage)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var claim = new BillingClaim { Key = key, CreatedAtUtc = DateTime.UtcNow };
            try
            {
                _db.BillingClaims.Add(claim);
                await _db.SaveChangesAsync(CancellationToken.None); // the store's primary key refuses a second claim
                return claim;
            }
            catch (Exception e) when (e is DbUpdateException or InvalidOperationException or ArgumentException)
            {
                _db.ChangeTracker.Clear();
                var existing = await _db.BillingClaims.FirstOrDefaultAsync(c => c.Key == key);
                if (existing != null && attempt == 0 && DateTime.UtcNow - existing.CreatedAtUtc > ClaimTtl)
                {
                    // a claim whose owner never released it: drop it and claim once more
                    try
                    {
                        _db.BillingClaims.Remove(existing);
                        await _db.SaveChangesAsync(CancellationToken.None);
                    }
                    catch (DbUpdateException)
                    {
                        _db.ChangeTracker.Clear();
                        throw new BillingException(409, conflictMessage);
                    }

                    continue;
                }

                throw new BillingException(409, conflictMessage);
            }
        }

        throw new BillingException(409, conflictMessage);
    }

    private async Task ReleaseClaim(BillingClaim claim)
    {
        try
        {
            _db.BillingClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception e) when (e is DbUpdateException or InvalidOperationException)
        {
            _db.ChangeTracker.Clear();
            _logger.LogWarning(e, "Could not release billing claim {Key}; it expires on its own", claim.Key);
        }
    }

    // ------------------------------------------------- provider call boundary

    /// <summary>A read (Case B): any provider failure becomes the caller's status and reason.</summary>
    private Task<T> Read<T>(Func<Task<T>> call) where T : class => Run(call, ex => null, null);

    /// <summary>A call whose error is the typed <typeparamref name="TErr"/> (Case A); <paramref name="settle"/> re-reads after a lost connection.</summary>
    private Task<T> Send<T, TErr>(Func<Task<T>> call, Func<TErr, string?> reason, Func<Task<T?>>? settle = null)
        where T : class where TErr : ApiError =>
        Run(call, ex => ex is ApiException<TErr> typed ? reason(typed.Error) : null, settle);

    private async Task<T> Run<T>(Func<Task<T>> call, Func<ApiException, string?> reason, Func<Task<T?>>? settle) where T : class
    {
        try
        {
            return await call();
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogWarning(ex, "Maxio returned a body that could not be read (HTTP {Status})", (int)ex.StatusCode);
            if ((int)ex.StatusCode is >= 200 and < 300)
            {
                if (settle != null) return await Settle(settle, ex);
                throw new BillingException(502, "Maxio returned a response that could not be processed.", ex);
            }

            throw Fail(ex.StatusCode, null, ex);
        }
        catch (ApiException ex)
        {
            string? why = null;
            try { why = reason(ex); }
            catch (Exception) { /* the reason is best effort */ }
            _logger.LogInformation("Maxio answered HTTP {Status}: {Reason}", (int)ex.StatusCode, why);
            throw Fail(ex.StatusCode, why, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio could not be reached");
            if (settle != null) return await Settle(settle, ex);
            throw new BillingException(ex is SdkTimeoutException ? 504 : 503, "Maxio could not be reached.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or were refused");
            throw new BillingException(502, "The billing provider is unavailable.", ex);
        }
    }

    /// <summary>The write may have landed: re-read the provider instead of reporting a failure.</summary>
    private async Task<T> Settle<T>(Func<Task<T?>> settle, Exception cause) where T : class
    {
        T? found;
        try
        {
            found = await settle();
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Could not confirm the outcome of a write after a lost connection");
            throw new BillingException(504, "Maxio did not answer and the outcome could not be confirmed; check before retrying.", cause);
        }

        return found ?? throw new BillingException(503, "Maxio did not answer; the change was not applied. Try again.", cause);
    }

    private static BillingException Fail(HttpStatusCode status, string? reason, Exception inner)
    {
        var code = (int)status;
        var text = string.IsNullOrWhiteSpace(reason) ? $"Maxio refused the request (HTTP {code})." : reason!;
        return code switch
        {
            400 or 404 or 409 or 422 => new BillingException(code, text, inner),
            429 => new BillingException(503, "The billing provider is temporarily unavailable.", inner),
            _ => new BillingException(502, "The billing provider is unavailable.", inner),
        };
    }
}

internal static class Reasons
{
    public static string? Join(IEnumerable<string>? errors) =>
        errors == null ? null : string.Join("; ", errors);

    public static string? Join(IReadOnlyDictionary<string, System.Text.Json.JsonElement>? errors) =>
        errors == null ? null : string.Join("; ", errors.Select(kv => $"{kv.Key}: {string.Join(", ", Flatten(kv.Value).Distinct())}"));

    private static IEnumerable<string> Flatten(System.Text.Json.JsonElement e) =>
        e.ValueKind == System.Text.Json.JsonValueKind.Array
            ? e.EnumerateArray().Select(x => x.ValueKind == System.Text.Json.JsonValueKind.String ? x.GetString() ?? "" : x.ToString())
            : new[] { e.ValueKind == System.Text.Json.JsonValueKind.String ? e.GetString() ?? "" : e.ToString() };
}
