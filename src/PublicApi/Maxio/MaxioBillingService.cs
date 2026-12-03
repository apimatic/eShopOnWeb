using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Subscription billing on top of Maxio, which is the system of record. A shopper is identified by the name in the
/// JWT, which is stored in Maxio as the customer's reference; a plan is a Maxio product.
/// </summary>
public class MaxioBillingService
{
    private const int PageSize = 200;
    private const int MaxPlanPages = 50;
    private const int MaxUsagePages = 25;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioGateway _gateway;
    private readonly ClaimStore _claims;
    private readonly CatalogContext _db;

    public MaxioBillingService(MaxioAdvancedBillingClient client, MaxioGateway gateway, ClaimStore claims, CatalogContext db)
    {
        _client = client;
        _gateway = gateway;
        _claims = claims;
        _db = db;
    }

    // ------------------------------------------------------------------ 1. plans

    public async Task<ListPlansResponse> ListPlansAsync(CancellationToken ct)
    {
        var (products, truncated) = await ListOfferedProductsAsync(ct);
        var brands = await BrandsByProductAsync();
        return new ListPlansResponse
        {
            Plans = products.Select(p => ToPlan(p, brands)).ToList(),
            Truncated = truncated,
        };
    }

    /// <summary>The plans a shopper may subscribe to: not archived, and not needing a card.</summary>
    private async Task<(List<Product> Products, bool Truncated)> ListOfferedProductsAsync(CancellationToken ct)
    {
        var result = new List<Product>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var items = await _gateway.CallAsync(() => _client.Products.ListProducts(
                new MaxioAdvancedBilling.Requests.Products.ListProductsRequest { Page = page, PerPage = PageSize },
                cancellationToken: ct), "ListProducts");
            foreach (var item in items)
            {
                var p = item.Product;
                if (p is null || string.IsNullOrWhiteSpace(p.Handle) || p.ArchivedAt is not null || p.RequireCreditCard == true) { continue; }
                result.Add(p);
            }
            if (items.Count < PageSize) { return (result, false); }
        }
        return (result, true);
    }

    private async Task<Product> ResolveOfferedPlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) { throw new MaxioException(400, "planHandle is required."); }
        var (products, truncated) = await ListOfferedProductsAsync(ct);
        var plan = products.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan is not null) { return plan; }
        if (truncated) { throw new MaxioException(422, "The plan catalog is too large to verify that plan."); }
        throw new MaxioException(404, $"There is no plan '{handle}' that can be subscribed to.");
    }

    private async Task<Dictionary<int, string>> BrandsByProductAsync()
    {
        return await (from pb in _db.PlanBrands
                      join b in _db.CatalogBrands on pb.CatalogBrandId equals b.Id
                      select new { pb.ProductId, b.Brand }).ToDictionaryAsync(x => x.ProductId, x => x.Brand);
    }

    private static PlanDto ToPlan(Product p, IReadOnlyDictionary<int, string> brands) => new()
    {
        Id = p.Id ?? 0,
        Handle = p.Handle ?? string.Empty,
        Name = p.Name ?? string.Empty,
        Description = p.Description,
        MonthlyPrice = (p.PriceInCents ?? 0) / 100m,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
        Brand = p.Id is int id && brands.TryGetValue(id, out var brand) ? brand : null,
    };

    // ------------------------------------------------------------------ 2. subscribe

    public async Task<SubscriptionDto> SubscribeAsync(string user, string? planHandle, CancellationToken ct)
    {
        var plan = await ResolveOfferedPlanAsync(planHandle, ct);
        var handle = plan.Handle!;
        var key = $"subscribe:{user.ToLowerInvariant()}:{handle.ToLowerInvariant()}";
        var reference = $"eshop:{user.ToLowerInvariant()}:{handle.ToLowerInvariant()}";

        var subscriptionId = await _claims.RunAsync(key, permanent: true, async () =>
        {
            // A subscription for this shopper and plan may already exist in Maxio (e.g. the claim store was reset).
            var existing = await FindByReferenceAsync(reference, ct);
            if (existing?.Id is int existingId) { return existingId; }

            var site = await _gateway.CallAsync(() => _client.Sites.ReadSite(cancellationToken: ct), "ReadSite");
            var method = site.Site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            var customerId = await EnsureCustomerAsync(user, ct);

            var created = await _gateway.WriteAsync(
                () => _client.Subscriptions.CreateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                            Reference = reference,
                        },
                    },
                }, cancellationToken: ct),
                async () =>
                {
                    var found = await FindByReferenceAsync(reference, ct);
                    return found is null ? null : new SubscriptionResponse { Subscription = found };
                },
                "CreateSubscription");

            return created.Subscription?.Id ?? throw new MaxioException(502, "Maxio did not return the new subscription.");
        }, ct);

        return await GetOwnedPageAsync(subscriptionId, user, ct);
    }

    private async Task<Subscription?> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            var found = await _gateway.CallAsync(() => _client.Subscriptions.FindSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest { Reference = reference },
                cancellationToken: ct), "FindSubscription");
            return found.Subscription;
        }
        catch (MaxioException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    /// <summary>Find-or-create of the Maxio customer whose reference is the shopper's JWT name.</summary>
    private async Task<int> EnsureCustomerAsync(string user, CancellationToken ct)
    {
        return await _claims.RunAsync($"customer:{user.ToLowerInvariant()}", permanent: false, async () =>
        {
            var found = await FindCustomerAsync(user, ct);
            if (found is not null) { return found.Value; }

            var at = user.IndexOf('@');
            if (at <= 0 || at == user.Length - 1)
            {
                throw new MaxioException(422, "The signed-in user name is not an email address, so a billing customer cannot be created.");
            }

            try
            {
                var created = await _gateway.WriteAsync(
                    () => _client.Customers.CreateCustomer(new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = user[..at],
                                LastName = "Shopper",
                                Email = user,
                                Reference = user,
                            },
                        },
                    }, cancellationToken: ct),
                    async () =>
                    {
                        var id = await FindCustomerAsync(user, ct);
                        return id is null ? null : new CustomerResponse { Customer = new Customer { Id = id } };
                    },
                    "CreateCustomer");
                return created.Customer?.Id ?? throw new MaxioException(502, "Maxio did not return the new customer.");
            }
            catch (MaxioException ex) when (ex.Status == 422)
            {
                // The create was refused, maybe because the reference exists now (another system or instance won).
                var winner = await FindCustomerAsync(user, ct);
                if (winner is null) { throw; }
                return winner.Value;
            }
        }, ct);
    }

    private async Task<int?> FindCustomerAsync(string user, CancellationToken ct)
    {
        try
        {
            var found = await _gateway.CallAsync(() => _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = user },
                cancellationToken: ct), "ReadCustomerByReference");
            return found.Customer?.Id;
        }
        catch (MaxioException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ 3. subscription page

    public async Task<SubscriptionDto> GetOwnedPageAsync(int id, string user, CancellationToken ct) =>
        ToPage(await ReadOwnedAsync(id, user, ct));

    private async Task<Subscription> ReadOwnedAsync(int id, string user, CancellationToken ct)
    {
        Subscription? sub;
        try
        {
            sub = (await _gateway.CallAsync(() => _client.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id },
                cancellationToken: ct), "ReadSubscription")).Subscription;
        }
        catch (MaxioException ex) when (ex.Status == 404)
        {
            throw new MaxioException(404, "There is no such subscription.");
        }
        if (sub is null || !string.Equals(sub.Customer?.Reference, user, StringComparison.OrdinalIgnoreCase))
        {
            throw new MaxioException(404, "There is no such subscription.");     // never reveal another shopper's
        }
        return sub;
    }

    private static SubscriptionDto ToPage(Subscription sub)
    {
        if (sub.BalanceInCents is null)
        {
            throw new MaxioException(422, "Maxio did not report what is owed on this subscription.");
        }
        var due = sub.BalanceInCents.Value;
        return new SubscriptionDto
        {
            Id = sub.Id ?? 0,
            PlanHandle = sub.Product?.Handle,
            PlanName = sub.Product?.Name,
            State = sub.State?.Value,
            Paid = due <= 0,
            BalanceDue = Math.Max(due, 0) / 100m,
            CurrentPeriodEndsAt = sub.CurrentPeriodEndsAt,
            NextBillingAt = sub.NextAssessmentAt,
        };
    }

    // ------------------------------------------------------------------ 4/5/6. state transitions

    private static bool Is(Subscription s, params SubscriptionState[] states) => s.State is not null && states.Any(x => s.State == x);

    public Task<SubscriptionDto> PauseAsync(int id, string user, CancellationToken ct) =>
        TransitionAsync("pause", id, user, ct, async sub =>
        {
            if (Is(sub, SubscriptionState.OnHold, SubscriptionState.Paused)) { return; }
            await _gateway.WriteAsync(
                () => _client.SubscriptionStatus.PauseSubscription(
                    new MaxioAdvancedBilling.Requests.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
                () => ReconcileAsync(id, s => Is(s, SubscriptionState.OnHold, SubscriptionState.Paused), ct),
                "PauseSubscription");
        });

    public Task<SubscriptionDto> ResumeAsync(int id, string user, CancellationToken ct) =>
        TransitionAsync("resume", id, user, ct, async sub =>
        {
            if (Is(sub, SubscriptionState.Active, SubscriptionState.Trialing)) { return; }
            if (!Is(sub, SubscriptionState.OnHold, SubscriptionState.Paused))
            {
                throw new MaxioException(422, $"Only a paused subscription can be resumed; this one is {sub.State?.Value}.");
            }
            await _gateway.WriteAsync(
                () => _client.SubscriptionStatus.ResumeSubscription(
                    new MaxioAdvancedBilling.Requests.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
                () => ReconcileAsync(id, s => Is(s, SubscriptionState.Active, SubscriptionState.Trialing), ct),
                "ResumeSubscription");
        });

    public Task<SubscriptionDto> CancelAsync(int id, string user, CancellationToken ct) =>
        TransitionAsync("cancel", id, user, ct, async sub =>
        {
            if (Is(sub, SubscriptionState.Canceled)) { return; }
            await _gateway.WriteAsync(
                () => _client.SubscriptionStatus.CancelSubscription(
                    new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
                () => ReconcileAsync(id, s => Is(s, SubscriptionState.Canceled), ct),
                "CancelSubscription");
        });

    public Task<SubscriptionDto> RestartAsync(int id, string user, CancellationToken ct) =>
        TransitionAsync("restart", id, user, ct, async sub =>
        {
            if (Is(sub, SubscriptionState.Active, SubscriptionState.Trialing)) { return; }
            if (!Is(sub, SubscriptionState.Canceled))
            {
                throw new MaxioException(422, $"Only a cancelled subscription can be restarted; this one is {sub.State?.Value}.");
            }
            await ReactivateAsync(id, ct);
        });

    public async Task<SubscriptionDto> SwitchAsync(int id, string user, string? planHandle, CancellationToken ct)
    {
        await ReadOwnedAsync(id, user, ct);
        var plan = await ResolveOfferedPlanAsync(planHandle, ct);
        var handle = plan.Handle!;

        return await TransitionAsync($"switch:{handle.ToLowerInvariant()}", id, user, ct, async sub =>
        {
            var onTarget = string.Equals(sub.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase);
            if (Is(sub, SubscriptionState.Active, SubscriptionState.Trialing))
            {
                if (onTarget) { return; }
                await _gateway.WriteAsync(
                    () => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = handle },
                            },
                        }, cancellationToken: ct),
                    () => ReconcileAsync(id, s => string.Equals(s.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase), ct),
                    "MigrateSubscriptionProduct");
                return;
            }

            if (Is(sub, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded))
            {
                // A cancelled subscription cannot be migrated: change its product, then reactivate it so the
                // shopper ends up on the new plan.
                if (!onTarget) { await ChangeProductAsync(id, handle, ct); }
                await ReactivateAsync(id, ct);
                return;
            }

            if (Is(sub, SubscriptionState.OnHold, SubscriptionState.Paused, SubscriptionState.PastDue, SubscriptionState.SoftFailure, SubscriptionState.Suspended))
            {
                if (onTarget) { return; }
                await ChangeProductAsync(id, handle, ct);
                return;
            }

            throw new MaxioException(422, $"A subscription that is {sub.State?.Value} cannot be switched to another plan.");
        });
    }

    private async Task ChangeProductAsync(int id, string handle, CancellationToken ct)
    {
        await _gateway.WriteAsync(
            () => _client.Subscriptions.UpdateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } },
            }, cancellationToken: ct),
            () => ReconcileAsync(id, s => string.Equals(s.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase), ct),
            "UpdateSubscription");
    }

    private async Task ReactivateAsync(int id, CancellationToken ct)
    {
        await _gateway.WriteAsync(
            () => _client.SubscriptionStatus.ReactivateSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = true, PreserveBalance = true },
            }, cancellationToken: ct),
            () => ReconcileAsync(id, s => Is(s, SubscriptionState.Active, SubscriptionState.Trialing), ct),
            "ReactivateSubscription");
    }

    /// <summary>Re-reads a subscription after an unknown write outcome; non-null when the write's effect is visible.</summary>
    private async Task<SubscriptionResponse?> ReconcileAsync(int id, Func<Subscription, bool> landed, CancellationToken ct)
    {
        var read = await _client.Subscriptions.ReadSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
        return read.Subscription is not null && landed(read.Subscription) ? read : null;
    }

    /// <summary>
    /// One state change on one subscription, under a claim so two identical requests make one call to Maxio.
    /// The action does nothing when the subscription is already in the wanted state.
    /// </summary>
    private async Task<SubscriptionDto> TransitionAsync(string action, int id, string user, CancellationToken ct, Func<Subscription, Task> act)
    {
        await ReadOwnedAsync(id, user, ct);                                    // 404 for anyone else's, before any claim

        // The same request twice at once: one claim at a time; the one that waits then finds the work done.
        await _claims.RunAsync($"{action}:{id}", permanent: false, async () =>
        {
            var sub = await ReadOwnedAsync(id, user, ct);
            await act(sub);
            return true;
        }, ct);
        return await GetOwnedPageAsync(id, user, ct);
    }

    // ------------------------------------------------------------------ 7. usage for a day

    public async Task<UsageResponse> UsageAsync(int id, string user, string? date, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(date) ||
            !DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            throw new MaxioException(400, "date is required and must be a calendar day written YYYY-MM-DD.");
        }

        var sub = await ReadOwnedAsync(id, user, ct);
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? sub.CreatedAt?.Offset ?? TimeSpan.Zero;
        var since = new DateTimeOffset(DateTime.SpecifyKind(day.Date, DateTimeKind.Unspecified), offset);
        var until = since.AddDays(1);

        var components = await _gateway.CallAsync(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id },
            cancellationToken: ct), "ListSubscriptionComponents");

        var response = new UsageResponse { SubscriptionId = id, Date = date };
        foreach (var item in components)
        {
            var c = item.Component;
            if (c?.ComponentId is not int componentId || c.Kind != ComponentKind.MeteredComponent || c.ArchivedAt is not null) { continue; }

            var entry = new ComponentUsageDto { ComponentId = componentId, ComponentHandle = c.ComponentHandle, Name = c.Name, UnitName = c.UnitName };
            var complete = false;
            for (var page = 1; page <= MaxUsagePages && !complete; page++)
            {
                var usages = await _gateway.CallAsync(() => _client.SubscriptionComponents.ListUsages(
                    new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                        ComponentId = ComponentIdModel.Int(componentId),
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PageSize,
                    }, cancellationToken: ct), "ListUsages");

                foreach (var u in usages)
                {
                    var usage = u.Usage;
                    if (usage is null) { continue; }
                    // The until bound is inclusive in Maxio; only rows that fall on the asked day belong.
                    if (usage.CreatedAt is DateTimeOffset at && (at < since || at >= until)) { continue; }
                    entry.Entries.Add(new UsageEntryDto { Quantity = ToQuantity(usage), Memo = usage.Memo, RecordedAt = usage.CreatedAt });
                }
                complete = usages.Count < PageSize;
            }
            entry.Truncated = !complete;
            entry.TotalQuantity = entry.Entries.Sum(e => e.Quantity);
            response.Truncated |= entry.Truncated;
            response.Components.Add(entry);
        }
        return response;
    }

    private static decimal ToQuantity(Usage usage)
    {
        if (usage.Quantity is null) { return 0m; }
        if (usage.Quantity.TryGetInt(out var whole)) { return whole; }
        if (usage.Quantity.TryGetString(out var text) &&
            decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)) { return parsed; }
        throw new MaxioException(422, "Maxio reported a usage quantity the app cannot read.");
    }

    // ------------------------------------------------------------------ 8. new plans

    public async Task<PlanDto> CreatePlanAsync(CreatePlanRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name)) { throw new MaxioException(400, "name is required."); }
        if (request.MonthlyPrice is null || request.MonthlyPrice <= 0) { throw new MaxioException(400, "monthlyPrice must be greater than zero."); }
        var cents = request.MonthlyPrice.Value * 100m;
        if (cents != decimal.Truncate(cents)) { throw new MaxioException(400, "monthlyPrice can have at most two decimals."); }

        var brand = await ResolveBrandAsync(request);
        var name = request.Name.Trim();
        var handle = Slug(name);
        if (handle.Length == 0) { throw new MaxioException(400, "name must contain letters or digits."); }

        var familyId = await ResolveFamilyAsync(request.ProductFamilyId, ct);

        var product = await _claims.RunAsync($"plan:{handle}", permanent: true, async () =>
        {
            var existing = await FindProductByHandleAsync(handle, ct);
            Product created;
            if (existing is not null)
            {
                created = existing;
            }
            else
            {
                created = (await _gateway.WriteAsync(
                    () => _client.Products.CreateProduct(new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
                    {
                        ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = name,
                                Handle = handle,
                                Description = $"{name} ({brand.Brand})",
                                PriceInCents = (long)cents,
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                                RequireCreditCard = false,
                            },
                        },
                    }, cancellationToken: ct),
                    async () =>
                    {
                        var found = await FindProductByHandleAsync(handle, ct);
                        return found is null ? null : new ProductResponse { Product = found };
                    },
                    "CreateProduct")).Product ?? throw new MaxioException(502, "Maxio did not return the new plan.");
            }
            return new PlanRecord { Id = created.Id ?? 0, Handle = created.Handle ?? handle, Name = created.Name ?? name, PriceInCents = created.PriceInCents ?? 0 };
        }, ct);

        if (product.PriceInCents != (long)cents)
        {
            throw new MaxioException(409, $"A plan with handle '{handle}' already exists with a different price.");
        }

        if (!await _db.PlanBrands.AnyAsync(p => p.ProductId == product.Id, ct))
        {
            _db.PlanBrands.Add(new PlanBrand { ProductId = product.Id, CatalogBrandId = brand.Id });
            try { await _db.SaveChangesAsync(ct); }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException) { _db.ChangeTracker.Clear(); }              // a concurrent twin stored it
        }

        return new PlanDto
        {
            Id = product.Id,
            Handle = product.Handle,
            Name = product.Name,
            Description = $"{name} ({brand.Brand})",
            MonthlyPrice = product.PriceInCents / 100m,
            Interval = 1,
            IntervalUnit = IntervalUnit.Month.Value,
            Brand = brand.Brand,
        };
    }

    public class PlanRecord
    {
        public int Id { get; set; }
        public string Handle { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public long PriceInCents { get; set; }
    }

    private async Task<CatalogBrand> ResolveBrandAsync(CreatePlanRequest request)
    {
        var brands = await _db.CatalogBrands.AsNoTracking().ToListAsync();
        CatalogBrand? match = null;
        if (request.CatalogBrandId is int brandId) { match = brands.FirstOrDefault(b => b.Id == brandId); }
        else if (!string.IsNullOrWhiteSpace(request.Brand))
        {
            var text = request.Brand.Trim();
            match = brands.FirstOrDefault(b => string.Equals(b.Brand, text, StringComparison.OrdinalIgnoreCase))
                    ?? (int.TryParse(text, out var asId) ? brands.FirstOrDefault(b => b.Id == asId) : null);
        }
        else
        {
            throw new MaxioException(400, "brand is required.");
        }
        return match ?? throw new MaxioException(422, $"That brand is not in the catalog. Known brands: {string.Join(", ", brands.Select(b => b.Brand))}.");
    }

    private async Task<int> ResolveFamilyAsync(int? requested, CancellationToken ct)
    {
        var families = (await _gateway.CallAsync(() => _client.ProductFamilies.ListProductFamilies(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct), "ListProductFamilies"))
            .Select(f => f.ProductFamily).Where(f => f?.Id is not null && f.ArchivedAt is null).Select(f => f!.Id!.Value).ToList();
        if (requested is int id)
        {
            return families.Contains(id) ? id : throw new MaxioException(422, $"There is no product family {id} on the billing site.");
        }
        if (families.Count == 0) { throw new MaxioException(422, "The billing site has no product family to hold a new plan."); }
        if (families.Count == 1) { return families[0]; }

        // Several families and the caller named none: put the plan where the plans shoppers already see live,
        // the family holding the most of them (the lowest id on a tie).
        var (offered, _) = await ListOfferedProductsAsync(ct);
        var best = offered.Where(p => p.ProductFamily?.Id is int fid && families.Contains(fid))
            .GroupBy(p => p.ProductFamily!.Id!.Value)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key)
            .Select(g => (int?)g.Key).FirstOrDefault();
        return best ?? families.Min();
    }

    private async Task<Product?> FindProductByHandleAsync(string handle, CancellationToken ct)
    {
        try
        {
            return (await _gateway.CallAsync(() => _client.Products.ReadProductByHandle(
                new MaxioAdvancedBilling.Requests.Products.ReadProductByHandleRequest { ApiHandle = handle },
                cancellationToken: ct), "ReadProductByHandle")).Product;
        }
        catch (MaxioException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9') { sb.Append(ch); }
            else if (sb.Length > 0 && sb[^1] != '-') { sb.Append('-'); }
        }
        return sb.ToString().Trim('-');
    }

    // ------------------------------------------------------------------ 9. price in another currency

    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, CurrencyPriceRequest request, CancellationToken ct)
    {
        var currency = request.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency) || currency.Length != 3) { throw new MaxioException(400, "currency must be a three-letter code."); }
        if (request.Price is null || request.Price <= 0) { throw new MaxioException(400, "price must be greater than zero."); }
        var price = request.Price.Value;

        return await _claims.RunAsync($"currency:{planId}:{currency}", permanent: false, async () =>
        {
            var site = await _gateway.CallAsync(() => _client.Sites.ReadSite(cancellationToken: ct), "ReadSite");
            var allowed = site.Site?.NonPrimaryCurrencies ?? [];
            // When the site lists its other currencies, a currency outside the list is refused here with the list.
            // When it lists none, Maxio itself is asked and its answer (and reason) is passed on.
            if (allowed.Count > 0 && !allowed.Contains(currency, StringComparer.OrdinalIgnoreCase))
            {
                throw new MaxioException(422, $"{currency} is not a currency of the billing site. Configured: {string.Join(", ", allowed)}.");
            }

            Product product;
            try
            {
                product = (await _gateway.CallAsync(() => _client.Products.ReadProduct(
                    new MaxioAdvancedBilling.Requests.Products.ReadProductRequest { ProductId = planId }, cancellationToken: ct), "ReadProduct")).Product
                    ?? throw new MaxioException(404, "There is no such plan.");
            }
            catch (MaxioException ex) when (ex.Status == 404) { throw new MaxioException(404, "There is no such plan."); }
            if (product.ArchivedAt is not null) { throw new MaxioException(422, "That plan is archived."); }
            var pricePointId = product.DefaultProductPricePointId ?? throw new MaxioException(422, "That plan has no default price point.");

            var point = (await _gateway.CallAsync(() => ReadPricePointAsync(planId, pricePointId, ct), "ReadProductPricePoint")).PricePoint;
            if (point is null) { throw new MaxioException(502, "Maxio did not return the plan's price point."); }
            if (point.Type == PricePointType.Custom) { throw new MaxioException(422, "A plan with a custom price point cannot be priced in another currency."); }
            if ((point.TrialPriceInCents ?? 0) > 0 || (point.InitialChargeInCents ?? 0) > 0)
            {
                throw new MaxioException(422, "A plan with a trial or an initial charge needs more prices than this call sets.");
            }

            var current = point.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            if (current?.Id is int existingId)
            {
                await _gateway.WriteAsync(
                    () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new MaxioAdvancedBilling.Requests.ProductPricePoints.UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = existingId, Price = (double)price }] },
                    }, cancellationToken: ct),
                    async () => await PriceLandedAsync(planId, pricePointId, currency, price, ct),
                    "UpdateProductCurrencyPrices");
            }
            else
            {
                if (price != decimal.Truncate(price))
                {
                    throw new MaxioException(422, "A first price in a currency must be a whole amount; set it, then update it for cents.");
                }
                await _gateway.WriteAsync(
                    () => _client.ProductPricePoints.CreateProductCurrencyPrices(new MaxioAdvancedBilling.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = (int)price, Role = CurrencyPriceRole.Baseline }],
                        },
                    }, cancellationToken: ct),
                    async () => await PriceLandedAsync(planId, pricePointId, currency, price, ct),
                    "CreateProductCurrencyPrices");
            }

            var after = (await _gateway.CallAsync(() => ReadPricePointAsync(planId, pricePointId, ct), "ReadProductPricePoint")).PricePoint;
            var stored = after?.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            return new CurrencyPriceDto { PlanId = planId, Currency = currency, Price = stored?.Price is double d ? (decimal)d : price };
        }, ct);
    }

    private Task<ProductPricePointResponse> ReadPricePointAsync(int planId, int pricePointId, CancellationToken ct) =>
        _client.ProductPricePoints.ReadProductPricePoint(new MaxioAdvancedBilling.Requests.ProductPricePoints.ReadProductPricePointRequest
        {
            ProductId = ProductIdModel.Int(planId),
            PricePointId = PricePointIdModel.Int(pricePointId),
            CurrencyPrices = true,
        }, cancellationToken: ct);

    private async Task<CurrencyPricesResponse?> PriceLandedAsync(int planId, int pricePointId, string currency, decimal price, CancellationToken ct)
    {
        var point = (await ReadPricePointAsync(planId, pricePointId, ct)).PricePoint;
        var found = point?.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        return found is not null ? new CurrencyPricesResponse { CurrencyPrices = point!.CurrencyPrices! } : null;
    }

    // ------------------------------------------------------------------ 10. next billing date

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(date) ||
            !DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            throw new MaxioException(400, "date is required and must be a calendar day written YYYY-MM-DD.");
        }

        return await _claims.RunAsync($"nextbilling:{id}", permanent: false, async () =>
        {
            var sub = await ReadAnyAsync(id, ct);
            if (!Is(sub, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue, SubscriptionState.SoftFailure))
            {
                throw new MaxioException(422, $"A subscription that is {sub.State?.Value} is not billed, so it has no next billing date to set.");
            }
            if (!string.IsNullOrEmpty(sub.SnapDay)) { throw new MaxioException(422, "A calendar-billing subscription is billed on its snap day, not on a chosen date."); }

            var offset = sub.CurrentPeriodEndsAt?.Offset ?? sub.CreatedAt?.Offset ?? TimeSpan.Zero;
            var target = new DateTimeOffset(day.Year, day.Month, day.Day, 12, 0, 0, offset);
            var today = DateTimeOffset.UtcNow.ToOffset(offset).Date;
            if (day.Date <= today) { throw new MaxioException(422, "The next billing date must be a day after today."); }

            await _gateway.WriteAsync(
                () => _client.Subscriptions.UpdateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } },
                }, cancellationToken: ct),
                () => ReconcileAsync(id, s => s.CurrentPeriodEndsAt?.ToOffset(offset).Date == day.Date, ct),
                "UpdateSubscription.NextBillingAt");

            var after = await ReadAnyAsync(id, ct);
            return ToPage(after);
        }, ct);
    }

    private async Task<Subscription> ReadAnyAsync(int id, CancellationToken ct)
    {
        try
        {
            return (await _gateway.CallAsync(() => _client.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id },
                cancellationToken: ct), "ReadSubscription")).Subscription ?? throw new MaxioException(404, "There is no such subscription.");
        }
        catch (MaxioException ex) when (ex.Status == 404)
        {
            throw new MaxioException(404, "There is no such subscription.");
        }
    }
}
