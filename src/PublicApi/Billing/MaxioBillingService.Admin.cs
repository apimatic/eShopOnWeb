using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public partial class MaxioBillingService
{
    private const int UsagePageSize = 200;
    private const int UsagePageCap = 50;

    // ------------------------------------------------------------ feature 7: usage for a day

    public async Task<UsageDto> GetUsageAsync(int id, string username, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must look like YYYY-MM-DD.");
        await OwnedAsync(id, username, ct);

        var components = await CallRaw(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));

        var result = new UsageDto { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        // since/until are midnight boundaries of unknown inclusivity: ask one day wider each side, keep the exact day below.
        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        foreach (var component in components.Select(c => c.Component).Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent))
        {
            var dto = new UsageComponentDto
            {
                ComponentId = component!.ComponentId!.Value,
                Handle = component.ComponentHandle,
                Name = component.Name,
                Unit = component.UnitName,
            };
            var page = 1;
            while (true)
            {
                var usages = await CallRaw(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(dto.ComponentId),
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = UsagePageSize,
                }, cancellationToken: ct));
                foreach (var u in usages.Select(x => x.Usage).Where(x => x?.CreatedAt != null))
                {
                    if (DateOnly.FromDateTime(u!.CreatedAt!.Value.DateTime) != day) continue;
                    var qty = 0m;
                    if (u.Quantity != null)
                    {
                        if (u.Quantity.TryGetString(out var s)) decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out qty);
                        else if (u.Quantity.TryGetInt(out var n)) qty = n;
                    }
                    dto.Entries.Add(new UsageEntryDto { Id = u.Id, RecordedAt = u.CreatedAt, Quantity = qty, Memo = u.Memo });
                    dto.TotalQuantity += qty;
                }
                if (usages.Count < UsagePageSize) break;
                if (++page > UsagePageCap) { result.Truncated = true; break; }
            }
            result.Components.Add(dto);
        }
        return result;
    }

    // ------------------------------------------------------------ feature 9: price in another currency

    public async Task<(CurrencyPriceDto Price, bool Created)> SetCurrencyPriceAsync(int planId, string? currency, decimal price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3 || !currency.Trim().All(char.IsLetter))
            throw new BillingException(400, "currency must be a three-letter ISO code.");
        if (price < 0) throw new BillingException(400, "price cannot be negative.");
        if (decimal.Round(price, 2) != price) throw new BillingException(400, "price can have at most two decimals.");
        currency = currency.Trim().ToUpperInvariant();

        var offered = await OfferedAsync(ct);
        var plan = offered.Plans.FirstOrDefault(p => p.Product.Id == planId);
        if (plan == null)
        {
            if (!offered.Complete) throw new BillingException(502, "The list of plans could not be read completely; try again.");
            throw new MaxioNotFoundException($"Plan {planId} is not a plan this shop offers.");
        }
        var pricePointId = plan.Product.DefaultProductPricePointId
            ?? throw new BillingException(502, "Maxio returned no default price point for the plan.");

        var site = (await CallRaw(() => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{currency} is the shop's main currency; the plan's monthly price is already in it.");
        if (site.NonPrimaryCurrencies?.Contains(currency, StringComparer.OrdinalIgnoreCase) != true)
            throw new BillingException(422, $"{currency} is not a currency this shop is set up to charge in.");

        async Task<ProductPricePoint> ReadPoint(CancellationToken c) => (await CallRaw(() => _client.ProductPricePoints.ReadProductPricePoint(
            new ReadProductPricePointRequest
            {
                ProductId = ProductIdModel.Int(planId),
                PricePointId = PricePointIdModel.Int(pricePointId),
                CurrencyPrices = true,
            }, cancellationToken: c))).PricePoint;

        var point = await ReadPoint(ct);
        if (point.Type == PricePointType.Custom)
            throw new BillingException(409, "The plan's price point is custom and cannot be priced in another currency.");
        if ((point.TrialPriceInCents ?? 0) > 0 || (point.InitialChargeInCents ?? 0) > 0)
            throw new BillingException(409, "The plan has a trial or setup price, which this API does not price in other currencies.");

        CurrencyPrice? Existing(ProductPricePoint p) => p.CurrencyPrices?.FirstOrDefault(c =>
            string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);

        var existing = Existing(point);
        var key = $"cur:{planId}:{currency}:{price.ToString(CultureInfo.InvariantCulture)}:{existing?.Price?.ToString(CultureInfo.InvariantCulture)}";

        var (dto, created) = await ClaimedAsync(key,
            async c =>
            {
                CurrencyPrice? current = existing;
                if (current == null)
                {
                    try
                    {
                        // The create takes whole units; the exact amount is set by the update below.
                        await CallTyped<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                            () => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                            {
                                ProductPricePointId = pricePointId,
                                Body = new CreateProductCurrencyPricesRequest
                                {
                                    CurrencyPrices = new List<CreateProductCurrencyPrice>
                                    {
                                        new() { Currency = currency, Price = (int)decimal.Round(price, 0, MidpointRounding.AwayFromZero), Role = CurrencyPriceRole.Baseline },
                                    },
                                },
                            }, cancellationToken: c),
                            e => null);
                    }
                    catch (BillingException ex) when (ex.Status == 422 && !ex.OutcomeUnknown)
                    {
                        // Refused because it exists already (someone created it meanwhile): carry on with theirs.
                        if (Existing(await ReadPoint(c)) == null) throw;
                    }
                    current = Existing(await ReadPoint(c)) ?? throw new BillingException(502, "Maxio did not keep the currency price.");
                }
                if (current.Price is not { } have || (decimal)have != price)
                {
                    await CallTyped<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                        () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = new List<UpdateCurrencyPrice> { new() { Id = current.Id ?? 0, Price = (double)price } },
                            },
                        }, cancellationToken: c),
                        e => null);
                }
                _log.LogInformation("Plan {PlanId} priced in {Currency}", planId, currency);
                return pricePointId;
            },
            async (_, c) =>
            {
                var stored = Existing(await ReadPoint(c)) ?? throw new BillingException(502, "Maxio did not keep the currency price.");
                if ((decimal)(stored.Price ?? -1) != price)
                    throw new BillingException(502, "Maxio stored a different price than the one requested.");
                return new CurrencyPriceDto(planId, currency, price, stored.FormattedPrice);
            },
            async c => Existing(await ReadPoint(c)) is { } e && (decimal)(e.Price ?? -1) == price ? pricePointId : null,
            ct);
        return (dto, created);
    }

    // ------------------------------------------------------------ feature 10: next billing date

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? input, CancellationToken ct)
    {
        var sub = await AppSubscriptionAsync(id, ct);

        DateTimeOffset when;
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        if (DateOnly.TryParseExact(input, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            when = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset); // noon at the subscription's own offset
        else if (!DateTimeOffset.TryParse(input, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out when) || !(input?.Contains('T') ?? false))
            throw new BillingException(400, "nextBillingDate is required and must be YYYY-MM-DD or a timestamp with an offset.");
        if (when <= DateTimeOffset.UtcNow) throw new BillingException(400, "nextBillingDate must be in the future.");

        var state = StateOf(sub);
        Func<CancellationToken, Task>? prepare = state switch
        {
            "active" or "trialing" or "past_due" => null,
            "on_hold" => c => ResumeWrite(id, c),
            "canceled" or "unpaid" or "trial_ended" => c => ReactivateWrite(id, c),
            _ => throw Conflict("The billing date cannot be set in this state", sub),
        };

        bool Matches(Subscription s) =>
            (s.NextAssessmentAt != null && s.NextAssessmentAt.Value.UtcDateTime.Date == when.UtcDateTime.Date) ||
            (s.CurrentPeriodEndsAt != null && s.CurrentPeriodEndsAt.Value.UtcDateTime.Date == when.UtcDateTime.Date);

        async Task<long?> Reconcile(CancellationToken c) => Matches(await ReadSubscriptionAsync(id, c)) ? id : null;

        var (dto, _) = await ClaimedAsync($"sub:{id}:nbd:{when.UtcTicks}:{Ticks(sub)}",
            async c =>
            {
                if (prepare != null) await prepare(c);
                await CallTyped<SubscriptionResponse, UpdateSubscriptionError>(
                    () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = when } },
                    }, cancellationToken: c),
                    e => e.TryGetErrorListResponse1(out var l) ? Joined(l.Errors) : null);
                _log.LogInformation("Subscription {Id}: next billing date set to {When}", id, when);
                return (long)id;
            },
            async (sid, c) =>
            {
                var after = await ReadSubscriptionAsync((int)sid, c);
                if (!Matches(after)) throw new BillingException(502, "Maxio did not keep the new billing date.");
                return await ToDtoAsync(after, c);
            },
            Reconcile, ct);
        return dto;
    }
}
