using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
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
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using MaxioSubscription = MaxioAdvancedBilling.Models.Subscription;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, string? Description, decimal MonthlyPrice, string? Brand, string? BrandHandle);

public record PlansResult(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int Id,
    string? State,
    bool Paid,
    bool PaidComplete,
    PlanRef? Plan,
    string? PaymentCollectionMethod,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt,
    string? Note = null);

public record PlanRef(int? Id, string? Handle, string? Name);

public record UsageComponentDto(int ComponentId, string? Name, string? UnitName, decimal Quantity, int Records);

public record UsageDto(int SubscriptionId, string Date, IReadOnlyList<UsageComponentDto> Components, bool Truncated);

public record CurrencyPriceDto(int PlanId, int PricePointId, string Currency, decimal Price, string? FormattedPrice);

public record NextBillingDateDto(int SubscriptionId, string NextBillingDate);

/// <summary>
/// Subscription billing on top of Maxio (the system of record). Nothing about plans, customers or subscriptions is stored locally.
/// </summary>
public class BillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 50;

    private static readonly string[] LiveStates = { "active", "trialing" };

    private readonly MaxioGateway _maxio;
    private readonly Converge _converge;
    private readonly IMemoryCache _cache;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioGateway maxio, Converge converge, IMemoryCache cache, ILogger<BillingService> logger)
    {
        _maxio = maxio;
        _converge = converge;
        _cache = cache;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<PlansResult> ListPlans()
    {
        var all = new List<Product>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MaxPages) { truncated = true; break; }
            var batch = await _maxio.Read("ListProducts", ct => _maxio.Client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: ct));
            all.AddRange(batch.Select(p => p.Product).Where(p => p is not null)!);
            if (batch.Count < PageSize) break;
        }

        // Plans offered to shoppers: not archived, and subscribable without card details.
        var plans = all
            .Where(p => p.ArchivedAt is null && p.RequireCreditCard != true && p.Id is not null && p.Handle is not null)
            .Select(ToPlan)
            .ToList();
        return new PlansResult(plans, truncated);
    }

    private static PlanDto ToPlan(Product p) => new(
        p.Id!.Value, p.Handle!, p.Name ?? p.Handle!, p.Description, (p.PriceInCents ?? 0) / 100m,
        p.ProductFamily?.Name, p.ProductFamily?.Handle);

    private async Task<PlanDto> RequireOfferedPlan(string? handle, string what)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw BillingException.BadRequest($"{what} is required.");
        var offered = await ListPlans();
        var plan = offered.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (offered.Truncated)
            throw new BillingException(503, "The plan catalog is too large to check this plan right now.");
        throw BillingException.Invalid($"Unknown or unavailable plan '{handle}'.");
    }

    // ------------------------------------------------------------- customers

    private async Task<Customer?> FindCustomer(string user)
    {
        try
        {
            var response = await _maxio.Read("ReadCustomerByReference", ct => _maxio.Client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: ct));
            return response.Customer;
        }
        catch (BillingException ex) when (ex.UpstreamStatus == 404)
        {
            return null;
        }
    }

    private Task<Customer> EnsureCustomer(string user) =>
        _converge.Once($"customer:{user.ToLowerInvariant()}", () => FindCustomer(user), async () =>
        {
            var local = user.Contains('@') ? user[..user.IndexOf('@')] : user;
            var email = user.Contains('@') ? user : $"{user}@eshoponweb.example";
            var created = await _maxio.Send("CreateCustomer", ct => _maxio.Client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                            LastName = "Shopper",
                            Email = email,
                            Reference = user
                        }
                    }
                }, _maxio.Write, ct));
            return created.Customer ?? throw new BillingException(502, "The billing system returned no customer.");
        });

    // ---------------------------------------------------------- subscriptions

    private async Task<bool> RelationshipInvoicing()
    {
        var site = await _cache.GetOrCreateAsync("maxio:site", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10);
            return (await _maxio.Read("ReadSite", ct => _maxio.Client.Sites.ReadSite(cancellationToken: ct))).Site;
        });
        return site?.RelationshipInvoicingEnabled == true;
    }

    private async Task<Site> ReadSite() =>
        (await _maxio.Read("ReadSite", ct => _maxio.Client.Sites.ReadSite(cancellationToken: ct))).Site
        ?? throw new BillingException(502, "The billing system returned no site.");

    public async Task<(SubscriptionDto Subscription, bool Created)> Subscribe(string user, string? planHandle)
    {
        var plan = await RequireOfferedPlan(planHandle, "planHandle");
        var site = await ReadSite();
        var customer = await EnsureCustomer(user);
        var customerId = customer.Id ?? throw new BillingException(502, "The billing system returned a customer without an id.");

        var created = false;
        var subscription = await _converge.Once($"subscribe:{customerId}:{plan.Handle}",
            () => FindLiveSubscription(customerId, plan.Handle),
            async () =>
            {
                var response = await _maxio.Send("CreateSubscription", ct => _maxio.Client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = site.RelationshipInvoicingEnabled == true
                                    ? CollectionMethod.Remittance
                                    : CollectionMethod.Invoice
                            }
                        }
                    }, _maxio.Write, ct));
                created = true;
                return response.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
            });
        return (await ToDto(subscription), created);
    }

    private async Task<MaxioSubscription?> FindLiveSubscription(int customerId, string planHandle)
    {
        for (var page = 1; ; page++)
        {
            if (page > MaxPages)
                throw new BillingException(503, "Could not check the existing subscriptions right now.");
            var batch = await _maxio.Read("ListSubscriptions", ct => _maxio.Client.Subscriptions.ListSubscriptions(
                new ListSubscriptionsRequest { CustomerId = customerId, Page = page, PerPage = PageSize }, cancellationToken: ct));
            foreach (var item in batch)
            {
                var s = item.Subscription;
                if (s?.Product?.Handle == planHandle && s.State is { } st
                    && !(st == SubscriptionState.Canceled || st == SubscriptionState.Expired || st == SubscriptionState.FailedToCreate))
                    return s;
            }
            if (batch.Count < PageSize) return null;
        }
    }

    private async Task<MaxioSubscription> ReadSubscription(int id)
    {
        var response = await _maxio.Read("ReadSubscription", ct => _maxio.Client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return response.Subscription ?? throw BillingException.NotFound("Subscription not found.");
    }

    private static int ParseId(string? id) =>
        int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : throw BillingException.NotFound("Subscription not found.");

    /// <summary>
    /// Every shopper route goes through here: unknown, malformed and someone else's subscription all answer the same 404.
    /// </summary>
    private async Task<MaxioSubscription> GetOwned(string user, string? subscriptionId)
    {
        var id = ParseId(subscriptionId);
        MaxioSubscription subscription;
        try
        {
            subscription = await ReadSubscription(id);
        }
        catch (BillingException ex) when (ex.UpstreamStatus == 404)
        {
            throw BillingException.NotFound("Subscription not found.");
        }
        if (!string.Equals(subscription.Customer?.Reference, user, StringComparison.OrdinalIgnoreCase))
            throw BillingException.NotFound("Subscription not found.");
        return subscription;
    }

    public async Task<SubscriptionDto> Get(string user, string? subscriptionId) =>
        await ToDto(await GetOwned(user, subscriptionId));

    private async Task<SubscriptionDto> ToDto(MaxioSubscription s, string? note = null)
    {
        var (paid, complete) = await IsPaid(s);
        return new SubscriptionDto(
            s.Id ?? 0, s.State?.Value, paid, complete,
            new PlanRef(s.Product?.Id, s.Product?.Handle, s.Product?.Name),
            s.PaymentCollectionMethod?.Value, s.NextAssessmentAt ?? s.CurrentPeriodEndsAt, s.CanceledAt, note);
    }

    /// <summary>paid = the shopper owes nothing: no balance and no open invoice with an amount due.</summary>
    private async Task<(bool Paid, bool Complete)> IsPaid(MaxioSubscription s)
    {
        if ((s.BalanceInCents ?? 0) != 0)
            return (false, true);
        if (!await RelationshipInvoicing())
            return (true, true);

        for (var page = 1; ; page++)
        {
            if (page > MaxPages)
                return (false, false); // cut short: never claim paid
            var batch = await _maxio.Read("ListInvoices", ct => _maxio.Client.Invoices.ListInvoices(
                new ListInvoicesRequest { SubscriptionId = s.Id, Status = InvoiceStatus.Open, Page = page, PerPage = PageSize }, cancellationToken: ct));
            var invoices = batch.Invoices;
            if (invoices.Any(i => i.SubscriptionId == s.Id && i.DueAmount is { } due
                && decimal.TryParse(due, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount) && amount > 0))
                return (false, true);
            if (invoices.Count < PageSize) return (true, true);
        }
    }

    // ------------------------------------------------------ status changes

    public async Task<SubscriptionDto> Pause(string user, string? subscriptionId)
    {
        var s = await GetOwned(user, subscriptionId);
        var id = s.Id!.Value;
        if (!(s.State == SubscriptionState.OnHold || LiveStates.Contains(s.State?.Value) || s.State == SubscriptionState.PastDue))
            throw BillingException.Conflict($"A subscription in state '{s.State?.Value}' cannot be paused.");
        var result = await _converge.Once($"sub:{id}", async () => await StateIs(id, SubscriptionState.OnHold), async () =>
            (await _maxio.Send("PauseSubscription", ct => _maxio.Client.SubscriptionStatus.PauseSubscription(
                new PauseSubscriptionRequest { SubscriptionId = id }, _maxio.Write, ct))).Subscription
            ?? throw new BillingException(502, "The billing system returned no subscription."));
        return await ToDto(result);
    }

    public async Task<SubscriptionDto> Resume(string user, string? subscriptionId)
    {
        var s = await GetOwned(user, subscriptionId);
        var id = s.Id!.Value;
        if (!(s.State == SubscriptionState.OnHold || LiveStates.Contains(s.State?.Value)))
            throw BillingException.Conflict($"A subscription in state '{s.State?.Value}' cannot be resumed.");
        string? note = null;
        var result = await _converge.Once($"sub:{id}", async () =>
        {
            var current = await ReadSubscription(id);
            return LiveStates.Contains(current.State?.Value) ? current : null;
        }, async () =>
        {
            var resumed = (await _maxio.Send("ResumeSubscription", ct => _maxio.Client.SubscriptionStatus.ResumeSubscription(
                new ResumeSubscriptionRequest { SubscriptionId = id }, _maxio.Write, ct))).Subscription
                ?? throw new BillingException(502, "The billing system returned no subscription.");
            note = "Resumed. If the renewal date had already passed, the renewal is billed now.";
            return resumed;
        });
        return await ToDto(result, note);
    }

    public async Task<SubscriptionDto> Cancel(string user, string? subscriptionId)
    {
        var s = await GetOwned(user, subscriptionId);
        var id = s.Id!.Value;
        if (s.State == SubscriptionState.Expired || s.State == SubscriptionState.FailedToCreate)
            throw BillingException.Conflict($"A subscription in state '{s.State?.Value}' cannot be cancelled.");
        var result = await _converge.Once($"sub:{id}", async () => await StateIs(id, SubscriptionState.Canceled), async () =>
            (await _maxio.Send("CancelSubscription", ct => _maxio.Client.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest { SubscriptionId = id }, _maxio.Write, ct))).Subscription
            ?? throw new BillingException(502, "The billing system returned no subscription."));
        return await ToDto(result);
    }

    public async Task<SubscriptionDto> Restart(string user, string? subscriptionId)
    {
        var s = await GetOwned(user, subscriptionId);
        var id = s.Id!.Value;
        var restartable = s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Unpaid || s.State == SubscriptionState.TrialEnded;
        if (!restartable && !LiveStates.Contains(s.State?.Value))
            throw BillingException.Conflict($"A subscription in state '{s.State?.Value}' cannot be restarted.");
        var result = await _converge.Once($"sub:{id}", async () =>
        {
            var current = await ReadSubscription(id);
            return LiveStates.Contains(current.State?.Value) ? current : null;
        }, () => Reactivate(id));
        return await ToDto(result);
    }

    private async Task<MaxioSubscription> Reactivate(int id) =>
        (await _maxio.Send("ReactivateSubscription", ct => _maxio.Client.SubscriptionStatus.ReactivateSubscription(
            new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                // Continue the cancelled period when possible; never erase what the shopper owes.
                Body = new ReactivateSubscriptionRequest { Resume = true, PreserveBalance = true }
            }, _maxio.Write, ct))).Subscription
        ?? throw new BillingException(502, "The billing system returned no subscription.");

    private async Task<MaxioSubscription?> StateIs(int id, SubscriptionState state)
    {
        var current = await ReadSubscription(id);
        return current.State == state ? current : null;
    }

    // ----------------------------------------------------------------- switch

    public async Task<SubscriptionDto> Switch(string user, string? subscriptionId, string? newPlanHandle)
    {
        var target = await RequireOfferedPlan(newPlanHandle, "planHandle");
        var s = await GetOwned(user, subscriptionId);
        var id = s.Id!.Value;
        if (s.State == SubscriptionState.Expired || s.State == SubscriptionState.FailedToCreate)
            throw BillingException.Conflict($"A subscription in state '{s.State?.Value}' cannot be switched.");

        var result = await _converge.Once($"switch:{id}:{target.Handle}", async () =>
        {
            var current = await ReadSubscription(id);
            if (current.Product?.Handle != target.Handle) return null;
            // On the plan: done when the subscription is also live (or in a state a plan change does not move).
            return LiveStates.Contains(current.State?.Value) || !IsRevivable(current.State) ? current : null;
        }, async () =>
        {
            var current = await ReadSubscription(id);
            await DoSwitch(id, current, target.Handle);
            return await ReadSubscription(id);
        });
        return await ToDto(result);
    }

    private static bool IsRevivable(SubscriptionState? state) =>
        state == SubscriptionState.Canceled || state == SubscriptionState.Unpaid || state == SubscriptionState.TrialEnded || state == SubscriptionState.OnHold;

    private async Task DoSwitch(int id, MaxioSubscription current, string targetHandle)
    {
        var state = current.State;
        if (state == SubscriptionState.OnHold)
        {
            await _maxio.Send("ResumeSubscription", ct => _maxio.Client.SubscriptionStatus.ResumeSubscription(
                new ResumeSubscriptionRequest { SubscriptionId = id }, _maxio.Write, ct));
            await Migrate(id, targetHandle);
        }
        else if (LiveStates.Contains(state?.Value))
        {
            await Migrate(id, targetHandle);
        }
        else if (state == SubscriptionState.Canceled || state == SubscriptionState.Unpaid || state == SubscriptionState.TrialEnded)
        {
            // Change the plan first (while cancelled), then bring the subscription back on it.
            var changed = current.Product?.Handle == targetHandle;
            if (!changed)
            {
                try
                {
                    await ChangeProduct(id, targetHandle);
                    changed = true;
                }
                catch (BillingException ex) when (ex.UpstreamStatus is >= 400 and < 500)
                {
                    _logger.LogInformation("Plan change on a {State} subscription was refused; reactivating first", state);
                }
            }
            await Reactivate(id);
            if (!changed)
                await Migrate(id, targetHandle);
        }
        else
        {
            await ChangeProduct(id, targetHandle);
        }
    }

    private async Task Migrate(int id, string targetHandle)
    {
        try
        {
            await _maxio.Send("MigrateSubscriptionProduct", ct => _maxio.Client.SubscriptionProducts.MigrateSubscriptionProduct(
                new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = targetHandle, PreservePeriod = true }
                    }
                }, _maxio.Write, ct));
        }
        catch (BillingException ex) when (ex.UpstreamStatus == 422)
        {
            _logger.LogInformation("Prorated migration refused ({Reason}); changing the product directly", ex.Message);
            await ChangeProduct(id, targetHandle);
        }
    }

    private Task ChangeProduct(int id, string targetHandle) =>
        _maxio.Send("UpdateSubscription", ct => _maxio.Client.Subscriptions.UpdateSubscription(
            new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = targetHandle } }
            }, _maxio.Write, ct));

    // ------------------------------------------------------------------ usage

    public async Task<UsageDto> Usage(string user, string? subscriptionId, string? date)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw BillingException.BadRequest("date is required and must be a real calendar date formatted YYYY-MM-DD.");
        var s = await GetOwned(user, subscriptionId);
        var id = s.Id!.Value;

        var components = await _maxio.Read("ListSubscriptionComponents", ct => _maxio.Client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));

        var truncated = false;
        var result = new List<UsageComponentDto>();
        foreach (var component in components.Select(c => c.Component).Where(c => c is not null))
        {
            if (component!.ComponentId is not { } componentId) continue;
            if (!(component.Kind == ComponentKind.MeteredComponent || component.Kind == ComponentKind.PrepaidUsageComponent)) continue;

            // Maxio reads both bounds as midnight and excludes later usage: ask for a wider window, keep the requested day.
            var since = new DateTimeOffset(day.AddDays(-1), TimeSpan.Zero);
            var until = new DateTimeOffset(day.AddDays(2), TimeSpan.Zero);
            decimal total = 0;
            var records = 0;
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) { truncated = true; break; }
                var batch = await _maxio.Read("ListUsages", ct => _maxio.Client.SubscriptionComponents.ListUsages(
                    new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = componentId,
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PageSize
                    }, cancellationToken: ct));
                foreach (var usage in batch.Select(u => u.Usage))
                {
                    if (usage?.CreatedAt is not { } createdAt || createdAt.Date != day.Date) continue;
                    total += QuantityOf(usage.Quantity);
                    records++;
                }
                if (batch.Count < PageSize) break;
            }
            result.Add(new UsageComponentDto(componentId, component.Name, component.UnitName, total, records));
        }
        return new UsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
    }

    private static decimal QuantityOf(QuantityAllocationPreviewItem? quantity)
    {
        if (quantity is null) return 0;
        if (quantity.TryGetInt(out var i)) return i;
        if (quantity.TryGetString(out var text) && decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ------------------------------------------------------------------ admin

    public async Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, string? brand, IReadOnlyList<(int Id, string Name)> catalogBrands)
    {
        if (string.IsNullOrWhiteSpace(name)) throw BillingException.BadRequest("name is required.");
        if (monthlyPrice is null) throw BillingException.BadRequest("monthlyPrice is required.");
        if (monthlyPrice <= 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
            throw BillingException.Invalid("monthlyPrice must be positive with at most two decimals.");
        if (string.IsNullOrWhiteSpace(brand)) throw BillingException.BadRequest("brand is required.");

        var match = catalogBrands.FirstOrDefault(b => string.Equals(b.Name, brand.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match.Name is null)
            throw BillingException.Invalid($"Unknown brand '{brand}'. Valid brands: {string.Join(", ", catalogBrands.Select(b => b.Name))}.");

        var slug = Slug(name);
        if (slug.Length == 0) throw BillingException.Invalid("name must contain letters or digits.");
        var handle = $"brand-{match.Id}-{slug}";
        var priceInCents = (long)(monthlyPrice.Value * 100m);
        var family = await EnsureFamily(match.Id, match.Name);

        var created = await _converge.Once($"plan:{handle}", () => FindProduct(handle), async () =>
        {
            var response = await _maxio.Send("CreateProduct", ct => _maxio.Client.Products.CreateProduct(
                new CreateProductRequest
                {
                    ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Description = $"{name.Trim()} ({match.Name})",
                            PriceInCents = priceInCents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            Handle = handle,
                            AccountingCode = $"eshop-brand-{match.Id}",
                            RequireCreditCard = false
                        }
                    }
                }, _maxio.Write, ct));
            return response.Product ?? throw new BillingException(502, "The billing system returned no product.");
        });

        if (created.PriceInCents != priceInCents || !string.Equals(created.Name, name.Trim(), StringComparison.Ordinal))
            throw BillingException.Conflict($"A plan '{handle}' already exists with a different name or price.");
        return ToPlan(created);
    }

    private async Task<Product?> FindProduct(string handle)
    {
        try
        {
            var response = await _maxio.Read("ReadProductByHandle", ct => _maxio.Client.Products.ReadProductByHandle(
                new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct));
            return response.Product?.Handle == handle ? response.Product : null;
        }
        catch (BillingException ex) when (ex.UpstreamStatus == 404)
        {
            return null;
        }
    }

    private Task<ProductFamily> EnsureFamily(int brandId, string brandName)
    {
        var handle = $"eshop-brand-{brandId}";
        return _converge.Once($"family:{handle}", async () =>
        {
            var families = await _maxio.Read("ListProductFamilies", ct => _maxio.Client.ProductFamilies.ListProductFamilies(
                new ListProductFamiliesRequest(), cancellationToken: ct));
            return families.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle);
        }, async () =>
        {
            var response = await _maxio.Send("CreateProductFamily", ct => _maxio.Client.ProductFamilies.CreateProductFamily(
                new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brandName, Handle = handle }
                    }
                }, _maxio.Write, ct));
            return response.ProductFamily ?? throw new BillingException(502, "The billing system returned no product family.");
        });
    }

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var c in name.Trim().ToLowerInvariant())
            sb.Append(c is >= 'a' and <= 'z' or >= '0' and <= '9' ? c : '-');
        return Regex.Replace(sb.ToString(), "-+", "-").Trim('-');
    }

    public async Task<CurrencyPriceDto> SetCurrencyPrice(string? planId, string? currency, decimal? price)
    {
        if (!int.TryParse(planId, NumberStyles.None, CultureInfo.InvariantCulture, out var productId))
            throw BillingException.NotFound("Plan not found.");
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
            throw BillingException.BadRequest("currency must be a three-letter code.");
        if (price is null) throw BillingException.BadRequest("price is required.");
        if (price <= 0) throw BillingException.Invalid("price must be positive.");
        var code = currency.Trim().ToUpperInvariant();

        var offered = await ListPlans();
        if (offered.Plans.All(p => p.Id != productId))
            throw BillingException.NotFound("Plan not found.");

        var site = await ReadSite();
        if (string.Equals(site.Currency, code, StringComparison.OrdinalIgnoreCase))
            throw BillingException.Invalid($"{code} is the shop's own currency; use the plan price.");
        if (site.NonPrimaryCurrencies is null || !site.NonPrimaryCurrencies.Contains(code, StringComparer.OrdinalIgnoreCase))
            throw BillingException.Invalid($"Currency {code} is not enabled on the billing site.");

        var product = (await _maxio.Read("ReadProduct", ct => _maxio.Client.Products.ReadProduct(
            new ReadProductRequest { ProductId = productId }, cancellationToken: ct))).Product
            ?? throw BillingException.NotFound("Plan not found.");
        var pricePointId = product.DefaultProductPricePointId
            ?? throw BillingException.Invalid("The plan has no default price point.");

        ProductPricePoint pricePoint = await ReadPricePoint(productId, pricePointId);
        if ((pricePoint.TrialPriceInCents ?? 0) > 0 || (pricePoint.InitialChargeInCents ?? 0) > 0)
            throw BillingException.Invalid("The plan has trial or initial charges; only plain monthly plans can take a currency price.");
        if (pricePoint.UseSiteExchangeRate == true)
            throw BillingException.Conflict("The plan's prices follow the site exchange rate, so a fixed currency price cannot be set.");

        var existing = pricePoint.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
        if (existing is null || existing.Price != (double)price.Value)
        {
            await _converge.Once($"currency:{pricePointId}:{code}", async () =>
            {
                var current = await ReadPricePoint(productId, pricePointId);
                return current.CurrencyPrices?.Any(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase) && c.Price == (double)price.Value) == true
                    ? current : null;
            }, async () =>
            {
                if (existing is null)
                {
                    if (decimal.Round(price.Value) != price.Value)
                        throw BillingException.Invalid("price must be a whole number of currency units.");
                    await _maxio.Send("CreateProductCurrencyPrices", ct => _maxio.Client.ProductPricePoints.CreateProductCurrencyPrices(
                        new CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = new List<CreateProductCurrencyPrice>
                                {
                                    new() { Currency = code, Price = (int)price.Value, Role = CurrencyPriceRole.Baseline }
                                }
                            }
                        }, _maxio.Write, ct));
                }
                else
                {
                    await _maxio.Send("UpdateProductCurrencyPrices", ct => _maxio.Client.ProductPricePoints.UpdateProductCurrencyPrices(
                        new UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = new List<UpdateCurrencyPrice> { new() { Id = existing.Id!.Value, Price = (double)price.Value } }
                            }
                        }, _maxio.Write, ct));
                }
                return await ReadPricePoint(productId, pricePointId);
            });
        }

        var final = await ReadPricePoint(productId, pricePointId);
        var stored = final.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase))
            ?? throw new BillingException(502, "The currency price could not be confirmed in the billing system.");
        return new CurrencyPriceDto(productId, pricePointId, code, (decimal)(stored.Price ?? 0), stored.FormattedPrice);
    }

    private async Task<ProductPricePoint> ReadPricePoint(int productId, int pricePointId) =>
        (await _maxio.Read("ReadProductPricePoint", ct => _maxio.Client.ProductPricePoints.ReadProductPricePoint(
            new ReadProductPricePointRequest { ProductId = productId, PricePointId = pricePointId, CurrencyPrices = true },
            cancellationToken: ct))).PricePoint;

    public async Task<NextBillingDateDto> SetNextBillingDate(string? subscriptionId, string? date)
    {
        var id = ParseId(subscriptionId);
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw BillingException.BadRequest("date is required and must be a real calendar date formatted YYYY-MM-DD.");

        MaxioSubscription s;
        try { s = await ReadSubscription(id); }
        catch (BillingException ex) when (ex.UpstreamStatus == 404) { throw BillingException.NotFound("Subscription not found."); }

        var current = s.CurrentPeriodEndsAt ?? s.NextAssessmentAt;
        var offset = current?.Offset ?? TimeSpan.Zero;
        var target = new DateTimeOffset(day.Date.AddHours(12), offset);

        if (!(LiveStates.Contains(s.State?.Value) || s.State == SubscriptionState.PastDue))
            throw BillingException.Conflict($"A subscription in state '{s.State?.Value}' is not billed, so it has no billing date to set.");
        if (target <= DateTimeOffset.UtcNow)
            throw BillingException.Invalid("The next billing date must be in the future.");
        if (s.ExpiresAt is { } expires && expires < target)
            throw BillingException.Invalid("The subscription expires before that date.");
        if ((s.DelayedCancelAt ?? s.ScheduledCancellationAt) is { } cancelAt && cancelAt < target)
            throw BillingException.Invalid("The subscription is scheduled to end before that date.");
        if (!string.IsNullOrEmpty(s.SnapDay))
            throw BillingException.Conflict("The subscription uses calendar billing; its billing date follows the snap day.");

        var updated = await _converge.Once($"billdate:{id}:{day:yyyyMMdd}", async () =>
        {
            var read = await ReadSubscription(id);
            return BillingDateIs(read, day) ? read : null;
        }, async () =>
        {
            await _maxio.Send("UpdateSubscription", ct => _maxio.Client.Subscriptions.UpdateSubscription(
                new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
                }, _maxio.Write, ct));
            return await ReadSubscription(id);
        });

        if (!BillingDateIs(updated, day))
            throw new BillingException(502, "The billing system did not apply the new billing date.");
        return new NextBillingDateDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }

    private static bool BillingDateIs(MaxioSubscription s, DateTime day) =>
        s.NextAssessmentAt?.Date == day.Date || s.CurrentPeriodEndsAt?.Date == day.Date;
}
