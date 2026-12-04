using System;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Staff: adds a plan with its name, monthly price and catalog brand
/// </summary>
public class AdminCreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BillingEndpointHelpers.Admins, AuthenticationSchemes = BillingEndpointHelpers.Jwt)] async (JsonElement body, AdminPlanService svc, CancellationToken ct) =>
            {
                var name = BillingEndpointHelpers.Text(body, "name") ?? throw BillingException.BadRequest("'name' is required.");
                var price = ParsePrice(BillingEndpointHelpers.Text(body, "price", "monthlyPrice", "monthly_price"), "price");

                int? brandId = null;
                string? brandName = null;
                var brandText = BillingEndpointHelpers.Text(body, "brand");
                if (brandText is not null)
                {
                    if (int.TryParse(brandText, NumberStyles.None, CultureInfo.InvariantCulture, out var id)) brandId = id;
                    else brandName = brandText;
                }
                var idText = BillingEndpointHelpers.Text(body, "brandId");
                if (idText is not null)
                {
                    if (!int.TryParse(idText, NumberStyles.None, CultureInfo.InvariantCulture, out var id2))
                        throw BillingException.BadRequest("'brandId' must be a number.");
                    if (brandId is not null && brandId != id2) throw BillingException.BadRequest("'brand' and 'brandId' disagree.");
                    brandId = id2;
                }
                if (brandId is null && brandName is null) throw BillingException.BadRequest("'brand' is required.");

                var plan = await svc.CreatePlanAsync(name, price, brandId, brandName, ct);
                return Results.Created($"api/plans", plan);
            })
            .WithTags("BillingEndpoints");
    }

    internal static decimal ParsePrice(string? text, string field)
    {
        if (text is null) throw BillingException.BadRequest($"'{field}' is required.");
        if (!decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var price) || price <= 0)
            throw BillingException.BadRequest($"'{field}' must be a number greater than zero.");
        return price;
    }
}

/// <summary>
/// Staff: prices a plan in another currency
/// </summary>
public class AdminCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BillingEndpointHelpers.Admins, AuthenticationSchemes = BillingEndpointHelpers.Jwt)] async (string planId, JsonElement body, AdminPlanService svc, CancellationToken ct) =>
            {
                if (!int.TryParse(planId, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                    throw BillingException.NotFound($"Plan '{planId}' is not offered.");
                var currency = BillingEndpointHelpers.Text(body, "currency") ?? throw BillingException.BadRequest("'currency' is required.");
                if (currency.Length != 3) throw BillingException.BadRequest("'currency' must be a 3-letter ISO 4217 code.");
                var price = AdminCreatePlanEndpoint.ParsePrice(BillingEndpointHelpers.Text(body, "price"), "price");
                return Results.Ok(await svc.SetCurrencyPriceAsync(id, currency, price, ct));
            })
            .WithTags("BillingEndpoints");
    }
}

/// <summary>
/// Staff: sets the date a subscriber is next billed
/// </summary>
public class AdminNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BillingEndpointHelpers.Admins, AuthenticationSchemes = BillingEndpointHelpers.Jwt)] async (string subscriptionId, JsonElement body, SubscriptionService svc, CancellationToken ct) =>
            {
                var id = SubscriptionId.Parse(subscriptionId);
                var text = BillingEndpointHelpers.Text(body, "date", "nextBillingDate") ?? throw BillingException.BadRequest("'date' is required (YYYY-MM-DD).");
                DateOnly? day = null;
                DateTimeOffset? instant = null;
                if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) day = d;
                else if (text.Length > 10 && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var i)) instant = i;
                else throw BillingException.BadRequest("'date' must be YYYY-MM-DD.");
                return Results.Ok(await svc.SetNextBillingDateAsync(id, day, instant, ct));
            })
            .WithTags("BillingEndpoints");
    }
}
