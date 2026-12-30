using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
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
using SdkProductFamily = MaxioAdvancedBilling.Models.ProductFamily;
using SdkSubscription = MaxioAdvancedBilling.Models.Subscription;
using SdkProduct = MaxioAdvancedBilling.Models.Product;
using SdkIntervalUnit = MaxioAdvancedBilling.Models.Enums.IntervalUnit;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class BillingService
{
    public const string FamilyHandle = "eshop-plans";
    private const string BrandPrefix = "brand:";
    private const int PerPage = 200;
    private const int MaxCatalogPages = 25;
    private const int MaxUsagePages = 50;

    private readonly MaxioGateway _gw;
    private readonly Turns _turns;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioGateway gw, Turns turns, IReadRepository<CatalogBrand> brands, ILogger<BillingService> logger)
    {
        _gw = gw;
        _turns = turns;
        _brands = brands;
        _logger = logger;
    }

    private MaxioAdvancedBilling.MaxioAdvancedBillingClient C => _gw.Client;

    // ------------------------------------------------------------------ plans

    private sealed record Catalog(int FamilyId, List<SdkProduct> Products, bool Truncated);

    private async Task<int?> FindFamilyId(CancellationToken ct)
    {
        var families = await _gw.Run("ListProductFamilies",
            () => C.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
        return families
            .Select(f => f.ProductFamily)
            .FirstOrDefault(f => f != null && f.ArchivedAt == null
                                 && string.Equals(f.Handle, FamilyHandle, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private async Task<Catalog?> LoadCatalog(CancellationToken ct)
    {
        var familyId = await FindFamilyId(ct);
        if (familyId == null)
        {
            return null;
        }

        var products = new List<SdkProduct>();
        var truncated = false;
        for (var page = 1; page <= MaxCatalogPages; page++)
        {
            var current = page;
            var batch = await _gw.Run("ListProductsForProductFamily", () => C.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = familyId.Value.ToString(CultureInfo.InvariantCulture),
                    Page = current,
                    PerPage = PerPage,
                }, cancellationToken: ct));
            products.AddRange(batch.Select(b => b.Product).Where(p => p != null && p.ArchivedAt == null)!);
            if (batch.Count < PerPage)
            {
                break;
            }

            if (page == MaxCatalogPages)
            {
                truncated = true;
            }
        }

        return new Catalog(familyId.Value, products, truncated);
    }

    private static int? BrandIdOf(SdkProduct p) =>
        p.AccountingCode != null && p.AccountingCode.StartsWith(BrandPrefix, StringComparison.Ordinal)
        && int.TryParse(p.AccountingCode.AsSpan(BrandPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? id
            : null;

    private PlanDto ToPlan(SdkProduct p, IReadOnlyDictionary<int, string> brandNames)
    {
        var brandId = BrandIdOf(p);
        return new PlanDto
        {
            Id = p.Id ?? 0,
            Handle = p.Handle,
            Name = p.Name,
            MonthlyPrice = (p.PriceInCents ?? 0) / 100m,
            BrandId = brandId,
            BrandName = brandId != null && brandNames.TryGetValue(brandId.Value, out var n) ? n : null,
        };
    }

    private async Task<Dictionary<int, string>> BrandNames(CancellationToken ct) =>
        (await _brands.ListAsync(ct)).ToDictionary(b => b.Id, b => b.Brand);

    public async Task<ListPlansResponse> ListPlans(CancellationToken ct)
    {
        var catalog = await LoadCatalog(ct);
        var names = await BrandNames(ct);
        return new ListPlansResponse
        {
            Plans = catalog?.Products.Select(p => ToPlan(p, names)).ToList() ?? new List<PlanDto>(),
            Truncated = catalog?.Truncated ?? false,
        };
    }

    /// <summary>The plan a handle names, only if the plans list offers it (never a product that merely exists).</summary>
    private async Task<SdkProduct> RequireOfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
        {
            throw new BillingException(400, "planHandle is required.");
        }

        var catalog = await LoadCatalog(ct);
        var plan = catalog?.Products.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan != null)
        {
            return plan;
        }

        if (catalog is { Truncated: true })
        {
            throw new BillingException(503, "The plan catalog is too large to verify the plan right now.");
        }

        throw new BillingException(422, $"'{handle}' is not a plan on offer. List the plans with GET /api/plans.");
    }

    // ---------------------------------------------------------- subscriptions

    private static string StateOf(SdkSubscription s) => s.State?.Value ?? "";

    private static bool IsLive(SdkSubscription s) => StateOf(s) is "active" or "trialing";

    private static SubscriptionDto ToDto(SdkSubscription s)
    {
        var balance = s.BalanceInCents ?? throw new BillingException(502, "The billing provider did not report a balance for this subscription.");
        return new SubscriptionDto
        {
            Id = s.Id ?? 0,
            State = StateOf(s),
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            Paid = balance <= 0,
            BalanceDue = Math.Max(balance, 0) / 100m,
            CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
            CanceledAt = s.CanceledAt,
        };
    }

    private async Task<SdkSubscription> ReadSubscription(int id, CancellationToken ct)
    {
        var response = await _gw.Run("ReadSubscription",
            () => C.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return response.Subscription ?? throw new BillingException(502, "The billing provider returned no subscription.");
    }

    /// <summary>Loads a subscription that belongs to the signed-in shopper; anything else is a 404.</summary>
    private async Task<SdkSubscription> ReadOwned(int id, string user, CancellationToken ct)
    {
        SdkSubscription sub;
        try
        {
            sub = await ReadSubscription(id, ct);
        }
        catch (BillingException ex) when (ex.Status == 404)
        {
            throw NotFound(id);
        }

        if (!string.Equals(sub.Customer?.Reference, user, StringComparison.OrdinalIgnoreCase))
        {
            throw NotFound(id);
        }

        return sub;
    }

    private static BillingException NotFound(int id) => new(404, $"Subscription {id} was not found.");

    public async Task<SubscriptionDto> GetSubscription(int id, string user, CancellationToken ct) =>
        ToDto(await ReadOwned(id, user, ct));

    private async Task<int> EnsureCustomer(string user, SubscribeRequest request, CancellationToken ct)
    {
        async Task<int?> Find()
        {
            try
            {
                var found = await _gw.Run("ReadCustomerByReference", () => C.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: ct));
                return found.Customer?.Id;
            }
            catch (BillingException ex) when (ex.Status == 404)
            {
                return null;
            }
        }

        var existing = await Find();
        if (existing != null)
        {
            return existing.Value;
        }

        var email = user.Contains('@') ? user : user + "@shopper.invalid";
        var local = email[..email.IndexOf('@')];
        try
        {
            var created = await _gw.Run("CreateCustomer", () => C.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = string.IsNullOrWhiteSpace(request.FirstName) ? local : request.FirstName.Trim(),
                        LastName = string.IsNullOrWhiteSpace(request.LastName) ? "Shopper" : request.LastName.Trim(),
                        Email = email,
                        Reference = user,
                    },
                },
            }, MaxioGateway.Once, ct), write: true);
            return created.Customer?.Id ?? throw new BillingException(502, "The billing provider returned no customer.");
        }
        catch (BillingException ex) when (ex.OutcomeUnknown || ex.Status == 422)
        {
            // a dropped call or "reference already taken": the customer we asked for is either there or it is not
            var again = await Find();
            if (again != null)
            {
                return again.Value;
            }

            throw ex.OutcomeUnknown ? new BillingException(502, "Whether the customer account was created is unknown; try again.") : ex;
        }
    }

    private async Task<(SdkSubscription? Found, bool Capped)> FindLiveSubscription(int customerId, string planHandle, CancellationToken ct)
    {
        for (var page = 1; page <= MaxCatalogPages; page++)
        {
            var current = page;
            var batch = await _gw.Run("ListSubscriptions", () => C.Subscriptions.ListSubscriptions(
                new ListSubscriptionsRequest { CustomerId = customerId, Page = current, PerPage = PerPage }, cancellationToken: ct));
            foreach (var item in batch)
            {
                var s = item.Subscription;
                if (s != null && string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal)
                    && StateOf(s) is not ("canceled" or "expired" or "failed_to_create"))
                {
                    return (s, false);
                }
            }

            if (batch.Count < PerPage)
            {
                return (null, false);
            }
        }

        return (null, true);
    }

    /// <returns>The subscription and whether it was newly created.</returns>
    public async Task<(SubscriptionDto Subscription, bool Created)> Subscribe(string user, SubscribeRequest request, CancellationToken ct)
    {
        var plan = await RequireOfferedPlan(request.PlanHandle, ct);
        var handle = plan.Handle!;

        return await _turns.Take("subscribe:" + user.ToLowerInvariant(), async () =>
        {
            var customerId = await EnsureCustomer(user, request, ct);

            var (existing, capped) = await FindLiveSubscription(customerId, handle, ct);
            if (existing != null)
            {
                return (ToDto(existing), false);
            }

            if (capped)
            {
                throw new BillingException(503, "Existing subscriptions could not be fully checked; nothing was created.");
            }

            var site = await _gw.Run("ReadSite", () => C.Sites.ReadSite(cancellationToken: ct));
            var method = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

            try
            {
                var created = await _gw.Run("CreateSubscription", () => C.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = method,
                            },
                        },
                    }, MaxioGateway.Once, ct), write: true);
                return (ToDto(created.Subscription ?? throw new BillingException(502, "The billing provider returned no subscription.")), true);
            }
            catch (BillingException ex) when (ex.OutcomeUnknown)
            {
                var (found, _) = await FindLiveSubscription(customerId, handle, ct);
                if (found != null)
                {
                    return (ToDto(found), true);
                }

                throw new BillingException(502, "Whether the subscription was created is unknown; check your subscriptions before trying again.");
            }
        }, ct);
    }

    /// <summary>
    /// Moves an owned subscription to a state. A subscription already there is the answer; the write is sent once,
    /// and after a dropped call a read decides.
    /// </summary>
    private Task<SubscriptionDto> Transition(
        int id, string user, string operation,
        Func<SdkSubscription, bool> alreadyDone,
        Func<SdkSubscription, string?> refusal,
        Func<SdkSubscription, Task<MaxioAdvancedBilling.Models.SubscriptionResponse>> write,
        Func<SdkSubscription, bool> proof,
        CancellationToken ct) =>
        _turns.Take("sub:" + id, async () =>
        {
            var sub = await ReadOwned(id, user, ct);
            if (alreadyDone(sub))
            {
                return ToDto(sub);
            }

            var why = refusal(sub);
            if (why != null)
            {
                throw new BillingException(409, why);
            }

            try
            {
                var response = await write(sub);
                var result = response.Subscription;
                if (result == null || !proof(result))
                {
                    result = await ReadSubscription(id, ct);
                }

                return ToDto(result);
            }
            catch (BillingException ex) when (ex.OutcomeUnknown)
            {
                var after = await ReadOwned(id, user, ct);
                if (proof(after))
                {
                    return ToDto(after);
                }

                throw new BillingException(502, $"Whether {operation} took effect is unknown; read the subscription before trying again.");
            }
        }, ct);

    public Task<SubscriptionDto> Pause(int id, string user, CancellationToken ct) =>
        Transition(id, user, "the pause",
            s => StateOf(s) == "on_hold",
            s => IsLive(s) || StateOf(s) is "past_due" or "soft_failure" ? null : $"A subscription in state '{StateOf(s)}' cannot be paused.",
            s => _gw.Run("PauseSubscription", () => C.SubscriptionStatus.PauseSubscription(
                new PauseSubscriptionRequest { SubscriptionId = id }, MaxioGateway.Once, ct), write: true),
            s => StateOf(s) == "on_hold", ct);

    public Task<SubscriptionDto> Resume(int id, string user, CancellationToken ct) =>
        Transition(id, user, "the resume",
            s => IsLive(s),
            s => StateOf(s) == "on_hold" ? null : $"A subscription in state '{StateOf(s)}' is not paused and cannot be resumed.",
            s => _gw.Run("ResumeSubscription", () => C.SubscriptionStatus.ResumeSubscription(
                new ResumeSubscriptionRequest { SubscriptionId = id }, MaxioGateway.Once, ct), write: true),
            s => IsLive(s), ct);

    public Task<SubscriptionDto> Cancel(int id, string user, CancellationToken ct) =>
        Transition(id, user, "the cancellation",
            s => StateOf(s) == "canceled",
            s => StateOf(s) is "expired" or "failed_to_create" ? $"A subscription in state '{StateOf(s)}' cannot be cancelled." : null,
            s => _gw.Run("CancelSubscription", () => C.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest
                {
                    SubscriptionId = id,
                    Body = new CancellationRequest { Subscription = new CancellationOptions() },
                }, MaxioGateway.Once, ct), write: true),
            s => StateOf(s) == "canceled", ct);

    private static bool Restartable(SdkSubscription s) => StateOf(s) is "canceled" or "unpaid" or "trial_ended";

    private Task<MaxioAdvancedBilling.Models.SubscriptionResponse> Reactivate(int id, bool resume, CancellationToken ct) =>
        _gw.Run("ReactivateSubscription", () => C.SubscriptionStatus.ReactivateSubscription(
            new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest
                {
                    PreserveBalance = true, // a restart never wipes what was owed
                    Resume = resume ? MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true) : null,
                },
            }, MaxioGateway.Once, ct), write: true);

    public Task<SubscriptionDto> Restart(int id, string user, CancellationToken ct) =>
        Transition(id, user, "the restart",
            s => IsLive(s),
            s => Restartable(s) ? null
                : StateOf(s) == "on_hold" ? "The subscription is paused; resume it instead."
                : $"A subscription in state '{StateOf(s)}' cannot be restarted.",
            s => Reactivate(id, true, ct),
            s => IsLive(s), ct);

    public async Task<SubscriptionDto> Switch(int id, string user, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedPlan(planHandle, ct);
        var target = plan.Handle!;

        return await _turns.Take("sub:" + id, async () =>
        {
            var sub = await ReadOwned(id, user, ct);
            var onTarget = string.Equals(sub.Product?.Handle, target, StringComparison.Ordinal);
            if (onTarget && IsLive(sub))
            {
                return ToDto(sub);
            }

            var state = StateOf(sub);
            var live = IsLive(sub);
            if (!live && !Restartable(sub))
            {
                throw new BillingException(409, $"A subscription in state '{state}' cannot be switched to another plan.");
            }

            bool Done(SdkSubscription s) => IsLive(s) && string.Equals(s.Product?.Handle, target, StringComparison.Ordinal);

            try
            {
                SdkSubscription? result;
                if (live)
                {
                    var migrated = await _gw.Run("MigrateSubscriptionProduct", () => C.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = target },
                            },
                        }, MaxioGateway.Once, ct), write: true);
                    result = migrated.Subscription;
                }
                else
                {
                    // a cancelled subscription: put it on the new plan, then bring it back, so it ends up live on the new plan
                    if (!onTarget)
                    {
                        await _gw.Run("UpdateSubscription", () => C.Subscriptions.UpdateSubscription(
                            new UpdateSubscriptionOperationRequest
                            {
                                SubscriptionId = id,
                                Body = new UpdateSubscriptionRequest
                                {
                                    Subscription = new UpdateSubscription { ProductHandle = target },
                                },
                            }, MaxioGateway.Once, ct), write: true);
                    }

                    var reactivated = await Reactivate(id, false, ct);
                    result = reactivated.Subscription;
                }

                if (result == null || !Done(result))
                {
                    result = await ReadSubscription(id, ct);
                }

                return ToDto(result);
            }
            catch (BillingException ex) when (ex.OutcomeUnknown)
            {
                var after = await ReadOwned(id, user, ct);
                if (Done(after))
                {
                    return ToDto(after);
                }

                throw new BillingException(502, "Whether the plan switch took effect is unknown; read the subscription before trying again.");
            }
        }, ct);
    }

    // ------------------------------------------------------------------ usage

    public async Task<DailyUsageResponse> UsageForDay(int id, string user, string? date, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            throw new BillingException(400, "date is required, as YYYY-MM-DD.");
        }

        await ReadOwned(id, user, ct);

        var components = await _gw.Run("ListSubscriptionComponents", () => C.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));

        var response = new DailyUsageResponse { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        var since = new DateTimeOffset(day, TimeSpan.Zero);
        var until = since.AddDays(1);

        foreach (var component in components.Select(c => c.Component)
                     .Where(c => c is { ComponentId: not null } && c.Kind == ComponentKind.MeteredComponent))
        {
            var componentId = component!.ComponentId!.Value;
            decimal total = 0;
            for (var page = 1; page <= MaxUsagePages; page++)
            {
                var current = page;
                var usages = await _gw.Run("ListUsages", () => C.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdCloneComponentPricePoint.Int(componentId),
                    SinceDate = since,
                    UntilDate = until, // inclusive: the next midnight is read too and dropped below
                    Page = current,
                    PerPage = PerPage,
                }, cancellationToken: ct));

                foreach (var usage in usages.Select(u => u.Usage).Where(u => u != null))
                {
                    if (usage!.CreatedAt is { } at && at.Date == day.Date)
                    {
                        total += QuantityOf(usage.Quantity);
                    }
                }

                if (usages.Count < PerPage)
                {
                    break;
                }

                if (page == MaxUsagePages)
                {
                    response.Truncated = true;
                }
            }

            response.Components.Add(new UsageComponentDto
            {
                ComponentId = componentId,
                Name = component.Name,
                UnitName = component.UnitName,
                Quantity = total,
            });
        }

        return response;
    }

    private static decimal QuantityOf(QuantityAllocationPreviewItem? q)
    {
        if (q == null)
        {
            return 0;
        }

        if (q.TryGetInt(out var i))
        {
            return i;
        }

        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d))
        {
            return d;
        }

        return 0;
    }

    // ------------------------------------------------------------------ staff

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                sb.Append(ch);
            }
            else if (sb.Length > 0 && sb[^1] != '-')
            {
                sb.Append('-');
            }
        }

        return sb.ToString().Trim('-');
    }

    public async Task<PlanDto> CreatePlan(CreatePlanRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Trim().Length > 100)
        {
            throw new BillingException(400, "name is required (up to 100 characters).");
        }

        if (request.MonthlyPrice is not > 0 || decimal.Round(request.MonthlyPrice.Value, 2) != request.MonthlyPrice.Value
                                            || request.MonthlyPrice.Value > 1_000_000)
        {
            throw new BillingException(400, "monthlyPrice must be a positive amount with at most two decimals.");
        }

        var slug = Slug(request.Name);
        if (slug.Length == 0)
        {
            throw new BillingException(400, "name must contain letters or digits.");
        }

        // the brand must be one of the shop's catalog brands: checked before anything is written at Maxio
        var brands = await _brands.ListAsync(ct);
        CatalogBrand? brand = request.BrandId != null
            ? brands.FirstOrDefault(b => b.Id == request.BrandId)
            : !string.IsNullOrWhiteSpace(request.Brand)
                ? brands.FirstOrDefault(b => string.Equals(b.Brand, request.Brand.Trim(), StringComparison.OrdinalIgnoreCase))
                : null;
        if (brand == null)
        {
            throw new BillingException(422,
                "brandId (or brand) must be one of the catalog brands: " + string.Join(", ", brands.Select(b => $"{b.Id}={b.Brand}")));
        }

        var name = request.Name.Trim();
        var cents = (long)decimal.Round(request.MonthlyPrice.Value * 100, 0);

        return await _turns.Take("plan:" + slug, async () =>
        {
            var catalog = await LoadCatalog(ct);
            if (catalog == null)
            {
                catalog = new Catalog(await CreateFamily(ct), new List<SdkProduct>(), false);
            }

            if (catalog.Truncated)
            {
                throw new BillingException(503, "The plan catalog is too large to check for duplicates.");
            }

            if (catalog.Products.Any(p => string.Equals(p.Handle, slug, StringComparison.Ordinal)
                                          || string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new BillingException(409, $"A plan named '{name}' already exists.");
            }

            SdkProduct product;
            try
            {
                var created = await _gw.Run("CreateProduct", () => C.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = catalog.FamilyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name,
                            Handle = slug,
                            Description = name,
                            AccountingCode = BrandPrefix + brand.Id.ToString(CultureInfo.InvariantCulture),
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = SdkIntervalUnit.Month,
                        },
                    },
                }, MaxioGateway.Once, ct), write: true);
                product = created.Product;
            }
            catch (BillingException ex) when (ex.OutcomeUnknown)
            {
                var again = await LoadCatalog(ct);
                var found = again?.Products.FirstOrDefault(p => p.Handle == slug && p.PriceInCents == cents && BrandIdOf(p) == brand.Id);
                if (found == null)
                {
                    throw new BillingException(502, "Whether the plan was created is unknown; list the plans before trying again.");
                }

                product = found;
            }

            // a fixed price point, so that fixed prices in other currencies can be set on it later
            var productId = product.Id ?? throw new BillingException(502, "The billing provider returned no plan id.");
            var pricePoint = await _gw.Run("CreateProductPricePoint", () => C.ProductPricePoints.CreateProductPricePoint(
                new CreateProductPricePointOperationRequest
                {
                    ProductId = ProductId.Int(productId),
                    Body = new CreateProductPricePointRequest
                    {
                        PricePoint = new CreateProductPricePoint
                        {
                            Name = "Monthly",
                            Handle = slug + "-monthly",
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = SdkIntervalUnit.Month,
                            UseSiteExchangeRate = false,
                        },
                    },
                }, MaxioGateway.Once, ct), write: true);
            var pricePointId = pricePoint.PricePoint.Id ?? throw new BillingException(502, "The billing provider returned no price point id.");

            var promoted = await _gw.Run("PromoteProductPricePointToDefault", () => C.ProductPricePoints.PromoteProductPricePointToDefault(
                new PromoteProductPricePointToDefaultRequest { ProductId = productId, PricePointId = pricePointId },
                MaxioGateway.Once, ct), write: true);

            var names = brands.ToDictionary(b => b.Id, b => b.Brand);
            return ToPlan(promoted.Product ?? product, names);
        }, ct);
    }

    private async Task<int> CreateFamily(CancellationToken ct)
    {
        try
        {
            var created = await _gw.Run("CreateProductFamily", () => C.ProductFamilies.CreateProductFamily(
                new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = "eShop plans", Handle = FamilyHandle },
                    },
                }, MaxioGateway.Once, ct), write: true);
            return created.ProductFamily?.Id ?? throw new BillingException(502, "The billing provider returned no product family.");
        }
        catch (BillingException ex) when (ex.OutcomeUnknown || ex.Status == 422)
        {
            return await FindFamilyId(ct)
                   ?? throw (ex.OutcomeUnknown ? new BillingException(502, "Whether the plan family was created is unknown; try again.") : ex);
        }
    }

    public async Task<CurrencyPriceDto> SetCurrencyPrice(int planId, CurrencyPriceRequest request, CancellationToken ct)
    {
        var currency = request.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency) || currency.Length != 3 || !currency.All(char.IsLetter))
        {
            throw new BillingException(400, "currency must be a three-letter code such as EUR.");
        }

        if (request.Price is not > 0 || request.Price.Value > 1_000_000)
        {
            throw new BillingException(400, "price must be a positive amount.");
        }

        var catalog = await LoadCatalog(ct);
        var plan = catalog?.Products.FirstOrDefault(p => p.Id == planId);
        if (plan == null)
        {
            throw catalog is { Truncated: true }
                ? new BillingException(503, "The plan catalog is too large to verify the plan right now.")
                : new BillingException(404, $"Plan {planId} was not found.");
        }

        var pricePointId = plan.DefaultProductPricePointId
                           ?? throw new BillingException(502, "The plan has no default price point.");

        var site = (await _gw.Run("ReadSite", () => C.Sites.ReadSite(cancellationToken: ct))).Site;
        var enabled = site.NonPrimaryCurrencies ?? new List<string>();
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
        {
            throw new BillingException(422, $"{currency} is the plan's own currency; set a price in another currency.");
        }

        if (!enabled.Contains(currency, StringComparer.OrdinalIgnoreCase))
        {
            throw new BillingException(422,
                $"{currency} is not enabled for pricing on the billing site. Enabled: {(enabled.Count == 0 ? "none" : string.Join(", ", enabled))}.");
        }

        var wire = ToWirePrice(request.Price.Value);

        return await _turns.Take($"currency:{planId}:{currency}", async () =>
        {
            async Task<CurrencyPrice?> Existing()
            {
                var read = await _gw.Run("ReadProductPricePoint", () => C.ProductPricePoints.ReadProductPricePoint(
                    new ReadProductPricePointRequest
                    {
                        ProductId = ProductId.Int(planId),
                        PricePointId = PricePointIdCloneComponentPricePoint.Int(pricePointId),
                        CurrencyPrices = true,
                    }, cancellationToken: ct));
                return read.PricePoint.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            }

            CurrencyPriceDto Dto(CurrencyPrice c) => new()
            {
                PlanId = planId, Currency = c.Currency, Price = FromWirePrice(c.Price ?? 0), FormattedPrice = c.FormattedPrice,
            };

            bool Matches(CurrencyPrice? c) => c != null && Math.Abs(FromWirePrice(c.Price ?? 0) - request.Price.Value) < 0.005m;

            var current = await Existing();
            if (Matches(current))
            {
                return Dto(current!);
            }

            try
            {
                if (current?.Id != null)
                {
                    await _gw.Run("UpdateProductCurrencyPrices", () => C.ProductPricePoints.UpdateProductCurrencyPrices(
                        new UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = current.Id.Value, Price = wire } },
                            },
                        }, MaxioGateway.Once, ct), write: true);
                }
                else
                {
                    await _gw.Run("CreateProductCurrencyPrices", () => C.ProductPricePoints.CreateProductCurrencyPrices(
                        new CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = new[]
                                {
                                    new CreateProductCurrencyPrice
                                    {
                                        Currency = currency, Price = (int)wire, Role = CurrencyPriceRole.Baseline,
                                    },
                                },
                            },
                        }, MaxioGateway.Once, ct), write: true);
                }
            }
            catch (BillingException ex) when (ex.OutcomeUnknown)
            {
                if (!Matches(await Existing()))
                {
                    throw new BillingException(502, "Whether the currency price was set is unknown; read the plan before trying again.");
                }
            }

            var after = await Existing();
            if (!Matches(after))
            {
                throw new BillingException(502, "The billing provider did not keep the currency price that was sent.");
            }

            return Dto(after!);
        }, ct);
    }

    // UNVERIFIED against live (the sandbox site has no extra currency): the SDK types the amount as a whole number
    // (CreateProductCurrencyPrice.Price is an int), so it is sent as whole currency units, and a fractional amount is refused.
    private static int ToWirePrice(decimal amount)
    {
        if (decimal.Truncate(amount) != amount)
        {
            throw new BillingException(422, "price must be a whole amount of the currency (no cents) for currency prices.");
        }

        return checked((int)amount);
    }

    private static decimal FromWirePrice(double wire) => (decimal)wire;

    public async Task<SubscriptionDto> SetNextBillingDate(int id, string? date, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            throw new BillingException(400, "date is required, as YYYY-MM-DD.");
        }

        if (day.Date <= DateTime.UtcNow.Date)
        {
            throw new BillingException(422, "The next billing date must be after today.");
        }

        return await _turns.Take("sub:" + id, async () =>
        {
            SdkSubscription sub;
            try
            {
                sub = await ReadSubscription(id, ct);
            }
            catch (BillingException ex) when (ex.Status == 404)
            {
                throw NotFound(id);
            }

            bool OnDay(SdkSubscription s) => s.CurrentPeriodEndsAt is { } at && at.Date == day.Date;

            if (OnDay(sub))
            {
                return ToDto(sub);
            }

            if (!IsLive(sub))
            {
                throw new BillingException(409, $"A subscription in state '{StateOf(sub)}' is not billed; its next billing date cannot be set.");
            }

            try
            {
                await _gw.Run("UpdateSubscription", () => C.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest
                    {
                        // noon UTC keeps the calendar day in every site time zone from UTC-11 to UTC+11
                        Subscription = new UpdateSubscription { NextBillingAt = new DateTimeOffset(day.Date.AddHours(12), TimeSpan.Zero) },
                    },
                }, MaxioGateway.Once, ct), write: true);
            }
            catch (BillingException ex) when (ex.OutcomeUnknown)
            {
                if (OnDay(await ReadSubscription(id, ct)))
                {
                    return ToDto(await ReadSubscription(id, ct));
                }

                throw new BillingException(502, "Whether the billing date was set is unknown; read the subscription before trying again.");
            }

            var after = await ReadSubscription(id, ct);
            if (!OnDay(after))
            {
                _logger.LogError("Maxio kept next billing at {Actual} instead of {Wanted} for subscription {Id}", after.CurrentPeriodEndsAt, day, id);
                throw new BillingException(502, "The billing provider did not move the billing date as asked.");
            }

            return ToDto(after);
        }, ct);
    }
}
