using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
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
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>All calls to Maxio. Failures are translated into <see cref="BillingException"/> (4xx with a reason / 5xx).</summary>
public class MaxioBillingService
{
    private const int MaxPlanPages = 25;
    private const int MaxUsagePages = 10;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new();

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

    private static string? Wire(object? v) => v?.ToString();
    private static bool Is(object? v, string wire) => string.Equals(Wire(v), wire, StringComparison.OrdinalIgnoreCase);

    // ---------- error translation ----------

    private async Task<T> Call<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (BillingException) { throw; }
        catch (ApiException ex)
        {
            throw Translate(ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(502, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials rejected or missing");
            throw new BillingException(502, "The billing system is not available.", ex);
        }
    }

    private BillingException Translate(ApiException ex)
    {
        var status = (int)ex.StatusCode;
        var detail = Describe(ex);
        _logger.LogWarning("Maxio answered {Status}: {Detail}", status, detail);
        return status switch
        {
            401 or 403 => new BillingException(502, "The billing system is not available.", ex),
            429 => new BillingException(503, "The billing system is busy, try again shortly.", ex),
            404 => new BillingException(404, detail ?? "Not found.", ex),
            >= 400 and < 500 => new BillingException(status == 422 ? 422 : 400, detail ?? $"The billing system refused the request ({status}).", ex),
            _ => new BillingException(502, "The billing system failed to process the request.", ex),
        };
    }

    private static string? Trim(string? s) => string.IsNullOrWhiteSpace(s) ? null : (s.Length > 500 ? s[..500] : s);
    private static string? FromRaw(ApiError e) => e.TryGetRawError(out var r) ? Trim(r.ReadAsString()) : null;
    private static string? List(ErrorListResponse1? l) => l == null ? null : string.Join("; ", l.Errors);

    private static string? Describe(ApiException ex)
    {
        return ex switch
        {
            ApiException<RawError> e => Trim(e.Error.ReadAsString()),
            ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? List(l) : FromRaw(e.Error),
            ApiException<UpdateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? List(l) : FromRaw(e.Error),
            ApiException<PauseSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? List(l) : FromRaw(e.Error),
            ApiException<ResumeSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? List(l) : FromRaw(e.Error),
            ApiException<ReactivateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? List(l) : FromRaw(e.Error),
            ApiException<MigrateSubscriptionProductError> e => e.Error.TryGetErrorListResponse1(out var l) ? List(l) : FromRaw(e.Error),
            ApiException<CreateProductError> e => e.Error.TryGetErrorListResponse1(out var l) ? List(l) : FromRaw(e.Error),
            ApiException<CreateProductFamilyError> e => e.Error.TryGetErrorListResponse1(out var l) ? List(l) : FromRaw(e.Error),
            ApiException<CreateCustomerError> e => e.Error.TryGetCustomerErrorResponse1(out var c) ? Trim(c.ToString()) : FromRaw(e.Error),
            ApiException<CancelSubscriptionError> e => e.Error.TryGetCancelSubscriptionErrorResponse(out var c) ? Trim(c.ToString()) : FromRaw(e.Error),
            ApiException<CreateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var c) ? Trim(c.ToString()) : FromRaw(e.Error),
            _ => null,
        };
    }

    // ---------- plans ----------

    private async Task<HashSet<string>> BrandNamesAsync()
    {
        var brands = await _brands.ListAsync();
        return brands.Select(b => b.Brand).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The plans a shopper may subscribe to: non-archived, in a family named like a catalog brand, no card required.</summary>
    public async Task<ListPlansResponse> GetOfferedPlansAsync(CancellationToken ct)
    {
        var brands = await BrandNamesAsync();
        var result = new ListPlansResponse();
        for (var page = 1; ; page++)
        {
            if (page > MaxPlanPages) { result.Truncated = true; break; }
            var products = await Call(() => _client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = 200 }, cancellationToken: ct));
            foreach (var p in products.Select(x => x.Product))
            {
                var family = p.ProductFamily?.Name;
                if (p.ArchivedAt != null || string.IsNullOrEmpty(p.Handle) || p.Id == null || family == null) continue;
                if (p.RequireCreditCard == true || !brands.Contains(family)) continue;
                result.Plans.Add(new PlanDto
                {
                    Id = p.Id.Value, Name = p.Name ?? p.Handle, Handle = p.Handle, Brand = family,
                    PriceInCents = p.PriceInCents ?? 0,
                });
            }
            if (products.Count < 200) break;
        }
        return result;
    }

    private async Task<PlanDto> RequireOfferedPlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var offered = await GetOfferedPlansAsync(ct);
        var plan = offered.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase));
        if (plan != null) return plan;
        if (offered.Truncated) throw new BillingException(503, "The plan list is too large to verify the plan right now.");
        throw new BillingException(422, $"'{handle}' is not a plan that can be subscribed to.");
    }

    // ---------- subscriptions ----------

    private async Task<Subscription> ReadOwnedAsync(int id, string userName, CancellationToken ct)
    {
        Subscription? sub;
        try
        {
            sub = (await Call(() => _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct))).Subscription;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw new BillingException(404, "Subscription not found.");
        }
        if (sub == null || !string.Equals(sub.Customer?.Reference, userName, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<Subscription> ReadAnyAsync(int id, CancellationToken ct)
    {
        try
        {
            var sub = (await Call(() => _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct))).Subscription;
            return sub ?? throw new BillingException(404, "Subscription not found.");
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw new BillingException(404, "Subscription not found.");
        }
    }

    private static SubscriptionDto ToDto(Subscription s)
    {
        if (s.BalanceInCents == null)
            throw new BillingException(502, "The billing system did not report a balance for this subscription.");
        return new SubscriptionDto
        {
            SubscriptionId = s.Id ?? 0,
            State = Wire(s.State),
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            BalanceInCents = s.BalanceInCents,
            Paid = s.BalanceInCents <= 0,
            NextBillingAt = s.CurrentPeriodEndsAt,
        };
    }

    private async Task<int> EnsureCustomerAsync(string userName, CancellationToken ct)
    {
        try
        {
            var existing = await Call(() => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = userName }, cancellationToken: ct));
            if (existing.Customer?.Id != null) return existing.Customer.Id.Value;
        }
        catch (BillingException ex) when (ex.StatusCode == 404) { }

        var user = await _users.FindByNameAsync(userName);
        var email = !string.IsNullOrWhiteSpace(user?.Email) ? user!.Email! : userName;
        var local = email.Split('@')[0];
        var created = await Call(() => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                    LastName = "Shopper",
                    Email = email,
                    Reference = userName,
                },
            },
        }, cancellationToken: ct));
        return created.Customer?.Id ?? throw new BillingException(502, "The billing system did not return the customer.");
    }

    private async Task<CollectionMethod> NoCardCollectionMethodAsync(CancellationToken ct)
    {
        var site = (await Call(() => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        return site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
    }

    public async Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedPlanAsync(planHandle, ct);
        var gate = Locks.GetOrAdd($"subscribe:{userName}:{plan.Handle}", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var customerId = await EnsureCustomerAsync(userName, ct);
            var existing = await Call(() => _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct));
            if (existing.Any(e => string.Equals(e.Subscription?.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase)
                                  && !Is(e.Subscription?.State, "canceled")))
                throw new BillingException(409, "You already have a subscription to this plan.");

            var method = await NoCardCollectionMethodAsync(ct);
            var created = await Call(() => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = method,
                    },
                },
            }, cancellationToken: ct));
            var sub = created.Subscription ?? throw new BillingException(502, "The billing system did not return the subscription.");
            return ToDto(await ReadAnyAsync(sub.Id!.Value, ct));
        }
        finally { gate.Release(); }
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(string userName, int id, CancellationToken ct)
        => ToDto(await ReadOwnedAsync(id, userName, ct));

    private static void RequireState(Subscription s, string action, params string[] allowed)
    {
        if (!allowed.Any(a => Is(s.State, a)))
            throw new BillingException(409, $"Cannot {action} a subscription that is {Wire(s.State)}.");
    }

    public async Task<SubscriptionDto> PauseAsync(string userName, int id, CancellationToken ct)
    {
        RequireState(await ReadOwnedAsync(id, userName, ct), "pause", "active", "trialing");
        await Call(() => _client.SubscriptionStatus.PauseSubscription(
            new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return ToDto(await ReadAnyAsync(id, ct));
    }

    public async Task<SubscriptionDto> ResumeAsync(string userName, int id, CancellationToken ct)
    {
        RequireState(await ReadOwnedAsync(id, userName, ct), "resume", "on_hold");
        await Call(() => _client.SubscriptionStatus.ResumeSubscription(
            new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return ToDto(await ReadAnyAsync(id, ct));
    }

    public async Task<SubscriptionDto> CancelAsync(string userName, int id, CancellationToken ct)
    {
        var s = await ReadOwnedAsync(id, userName, ct);
        if (Is(s.State, "canceled")) throw new BillingException(409, "The subscription is already canceled.");
        await Call(() => _client.SubscriptionStatus.CancelSubscription(
            new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return ToDto(await ReadAnyAsync(id, ct));
    }

    public async Task<SubscriptionDto> RestartAsync(string userName, int id, CancellationToken ct)
    {
        RequireState(await ReadOwnedAsync(id, userName, ct), "restart", "canceled");
        await Call(() => _client.SubscriptionStatus.ReactivateSubscription(
            new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: ct));
        return ToDto(await ReadAnyAsync(id, ct));
    }

    public async Task<SubscriptionDto> SwitchAsync(string userName, int id, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedPlanAsync(planHandle, ct);
        var s = await ReadOwnedAsync(id, userName, ct);
        if (string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase)
            && (Is(s.State, "active") || Is(s.State, "trialing")))
            throw new BillingException(409, "The subscription is already on this plan.");

        Task Migrate() => Call(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
            new MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle },
                },
            }, cancellationToken: ct));

        if (Is(s.State, "active") || Is(s.State, "trialing"))
        {
            await Migrate();
        }
        else if (Is(s.State, "on_hold"))
        {
            await Call(() => _client.SubscriptionStatus.ResumeSubscription(
                new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
            await Migrate();
        }
        else if (Is(s.State, "canceled") || Is(s.State, "unpaid") || Is(s.State, "trial_ended"))
        {
            // Reactivate first, then migrate, so the shopper ends up active on the new plan.
            await Call(() => _client.SubscriptionStatus.ReactivateSubscription(
                new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: ct));
            await Migrate();
        }
        else
        {
            throw new BillingException(409, $"Cannot switch plan while the subscription is {Wire(s.State)}.");
        }

        var after = await ReadAnyAsync(id, ct);
        if (!(Is(after.State, "active") || Is(after.State, "trialing"))
            || !string.Equals(after.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(409, $"The switch did not complete: the subscription is {Wire(after.State)} on plan '{after.Product?.Handle}'.");
        return ToDto(after);
    }

    // ---------- usage ----------

    public async Task<UsageResponse> GetUsageAsync(string userName, int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required in YYYY-MM-DD format.");
        await ReadOwnedAsync(id, userName, ct);

        var components = await Call(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        var response = new UsageResponse { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };

        foreach (var c in components.Select(x => x.Component).Where(c => c?.ComponentId != null && Is(c.Kind, "metered_component")))
        {
            var entry = new UsageEntryDto { ComponentId = c!.ComponentId!.Value, ComponentName = c.Name, UnitName = c.UnitName };
            // Ask for a window around the day (midnight semantics / site time zone), then keep only that calendar day.
            var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            for (var page = 1; ; page++)
            {
                if (page > MaxUsagePages) { response.Truncated = true; break; }
                var usages = await Call(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = c.ComponentId.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = 200,
                }, cancellationToken: ct));
                foreach (var u in usages.Select(x => x.Usage))
                {
                    if (u?.CreatedAt == null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                    entry.Quantity += ParseQuantity(u.Quantity);
                    entry.Entries++;
                }
                if (usages.Count < 200) break;
            }
            response.Components.Add(entry);
        }
        return response;
    }

    private static decimal ParseQuantity(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---------- staff ----------

    private static string Slug(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s.Trim().ToLowerInvariant())
            sb.Append(char.IsLetterOrDigit(ch) && ch < 128 ? ch : '-');
        return string.Join('-', sb.ToString().Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    public async Task<PlanDto> CreatePlanAsync(CreatePlanRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name)) throw new BillingException(400, "name is required.");
        if (request.MonthlyPrice == null || request.MonthlyPrice < 0) throw new BillingException(400, "monthlyPrice must be zero or more.");
        if (decimal.Round(request.MonthlyPrice.Value, 2) != request.MonthlyPrice.Value)
            throw new BillingException(400, "monthlyPrice can have at most two decimals.");
        if (string.IsNullOrWhiteSpace(request.Brand)) throw new BillingException(400, "brand is required.");

        var brand = (await _brands.ListAsync()).FirstOrDefault(b => string.Equals(b.Brand, request.Brand.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand == null) throw new BillingException(422, $"'{request.Brand}' is not a brand in the catalog.");

        var gate = Locks.GetOrAdd($"plan:{Slug(brand.Brand)}", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var families = await Call(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
            var family = families.Select(f => f.ProductFamily)
                .FirstOrDefault(f => f?.Id != null && f.ArchivedAt == null && string.Equals(f.Name, brand.Brand, StringComparison.OrdinalIgnoreCase));
            if (family == null)
            {
                var created = await Call(() => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = Slug(brand.Brand) },
                    },
                }, cancellationToken: ct));
                family = created.ProductFamily;
            }
            if (family?.Id == null) throw new BillingException(502, "The billing system did not return the brand's product family.");

            var handle = $"{Slug(brand.Brand)}-{Slug(request.Name)}";
            var product = await Call(() => _client.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = family.Id.Value.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = request.Name.Trim(),
                        Description = request.Name.Trim(),
                        PriceInCents = (long)decimal.Round(request.MonthlyPrice.Value * 100m),
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        Handle = handle,
                        RequireCreditCard = false,
                    },
                },
            }, cancellationToken: ct));
            var p = product.Product ?? throw new BillingException(502, "The billing system did not return the plan.");
            return new PlanDto
            {
                Id = p.Id ?? 0, Name = p.Name ?? request.Name, Handle = p.Handle ?? handle, Brand = brand.Brand,
                PriceInCents = p.PriceInCents ?? 0,
            };
        }
        finally { gate.Release(); }
    }

    public async Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, CurrencyPriceRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Currency)) throw new BillingException(400, "currency is required.");
        if (request.Price == null || request.Price < 0) throw new BillingException(400, "price must be zero or more.");
        var currency = request.Currency.Trim().ToUpperInvariant();

        Product? product;
        try
        {
            product = (await Call(() => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: ct))).Product;
        }
        catch (BillingException ex) when (ex.StatusCode == 404) { throw new BillingException(404, "Plan not found."); }
        var brands = await BrandNamesAsync();
        if (product?.ProductFamily?.Name == null || !brands.Contains(product.ProductFamily.Name))
            throw new BillingException(404, "Plan not found.");
        if (product.DefaultProductPricePointId == null)
            throw new BillingException(409, "The plan has no default price point to price in another currency.");

        var site = (await Call(() => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        if (site?.NonPrimaryCurrencies == null || !site.NonPrimaryCurrencies.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(422, $"'{currency}' is not an additional currency enabled on the billing site.");

        var response = await Call(() => _client.ProductPricePoints.CreateProductCurrencyPrices(
            new CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = product.DefaultProductPricePointId.Value,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = new[]
                    {
                        new CreateProductCurrencyPrice
                        {
                            Currency = currency,
                            Price = (int)request.Price.Value,
                            Role = CurrencyPriceRole.Baseline,
                        },
                    },
                },
            }, cancellationToken: ct));
        var created = response.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        return new CurrencyPriceDto { PlanId = planId, Currency = currency, Price = created?.Price };
    }

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required in YYYY-MM-DD format.");
        if (day <= DateOnly.FromDateTime(DateTime.UtcNow)) throw new BillingException(400, "date must be in the future.");
        var s = await ReadAnyAsync(id, ct);
        RequireState(s, "set the next billing date of", "active", "trialing");

        await Call(() => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new UpdateSubscriptionRequest
            {
                Subscription = new UpdateSubscription
                {
                    NextBillingAt = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero),
                },
            },
        }, cancellationToken: ct));
        return ToDto(await ReadAnyAsync(id, ct));
    }
}
