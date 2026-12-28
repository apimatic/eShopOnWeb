using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public record PlaceOrderLine(int CatalogItemId, int Quantity);
public record PlaceOrderRequest(List<PlaceOrderLine>? Items, ShipToInput? ShipTo);

/// <summary>Places an order from catalog items; it starts awaiting payment.</summary>
public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlaceOrderRequest request, ClaimsPrincipal user, IPaymentService payments, CancellationToken ct) =>
            {
                var lines = (request.Items ?? new()).ConvertAll(l => new OrderLineInput(l.CatalogItemId, l.Quantity));
                var order = await payments.PlaceOrderAsync(user.BuyerId(), lines, request.ShipTo, ct);
                return Results.Created($"api/my-orders", Shape.Order(order));
            })
            .WithTags("PaymentEndpoints");
    }
}
