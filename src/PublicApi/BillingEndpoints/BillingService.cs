using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Models.AnyOf;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Subscription billing on top of Maxio (the billing system of record). Every failure the app cannot
/// carry out is raised as a <see cref="BillingException"/> carrying the HTTP status and the reason.
/// </summary>
public class BillingService
{
    private const int PER_PAGE = 200;
    private static readonly TimeSpan ClaimLifetime = TimeSpan.FromMinutes(5);

    private readonly MaxioAdvancedBillingClient _maxio;
    private readonly CatalogContext _db;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient maxio, CatalogContext db, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<BillingService> logger)
    {
        _maxio = maxio;
        _db = db;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans (1, 8, 9)

    /// <summary>The plans a shopper can subscribe to: every non-archived Maxio product. This is the offer set.</summary>
    public async Task<List<PlanDto>> ListPlansAsync(CancellationToken ct)
    {
        var products = await ListAllProductsAsync(ct);
        return products.Where(p => p.ArchivedAt == null && p.Handle != null).Select(ToPlan).ToList();
    }

    public async Task<PlanDto> CreatePlanAsync(string? name, decimal monthlyPrice, string? brand, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "A plan needs a name.");
        if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "A plan needs a brand.");
        if (monthlyPrice <= 0 || decimal.Round(monthlyPrice, 2) != monthlyPrice)
            throw new BillingException(400, "The monthly price must be positive with at most two decimals.");

        // The plan's brand must be one of the brands in the shop's catalog (checked before any Maxio write).
        var catalogBrand = (await _brands.ListAsync(ct)).FirstOrDefault(b => string.Equals(b.Brand, brand.Trim(), StringComparison.OrdinalIgnoreCase));
        if (catalogBrand == null)
            throw new BillingException(422, $"'{brand}' is not a brand in the shop's catalog.");

        var handle = Slug(name);
        if (handle.Length == 0) throw new BillingException(400, "The plan name must contain letters or digits.");

        var claim = await ClaimAsync($"plan:{handle}", "a plan with this name is already being created");
        try
        {
            var familyId = await EnsureFamilyAsync(catalogBrand.Brand, ct);
            var created = await RunTyped<ProductResponse, CreateProductError>(
                () => _maxio.Products.CreateProduct(new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Handle = handle,
                            Description = name.Trim(),
                            PriceInCents = (long)(monthlyPrice * 100m),
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month
                        }
                    }
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var l) ? Join(l) : null,
                settle: async () =>
                {
                    var plans = await ListAllProductsAsync(ct);
                    var found = plans.FirstOrDefault(p => p.Handle == handle);
                    return found == null ? null : new ProductResponse { Product = found };
                });
            _logger.LogInformation("Created Maxio plan {Handle}", handle);
            return ToPlan(created.Product!);
        }
        finally
        {
            await ReleaseAsync(claim);
        }
    }

    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string? currency, decimal price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3 || !currency.Trim().All(char.IsLetter))
            throw new BillingException(400, "The currency must be a 3-letter ISO currency code.");
        if (price <= 0) throw new BillingException(400, "The price must be positive.");
        var code = currency.Trim().ToUpperInvariant();

        // The plan must be one the plans list offers.
        var offered = await ListAllProductsAsync(ct);
        var product = offered.FirstOrDefault(p => p.Id == planId && p.ArchivedAt == null)
            ?? throw new BillingException(404, $"Plan {planId} is not a plan on offer.");

        var site = (await RunRaw(() => _maxio.Sites.ReadSite(cancellationToken: ct))).Site;
        if (string.Equals(site?.Currency, code, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{code} is the shop's own currency; it is priced by the plan's monthly price.");

        var pricePointId = product.DefaultProductPricePointId
            ?? throw new BillingException(422, "The plan has no default price point to price.");

        async Task<List<CurrencyPrice>> ReadCurrencyPrices()
        {
            var read = (await RunRaw(() => _maxio.ProductPricePoints.ReadProductPricePoint(
                new MaxioAdvancedBilling.Requests.ProductPricePoints.ReadProductPricePointRequest
                {
                    ProductId = planId,
                    PricePointId = pricePointId,
                    CurrencyPrices = true
                }, cancellationToken: ct))).PricePoint;
            return read?.CurrencyPrices?.Where(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase)).ToList() ?? new List<CurrencyPrice>();
        }

        async Task<CurrencyPricesResponse?> Settle()
        {
            var found = await ReadCurrencyPrices();
            return found.Count > 0 ? new CurrencyPricesResponse { CurrencyPrices = found } : null;
        }

        var existing = (await ReadCurrencyPrices()).FirstOrDefault();
        if (existing?.Id != null)
        {
            await RunTyped<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                () => _maxio.ProductPricePoints.UpdateProductCurrencyPrices(
                    new MaxioAdvancedBilling.Requests.ProductPricePoints.UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = [new UpdateCurrencyPrice { Id = existing.Id.Value, Price = (double)price }]
                        }
                    }, cancellationToken: ct),
                e => e.TryGetErrorArrayMapResponse1(out var m) ? Dict(m) : null, settle: Settle);
        }
        else
        {
            await RunTyped<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                () => _maxio.ProductPricePoints.CreateProductCurrencyPrices(
                    new MaxioAdvancedBilling.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice { Currency = code, Price = (int)price, Role = CurrencyPriceRole.Baseline }]
                        }
                    }, cancellationToken: ct),
                e => e.TryGetErrorArrayMapResponse1(out var m) ? Dict(m) : null, settle: Settle);
        }

        var stored = (await ReadCurrencyPrices()).FirstOrDefault();
        return new CurrencyPriceDto { PlanId = planId, Currency = code, Price = stored?.Price != null ? (decimal)stored.Price.Value : price };
    }

    // ---------------------------------------------------------------- subscribe (2)

    public async Task<SubscriptionDto> SubscribeAsync(string user, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "A plan handle is required.");
        var handle = planHandle.Trim();

        // The plan must be one the plans list offers.
        var plans = await ListPlansAsync(ct);
        if (plans.All(p => p.Handle != handle))
            throw new BillingException(422, $"'{handle}' is not a plan on offer.");

        var claim = await ClaimAsync($"subscribe:{user}:{handle}", "a subscription to this plan is already being created");
        try
        {
            var customerId = await EnsureCustomerAsync(user, ct);
            var site = (await RunRaw(() => _maxio.Sites.ReadSite(cancellationToken: ct))).Site;
            // No card details: collect by invoice (remittance on Relationship Invoicing sites).
            var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            var reference = claim.ToString("D");

            var created = await RunTyped<SubscriptionResponse, CreateSubscriptionError>(
                () => _maxio.Subscriptions.CreateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                            Reference = reference
                        }
                    }
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var l) ? Join(l) : null,
                settle: async () =>
                {
                    try
                    {
                        return await _maxio.Subscriptions.FindSubscription(
                            new MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
                    }
                    catch (ApiException<FindSubscriptionError>) { return null; }
                });
            _logger.LogInformation("User {User} subscribed to {Plan}: subscription {Id}", user, handle, created.Subscription?.Id);
            return await ToSubscriptionDtoAsync(created.Subscription!, ct);
        }
        finally
        {
            await ReleaseAsync(claim);
        }
    }

    // ---------------------------------------------------------------- shopper subscription actions (3-7)

    public async Task<SubscriptionDto> GetSubscriptionAsync(string user, int id, CancellationToken ct)
        => await ToSubscriptionDtoAsync(await ReadOwnedAsync(user, id, ct), ct);

    public async Task<SubscriptionDto> PauseAsync(string user, int id, CancellationToken ct)
    {
        await ReadOwnedAsync(user, id, ct);
        var result = await RunTyped<SubscriptionResponse, PauseSubscriptionError>(
            () => _maxio.SubscriptionStatus.PauseSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? Join(l) : null, conflictOn422: true,
            settle: () => SettleAsync(id, s => s.State == SubscriptionState.OnHold, ct));
        return await ToSubscriptionDtoAsync(result.Subscription!, ct);
    }

    public async Task<SubscriptionDto> ResumeAsync(string user, int id, CancellationToken ct)
    {
        var current = await ReadOwnedAsync(user, id, ct);
        if (current.State != SubscriptionState.OnHold)
            throw new BillingException(409, $"Only a paused subscription can be resumed; this one is {current.State}.");
        var result = await ResumeCallAsync(id, ct);
        return await ToSubscriptionDtoAsync(result.Subscription!, ct);
    }

    public async Task<SubscriptionDto> CancelAsync(string user, int id, CancellationToken ct)
    {
        var current = await ReadOwnedAsync(user, id, ct);
        if (current.State == SubscriptionState.Canceled)
            throw new BillingException(409, "The subscription is already cancelled.");
        var result = await RunTyped<SubscriptionResponse, CancelSubscriptionError>(
            () => _maxio.SubscriptionStatus.CancelSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetCancelSubscriptionErrorResponse(out var c)
                ? (c.TryGetErrorListResponse1(out var l) ? Join(l) : c.TryGetSingleErrorResponse1(out var s) ? s.Error : null)
                : null,
            conflictOn422: true,
            settle: () => SettleAsync(id, s => s.State == SubscriptionState.Canceled, ct));
        return await ToSubscriptionDtoAsync(result.Subscription!, ct);
    }

    public async Task<SubscriptionDto> RestartAsync(string user, int id, CancellationToken ct)
    {
        var current = await ReadOwnedAsync(user, id, ct);
        if (current.State != SubscriptionState.Canceled)
            throw new BillingException(409, $"Only a cancelled subscription can be restarted; this one is {current.State}.");
        var result = await ReactivateCallAsync(id, ct);
        return await ToSubscriptionDtoAsync(result.Subscription!, ct);
    }

    /// <summary>
    /// Switch at any time, whatever the state: a paused subscription is resumed and a cancelled one restarted
    /// first (Maxio only migrates an active/trialing one), then migrated immediately to the new plan.
    /// </summary>
    public async Task<SubscriptionDto> SwitchAsync(string user, int id, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "A plan handle is required.");
        var handle = planHandle.Trim();
        var current = await ReadOwnedAsync(user, id, ct);

        var plans = await ListPlansAsync(ct);
        if (plans.All(p => p.Handle != handle))
            throw new BillingException(422, $"'{handle}' is not a plan on offer.");
        if (current.Product?.Handle == handle && current.State != SubscriptionState.Canceled)
            throw new BillingException(409, "The subscription is already on that plan.");

        var completed = "nothing";
        try
        {
            if (current.State == SubscriptionState.OnHold)
            {
                await ResumeCallAsync(id, ct);
                completed = "the subscription was resumed";
            }
            else if (current.State == SubscriptionState.Canceled || current.State == SubscriptionState.Unpaid || current.State == SubscriptionState.TrialEnded)
            {
                await ReactivateCallAsync(id, ct);
                completed = "the subscription was restarted";
            }

            var migrated = await RunTyped<SubscriptionResponse, MigrateSubscriptionProductError>(
                () => _maxio.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = handle }
                        }
                    }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var l) ? Join(l) : null, conflictOn422: true,
                settle: () => SettleAsync(id, s => s.Product?.Handle == handle, ct));
            _logger.LogInformation("Subscription {Id} switched to {Plan}", id, handle);
            return await ToSubscriptionDtoAsync(migrated.Subscription!, ct);
        }
        catch (BillingException ex) when (completed != "nothing")
        {
            throw new BillingException(ex.StatusCode, $"{ex.Message} (Before this, {completed}; the subscription is not on the new plan yet.)", ex);
        }
    }

    public async Task<DayUsageDto> GetUsageAsync(string user, int id, string? date, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "The date must be a real calendar date written YYYY-MM-DD.");
        await ReadOwnedAsync(user, id, ct);

        var components = await RunRaw(() => _maxio.SubscriptionComponents.ListSubscriptionComponents(
            new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        var result = new DayUsageDto { Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };

        foreach (var component in components.Select(c => c.Component).Where(c => c != null && c.Kind == ComponentKind.MeteredComponent && c.ComponentId != null))
        {
            var componentId = component!.ComponentId!.Value;
            var dto = new ComponentUsageDto { ComponentId = componentId, Name = component.Name, UnitName = component.UnitName };
            for (var page = 1; ; page++)
            {
                var usages = await RunRaw(() => _maxio.SubscriptionComponents.ListUsages(
                    new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = componentId,
                        SinceDate = new DateTimeOffset(day, TimeSpan.Zero),
                        UntilDate = new DateTimeOffset(day.AddDays(1), TimeSpan.Zero),
                        Page = page,
                        PerPage = PER_PAGE
                    }, cancellationToken: ct));
                if (usages.Count == 0) break;
                foreach (var u in usages.Select(x => x.Usage))
                {
                    var q = ToDecimal(u.Quantity);
                    dto.Quantity += q;
                    dto.Events.Add(new UsageEventDto { Id = u.Id, Quantity = q, Memo = u.Memo, CreatedAt = u.CreatedAt });
                }
            }
            result.Components.Add(dto);
        }
        return result;
    }

    // ---------------------------------------------------------------- staff: next billing date (10)

    public async Task<NextBillingDateDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "The date must be a real calendar date written YYYY-MM-DD.");
        var at = new DateTimeOffset(day.AddHours(12), TimeSpan.Zero);

        // Staff may set this for any subscriber's subscription: no ownership and no state check here.
        await RunTyped<SubscriptionResponse, UpdateSubscriptionError>(
            () => _maxio.Subscriptions.UpdateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
            }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? Join(l) : null,
            settle: () => SettleAsync(id, s => s.NextAssessmentAt?.UtcDateTime.Date == day.Date, ct));

        // Confirm Maxio really holds the requested date.
        var read = await ReadSubscriptionAsync(id, ct);
        var actual = read.NextAssessmentAt;
        if (actual == null || actual.Value.UtcDateTime.Date != day.Date)
            throw new BillingException(502, $"Maxio accepted the change but the next billing date reads {actual?.ToString("O") ?? "unset"} rather than {date}.");
        return new NextBillingDateDto { SubscriptionId = id, NextBillingDate = date! };
    }

    // ---------------------------------------------------------------- Maxio helpers

    private Task<SubscriptionResponse> ResumeCallAsync(int id, CancellationToken ct) =>
        RunTyped<SubscriptionResponse, ResumeSubscriptionError>(
            () => _maxio.SubscriptionStatus.ResumeSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? Join(l) : null, conflictOn422: true,
            settle: () => SettleAsync(id, s => s.State != SubscriptionState.OnHold, ct));

    private Task<SubscriptionResponse> ReactivateCallAsync(int id, CancellationToken ct) =>
        RunTyped<SubscriptionResponse, ReactivateSubscriptionError>(
            () => _maxio.SubscriptionStatus.ReactivateSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    // What the shopper owes stays owed: a restart must not silently clear the balance.
                    Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
                }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? Join(l) : null, conflictOn422: true,
            settle: () => SettleAsync(id, s => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing, ct));

    private async Task<SubscriptionResponse?> SettleAsync(int id, Func<Subscription, bool> done, CancellationToken ct)
    {
        var read = await _maxio.Subscriptions.ReadSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
        return read.Subscription != null && done(read.Subscription) ? read : null;
    }

    private async Task<Subscription> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        var read = await RunRaw(() => _maxio.Subscriptions.ReadSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return read.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
    }

    /// <summary>Reads a subscription and proves it belongs to the caller (customer reference = the JWT user name).</summary>
    private async Task<Subscription> ReadOwnedAsync(string user, int id, CancellationToken ct)
    {
        Subscription sub;
        try
        {
            sub = await ReadSubscriptionAsync(id, ct);
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw new BillingException(404, "Subscription not found.", ex);
        }
        if (!string.Equals(sub.Customer?.Reference, user, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<int> EnsureCustomerAsync(string user, CancellationToken ct)
    {
        async Task<int?> Lookup()
        {
            try
            {
                var found = await _maxio.Customers.ReadCustomerByReference(
                    new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: ct);
                return found.Customer?.Id;
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        }

        var existing = await GuardLookup(Lookup);
        if (existing != null) return existing.Value;

        var identity = await _users.FindByNameAsync(user);
        var email = identity?.Email ?? throw new BillingException(422, "Your account has no email address to bill.");
        var created = await RunTyped<CustomerResponse, CreateCustomerError>(
            () => _maxio.Customers.CreateCustomer(new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = email.Split('@')[0], LastName = "Shopper", Email = email, Reference = user }
                }
            }, cancellationToken: ct),
            e => e.TryGetCustomerErrorResponse1(out var c) ? c.Errors?.ToString() : null,
            settle: async () =>
            {
                var id = await Lookup();
                return id == null ? null : new CustomerResponse { Customer = new Customer { Id = id } };
            });
        return created.Customer?.Id ?? throw new BillingException(502, "Maxio returned no customer.");
    }

    private async Task<int> EnsureFamilyAsync(string brand, CancellationToken ct)
    {
        async Task<int?> Find()
        {
            var families = await _maxio.ProductFamilies.ListProductFamilies(new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct);
            return families.Select(f => f.ProductFamily)
                .FirstOrDefault(f => f != null && f.ArchivedAt == null && string.Equals(f.Name, brand, StringComparison.OrdinalIgnoreCase))?.Id;
        }

        var existing = await GuardLookup(Find);
        if (existing != null) return existing.Value;

        var created = await RunTyped<ProductFamilyResponse, CreateProductFamilyError>(
            () => _maxio.ProductFamilies.CreateProductFamily(new MaxioAdvancedBilling.Requests.ProductFamilies.CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand, Handle = Slug(brand) } }
            }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? Join(l) : null,
            settle: async () =>
            {
                var id = await Find();
                return id == null ? null : new ProductFamilyResponse { ProductFamily = new ProductFamily { Id = id } };
            });
        return created.ProductFamily?.Id ?? throw new BillingException(502, "Maxio returned no product family.");
    }

    private async Task<List<Product>> ListAllProductsAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; ; page++)
        {
            var batch = await RunRaw(() => _maxio.Products.ListProducts(
                new MaxioAdvancedBilling.Requests.Products.ListProductsRequest { Page = page, PerPage = PER_PAGE }, cancellationToken: ct));
            if (batch.Count == 0) break;
            all.AddRange(batch.Where(r => r.Product != null).Select(r => r.Product!));
        }
        return all;
    }

    private async Task<SubscriptionDto> ToSubscriptionDtoAsync(Subscription sub, CancellationToken ct)
    {
        if (sub.BalanceInCents == null)
            throw new BillingException(502, "Maxio did not report the subscription's balance, so whether it is paid cannot be told.");

        // paid: nothing owed. The balance must be zero and no open invoice of the subscription may have an amount due.
        var paid = sub.BalanceInCents == 0;
        if (paid && sub.Id != null)
        {
            for (var page = 1; paid; page++)
            {
                var p = page;
                var invoices = await RunRaw(() => _maxio.Invoices.ListInvoices(new MaxioAdvancedBilling.Requests.Invoices.ListInvoicesRequest
                {
                    SubscriptionId = sub.Id,
                    Status = InvoiceStatus.Open,
                    Page = p,
                    PerPage = PER_PAGE
                }, cancellationToken: ct));
                if (invoices.Invoices.Count == 0) break;
                if (invoices.Invoices.Any(i => decimal.TryParse(i.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) ? due > 0 : i.DueAmount != null))
                    paid = false;
            }
        }

        return new SubscriptionDto
        {
            Id = sub.Id ?? 0,
            State = sub.State?.Value,
            PlanHandle = sub.Product?.Handle,
            PlanName = sub.Product?.Name,
            Balance = sub.BalanceInCents.Value / 100m,
            Paid = paid,
            CurrentPeriodEndsAt = sub.CurrentPeriodEndsAt,
            NextAssessmentAt = sub.NextAssessmentAt,
            CanceledAt = sub.CanceledAt
        };
    }

    private static PlanDto ToPlan(Product p) => new()
    {
        Id = p.Id ?? 0,
        Handle = p.Handle ?? string.Empty,
        Name = p.Name ?? string.Empty,
        MonthlyPrice = (p.PriceInCents ?? 0) / 100m,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
        Brand = p.ProductFamily?.Name
    };

    private static decimal ToDecimal(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    private static string Slug(string text)
    {
        var sb = new StringBuilder();
        foreach (var ch in text.Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch)) sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }

    private static string Join(ErrorListResponse1? l) => l == null ? string.Empty : string.Join("; ", l.Errors);

    private static string Dict(ErrorArrayMapResponse1? m) =>
        m?.Errors == null ? string.Empty : string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}"));

    // ---------------------------------------------------------------- claims (duplicate prevention)

    /// <summary>Takes the in-flight claim: the primary key refuses a second claimant. A claim older than the lifetime is taken over.</summary>
    private async Task<Guid> ClaimAsync(string key, string conflictMessage)
    {
        var claimId = Guid.NewGuid();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            _db.BillingClaims.Add(new BillingClaim { Key = key, ClaimId = claimId, CreatedAtUtc = DateTime.UtcNow });
            try
            {
                await _db.SaveChangesAsync();
                return claimId;
            }
            catch (DbUpdateException)
            {
                _db.ChangeTracker.Clear();
                var existing = await _db.BillingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key);
                if (existing != null && DateTime.UtcNow - existing.CreatedAtUtc <= ClaimLifetime)
                    throw new BillingException(409, $"Please wait: {conflictMessage}.");
                if (existing != null)
                {
                    _db.BillingClaims.Remove(existing);
                    try { await _db.SaveChangesAsync(); } catch (DbUpdateException) { _db.ChangeTracker.Clear(); }
                }
            }
        }
        throw new BillingException(409, $"Please wait: {conflictMessage}.");
    }

    private async Task ReleaseAsync(Guid claimId)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var mine = await _db.BillingClaims.FirstOrDefaultAsync(c => c.ClaimId == claimId);
            if (mine != null)
            {
                _db.BillingClaims.Remove(mine);
                await _db.SaveChangesAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release billing claim {Claim}; it expires on its own.", claimId);
        }
    }

    // ---------------------------------------------------------------- error boundary

    private sealed record Refusal(HttpStatusCode Status, string? Reason);

    private Task<T> RunRaw<T>(Func<Task<T>> call) where T : class =>
        Guard(call, ex => ex is ApiException<RawError> raw ? new Refusal(raw.StatusCode, SafeText(raw.Error)) : null, null, false);

    private Task<T> RunTyped<T, TError>(Func<Task<T>> call, Func<TError, string?> reason, bool conflictOn422 = false, Func<Task<T?>>? settle = null)
        where TError : ApiError
        where T : class =>
        Guard(call, ex => ex is ApiException<TError> typed
            ? new Refusal(typed.StatusCode, reason(typed.Error) is { Length: > 0 } r ? r : (typed.Error.TryGetRawError(out var raw) ? SafeText(raw) : null))
            : null, settle, conflictOn422);

    /// <summary>A lookup whose "not found" the caller already turned into null; other failures are mapped.</summary>
    private async Task<int?> GuardLookup(Func<Task<int?>> call)
    {
        var boxed = await Guard<object>(async () => (object?)await call() ?? new NotFound(), _ => null, null, false);
        return boxed is NotFound ? null : (int?)boxed;
    }

    private sealed class NotFound { }

    private static string? SafeText(RawError raw)
    {
        try { return raw.ReadAsString(); } catch { return null; }
    }

    private async Task<T> Guard<T>(Func<Task<T>> call, Func<ApiException, Refusal?> extract, Func<Task<T?>>? settle, bool conflictOn422)
        where T : class
    {
        try
        {
            return await call();
        }
        catch (ResponseDeserializationException ex)
        {
            // 2xx: the outcome is unknown; otherwise the provider rejected the request and only the detail was lost.
            _logger.LogError(ex, "Maxio returned an unreadable body (status {Status})", (int)ex.StatusCode);
            var ok = (int)ex.StatusCode is >= 200 and < 300;
            throw new BillingException(502, ok ? "Billing answered but the result could not be read." : "The billing provider rejected the request.", ex);
        }
        catch (ApiException ex)
        {
            var info = extract(ex);
            throw MapStatus((int)ex.StatusCode, info?.Reason, conflictOn422, ex);
        }
        catch (SdkConnectionException ex)
        {
            var status = ex is SdkTimeoutException ? 504 : 502;
            // The write may have landed: settle by re-reading provider state before reporting anything.
            if (settle != null)
            {
                try
                {
                    var settled = await settle();
                    if (settled != null) return settled;
                }
                catch (Exception settleEx) when (settleEx is not OperationCanceledException)
                {
                    _logger.LogWarning(settleEx, "Could not settle the unknown outcome of a Maxio write");
                }
                _logger.LogError(ex, "Maxio write outcome unknown");
                throw new BillingException(status, "The billing provider did not answer and the outcome of the change is unknown; check the subscription before trying again.", ex);
            }
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(status, "The billing provider is not reachable right now.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new BillingException(502, "Billing is unavailable.", ex);
        }
    }

    private BillingException MapStatus(int status, string? reason, bool conflictOn422, Exception inner)
    {
        var text = string.IsNullOrWhiteSpace(reason) ? "The billing provider refused the request." : reason!;
        if (status is 401 or 403 or 429 || status >= 500)
        {
            _logger.LogError(inner, "Maxio answered {Status}", status);
            return new BillingException(502, "Billing is unavailable.", inner);
        }
        _logger.LogWarning("Maxio refused with {Status}: {Reason}", status, text);
        return status switch
        {
            404 => new BillingException(404, text, inner),
            422 when conflictOn422 => new BillingException(409, text, inner),
            _ => new BillingException(422, text, inner)
        };
    }
}
