using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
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
using MaxioSubscription = MaxioAdvancedBilling.Models.Subscription;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Everything the billing endpoints do against Maxio. Maxio is the system of record: nothing is cached or
/// stubbed. A request the app or Maxio cannot carry out ends as a <see cref="BillingException"/> (4xx + reason).
/// </summary>
public class BillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly ClaimStore _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, ClaimStore claims,
        IReadRepository<CatalogBrand> brands, ILogger<BillingService> logger)
    {
        _client = client;
        _claims = claims;
        _brands = brands;
        _logger = logger;
    }

    // ------------------------------------------------------------------ plans

    public Task<(List<PlanDto> Plans, bool Truncated)> ListPlansAsync(CancellationToken ct) =>
        Guard(async ct =>
        {
            var (products, truncated) = await ReadPlansAsync(ct);
            return (products.Select(ToPlanDto).ToList(), truncated);
        }, ct);

    // -------------------------------------------------------------- subscribe

    public Task<SubscriptionDto> SubscribeAsync(string caller, string? planHandle, CancellationToken ct) =>
        Guard(async ct =>
        {
            if (string.IsNullOrWhiteSpace(planHandle))
            {
                throw new BillingException(400, "planHandle is required.");
            }

            var plan = await RequireOfferedPlanAsync(planHandle.Trim(), ct);

            await using var claim = await _claims.ClaimAsync($"subscribe:{caller}:{plan.Handle}", ct);
            var customerId = await EnsureCustomerAsync(caller, ct);
            var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
            var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            var reference = $"eshop-{Guid.NewGuid():N}";

            var created = await Write(
                async ct => (await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                            Reference = reference,
                        },
                    },
                }, cancellationToken: ct)).Subscription,
                async ct =>
                {
                    try
                    {
                        return (await _client.Subscriptions.FindSubscription(
                            new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct)).Subscription;
                    }
                    catch (ApiException ex) when ((int)ex.StatusCode == 404)
                    {
                        return null;
                    }
                },
                claim, ct);

            return await ToSubscriptionDtoAsync(RequireSubscription(created), ct);
        }, ct);

    // ------------------------------------------------------------------ read

    public Task<SubscriptionDto> GetSubscriptionAsync(string caller, int subscriptionId, CancellationToken ct) =>
        Guard(async ct => await ToSubscriptionDtoAsync(await OwnedAsync(subscriptionId, caller, ct), ct), ct);

    // ------------------------------------------------- pause/resume/cancel/restart

    public Task<SubscriptionDto> PauseAsync(string caller, int id, CancellationToken ct) =>
        Transition(caller, id, SubscriptionState.OnHold, null, async ct =>
            (await _client.SubscriptionStatus.PauseSubscription(
                new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription, ct);

    public Task<SubscriptionDto> ResumeAsync(string caller, int id, CancellationToken ct) =>
        Transition(caller, id, null, $"resume:{id}", async ct =>
            (await _client.SubscriptionStatus.ResumeSubscription(
                new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription, ct);

    public Task<SubscriptionDto> CancelAsync(string caller, int id, CancellationToken ct) =>
        Transition(caller, id, SubscriptionState.Canceled, null, async ct =>
            (await _client.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription, ct);

    public Task<SubscriptionDto> RestartAsync(string caller, int id, CancellationToken ct) =>
        Transition(caller, id, null, $"restart:{id}", async ct =>
            (await _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
            }, cancellationToken: ct)).Subscription, ct);

    private Task<SubscriptionDto> Transition(string caller, int id, SubscriptionState? expected, string? claimKey,
        Func<CancellationToken, Task<MaxioSubscription?>> call, CancellationToken ct) =>
        Guard(async ct =>
        {
            var before = await OwnedAsync(id, caller, ct);
            await using var claim = claimKey == null ? null : await _claims.ClaimAsync(claimKey, ct);
            var result = await Write(call,
                async ct =>
                {
                    // Re-read: the write took effect when the state moved off what it was before.
                    var now = (await _client.Subscriptions.ReadSubscription(
                        new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
                    var moved = expected != null
                        ? now?.State == expected
                        : now?.State != before.State;
                    return moved ? now : null;
                }, claim, ct);
            return await ToSubscriptionDtoAsync(RequireSubscription(result), ct);
        }, ct);

    // ---------------------------------------------------------------- switch

    public Task<SubscriptionDto> SwitchAsync(string caller, int id, string? planHandle, CancellationToken ct) =>
        Guard(async ct =>
        {
            if (string.IsNullOrWhiteSpace(planHandle))
            {
                throw new BillingException(400, "planHandle is required.");
            }

            var sub = await OwnedAsync(id, caller, ct);
            var plan = await RequireOfferedPlanAsync(planHandle.Trim(), ct);

            // Already on that plan: nothing to switch.
            if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.Ordinal))
            {
                return await ToSubscriptionDtoAsync(sub, ct);
            }

            await using var claim = await _claims.ClaimAsync($"switch:{id}", ct);
            var active = sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing;

            var result = await Write(
                async ct => active
                    ? (await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle },
                        },
                    }, cancellationToken: ct)).Subscription
                    : (await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest
                        {
                            Subscription = new UpdateSubscription { ProductHandle = plan.Handle },
                        },
                    }, cancellationToken: ct)).Subscription,
                async ct =>
                {
                    var now = (await _client.Subscriptions.ReadSubscription(
                        new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
                    return string.Equals(now?.Product?.Handle, plan.Handle, StringComparison.Ordinal) ? now : null;
                }, claim, ct);

            return await ToSubscriptionDtoAsync(RequireSubscription(result), ct);
        }, ct);

    // ----------------------------------------------------------------- usage

    public Task<UsageResponse> GetUsageAsync(string caller, int id, string? date, Guid correlationId, CancellationToken ct) =>
        Guard(async ct =>
        {
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            {
                throw new BillingException(400, "date is required, as YYYY-MM-DD.");
            }

            await OwnedAsync(id, caller, ct);

            var response = new UsageResponse(correlationId) { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
            var components = await _client.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct);

            var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            foreach (var item in components)
            {
                var component = item.Component;
                if (component?.ComponentId == null || component.Kind != ComponentKind.MeteredComponent)
                {
                    continue;
                }

                var dto = new ComponentUsageDto { ComponentId = component.ComponentId, Name = component.Name, UnitName = component.UnitName };
                for (var page = 1; ; page++)
                {
                    if (page > MaxPages)
                    {
                        response.Truncated = true;
                        break;
                    }

                    var usages = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = component.ComponentId.Value,
                        SinceDate = since,
                        UntilDate = since.AddDays(1),
                        Page = page,
                        PerPage = PageSize,
                    }, cancellationToken: ct);

                    foreach (var u in usages.Select(x => x.Usage).Where(x => x != null))
                    {
                        // The upper bound is inclusive of midnight: keep only usage recorded on the picked day.
                        if (u!.CreatedAt == null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day)
                        {
                            continue;
                        }

                        var quantity = ParseQuantity(u.Quantity);
                        dto.Usages.Add(new UsageRecordDto { UsageId = u.Id, RecordedAt = u.CreatedAt, Quantity = quantity, Memo = u.Memo });
                        dto.Quantity += quantity;
                    }

                    if (usages.Count < PageSize)
                    {
                        break;
                    }
                }

                response.Components.Add(dto);
            }

            return response;
        }, ct);

    private static decimal ParseQuantity(Quantity1? q)
    {
        if (q == null) return 0m;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0m;
    }

    // ------------------------------------------------------------ admin: plans

    public Task<PlanDto> CreatePlanAsync(string? name, decimal? monthlyPrice, string? brand, CancellationToken ct) =>
        Guard(async ct =>
        {
            if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
            if (monthlyPrice == null || monthlyPrice < 0) throw new BillingException(400, "monthlyPrice is required and cannot be negative.");
            if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "brand is required.");

            var brands = await _brands.ListAsync(ct);
            var catalogBrand = brands.FirstOrDefault(b => string.Equals(b.Brand, brand.Trim(), StringComparison.OrdinalIgnoreCase));
            if (catalogBrand == null)
            {
                throw new BillingException(400,
                    $"Unknown brand '{brand}'. Brands in the catalog: {string.Join(", ", brands.Select(b => b.Brand))}.");
            }

            var cents = (long)Math.Round(monthlyPrice.Value * 100m, MidpointRounding.AwayFromZero);
            var handle = Slug(name);
            if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");

            await using var claim = await _claims.ClaimAsync($"plan:{handle}", ct);
            var familyId = await EnsureFamilyAsync(catalogBrand.Brand, ct);

            var created = await Write(
                async ct => (await _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Handle = handle,
                            Description = name.Trim(),
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                        },
                    },
                }, cancellationToken: ct)).Product,
                async ct =>
                {
                    var (all, _) = await ReadPlansAsync(ct);
                    return all.FirstOrDefault(p => p.Handle == handle);
                }, claim, ct);

            return ToPlanDto(created ?? throw new BillingException(502, "Maxio returned no plan."));
        }, ct);

    private async Task<int> EnsureFamilyAsync(string brand, CancellationToken ct)
    {
        async Task<int?> FindAsync(CancellationToken ct) =>
            (await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct))
                .Select(f => f.ProductFamily)
                .FirstOrDefault(f => f != null && f.ArchivedAt == null
                                     && string.Equals(f.Name, brand, StringComparison.OrdinalIgnoreCase))?.Id;

        var existing = await FindAsync(ct);
        if (existing != null) return existing.Value;

        await using var claim = await _claims.ClaimAsync($"family:{Slug(brand)}", ct);
        existing = await FindAsync(ct);
        if (existing != null) return existing.Value;

        var created = await Write(
            async ct => (await _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest
                {
                    ProductFamily = new CreateProductFamily { Name = brand, Handle = Slug(brand) },
                },
            }, cancellationToken: ct)).ProductFamily,
            async ct =>
            {
                var id = await FindAsync(ct);
                return id == null ? null : new ProductFamily { Id = id };
            }, claim, ct);

        return created?.Id ?? throw new BillingException(502, "Maxio returned no product family.");
    }

    public Task<(int PlanId, List<CurrencyPriceDto> Prices)> SetCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct) =>
        Guard(async ct =>
        {
            if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3 || !currency.Trim().All(char.IsLetter))
                throw new BillingException(400, "currency is required, as a three-letter code such as EUR.");
            if (price == null || price <= 0) throw new BillingException(400, "price is required and must be greater than zero.");
            var code = currency.Trim().ToUpperInvariant();

            var (plans, _) = await ReadPlansAsync(ct);
            var plan = plans.FirstOrDefault(p => p.Id == planId)
                ?? throw new BillingException(404, $"No plan with id {planId}.");
            var pricePointId = plan.DefaultProductPricePointId
                ?? throw new BillingException(422, "The plan has no default price point to price.");

            var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
            if (string.Equals(site?.Currency, code, StringComparison.OrdinalIgnoreCase))
            {
                throw new BillingException(400, $"{code} is the site's own currency; give a price in another currency.");
            }

            await using var claim = await _claims.ClaimAsync($"currency:{planId}:{code}", ct);

            async Task<IReadOnlyList<CurrencyPrice>> ReadAsync(CancellationToken ct) =>
                (await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                {
                    ProductId = planId,
                    PricePointId = pricePointId,
                    CurrencyPrices = true,
                }, cancellationToken: ct)).PricePoint.CurrencyPrices ?? new List<CurrencyPrice>();

            var current = await ReadAsync(ct);
            var existing = current.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase)
                                                       && c.Role == CurrencyPriceRole.Baseline)
                           ?? current.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
            var exact = (double)price.Value;

            async Task<IReadOnlyList<CurrencyPrice>?> UpdateAsync(int id, CancellationToken ct) =>
                (await _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = id, Price = exact } },
                    },
                }, cancellationToken: ct)).CurrencyPrices;

            async Task<IReadOnlyList<CurrencyPrice>?> SettleAsync(CancellationToken ct)
            {
                var now = await ReadAsync(ct);
                return now.Any(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase) && c.Price == exact) ? now : null;
            }

            if (existing?.Id != null)
            {
                await Write(ct => UpdateAsync(existing.Id.Value, ct), SettleAsync, claim, ct);
            }
            else
            {
                var created = await Write(
                    async ct => (await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = new[]
                            {
                                new CreateProductCurrencyPrice
                                {
                                    Currency = code,
                                    Price = Math.Max(1, (int)Math.Round(price.Value, MidpointRounding.AwayFromZero)),
                                    Role = CurrencyPriceRole.Baseline,
                                },
                            },
                        },
                    }, cancellationToken: ct)).CurrencyPrices,
                    async ct =>
                    {
                        var now = await ReadAsync(ct);
                        return now.Any(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase)) ? now : null;
                    }, claim, ct);

                var made = created?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
                if (made?.Id != null && made.Price != exact)
                {
                    await Write(ct => UpdateAsync(made.Id.Value, ct), SettleAsync, claim, ct);
                }
            }

            var final = await ReadAsync(ct);
            return (planId, final.Select(c => new CurrencyPriceDto { Id = c.Id, Currency = c.Currency, Price = c.Price }).ToList());
        }, ct);

    // ---------------------------------------------------- admin: next billing

    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, DateOnly? date, CancellationToken ct) =>
        Guard(async ct =>
        {
            if (date == null) throw new BillingException(400, "date is required, as YYYY-MM-DD.");
            var day = date.Value;

            var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
            var result = await Write(
                async ct => (await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
                }, cancellationToken: ct)).Subscription,
                async ct =>
                {
                    var now = (await _client.Subscriptions.ReadSubscription(
                        new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
                    return now?.CurrentPeriodEndsAt != null && DateOnly.FromDateTime(now.CurrentPeriodEndsAt.Value.DateTime) == day ? now : null;
                }, null, ct);

            // The update answer carries no next billing date: confirm by reading it back.
            var confirmed = (await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription ?? result;
            return await ToSubscriptionDtoAsync(RequireSubscription(confirmed), ct);
        }, ct);

    // ------------------------------------------------------------- internals

    private async Task<(List<Product> Products, bool Truncated)> ReadPlansAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: ct);
            all.AddRange(items.Select(i => i.Product).Where(p => p != null && p.ArchivedAt == null && !string.IsNullOrEmpty(p.Handle))!);
            if (items.Count < PageSize) return (all, false);
        }

        return (all, true);
    }

    private async Task<Product> RequireOfferedPlanAsync(string handle, CancellationToken ct)
    {
        var (plans, truncated) = await ReadPlansAsync(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan != null) return plan;
        throw new BillingException(404, truncated
            ? $"Plan '{handle}' was not found (the plan list was too long to read in full)."
            : $"Plan '{handle}' is not one of the plans on offer.");
    }

    private async Task<int> EnsureCustomerAsync(string caller, CancellationToken ct)
    {
        async Task<int?> FindAsync(CancellationToken ct)
        {
            try
            {
                return (await _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = caller }, cancellationToken: ct)).Customer?.Id;
            }
            catch (ApiException ex) when ((int)ex.StatusCode == 404)
            {
                return null;
            }
        }

        var existing = await FindAsync(ct);
        if (existing != null) return existing.Value;

        ClaimStore.Claim claim;
        try
        {
            claim = await _claims.ClaimAsync($"customer:{caller}", ct);
        }
        catch (BillingException ex) when (ex.StatusCode == 409)
        {
            // Another request of the same shopper is creating the customer: wait for it, then use it.
            for (var attempt = 0; attempt < 20; attempt++)
            {
                await Task.Delay(500, ct);
                existing = await FindAsync(ct);
                if (existing != null) return existing.Value;
            }

            throw;
        }

        await using var _ = claim;
        existing = await FindAsync(ct);
        if (existing != null) return existing.Value;

        var local = caller.Contains('@') ? caller[..caller.IndexOf('@')] : caller;
        var created = await Write(
            async ct => (await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = local, LastName = local, Email = caller, Reference = caller },
                },
            }, cancellationToken: ct)).Customer,
            async ct =>
            {
                var id = await FindAsync(ct);
                return id == null ? null : new Customer { Id = id };
            }, claim, ct);

        return created?.Id ?? throw new BillingException(502, "Maxio returned no customer.");
    }

    private async Task<MaxioSubscription> OwnedAsync(int id, string caller, CancellationToken ct)
    {
        MaxioSubscription? sub;
        try
        {
            sub = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException ex) when ((int)ex.StatusCode == 404)
        {
            throw new BillingException(404, "Subscription not found.");
        }

        if (sub == null || !string.Equals(sub.Customer?.Reference, caller, StringComparison.OrdinalIgnoreCase))
        {
            throw new BillingException(404, "Subscription not found.");
        }

        return sub;
    }

    private static MaxioSubscription RequireSubscription(MaxioSubscription? s) =>
        s ?? throw new BillingException(502, "Maxio returned no subscription.");

    private async Task<SubscriptionDto> ToSubscriptionDtoAsync(MaxioSubscription sub, CancellationToken ct)
    {
        var dto = new SubscriptionDto
        {
            SubscriptionId = sub.Id ?? 0,
            State = sub.State?.ToString(),
            PlanHandle = sub.Product?.Handle,
            PlanName = sub.Product?.Name,
            BalanceDue = (sub.BalanceInCents ?? 0) / 100m,
            NextBillingAt = sub.CurrentPeriodEndsAt,
            CanceledAt = sub.CanceledAt,
        };

        // Paid = nothing owed: no balance, and no open invoice with an amount still due.
        var owes = (sub.BalanceInCents ?? 0) > 0;
        var truncated = false;
        if (!owes && sub.Id != null)
        {
            for (var page = 1; ; page++)
            {
                if (page > MaxPages)
                {
                    truncated = true;
                    break;
                }

                var invoices = (await _client.Invoices.ListInvoices(new ListInvoicesRequest
                {
                    SubscriptionId = sub.Id,
                    Status = InvoiceStatus.Open,
                    Page = page,
                    PerPage = PageSize,
                }, cancellationToken: ct)).Invoices;

                if (invoices.Any(i => decimal.TryParse(i.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var due) && due > 0))
                {
                    owes = true;
                    break;
                }

                if (invoices.Count < PageSize) break;
            }
        }

        dto.InvoicesTruncated = truncated;
        dto.Paid = !owes && !truncated;
        return dto;
    }

    private static PlanDto ToPlanDto(Product p) => new()
    {
        PlanId = p.Id ?? 0,
        Handle = p.Handle ?? string.Empty,
        Name = p.Name ?? string.Empty,
        MonthlyPrice = (p.PriceInCents ?? 0) / 100m,
        Interval = p.Interval ?? 0,
        IntervalUnit = p.IntervalUnit?.ToString(),
        Brand = p.ProductFamily?.Name,
    };

    private static string Slug(string text)
    {
        var sb = new StringBuilder();
        foreach (var c in text.Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(c)) sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }

        return sb.ToString().Trim('-');
    }

    /// <summary>
    /// Sends a write once. When the connection fails after Maxio may have acted, the outcome is settled by
    /// re-reading Maxio: <paramref name="settle"/> returns the result when the write took effect, null when it
    /// did not, and throws when the re-read fails too (the outcome stays unknown and the claim is kept).
    /// </summary>
    private async Task<T?> Write<T>(Func<CancellationToken, Task<T?>> call, Func<CancellationToken, Task<T?>> settle,
        ClaimStore.Claim? claim, CancellationToken ct) where T : class
    {
        try
        {
            return await call(ct);
        }
        catch (SdkConnectionException ex)
        {
            T? settled;
            try
            {
                settled = await settle(ct);
            }
            catch (Exception)
            {
                claim?.Retain();
                _logger.LogError(ex, "Maxio write outcome unknown");
                throw new BillingException(503, "Billing is temporarily unavailable and it is not known whether the change was made. Check the subscription before trying again.", ex);
            }

            if (settled != null) return settled;
            throw new BillingException(503, "Billing is temporarily unavailable. The change was not made.", ex);
        }
    }

    private async Task<T> Guard<T>(Func<CancellationToken, Task<T>> body, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (BillingException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(503, "Billing did not answer in time.");
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            var reason = Reason(ex);
            _logger.LogWarning("Maxio answered {Status}: {Reason}", status, reason);
            var mapped = status switch
            {
                401 or 403 => 502,
                429 => 503,
                >= 400 and < 500 => status,
                _ => 502,
            };
            throw new BillingException(mapped, mapped is 502 or 503 ? "Billing is temporarily unavailable." : reason ?? $"Maxio refused the request ({status}).", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio connection failure");
            throw new BillingException(503, "Billing is temporarily unavailable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new BillingException(502, "Billing is not available.", ex);
        }
    }

    private static string? Reason(ApiException ex)
    {
        static string? Body(object? o) => o == null ? null : JsonSerializer.Serialize(o, o.GetType());
        static string? Lst(ErrorListResponse1? e) => e?.Errors == null ? null : string.Join("; ", e.Errors);
        static string? Map(IReadOnlyDictionary<string, JsonElement>? errors) =>
            errors == null ? null : string.Join("; ", errors.Select(kv => kv.Key + ": " + (kv.Value.ValueKind == JsonValueKind.Array
                ? string.Join(", ", kv.Value.EnumerateArray().Select(x => x.ToString()).Distinct())
                : kv.Value.ToString())));
        static string? Raw(MaxioAdvancedBilling.Core.ErrorResponse.ApiError e) =>
            e.TryGetRawError(out var raw) ? raw.ReadAsString() : null;

        return ex switch
        {
            ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError> r => r.Error.ReadAsString(),
            ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var v) ? Lst(v) : Raw(e.Error),
            ApiException<UpdateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var v) ? Lst(v) : Raw(e.Error),
            ApiException<MigrateSubscriptionProductError> e => e.Error.TryGetErrorListResponse1(out var v) ? Lst(v) : Raw(e.Error),
            ApiException<PauseSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var v) ? Lst(v) : Raw(e.Error),
            ApiException<ResumeSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var v) ? Lst(v) : Raw(e.Error),
            ApiException<ReactivateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var v) ? Lst(v) : Raw(e.Error),
            ApiException<CancelSubscriptionError> e => e.Error.TryGetCancelSubscriptionErrorResponse(out var v) ? Body(v) : Raw(e.Error),
            ApiException<CreateProductError> e => e.Error.TryGetErrorListResponse1(out var v) ? Lst(v) : Raw(e.Error),
            ApiException<CreateProductFamilyError> e => e.Error.TryGetErrorListResponse1(out var v) ? Lst(v) : Raw(e.Error),
            ApiException<CreateCustomerError> e => e.Error.TryGetCustomerErrorResponse1(out var v) ? Body(v.Errors) : Raw(e.Error),
            ApiException<CreateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var v) ? Map(v.Errors) : Raw(e.Error),
            ApiException<UpdateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var v) ? Map(v.Errors) : Raw(e.Error),
            ApiException<FindSubscriptionError> e => Raw(e.Error),
            _ => null,
        };
    }
}
