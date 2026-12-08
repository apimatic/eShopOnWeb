using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing, with Maxio as the system of record. Every public method runs inside
/// <see cref="RunAsync{T}"/>, which bounds the whole request and turns SDK failures into
/// <see cref="BillingException"/> (a 4xx/5xx status with a reason).
/// </summary>
public class MaxioBillingService
{
    private const int PAGE_SIZE = 200;
    private const int MAX_PAGES = 50;
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(90);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _catalog;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, CatalogContext catalog,
        UserManager<ApplicationUser> users, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _catalog = catalog;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<ListPlansResponse> ListPlansAsync(CancellationToken ct)
        => RunAsync(ct, async t =>
        {
            var (plans, truncated) = await OfferedPlansAsync(t);
            return new ListPlansResponse { Plans = plans.Select(ToPlanDto).ToList(), Truncated = truncated };
        });

    /// <summary>Plans offered by this shop: non-archived products whose product family is a catalog brand.</summary>
    private async Task<(List<Product> Plans, bool Truncated)> OfferedPlansAsync(CancellationToken ct)
    {
        var brands = (await _catalog.CatalogBrands.AsNoTracking().Select(b => b.Brand).ToListAsync(ct))
            .Select(b => b.Trim().ToLowerInvariant()).ToHashSet();
        var plans = new List<Product>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MAX_PAGES) { truncated = true; break; }
            var items = await _client.Products.ListProducts(
                new MaxioAdvancedBilling.Requests.Products.ListProductsRequest { Page = page, PerPage = PAGE_SIZE },
                cancellationToken: ct);
            if (items.Count == 0) break;
            foreach (var item in items)
            {
                var p = item.Product;
                if (p?.Handle is null || p.ArchivedAt is not null) continue;
                var family = p.ProductFamily?.Name;
                if (family is not null && brands.Contains(family.Trim().ToLowerInvariant())) plans.Add(p);
            }
            if (items.Count < PAGE_SIZE) break;
        }
        return (plans, truncated);
    }

    private async Task<Product> OfferedPlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "planHandle is required.");
        var (plans, truncated) = await OfferedPlansAsync(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan is null)
            throw new BillingException(404, $"'{handle}' is not a plan that can be subscribed to."
                + (truncated ? " (The plan list was too long to check completely.)" : ""));
        return plan;
    }

    private static PlanDto ToPlanDto(Product p) => new()
    {
        Id = p.Id ?? 0,
        Handle = p.Handle ?? string.Empty,
        Name = p.Name ?? string.Empty,
        Brand = p.ProductFamily?.Name ?? string.Empty,
        MonthlyPrice = (p.PriceInCents ?? 0) / 100m
    };

    // ----------------------------------------------------------- subscribe

    public Task<SubscriptionDto> SubscribeAsync(string username, string? planHandle, CancellationToken ct)
        => RunAsync(ct, async t =>
        {
            var plan = await OfferedPlanAsync(planHandle, t);
            var key = $"sub:{username.ToLowerInvariant()}:{plan.Handle!.ToLowerInvariant()}";
            await ClaimAsync(key, "You are already subscribed to this plan (or a subscribe for it is in progress).", t);
            try
            {
                var customerId = await FindOrCreateCustomerAsync(username, t);
                Subscription sub;
                try
                {
                    sub = await CreateSubscriptionAsync(customerId, plan.Handle!, CollectionMethod.Remittance, t);
                }
                catch (BillingException ex) when (ex.StatusCode == 422
                    && ex.Message.Contains("collection", StringComparison.OrdinalIgnoreCase))
                {
                    // The site does not accept remittance without a payment profile: invoice instead.
                    sub = await CreateSubscriptionAsync(customerId, plan.Handle!, CollectionMethod.Invoice, t);
                }
                await SetClaimSubscriptionAsync(key, sub.Id, t);
                _logger.LogInformation("Subscribed {User} to {Plan} as subscription {Id}", username, plan.Handle, sub.Id);
                return await BuildDtoAsync(sub, t);
            }
            catch
            {
                await ReleaseClaimAsync(key);
                throw;
            }
        });

    private async Task<int> FindOrCreateCustomerAsync(string username, CancellationToken ct)
    {
        var existing = await TryReadCustomerAsync(username, ct);
        if (existing is not null) return existing.Value;

        var user = await _users.FindByNameAsync(username);
        var email = user?.Email ?? username;
        var local = email.Split('@')[0];
        try
        {
            var created = await _client.Customers.CreateCustomer(
                new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = local,
                            LastName = local,
                            Email = email,
                            Reference = username
                        }
                    }
                }, cancellationToken: ct);
            return created.Customer?.Id ?? throw new BillingException(502, "Billing provider returned no customer.");
        }
        catch (Exception ex) when (IsUnknownOutcome(ex))
        {
            // The create may have landed: look the customer up by its reference.
            var found = await TryReadCustomerAsync(username, ct);
            if (found is not null) return found.Value;
            throw;
        }
    }

    private async Task<int?> TryReadCustomerAsync(string username, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = username },
                cancellationToken: ct);
            return r.Customer?.Id;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<Subscription> CreateSubscriptionAsync(int customerId, string handle, CollectionMethod method, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.CreateSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method
                        }
                    }
                }, cancellationToken: ct);
            return r.Subscription ?? throw new BillingException(502, "Billing provider returned no subscription.");
        }
        catch (Exception ex) when (IsUnknownOutcome(ex))
        {
            // The create may have landed: a subscription of this customer on this product settles it.
            var list = await _client.Subscriptions.ListSubscriptions(
                new MaxioAdvancedBilling.Requests.Subscriptions.ListSubscriptionsRequest { CustomerId = customerId, PerPage = PAGE_SIZE },
                cancellationToken: ct);
            var match = list.Select(x => x.Subscription)
                .FirstOrDefault(s => s?.Product?.Handle == handle && s.State != SubscriptionState.Canceled);
            if (match is not null) return match;
            throw;
        }
    }

    // ------------------------------------------------------ read / paid

    public Task<SubscriptionDto> GetSubscriptionAsync(string username, int id, CancellationToken ct)
        => RunAsync(ct, async t => await BuildDtoAsync(await ReadOwnedAsync(username, id, t), t));

    private async Task<Subscription> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        var r = await _client.Subscriptions.ReadSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id },
            cancellationToken: ct);
        return r.Subscription ?? throw new BillingException(502, "Billing provider returned no subscription.");
    }

    private async Task<Subscription> ReadOwnedAsync(string username, int id, CancellationToken ct)
    {
        Subscription sub;
        try { sub = await ReadSubscriptionAsync(id, ct); }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            throw new BillingException(404, "Subscription not found.");
        }
        if (!string.Equals(sub.Customer?.Reference, username, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<SubscriptionDto> BuildDtoAsync(Subscription sub, CancellationToken ct)
    {
        var balance = (sub.BalanceInCents ?? 0) / 100m;
        var owes = balance > 0;
        var truncated = false;
        if (!owes && sub.Id is int id)
        {
            foreach (var status in new[] { InvoiceStatus.Open, InvoiceStatus.Processing })
            {
                for (var page = 1; !owes; page++)
                {
                    if (page > MAX_PAGES) { truncated = true; break; }
                    var r = await _client.Invoices.ListInvoices(
                        new MaxioAdvancedBilling.Requests.Invoices.ListInvoicesRequest
                        {
                            SubscriptionId = id,
                            Status = status,
                            Page = page,
                            PerPage = PAGE_SIZE
                        }, cancellationToken: ct);
                    if (r.Invoices.Count == 0) break;
                    owes = r.Invoices.Any(i => decimal.TryParse(i.DueAmount, NumberStyles.Number,
                        CultureInfo.InvariantCulture, out var due) && due > 0);
                    if (r.Invoices.Count < PAGE_SIZE) break;
                }
                if (owes) break;
            }
        }
        return new SubscriptionDto
        {
            Id = sub.Id ?? 0,
            State = sub.State?.Value ?? string.Empty,
            PlanHandle = sub.Product?.Handle ?? string.Empty,
            PlanName = sub.Product?.Name ?? string.Empty,
            NextBillingAt = sub.NextAssessmentAt,
            Balance = balance,
            Paid = !owes && !truncated,
            PaidCheckTruncated = truncated
        };
    }

    // ------------------------------------------- pause / resume / cancel / restart

    public Task<SubscriptionDto> PauseAsync(string username, int id, CancellationToken ct)
        => RunAsync(ct, async t =>
        {
            await ReadOwnedAsync(username, id, t);
            var sub = await WriteStateAsync(id, c => _client.SubscriptionStatus.PauseSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id },
                cancellationToken: c), s => s.State == SubscriptionState.OnHold, t);
            return await BuildDtoAsync(sub, t);
        });

    public Task<SubscriptionDto> ResumeAsync(string username, int id, CancellationToken ct)
        => RunAsync(ct, async t =>
        {
            var current = await ReadOwnedAsync(username, id, t);
            if (current.State != SubscriptionState.OnHold)
                throw new BillingException(409, $"Only a paused subscription can be resumed; this one is {current.State?.Value}.");
            return await BuildDtoAsync(await ResumeCoreAsync(id, t), t);
        });

    private Task<Subscription> ResumeCoreAsync(int id, CancellationToken ct)
        => WriteStateAsync(id, c => _client.SubscriptionStatus.ResumeSubscription(
            new MaxioAdvancedBilling.Requests.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id },
            cancellationToken: c), s => s.State != SubscriptionState.OnHold, ct);

    public Task<SubscriptionDto> CancelAsync(string username, int id, CancellationToken ct)
        => RunAsync(ct, async t =>
        {
            var current = await ReadOwnedAsync(username, id, t);
            if (current.State == SubscriptionState.Canceled)
                throw new BillingException(409, "The subscription is already cancelled.");
            var sub = await WriteStateAsync(id, c => _client.SubscriptionStatus.CancelSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id },
                cancellationToken: c), s => s.State == SubscriptionState.Canceled, t);
            return await BuildDtoAsync(sub, t);
        });

    public Task<SubscriptionDto> RestartAsync(string username, int id, CancellationToken ct)
        => RunAsync(ct, async t =>
        {
            var current = await ReadOwnedAsync(username, id, t);
            if (current.State != SubscriptionState.Canceled && current.State != SubscriptionState.Unpaid
                && current.State != SubscriptionState.TrialEnded)
                throw new BillingException(409, $"Only a cancelled subscription can be restarted; this one is {current.State?.Value}.");
            return await BuildDtoAsync(await ReactivateCoreAsync(id, t), t);
        });

    private Task<Subscription> ReactivateCoreAsync(int id, CancellationToken ct)
        => WriteStateAsync(id, c => _client.SubscriptionStatus.ReactivateSubscription(
            new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true, Resume = Resume.Bool(true) }
            }, cancellationToken: c),
            s => s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Unpaid
                && s.State != SubscriptionState.TrialEnded, ct);

    // ---------------------------------------------------------------- switch

    public Task<SubscriptionDto> SwitchPlanAsync(string username, int id, string? planHandle, CancellationToken ct)
        => RunAsync(ct, async t =>
        {
            var plan = await OfferedPlanAsync(planHandle, t);
            var handle = plan.Handle!;
            var sub = await ReadOwnedAsync(username, id, t);
            if (string.Equals(sub.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase)
                && sub.NextProductId is null && sub.State != SubscriptionState.Canceled)
                throw new BillingException(409, "The subscription is already on this plan.");

            // An immediate switch wins over a scheduled (delayed) one.
            if (sub.NextProductId is not null)
                sub = await UpdateProductAsync(id, new UpdateSubscription { NextProductId = string.Empty }, s => s.NextProductId is null, t);

            if (sub.State == SubscriptionState.OnHold)
                sub = await ResumeCoreAsync(id, t);

            if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing)
            {
                sub = await MigrateAsync(id, handle, t);
            }
            else if (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Unpaid
                || sub.State == SubscriptionState.TrialEnded)
            {
                // Change the plan first, then bring the subscription back so the shopper is on the new plan.
                try
                {
                    sub = await UpdateProductAsync(id, new UpdateSubscription { ProductHandle = handle },
                        s => string.Equals(s.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase), t);
                    sub = await ReactivateCoreAsync(id, t);
                }
                catch (BillingException ex) when (ex.StatusCode is >= 400 and < 500)
                {
                    sub = await ReactivateCoreAsync(id, t);
                    sub = await MigrateAsync(id, handle, t);
                }
            }
            else
            {
                sub = await UpdateProductAsync(id, new UpdateSubscription { ProductHandle = handle },
                    s => string.Equals(s.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase), t);
            }

            if (!string.Equals(sub.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase))
                sub = await MigrateAsync(id, handle, t);
            _logger.LogInformation("Subscription {Id} of {User} switched to {Plan}", id, username, handle);
            return await BuildDtoAsync(sub, t);
        });

    private Task<Subscription> MigrateAsync(int id, string handle, CancellationToken ct)
        => WriteStateAsync(id, c => _client.SubscriptionProducts.MigrateSubscriptionProduct(
            new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = handle }
                }
            }, cancellationToken: c),
            s => string.Equals(s.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase), ct);

    private Task<Subscription> UpdateProductAsync(int id, UpdateSubscription change, Func<Subscription, bool> done, CancellationToken ct)
        => WriteStateAsync(id, c => _client.Subscriptions.UpdateSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = change }
            }, cancellationToken: c), done, ct);

    // ----------------------------------------------------------------- usage

    public Task<UsageResponse> UsageForDayAsync(string username, int id, string? date, CancellationToken ct)
        => RunAsync(ct, async t =>
        {
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw new BillingException(400, "date is required and must be formatted YYYY-MM-DD.");
            await ReadOwnedAsync(username, id, t);

            var comps = await _client.SubscriptionComponents.ListSubscriptionComponents(
                new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id },
                cancellationToken: t);
            var response = new UsageResponse { Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
            foreach (var c in comps.Select(x => x.Component).Where(c => c?.ComponentId is not null
                && (c.Kind == ComponentKind.MeteredComponent || c.Kind == ComponentKind.PrepaidUsageComponent)))
            {
                var dto = new ComponentUsageDto { ComponentId = c!.ComponentId!.Value, ComponentHandle = c.ComponentHandle, Name = c.Name };
                var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                for (var page = 1; ; page++)
                {
                    if (page > MAX_PAGES) { response.Truncated = true; break; }
                    var usages = await _client.SubscriptionComponents.ListUsages(
                        new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListUsagesRequest
                        {
                            SubscriptionIdOrReference = id,
                            ComponentId = c.ComponentId.Value,
                            SinceDate = since,
                            UntilDate = since.AddDays(1),
                            Page = page,
                            PerPage = PAGE_SIZE
                        }, cancellationToken: t);
                    if (usages.Count == 0) break;
                    foreach (var u in usages.Select(x => x.Usage))
                    {
                        // The range bounds are inclusive midnights: keep only the picked day, in the site's own offset.
                        if (u?.CreatedAt is null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                        var q = QuantityText(u.Quantity);
                        dto.Usages.Add(new UsageItemDto { Id = u.Id, Quantity = q, Memo = u.Memo, CreatedAt = u.CreatedAt });
                        if (decimal.TryParse(q, NumberStyles.Number, CultureInfo.InvariantCulture, out var n)) dto.TotalQuantity += n;
                    }
                    if (usages.Count < PAGE_SIZE) break;
                }
                response.Components.Add(dto);
            }
            return response;
        });

    private static string? QuantityText(Quantity1? q)
    {
        if (q is null) return null;
        if (q.TryGetString(out var s)) return s;
        if (q.TryGetInt(out var i)) return i.ToString(CultureInfo.InvariantCulture);
        return q.TryGetUnknown(out var u) ? u.ToString() : null;
    }

    // ------------------------------------------------------------- admin: plans

    public Task<PlanDto> CreatePlanAsync(string? name, decimal? monthlyPrice, string? brand, CancellationToken ct)
        => RunAsync(ct, async t =>
        {
            if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
            if (monthlyPrice is null || monthlyPrice < 0) throw new BillingException(400, "monthlyPrice is required and cannot be negative.");
            if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "brand is required.");
            var catalogBrand = (await _catalog.CatalogBrands.AsNoTracking().ToListAsync(t))
                .FirstOrDefault(b => string.Equals(b.Brand.Trim(), brand.Trim(), StringComparison.OrdinalIgnoreCase));
            if (catalogBrand is null)
                throw new BillingException(400, $"'{brand}' is not a brand in the catalog.");

            var handle = Slug(name);
            if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");
            var key = $"plan:{handle}";
            await ClaimAsync(key, $"A plan '{handle}' is being created.", t);
            try
            {
                if (await ProductByHandleAsync(handle, t) is not null)
                    throw new BillingException(409, $"A plan with handle '{handle}' already exists.");
                var familyId = await FamilyIdAsync(catalogBrand.Brand, t);
                var cents = (long)Math.Round(monthlyPrice.Value * 100m, MidpointRounding.AwayFromZero);
                Product product;
                try
                {
                    var r = await _client.Products.CreateProduct(
                        new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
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
                                    RequireCreditCard = false
                                }
                            }
                        }, cancellationToken: t);
                    product = r.Product ?? throw new BillingException(502, "Billing provider returned no plan.");
                }
                catch (Exception ex) when (IsUnknownOutcome(ex))
                {
                    var landed = await ProductByHandleAsync(handle, t);
                    product = landed ?? throw new BillingException(502, "Creating the plan did not complete; please try again.", ex);
                }
                return ToPlanDto(product);
            }
            finally
            {
                await ReleaseClaimAsync(key);
            }
        });

    private async Task<Product?> ProductByHandleAsync(string handle, CancellationToken ct)
    {
        try
        {
            var r = await _client.Products.ReadProductByHandle(
                new MaxioAdvancedBilling.Requests.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct);
            return r.Product;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<int> FamilyIdAsync(string brand, CancellationToken ct)
    {
        var families = await _client.ProductFamilies.ListProductFamilies(
            new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct);
        var found = families.Select(f => f.ProductFamily).FirstOrDefault(f =>
            f?.Name is not null && string.Equals(f.Name.Trim(), brand.Trim(), StringComparison.OrdinalIgnoreCase));
        if (found?.Id is int id) return id;
        var created = await _client.ProductFamilies.CreateProductFamily(
            new MaxioAdvancedBilling.Requests.ProductFamilies.CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest
                {
                    ProductFamily = new CreateProductFamily { Name = brand.Trim(), Handle = Slug(brand) }
                }
            }, cancellationToken: ct);
        return created.ProductFamily?.Id ?? throw new BillingException(502, "Billing provider returned no product family.");
    }

    public Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct)
        => RunAsync(ct, async t =>
        {
            if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
                throw new BillingException(400, "currency is required and must be a 3-letter currency code.");
            if (price is null || price < 0) throw new BillingException(400, "price is required and cannot be negative.");
            var code = currency.Trim().ToUpperInvariant();

            Product product;
            try
            {
                product = (await _client.Products.ReadProduct(
                    new MaxioAdvancedBilling.Requests.Products.ReadProductRequest { ProductId = planId }, cancellationToken: t)).Product
                    ?? throw new BillingException(404, "Plan not found.");
            }
            catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
            {
                throw new BillingException(404, "Plan not found.");
            }
            var brands = (await _catalog.CatalogBrands.AsNoTracking().Select(b => b.Brand).ToListAsync(t))
                .Select(b => b.Trim().ToLowerInvariant()).ToHashSet();
            if (product.ArchivedAt is not null || product.ProductFamily?.Name is null
                || !brands.Contains(product.ProductFamily.Name.Trim().ToLowerInvariant()))
                throw new BillingException(404, "Plan not found.");

            var site = (await _client.Sites.ReadSite(cancellationToken: t)).Site;
            if (string.Equals(site?.Currency, code, StringComparison.OrdinalIgnoreCase))
                throw new BillingException(400, $"{code} is the site's own currency; the plan's monthly price already covers it.");
            if (site?.NonPrimaryCurrencies is null
                || !site.NonPrimaryCurrencies.Any(c => string.Equals(c, code, StringComparison.OrdinalIgnoreCase)))
                throw new BillingException(400, $"{code} is not a currency enabled on the billing site.");
            var pricePointId = product.DefaultProductPricePointId
                ?? throw new BillingException(409, "The plan has no default price point.");

            var key = $"cur:{planId}:{code}";
            await ClaimAsync(key, $"A {code} price for this plan is being set.", t);
            try
            {
                var existing = await ReadCurrencyPriceAsync(planId, pricePointId, code, t);
                if (existing is null)
                {
                    await WriteCurrencyAsync(planId, () => _client.ProductPricePoints.CreateProductCurrencyPrices(
                        new MaxioAdvancedBilling.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = new[]
                                {
                                    new CreateProductCurrencyPrice
                                    {
                                        Currency = code,
                                        Price = (int)Math.Round(price.Value, MidpointRounding.AwayFromZero),
                                        Role = CurrencyPriceRole.Baseline
                                    }
                                }
                            }
                        }, cancellationToken: t), pricePointId, code, price.Value, t);
                    existing = await ReadCurrencyPriceAsync(planId, pricePointId, code, t);
                }
                if (existing?.Id is int priceId && existing.Price != (double)price.Value)
                {
                    await WriteCurrencyAsync(planId, () => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                        new MaxioAdvancedBilling.Requests.ProductPricePoints.UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = priceId, Price = (double)price.Value } }
                            }
                        }, cancellationToken: t), pricePointId, code, price.Value, t);
                    existing = await ReadCurrencyPriceAsync(planId, pricePointId, code, t);
                }
                return new CurrencyPriceDto { PlanId = planId, Currency = code, Price = (decimal)(existing?.Price ?? (double)price.Value) };
            }
            finally
            {
                await ReleaseClaimAsync(key);
            }
        });

    private async Task<CurrencyPrice?> ReadCurrencyPriceAsync(int planId, int pricePointId, string code, CancellationToken ct)
    {
        var r = await _client.ProductPricePoints.ReadProductPricePoint(
            new MaxioAdvancedBilling.Requests.ProductPricePoints.ReadProductPricePointRequest
            {
                ProductId = planId,
                PricePointId = pricePointId,
                CurrencyPrices = true
            }, cancellationToken: ct);
        return r.PricePoint?.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
    }

    private async Task WriteCurrencyAsync<T>(int planId, Func<Task<T>> write, int pricePointId, string code, decimal price, CancellationToken ct)
    {
        try { await write(); }
        catch (Exception ex) when (IsUnknownOutcome(ex))
        {
            var found = await ReadCurrencyPriceAsync(planId, pricePointId, code, ct);
            if (found is null || found.Price != (double)price && Math.Abs((found.Price ?? 0) - (double)price) > 1) throw;
        }
    }

    // ------------------------------------------------------ admin: billing date

    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct)
        => RunAsync(ct, async t =>
        {
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw new BillingException(400, "date is required and must be formatted YYYY-MM-DD.");
            Subscription sub;
            try { sub = await ReadSubscriptionAsync(id, t); }
            catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
            {
                throw new BillingException(404, "Subscription not found.");
            }
            if (sub.NextAssessmentAt is null)
                throw new BillingException(409, $"The subscription is {sub.State?.Value} and has no upcoming billing to move.");
            var offset = sub.NextAssessmentAt.Value.Offset;
            var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
            if (day < today) throw new BillingException(400, "date cannot be in the past.");

            var target = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
            sub = await UpdateProductAsync(id, new UpdateSubscription { NextBillingAt = target },
                s => s.NextAssessmentAt is not null && DateOnly.FromDateTime(s.NextAssessmentAt.Value.DateTime) == day, t);
            if (sub.NextAssessmentAt is null || DateOnly.FromDateTime(sub.NextAssessmentAt.Value.DateTime) != day)
            {
                sub = await ReadSubscriptionAsync(id, t);
                if (sub.NextAssessmentAt is null || DateOnly.FromDateTime(sub.NextAssessmentAt.Value.DateTime) != day)
                    throw new BillingException(409, "Maxio did not move the next billing date to the requested day.");
            }
            return await BuildDtoAsync(sub, t);
        });

    // ----------------------------------------------------------- shared helpers

    private async Task<Subscription> WriteStateAsync(int id, Func<CancellationToken, Task<SubscriptionResponse>> write,
        Func<Subscription, bool> done, CancellationToken ct)
    {
        try
        {
            var r = await write(ct);
            return r.Subscription ?? throw new BillingException(502, "Billing provider returned no subscription.");
        }
        catch (Exception ex) when (IsUnknownOutcome(ex))
        {
            // The write may have landed: settle it by re-reading the subscription.
            var sub = await ReadSubscriptionAsync(id, ct);
            if (done(sub)) return sub;
            throw new BillingException(502, "The billing provider did not confirm the change; nothing was changed, please try again.", ex);
        }
    }

    private static bool IsUnknownOutcome(Exception ex)
        => ex is SdkConnectionException
           || (ex is ResponseDeserializationException rd && (int)rd.StatusCode is >= 200 and < 300);

    private static string Slug(string value)
        => Regex.Replace(value.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    private async Task ClaimAsync(string key, string conflictMessage, CancellationToken ct)
    {
        try
        {
            _catalog.MaxioWriteClaims.Add(new MaxioWriteClaim { Key = key });
            await _catalog.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _catalog.ChangeTracker.Clear();
            throw new BillingException(409, conflictMessage, ex);
        }
    }

    private async Task SetClaimSubscriptionAsync(string key, int? subscriptionId, CancellationToken ct)
    {
        var claim = await _catalog.MaxioWriteClaims.FindAsync(new object[] { key }, ct);
        if (claim is null) return;
        claim.SubscriptionId = subscriptionId;
        await _catalog.SaveChangesAsync(ct);
    }

    private async Task ReleaseClaimAsync(string key)
    {
        try
        {
            _catalog.ChangeTracker.Clear();
            var claim = await _catalog.MaxioWriteClaims.FindAsync(key);
            if (claim is not null)
            {
                _catalog.MaxioWriteClaims.Remove(claim);
                await _catalog.SaveChangesAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not release claim {Key}", key);
        }
    }

    private async Task<T> RunAsync<T>(CancellationToken ct, Func<CancellationToken, Task<T>> action)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(RequestBudget);
        try
        {
            return await action(cts.Token);
        }
        catch (BillingException)
        {
            throw;
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Unreadable Maxio response (status {Status})", (int)ex.StatusCode);
            throw new BillingException(502, "The billing provider returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            var reason = Reason(ex);
            _logger.LogWarning("Maxio answered {Status} for {Method} {Uri}: {Reason}", status, ex.Method, ex.RequestUri?.AbsolutePath, reason);
            throw status switch
            {
                401 or 403 => new BillingException(502, "The billing provider is unavailable.", ex),
                429 => new BillingException(503, "The billing provider is busy; try again shortly.", ex),
                >= 400 and < 500 => new BillingException(status, string.IsNullOrWhiteSpace(reason) ? "The billing provider refused the request." : reason, ex),
                _ => new BillingException(502, "The billing provider failed to process the request.", ex)
            };
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new BillingException(504, "The billing provider did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(502, "The billing provider is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or not applied");
            throw new BillingException(502, "The billing provider is unavailable.", ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The request took too long.", ex);
        }
    }

    private static string Reason(ApiException ex)
    {
        static string Raw(ApiError e) => e.TryGetRawError(out var r) ? r.ReadAsString() : string.Empty;
        static string Json(object o) => JsonSerializer.Serialize(o);
        static string List(ErrorListResponse1 l) => string.Join("; ", l.Errors);

        return ex switch
        {
            ApiException<RawError> e => e.Error.ReadAsString(),
            ApiException<CreateProductError> e => e.Error.TryGetErrorListResponse1(out var l) ? List(l) : Raw(e.Error),
            ApiException<CreateProductFamilyError> e => e.Error.TryGetErrorListResponse1(out var l) ? List(l) : Raw(e.Error),
            ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? List(l) : Raw(e.Error),
            ApiException<UpdateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? List(l) : Raw(e.Error),
            ApiException<PauseSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? List(l) : Raw(e.Error),
            ApiException<ResumeSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? List(l) : Raw(e.Error),
            ApiException<ReactivateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? List(l) : Raw(e.Error),
            ApiException<MigrateSubscriptionProductError> e => e.Error.TryGetErrorListResponse1(out var l) ? List(l) : Raw(e.Error),
            ApiException<CancelSubscriptionError> e => e.Error.TryGetCancelSubscriptionErrorResponse(out var c) ? Json(c) : Raw(e.Error),
            ApiException<CreateCustomerError> e => e.Error.TryGetCustomerErrorResponse1(out var c) ? Json(c) : Raw(e.Error),
            ApiException<CreateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var m) ? Json(m) : Raw(e.Error),
            ApiException<UpdateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var m) ? Json(m) : Raw(e.Error),
            _ => string.Empty
        };
    }
}
