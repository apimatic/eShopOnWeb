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
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;
using MSubscription = MaxioAdvancedBilling.Models.Subscription;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record SubscriptionPlanDto(int? Id, string? Handle, string? Name);

public record SubscriptionDto(
    int Id,
    string? State,
    bool? Paid,
    SubscriptionPlanDto Plan,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt);

public record UsageEntryDto(long? Id, DateTimeOffset? CreatedAt, string? Quantity, string? Memo);

public record ComponentUsageDto(int ComponentId, string? Handle, string? Name, string? UnitName, decimal TotalQuantity,
    IReadOnlyList<UsageEntryDto> Entries);

public record UsageDto(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated);

public record NextBillingDateDto(int SubscriptionId, string NextBillingDate);

public record CurrencyPriceDto(int PlanId, string Currency, int Price);

/// <summary>
/// The billing use cases. Maxio is the system of record: the app keeps only write claims
/// (<see cref="ClaimStore"/>). The shopper's identity is the JWT name, stored as the Maxio customer reference.
/// </summary>
public class BillingService
{
    private const int MaxPages = 50;
    private const int PerPage = 200;
    private static CollectionMethod? s_collectionMethod;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly PlanCatalog _catalog;
    private readonly ClaimStore _claims;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, PlanCatalog catalog, ClaimStore claims, ILogger<BillingService> logger)
    {
        _client = client;
        _catalog = catalog;
        _claims = claims;
        _logger = logger;
    }

    private Task<T> Maxio<T>(string operation, Func<Task<T>> call) => MaxioCalls.RunAsync(_logger, operation, call);

    // ───────────────────────── 1. plans ─────────────────────────

    public Task<PlansResponse> ListPlansAsync(CancellationToken ct) => _catalog.ListAsync(ct);

    // ───────────────────────── 2. subscribe ─────────────────────────

    public async Task<SubscriptionDto> SubscribeAsync(string shopper, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw BillingException.BadRequest("planHandle is required.");
        var plan = await _catalog.FindOfferedAsync(planHandle.Trim(), ct)
            ?? throw BillingException.NotFound($"There is no plan '{planHandle}' you can subscribe to.");

        // claim -> SDK call -> record the result
        var claimKey = SubscriptionClaimKey(shopper, plan.Handle);
        var reference = Guid.NewGuid().ToString("N");
        if (!await _claims.TryClaimAsync(claimKey, reference, ct))
            throw BillingException.Conflict("You are already subscribed to this plan (or a request for it is in progress); restart or switch that subscription instead.");

        try
        {
            var customerId = await EnsureCustomerAsync(shopper, ct);
            var method = await CollectionMethodAsync(ct);
            MSubscription? created;
            try
            {
                created = (await Maxio("CreateSubscription", () => _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = method,
                                Reference = reference,
                            }
                        }
                    }, cancellationToken: ct))).Subscription;
            }
            catch (BillingException ex) when (MaxioCalls.IsUnknownOutcome(ex) || ex.StatusCode == 502)
            {
                // The connection failed after Maxio may have acted: settle by looking the subscription up by its reference.
                created = (await Maxio("FindSubscription", () => _client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct))).Subscription;
            }
            if (created?.Id is null)
                throw new BillingException(502, "The billing system did not return the new subscription.");
            await _claims.SetValueAsync(claimKey, created.Id.Value.ToString(CultureInfo.InvariantCulture), ct);
            return Describe(created, null);
        }
        catch (BillingException ex)
        {
            // Maxio refused (or we could prove nothing was created): release the claim so the shopper can retry.
            if (!MaxioCalls.IsUnknownOutcome(ex))
                await _claims.ReleaseAsync(claimKey, CancellationToken.None);
            throw;
        }
    }

    private static string SubscriptionClaimKey(string shopper, string planHandle) => $"sub:{shopper}:{planHandle}";

    private async Task<int> EnsureCustomerAsync(string shopper, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(shopper, ct);
        if (existing is not null) return existing.Value;

        var claimKey = $"customer:{shopper}";
        if (!await _claims.TryClaimAsync(claimKey, null, ct))
        {
            // somebody else is creating it: wait for it to appear, never create a second one
            for (var i = 0; i < 8; i++)
            {
                await Task.Delay(500, ct);
                var again = await FindCustomerAsync(shopper, ct);
                if (again is not null) return again.Value;
            }
            throw BillingException.Conflict("Your billing profile is being created; try again in a moment.");
        }

        try
        {
            var at = shopper.IndexOf('@');
            var first = at > 0 ? shopper[..at] : shopper;
            var created = (await Maxio("CreateCustomer", () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = first,
                        LastName = "Shopper",
                        Email = shopper,
                        Reference = shopper,
                    }
                }
            }, cancellationToken: ct))).Customer.Id
                ?? throw new BillingException(502, "The billing system did not return the new customer.");
            await _claims.SetValueAsync(claimKey, created.ToString(CultureInfo.InvariantCulture), ct);
            return created;
        }
        catch (BillingException ex)
        {
            // unknown outcome: re-read by reference before deciding
            if (MaxioCalls.IsUnknownOutcome(ex))
            {
                var found = await FindCustomerAsync(shopper, ct);
                if (found is not null) return found.Value;
            }
            await _claims.ReleaseAsync(claimKey, CancellationToken.None);
            throw;
        }
    }

    private async Task<int?> FindCustomerAsync(string shopper, CancellationToken ct)
    {
        try
        {
            var r = await Maxio("ReadCustomerByReference", () => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = shopper }, cancellationToken: ct));
            return r.Customer.Id;
        }
        catch (BillingException ex) when (MaxioCalls.IsNotFound(ex))
        {
            return null;
        }
    }

    private async Task<CollectionMethod> CollectionMethodAsync(CancellationToken ct)
    {
        if (s_collectionMethod is not null) return s_collectionMethod;
        var site = (await Maxio("ReadSite", () => _client.Sites.ReadSite(cancellationToken: ct))).Site
            ?? throw new BillingException(502, "The billing system did not describe its site.");
        // A card-less subscription is billed by invoice: Relationship Invoicing sites use remittance.
        s_collectionMethod = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        return s_collectionMethod;
    }

    // ───────────────────────── 3. subscription page ─────────────────────────

    public async Task<SubscriptionDto> GetSubscriptionAsync(string shopper, int id, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(shopper, id, ct);
        return Describe(sub, await IsPaidAsync(sub, ct));
    }

    private async Task<bool> IsPaidAsync(MSubscription sub, CancellationToken ct)
    {
        // Unknown balance or a problem state is never reported as paid.
        if (sub.BalanceInCents is null || sub.BalanceInCents != 0) return false;
        var state = sub.State;
        if (state is null || state == SubscriptionState.PastDue || state == SubscriptionState.Unpaid || state == SubscriptionState.SoftFailure)
            return false;

        for (var page = 1; ; page++)
        {
            if (page > 20)
                throw new BillingException(502, "Could not determine whether the subscription is paid (too many open invoices to check).");
            var invoices = (await Maxio("ListInvoices", () => _client.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = sub.Id,
                Status = InvoiceStatus.Open,
                Page = page,
                PerPage = 20,
            }, cancellationToken: ct))).Invoices;
            foreach (var inv in invoices)
            {
                if (!decimal.TryParse(inv.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var due) || due > 0)
                    return false;
            }
            if (invoices.Count < 20) return true;
        }
    }

    // ───────────────────────── 4–6. status changes ─────────────────────────

    public Task<SubscriptionDto> PauseAsync(string shopper, int id, CancellationToken ct) =>
        ChangeAsync(shopper, id, "PauseSubscription", sub =>
        {
            if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
                throw BillingException.Conflict($"Only an active subscription can be paused (it is {sub.State}).");
            if (sub.NextAssessmentAt is { } next && next - DateTimeOffset.UtcNow < TimeSpan.FromHours(24))
                throw BillingException.Conflict("A subscription cannot be paused within 24 hours of its next billing.");
        },
        sub => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = sub.Id!.Value }, cancellationToken: ct),
        s => s.State == SubscriptionState.OnHold, ct);

    public Task<SubscriptionDto> ResumeAsync(string shopper, int id, CancellationToken ct) =>
        ChangeAsync(shopper, id, "ResumeSubscription", sub =>
        {
            if (sub.State != SubscriptionState.OnHold)
                throw BillingException.Conflict($"Only a paused subscription can be resumed (it is {sub.State}).");
        },
        sub => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = sub.Id!.Value }, cancellationToken: ct),
        s => s.State != SubscriptionState.OnHold, ct);

    public Task<SubscriptionDto> CancelAsync(string shopper, int id, CancellationToken ct) =>
        ChangeAsync(shopper, id, "CancelSubscription", sub =>
        {
            if (sub.State == SubscriptionState.Canceled)
                throw BillingException.Conflict("The subscription is already cancelled.");
        },
        sub => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = sub.Id!.Value }, cancellationToken: ct),
        s => s.State == SubscriptionState.Canceled, ct);

    public Task<SubscriptionDto> RestartAsync(string shopper, int id, CancellationToken ct) =>
        ChangeAsync(shopper, id, "ReactivateSubscription", sub =>
        {
            if (!CanReactivate(sub))
                throw BillingException.Conflict($"Only a cancelled subscription can be restarted (it is {sub.State}).");
        },
        sub => ReactivateAsync(sub.Id!.Value, ct),
        s => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing, ct);

    private static bool CanReactivate(MSubscription sub) =>
        sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Unpaid || sub.State == SubscriptionState.TrialEnded;

    private Task<SubscriptionResponse> ReactivateAsync(int id, CancellationToken ct) =>
        _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new ReactivateSubscriptionRequest
            {
                // a shopper cannot clear what they owe by cancelling and restarting
                PreserveBalance = true,
                Resume = Resume.ResumeOptions(new ResumeOptions { RequireResume = false, ForgiveBalance = false }),
            }
        }, cancellationToken: ct);

    public async Task<SubscriptionDto> SwitchAsync(string shopper, int id, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw BillingException.BadRequest("planHandle is required.");
        var sub0 = await LoadOwnedAsync(shopper, id, ct);
        var target = await _catalog.FindOfferedAsync(planHandle.Trim(), ct)
            ?? throw BillingException.NotFound($"There is no plan '{planHandle}' you can switch to.");
        var currentHandle = sub0.Product?.Handle;
        var targetKey = SubscriptionClaimKey(shopper, target.Handle);
        var sameProduct = string.Equals(currentHandle, target.Handle, StringComparison.Ordinal);

        var claimedTarget = false;
        if (!sameProduct)
        {
            if (!await _claims.TryClaimAsync(targetKey, id.ToString(CultureInfo.InvariantCulture), ct))
                throw BillingException.Conflict("You already have a subscription to that plan.");
            claimedTarget = true;
        }

        try
        {
            var result = await ChangeAsync(shopper, id, "SwitchPlan", sub =>
            {
                var s = sub.State;
                var ok = s == SubscriptionState.Active || s == SubscriptionState.Trialing || s == SubscriptionState.OnHold || CanReactivate(sub);
                if (!ok)
                    throw BillingException.Conflict($"A subscription that is {s} cannot be switched; settle what is owed first.");
            },
            sub => SwitchStepsAsync(sub, target.Handle, sameProduct, ct),
            s => (s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing)
                 && string.Equals(s.Product?.Handle, target.Handle, StringComparison.Ordinal), ct);

            // the shopper no longer holds the old plan through this subscription
            if (claimedTarget && currentHandle is not null)
            {
                var oldKey = SubscriptionClaimKey(shopper, currentHandle);
                if (await _claims.GetValueAsync(oldKey, ct) == id.ToString(CultureInfo.InvariantCulture))
                    await _claims.ReleaseAsync(oldKey, ct);
            }
            return result;
        }
        catch (BillingException)
        {
            if (claimedTarget) await _claims.ReleaseAsync(targetKey, CancellationToken.None);
            throw;
        }
    }

    private async Task<SubscriptionResponse> SwitchStepsAsync(MSubscription sub, string targetHandle, bool sameProduct, CancellationToken ct)
    {
        var id = sub.Id!.Value;
        var s = sub.State;
        if (s == SubscriptionState.Active || s == SubscriptionState.Trialing || s == SubscriptionState.OnHold)
        {
            if (sameProduct && s != SubscriptionState.OnHold) return new SubscriptionResponse { Subscription = sub };
            if (sub.DelayedCancelAt is not null)
                await Maxio("CancelDelayedCancellation", () => _client.SubscriptionStatus.CancelDelayedCancellation(
                    new CancelDelayedCancellationRequest { SubscriptionId = id }, cancellationToken: ct));
            if (s == SubscriptionState.OnHold)
                await Maxio("ResumeSubscription", () => _client.SubscriptionStatus.ResumeSubscription(
                    new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
            if (sameProduct) return await Maxio("ReadSubscription", () => ReadAsync(id, ct));
            return await Maxio("MigrateSubscriptionProduct", () => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration
                        {
                            ProductHandle = targetHandle,
                            PreservePeriod = false,
                            IncludeTrial = false,
                        }
                    }
                }, cancellationToken: ct));
        }

        // cancelled / unpaid / trial ended: change the product, then reactivate
        if (!sameProduct)
            await Maxio("UpdateSubscription", () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = targetHandle } }
            }, cancellationToken: ct));
        return await Maxio("ReactivateSubscription", () => ReactivateAsync(id, ct));
    }

    /// <summary>
    /// Shared shape of every state change on one subscription: ownership, pre-check, one transient claim,
    /// the write, and settling an uncertain outcome by re-reading the subscription.
    /// </summary>
    private async Task<SubscriptionDto> ChangeAsync(string shopper, int id, string operation,
        Action<MSubscription> precheck, Func<MSubscription, Task<SubscriptionResponse>> write,
        Func<MSubscription, bool> intended, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(shopper, id, ct);
        precheck(sub);

        var claimKey = $"op:{id}";
        if (!await _claims.TryClaimTransientAsync(claimKey, ct))
            throw BillingException.Conflict("Another change to this subscription is in progress.");
        try
        {
            try
            {
                await Maxio(operation, () => write(sub));
            }
            catch (BillingException ex)
            {
                // A resent write may have found the work already done; a dropped connection may have
                // landed. Re-read before reporting anything.
                var current = await TryReadAsync(id, ct);
                if (current is not null && intended(current))
                    return Describe(current, null);
                if (MaxioCalls.IsUnknownOutcome(ex) || ex.StatusCode is 502 or 504)
                    throw new BillingException(502, $"The outcome of {operation} is unknown; the subscription is {current?.State?.ToString() ?? "unreadable"}. Check it before retrying.", ex);
                throw;
            }

            var after = await LoadOwnedAsync(shopper, id, ct);
            if (!intended(after))
                throw new BillingException(502, $"{operation} did not leave the subscription as expected (it is {after.State} on '{after.Product?.Handle}').");
            return Describe(after, null);
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey, CancellationToken.None);
        }
    }

    // ───────────────────────── 7. usage for a day ─────────────────────────

    public async Task<UsageDto> UsageAsync(string shopper, int id, DateTime day, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(shopper, id, ct);
        var components = await Maxio("ListSubscriptionComponents", () => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = sub.Id!.Value }, cancellationToken: ct));

        var result = new List<ComponentUsageDto>();
        var truncated = false;
        foreach (var cr in components)
        {
            var c = cr.Component;
            if (c?.ComponentId is null || c.Kind != ComponentKind.MeteredComponent) continue;
            var entries = new List<UsageEntryDto>();
            decimal total = 0;
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) { truncated = true; break; }
                var usages = await Maxio("ListUsages", () => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = sub.Id!.Value,
                    ComponentId = c.ComponentId.Value,
                    SinceDate = new DateTimeOffset(day, TimeSpan.Zero),
                    UntilDate = new DateTimeOffset(day.AddDays(1), TimeSpan.Zero),
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct));
                foreach (var ur in usages)
                {
                    var u = ur.Usage;
                    // the window's upper midnight is inclusive: keep only entries dated on the requested day
                    if (u.CreatedAt is not { } at || at.Date != day.Date) continue;
                    var q = QuantityText(u.Quantity);
                    if (decimal.TryParse(q, NumberStyles.Any, CultureInfo.InvariantCulture, out var n)) total += n;
                    entries.Add(new UsageEntryDto(u.Id, u.CreatedAt, q, u.Memo));
                }
                if (usages.Count < PerPage) break;
            }
            result.Add(new ComponentUsageDto(c.ComponentId.Value, c.ComponentHandle, c.Name, c.UnitName, total, entries));
        }
        return new UsageDto(sub.Id!.Value, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
    }

    private static string? QuantityText(Quantity1? q)
    {
        if (q is null) return null;
        if (q.TryGetString(out var s)) return s;
        if (q.TryGetInt(out var i)) return i.ToString(CultureInfo.InvariantCulture);
        return null;
    }

    // ───────────────────────── 8. new plans (staff) ─────────────────────────

    public async Task<PlanDto> CreatePlanAsync(string? name, decimal monthlyPrice, int brandId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw BillingException.BadRequest("name is required.");
        if (monthlyPrice <= 0 || decimal.Round(monthlyPrice, 2) != monthlyPrice)
            throw BillingException.BadRequest("monthlyPrice must be greater than zero with at most two decimals.");
        var brandName = await _catalog.BrandNameAsync(brandId, ct)
            ?? throw BillingException.BadRequest($"Brand {brandId} is not a brand of the catalog.");
        var slug = Slug(name);
        if (slug.Length == 0) throw BillingException.BadRequest("name must contain letters or digits.");
        var cents = (long)(monthlyPrice * 100m);

        var familyHandle = PlanCatalog.FamilyHandle(brandId);
        var productHandle = $"{familyHandle}-{slug}";
        var claimKey = $"plan:{brandId}:{slug}";
        if (!await _claims.TryClaimAsync(claimKey, null, ct))
            throw BillingException.Conflict($"A plan named '{name}' already exists for this brand.");

        try
        {
            await EnsureFamilyAsync(brandId, brandName, ct);
            Product? product;
            try
            {
                product = (await Maxio("CreateProduct", () => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = $"handle:{familyHandle}",
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Description = name.Trim(),
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            Handle = productHandle,
                            RequireCreditCard = false,
                        }
                    }
                }, cancellationToken: ct))).Product;
            }
            catch (BillingException ex) when (MaxioCalls.IsUnknownOutcome(ex))
            {
                // settle: is the product there under its deterministic handle?
                var all = await Maxio("ListProductsForProductFamily", () => _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest { ProductFamilyId = $"handle:{familyHandle}", PerPage = PerPage }, cancellationToken: ct));
                product = all.Select(p => p.Product).FirstOrDefault(p => p?.Handle == productHandle);
                if (product is null) throw;
            }
            if (product?.Id is null) throw new BillingException(502, "The billing system did not return the new plan.");
            await _claims.SetValueAsync(claimKey, product.Id.Value.ToString(CultureInfo.InvariantCulture), ct);
            return PlanCatalog.ToDto(product, brandId, brandName);
        }
        catch (BillingException ex)
        {
            if (!MaxioCalls.IsUnknownOutcome(ex)) await _claims.ReleaseAsync(claimKey, CancellationToken.None);
            throw;
        }
    }

    private async Task EnsureFamilyAsync(int brandId, string brandName, CancellationToken ct)
    {
        var handle = PlanCatalog.FamilyHandle(brandId);
        if (await FamilyExistsAsync(handle, ct)) return;

        var claimKey = $"family:{brandId}";
        if (!await _claims.TryClaimAsync(claimKey, null, ct))
        {
            for (var i = 0; i < 8; i++)
            {
                await Task.Delay(500, ct);
                if (await FamilyExistsAsync(handle, ct)) return;
            }
            throw BillingException.Conflict("The brand is being set up; try again in a moment.");
        }

        try
        {
            await Maxio("CreateProductFamily", () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName, Handle = handle } }
            }, cancellationToken: ct));
        }
        catch (BillingException ex)
        {
            if (MaxioCalls.IsUnknownOutcome(ex) && await FamilyExistsAsync(handle, ct)) return;
            await _claims.ReleaseAsync(claimKey, CancellationToken.None);
            throw;
        }
    }

    private async Task<bool> FamilyExistsAsync(string handle, CancellationToken ct)
    {
        var families = await Maxio("ListProductFamilies", () => _client.ProductFamilies.ListProductFamilies(
            new ListProductFamiliesRequest(), cancellationToken: ct));
        return families.Any(f => f.ProductFamily?.Handle == handle);
    }

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }

    // ───────────────────────── 9. price in another currency (staff) ─────────────────────────

    public async Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, string? currency, decimal price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3 || !currency.Trim().All(char.IsLetter))
            throw BillingException.BadRequest("currency must be a three-letter code.");
        if (price <= 0 || price != decimal.Truncate(price) || price > int.MaxValue)
            throw BillingException.BadRequest("price must be a positive whole number.");
        var code = currency.Trim().ToUpperInvariant();

        var product = (await Maxio("ReadProduct", () => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: ct))).Product;
        if (!PlanCatalog.TryParseBrandId(product.ProductFamily?.Handle, out var brandId) || !await _catalog.BrandExistsAsync(brandId, ct))
            throw BillingException.NotFound($"Plan {planId} is not a plan of this shop.");
        if (product.DefaultProductPricePointId is null)
            throw BillingException.Conflict("The plan has no default price point to attach a currency price to.");
        if (product.TrialPriceInCents is > 0 || product.InitialChargeInCents is > 0)
            throw BillingException.Conflict("A plan with a trial or setup fee cannot be priced in another currency here.");

        var site = (await Maxio("ReadSite", () => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        var siteCurrencies = new List<string>();
        if (site?.Currency is { Length: > 0 } primary) siteCurrencies.Add(primary);
        if (site?.NonPrimaryCurrencies is not null) siteCurrencies.AddRange(site.NonPrimaryCurrencies);
        if (!siteCurrencies.Contains(code, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(422, $"{code} is not a currency of the billing site (available: {string.Join(", ", siteCurrencies)}).");

        var pricePointId = product.DefaultProductPricePointId.Value;
        var claimKey = $"currency:{planId}:{code}";
        if (!await _claims.TryClaimAsync(claimKey, null, ct))
            throw BillingException.Conflict($"The plan already has a {code} price.");

        try
        {
            try
            {
                await Maxio("CreateProductCurrencyPrices", () => CreateCurrencyPriceAsync(
                    new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = new List<CreateProductCurrencyPrice>
                            {
                                new() { Currency = code, Price = (int)price, Role = CurrencyPriceRole.Baseline }
                            }
                        }
                    }, ct));
            }
            catch (BillingException ex) when (MaxioCalls.IsUnknownOutcome(ex))
            {
                if (!await CurrencyPriceExistsAsync(planId, pricePointId, code, ct)) throw;
            }

            // read back: the write must be visible
            if (!await CurrencyPriceExistsAsync(planId, pricePointId, code, ct))
                throw new BillingException(502, "The currency price was sent but could not be read back from the billing system.");
            await _claims.SetValueAsync(claimKey, ((int)price).ToString(CultureInfo.InvariantCulture), ct);
            return new CurrencyPriceDto(planId, code, (int)price);
        }
        catch (BillingException ex)
        {
            if (!MaxioCalls.IsUnknownOutcome(ex) && ex.StatusCode != 502) await _claims.ReleaseAsync(claimKey, CancellationToken.None);
            throw;
        }
    }

    /// <summary>Calls the SDK and carries Maxio's own reason for a refusal (typed error body) to the caller.</summary>
    private async Task<CurrencyPricesResponse> CreateCurrencyPriceAsync(CreateProductCurrencyPricesOperationRequest request, CancellationToken ct)
    {
        try
        {
            return await _client.ProductPricePoints.CreateProductCurrencyPrices(request, cancellationToken: ct);
        }
        catch (MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.CreateProductCurrencyPricesError> ex)
        {
            var reason = ex.Error.TryGetErrorArrayMapResponse1(out var body) && body.Errors is { Count: > 0 }
                ? string.Join("; ", body.Errors.Select(e => $"{e.Key}: {e.Value}"))
                : $"HTTP {(int)ex.StatusCode}";
            throw new BillingException((int)ex.StatusCode is >= 400 and < 500 && (int)ex.StatusCode != 429 && (int)ex.StatusCode is not (401 or 403) ? 422 : 502,
                $"The billing system refused the currency price: {reason}", ex);
        }
    }

    private async Task<bool> CurrencyPriceExistsAsync(int planId, int pricePointId, string code, CancellationToken ct)
    {
        for (var page = 1; page <= 5; page++)
        {
            var r = await Maxio("ListProductPricePoints", () => _client.ProductPricePoints.ListProductPricePoints(
                new ListProductPricePointsRequest { ProductId = planId, CurrencyPrices = true, Page = page, PerPage = 10 }, cancellationToken: ct));
            foreach (var pp in r.PricePoints)
                if (pp.Id == pricePointId && pp.CurrencyPrices?.Any(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase)) == true)
                    return true;
            if (r.PricePoints.Count < 10) break;
        }
        return false;
    }

    // ───────────────────────── 10. next billing date (staff) ─────────────────────────

    public async Task<NextBillingDateDto> SetNextBillingDateAsync(int id, DateTime date, CancellationToken ct)
    {
        var sub = await ReadSubscriptionAsync(id, ct);
        if (sub.NextAssessmentAt is not { } current)
            throw BillingException.Conflict($"The subscription is {sub.State} and has no next billing date to change.");
        if (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Expired)
            throw BillingException.Conflict($"The subscription is {sub.State}; it is not billed.");

        // dates are in the site's zone: keep the time of day and offset Maxio reports
        var today = DateTimeOffset.UtcNow.ToOffset(current.Offset).Date;
        if (date.Date <= today)
            throw BillingException.BadRequest("The next billing date must be after today.");
        var target = new DateTimeOffset(date.Date + current.TimeOfDay, current.Offset);

        var claimKey = $"op:{id}";
        if (!await _claims.TryClaimTransientAsync(claimKey, ct))
            throw BillingException.Conflict("Another change to this subscription is in progress.");
        try
        {
            try
            {
                await Maxio("UpdateSubscription", () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
                }, cancellationToken: ct));
            }
            catch (BillingException ex)
            {
                var again = await TryReadAsync(id, ct);
                if (again is not null && Matches(again, date)) return new NextBillingDateDto(id, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                throw;
            }
            var after = await ReadSubscriptionAsync(id, ct);
            if (!Matches(after, date))
                throw new BillingException(502, "The billing system did not move the billing date as requested.");
            return new NextBillingDateDto(id, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey, CancellationToken.None);
        }
    }

    private static bool Matches(MSubscription s, DateTime date) =>
        s.CurrentPeriodEndsAt?.Date == date.Date || s.NextAssessmentAt?.Date == date.Date;

    // ───────────────────────── shared reads ─────────────────────────

    private async Task<MSubscription> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        try
        {
            return (await Maxio("ReadSubscription", () => ReadAsync(id, ct))).Subscription
                ?? throw new BillingException(502, "The billing system returned no subscription.");
        }
        catch (BillingException ex) when (MaxioCalls.IsNotFound(ex))
        {
            throw BillingException.NotFound($"Subscription {id} was not found.");
        }
    }

    private Task<SubscriptionResponse> ReadAsync(int id, CancellationToken ct) =>
        _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);

    private async Task<MSubscription?> TryReadAsync(int id, CancellationToken ct)
    {
        try { return (await ReadAsync(id, ct)).Subscription; }
        catch (Exception ex) when (ex is MaxioAdvancedBilling.Core.Exceptions.SdkException) { return null; }
    }

    /// <summary>A subscription that exists but is not the caller's answers exactly like one that does not exist.</summary>
    private async Task<MSubscription> LoadOwnedAsync(string shopper, int id, CancellationToken ct)
    {
        var sub = await ReadSubscriptionAsync(id, ct);
        if (!string.Equals(sub.Customer?.Reference, shopper, StringComparison.Ordinal))
            throw BillingException.NotFound($"Subscription {id} was not found.");
        return sub;
    }

    private static SubscriptionDto Describe(MSubscription s, bool? paid) =>
        new(s.Id ?? 0, s.State?.ToString(), paid,
            new SubscriptionPlanDto(s.Product?.Id, s.Product?.Handle, s.Product?.Name),
            s.CurrentPeriodEndsAt, s.CanceledAt);
}
