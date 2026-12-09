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
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Models.AnyOf;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record SubscriptionDto(int Id, string State, string PlanHandle, string PlanName, string? NextBillingAt, bool? Paid = null);

public record UsageLine(int ComponentId, string? Handle, string? Name, string? Unit, decimal Quantity);

public record UsageForDay(int SubscriptionId, string Date, IReadOnlyList<UsageLine> Components, bool Truncated);

public class BillingService
{
    private static readonly SubscriptionState[] Billable = { SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue };
    private readonly MaxioAdvancedBillingClient _client;
    private readonly PlanCatalog _plans;
    private readonly ClaimStore _claims;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, PlanCatalog plans, ClaimStore claims,
        UserManager<ApplicationUser> users, ILogger<BillingService> logger)
    {
        _client = client;
        _plans = plans;
        _claims = claims;
        _users = users;
        _logger = logger;
    }

    // ---------- shopper: plans & subscriptions ----------

    public Task<PlanList> ListPlans(CancellationToken ct) => _plans.ListAsync(ct);

    public async Task<SubscriptionDto> Subscribe(string user, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        await using var claim = await _claims.ClaimAsync($"subscribe:{user.ToLowerInvariant()}", ct);

        var plan = await _plans.GetByHandleAsync(planHandle.Trim(), ct);

        var customerId = await FindCustomerId(user, ct);
        var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
        var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var attributes = customerId is null ? await NewCustomer(user) : null;
        var body = new CreateSubscription
        {
            ProductHandle = plan.Handle,
            PaymentCollectionMethod = method,
            Reference = $"eshop-{Guid.NewGuid():N}",
            CustomerId = customerId,
            CustomerAttributes = attributes,
        };

        Subscription created;
        try
        {
            created = (await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest { Body = new CreateSubscriptionRequest { Subscription = body } },
                cancellationToken: ct)).Subscription;
        }
        catch (SdkConnectionException ex)
        {
            // The write may have landed: settle by looking the subscription up by the reference we sent.
            created = await SettleCreate(body.Reference!, ex);
        }
        return ToDto(created);
    }

    private async Task<Subscription> SettleCreate(string reference, SdkConnectionException cause)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var found = await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: cts.Token);
            return found.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when ((int)ex.StatusCode == 404)
        {
            throw new BillingException(503, "The subscription was not created; please try again.");
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            _logger.LogError(ex, "Subscribe outcome unknown for reference {Reference}", reference);
            throw new BillingException(504, "The outcome of the subscription request is unknown; check your subscriptions before retrying.");
        }
    }

    private async Task<int?> FindCustomerId(string user, CancellationToken ct)
    {
        try
        {
            var customer = (await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: ct)).Customer;
            return customer.Id;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<CustomerAttributes> NewCustomer(string user)
    {
        var identity = await _users.FindByNameAsync(user);
        var email = identity?.Email;
        if (string.IsNullOrWhiteSpace(email)) email = $"{Regex.Replace(user, "[^A-Za-z0-9._-]", "")}@eshop.example.com";
        var local = email.Split('@')[0];
        return new CustomerAttributes { FirstName = local, LastName = "Shopper", Email = email, Reference = user };
    }

    private async Task<Subscription> LoadOwned(string user, int id, CancellationToken ct)
    {
        Subscription sub;
        try
        {
            sub = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            throw NotYours(id);
        }
        if (!string.Equals(sub.Customer?.Reference, user, StringComparison.OrdinalIgnoreCase)) throw NotYours(id);
        return sub;
    }

    private static BillingException NotYours(int id) => new(404, $"Subscription {id} was not found.");

    public async Task<SubscriptionDto> Get(string user, int id, CancellationToken ct)
    {
        var sub = await LoadOwned(user, id, ct);
        return ToDto(sub) with { Paid = await IsPaid(sub, ct) };
    }

    private async Task<bool> IsPaid(Subscription sub, CancellationToken ct)
    {
        if (sub.BalanceInCents is null) throw new BillingException(502, "The billing system did not report a balance for this subscription.");
        if (sub.BalanceInCents > 0) return false;
        for (var page = 1; page <= 20; page++)
        {
            var invoices = (await _client.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = sub.Id,
                Status = InvoiceStatus.Open,
                Page = page,
                PerPage = 100,
            }, cancellationToken: ct)).Invoices;
            foreach (var invoice in invoices)
                if (decimal.TryParse(invoice.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0) return false;
            if (invoices.Count < 100) return true;
        }
        return false; // cap reached: conservatively not shown as settled
    }

    public async Task<SubscriptionDto> Pause(string user, int id, CancellationToken ct)
    {
        var sub = await LoadOwned(user, id, ct);
        if (sub.State == SubscriptionState.OnHold || sub.State == SubscriptionState.Paused) throw new BillingException(409, "The subscription is already paused.");
        if (!Billable.Contains(sub.State!)) throw new BillingException(409, $"A subscription that is {sub.State} cannot be paused.");
        return await WriteState(id, ct, s => s == SubscriptionState.OnHold, async () =>
            (await _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription);
    }

    public async Task<SubscriptionDto> Resume(string user, int id, CancellationToken ct)
    {
        var sub = await LoadOwned(user, id, ct);
        if (sub.State != SubscriptionState.OnHold && sub.State != SubscriptionState.Paused) throw new BillingException(409, "Only a paused subscription can be resumed.");
        return await WriteState(id, ct, s => s != SubscriptionState.OnHold && s != SubscriptionState.Paused, async () =>
            (await _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription);
    }

    public async Task<SubscriptionDto> Cancel(string user, int id, CancellationToken ct)
    {
        var sub = await LoadOwned(user, id, ct);
        if (sub.State == SubscriptionState.Canceled) throw new BillingException(409, "The subscription is already cancelled.");
        return await WriteState(id, ct, s => s == SubscriptionState.Canceled, async () =>
            (await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
            {
                SubscriptionId = id,
                Body = new CancellationRequest { Subscription = new CancellationOptions() },
            }, new RequestOptions { MaxRetries = 0 }, ct)).Subscription);
    }

    public async Task<SubscriptionDto> Restart(string user, int id, CancellationToken ct)
    {
        var sub = await LoadOwned(user, id, ct);
        if (sub.State != SubscriptionState.Canceled) throw new BillingException(409, "Only a cancelled subscription can be restarted.");
        return await WriteState(id, ct, s => s != SubscriptionState.Canceled, async () =>
            (await _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true), PreserveBalance = true },
            }, new RequestOptions { MaxRetries = 0 }, ct)).Subscription);
    }

    /// <summary>Runs a state-changing write; on a connection failure re-reads the subscription to settle the outcome.</summary>
    private async Task<SubscriptionDto> WriteState(int id, CancellationToken ct, Func<SubscriptionState, bool> reached, Func<Task<Subscription>> write)
    {
        try
        {
            return ToDto(await write());
        }
        catch (SdkConnectionException ex)
        {
            var sub = await Reread(id, ex);
            if (sub.State is not null && reached(sub.State)) return ToDto(sub);
            throw new BillingException(503, "The change was not applied; please try again.");
        }
    }

    private async Task<Subscription> Reread(int id, SdkConnectionException cause)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            return (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: cts.Token)).Subscription;
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            _logger.LogError(cause, "Write on subscription {Id} has an unknown outcome and the re-read failed", id);
            throw new BillingException(504, "The outcome of the change is unknown; check the subscription before retrying.");
        }
    }

    public async Task<SubscriptionDto> Switch(string user, int id, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        var sub = await LoadOwned(user, id, ct);
        var plan = await _plans.GetByHandleAsync(planHandle.Trim(), ct);
        if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.Ordinal)) throw new BillingException(409, "The subscription is already on that plan.");

        try
        {
            if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing)
            {
                await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle },
                    },
                }, new RequestOptions { MaxRetries = 0 }, ct);
            }
            else
            {
                await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest
                    {
                        Subscription = new UpdateSubscription { ProductHandle = plan.Handle, ProductChangeDelayed = false },
                    },
                }, cancellationToken: ct);
            }
        }
        catch (SdkConnectionException)
        {
            // outcome unknown: fall through to the verification re-read below
        }

        var after = await LoadOwned(user, id, ct);
        if (!string.Equals(after.Product?.Handle, plan.Handle, StringComparison.Ordinal))
            throw new BillingException(502, "The billing system did not move the subscription to the requested plan.");
        return ToDto(after);
    }

    public async Task<UsageForDay> Usage(string user, int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be given as YYYY-MM-DD.");
        await LoadOwned(user, id, ct);

        var components = await _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct);
        var lines = new List<UsageLine>();
        var truncated = false;
        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        foreach (var wrapper in components)
        {
            var c = wrapper.Component;
            if (c?.ComponentId is null || c.Kind != ComponentKind.MeteredComponent) continue;
            decimal total = 0;
            var done = false;
            for (var page = 1; page <= 50 && !done; page++)
            {
                var usages = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = c.ComponentId.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = 200,
                }, cancellationToken: ct);
                foreach (var u in usages)
                {
                    var usage = u.Usage;
                    if (usage.CreatedAt is null || DateOnly.FromDateTime(usage.CreatedAt.Value.DateTime) != day) continue;
                    total += Quantity(usage.Quantity);
                }
                if (usages.Count < 200) done = true;
                else if (page == 50) truncated = true;
            }
            lines.Add(new UsageLine(c.ComponentId.Value, c.ComponentHandle, c.Name, c.UnitName, total));
        }
        return new UsageForDay(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), lines, truncated);
    }

    private static decimal Quantity(Quantity1? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    private static SubscriptionDto ToDto(Subscription s) => new(
        s.Id ?? 0, s.State?.Value ?? "unknown", s.Product?.Handle ?? "", s.Product?.Name ?? "",
        (s.NextAssessmentAt ?? s.CurrentPeriodEndsAt)?.ToString("o", CultureInfo.InvariantCulture));

    // ---------- staff ----------

    public async Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, int? brandId, string? brand, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (monthlyPrice is null || monthlyPrice <= 0) throw new BillingException(400, "monthlyPrice must be greater than zero.");
        if (decimal.Round(monthlyPrice.Value, 2) != monthlyPrice.Value) throw new BillingException(400, "monthlyPrice can have at most two decimals.");
        if (brandId is null && string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "brand is required.");

        var brands = await _plans.BrandsAsync(ct);
        var match = brandId is not null
            ? brands.FirstOrDefault(b => b.Id == brandId)
            : brands.FirstOrDefault(b => string.Equals(b.Brand, brand!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match is null) throw new BillingException(400, "brand is not one of the brands in the shop's catalog.");

        var slug = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (slug.Length == 0) throw new BillingException(400, "name must contain letters or digits.");
        var handle = $"plan-{match.Id}-{slug}";
        if (handle.Length > 100) throw new BillingException(400, "name is too long.");

        await using var claim = await _claims.ClaimAsync($"plan:{match.Id}:{handle}", ct);

        var familyHandle = PlanCatalog.FamilyHandleFor(match.Id);
        var familyId = await EnsureFamily(familyHandle, match.Brand, ct);

        var body = new CreateOrUpdateProductRequest
        {
            Product = new CreateOrUpdateProduct
            {
                Name = name.Trim(),
                Description = name.Trim(),
                Handle = handle,
                PriceInCents = (long)decimal.Round(monthlyPrice.Value * 100m),
                Interval = 1,
                IntervalUnit = IntervalUnit.Month,
                RequireCreditCard = false,
            },
        };
        Product created;
        try
        {
            created = (await _client.Products.CreateProduct(
                new CreateProductRequest { ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture), Body = body }, cancellationToken: ct)).Product;
        }
        catch (ApiException<CreateProductError> ex) when ((int)ex.StatusCode == 422)
        {
            var reasons = ex.Error.TryGetErrorListResponse1(out var l) ? l.Errors : Array.Empty<string>();
            throw new BillingException(409, "A plan with that name could not be created.", reasons);
        }
        catch (SdkConnectionException)
        {
            created = await SettleProduct(handle);
        }
        return new PlanDto(created.Id ?? 0, created.Handle ?? handle, created.Name ?? name.Trim(), (created.PriceInCents ?? 0) / 100m, match.Id, match.Brand);
    }

    private async Task<Product> SettleProduct(string handle)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            return (await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: cts.Token)).Product;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            throw new BillingException(503, "The plan was not created; please try again.");
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            throw new BillingException(504, "The outcome of the plan creation is unknown; list the plans before retrying.");
        }
    }

    private async Task<int> EnsureFamily(string handle, string brandName, CancellationToken ct)
    {
        var existing = await FindFamily(handle, ct);
        if (existing is not null) return existing.Value;
        try
        {
            var created = (await _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName, Handle = handle } },
            }, cancellationToken: ct)).ProductFamily;
            if (created?.Id is not null) return created.Id.Value;
        }
        catch (Exception ex) when (ex is ApiException<CreateProductFamilyError> or SdkConnectionException)
        {
            // already exists (or the create's outcome is unknown): look it up again
        }
        return await FindFamily(handle, ct) ?? throw new BillingException(502, "The brand's product family could not be created.");
    }

    private async Task<int?> FindFamily(string handle, CancellationToken ct)
    {
        var families = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct);
        return families.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle && f.ArchivedAt is null)?.Id;
    }

    public async Task<object> AddCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "currency is required.");
        if (price is null || price <= 0) throw new BillingException(400, "price must be greater than zero.");
        if (decimal.Truncate(price.Value) != price.Value || price > int.MaxValue) throw new BillingException(400, "price must be a whole number of currency units.");
        var code = currency.Trim().ToUpperInvariant();

        var plan = await _plans.GetByIdAsync(planId, ct);
        var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
        var allowed = site?.NonPrimaryCurrencies ?? Array.Empty<string>();
        if (!allowed.Contains(code, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(422, $"{code} is not a currency this site can price in.", new[] { allowed.Count == 0 ? "The site has no additional currencies configured." : "Allowed: " + string.Join(", ", allowed) });

        var product = (await _client.Products.ReadProduct(new ReadProductRequest { ProductId = plan.Id }, cancellationToken: ct)).Product;
        var pricePointId = product.DefaultProductPricePointId ?? throw new BillingException(502, "The plan has no default price point.");

        await using var claim = await _claims.ClaimAsync($"price:{planId}:{code}", ct);
        try
        {
            var created = await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = pricePointId,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = new[]
                    {
                        new CreateProductCurrencyPrice { Currency = code, Price = (int)price.Value, Role = CurrencyPriceRole.Baseline },
                    },
                },
            }, cancellationToken: ct);
            return new { planId, currency = code, prices = created.CurrencyPrices.Select(p => new { currency = p.Currency, price = p.Price, role = p.Role?.Value }) };
        }
        catch (ApiException<CreateProductCurrencyPricesError> ex) when ((int)ex.StatusCode == 422)
        {
            throw new BillingException(422, $"The billing system refused the {code} price.");
        }
        catch (SdkConnectionException)
        {
            throw new BillingException(504, "The outcome of the price change is unknown; read the plan's prices before retrying.");
        }
    }

    public async Task<SubscriptionDto> SetNextBillingDate(int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be given as YYYY-MM-DD.");
        if (day <= DateOnly.FromDateTime(DateTime.UtcNow)) throw new BillingException(400, "date must be in the future.");

        Subscription sub;
        try
        {
            sub = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            throw new BillingException(404, $"Subscription {id} was not found.");
        }
        if (sub.State is null || !Billable.Contains(sub.State)) throw new BillingException(409, $"A subscription that is {sub.State} is not billed.");

        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        try
        {
            await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
            }, cancellationToken: ct);
        }
        catch (SdkConnectionException)
        {
            // outcome unknown: settled by the read-back below
        }
        var after = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
        return ToDto(after);
    }
}
