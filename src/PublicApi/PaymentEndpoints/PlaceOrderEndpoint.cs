using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;
using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class PlaceOrderRequest
{
    public List<PlaceOrderLine>? Items { get; set; }
    public ShipToDto? ShipTo { get; set; }
}
public class PlaceOrderLine { public int CatalogItemId { get; set; } public int Quantity { get; set; } }
public class ShipToDto { public string? Street { get; set; } public string? City { get; set; } public string? State { get; set; } public string? Country { get; set; } public string? ZipCode { get; set; } }

/// <summary>Places an order (awaiting payment) from catalog items, priced from the catalog.</summary>
public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (PlaceOrderRequest request, ClaimsPrincipal user, HttpContext http, OrderPlacementService orders, OrderPaymentService payments) =>
                PaymentApi.RunAsync(http, true, async ct =>
                {
                    var order = await orders.PlaceAsync(PaymentApi.BuyerId(user),
                        request.Items?.Select(i => new OrderLineInput(i.CatalogItemId, i.Quantity)).ToList(),
                        request.ShipTo == null ? null : new ShipToInput(request.ShipTo.Street, request.ShipTo.City, request.ShipTo.State, request.ShipTo.Country, request.ShipTo.ZipCode), ct);
                    return Results.Json(PaymentApi.ToDto(order, null), statusCode: 201);
                }))
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>The caller's orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (ClaimsPrincipal user, HttpContext http, OrderPaymentService payments) =>
                PaymentApi.RunAsync(http, false, async ct =>
                {
                    var list = await payments.MyOrdersAsync(PaymentApi.BuyerId(user), ct);
                    return Results.Ok(new { orders = list.Select(x => PaymentApi.ToDto(x.Order, x.Payment)) });
                }))
            .WithTags("PaymentEndpoints");
    }
}
