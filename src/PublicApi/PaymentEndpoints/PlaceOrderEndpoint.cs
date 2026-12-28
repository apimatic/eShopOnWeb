using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class PlaceOrderRequest : BaseRequest
{
    public List<OrderLineInput>? Items { get; set; }
    public ShipToInput? ShipToAddress { get; set; }
    internal string Owner { get; set; } = string.Empty;
}

/// <summary>Places an order for the caller from catalog item ids and quantities; it starts awaiting payment.</summary>
public class PlaceOrderEndpoint : IEndpoint<IResult, PlaceOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlaceOrderRequest request, ClaimsPrincipal user, PaymentService service) =>
            {
                request.Owner = CallerIdentity.Owner(user);
                return await HandleAsync(request, service);
            })
            .Produces<OrderView>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PlaceOrderRequest request, PaymentService service)
    {
        var order = await service.PlaceOrderAsync(request.Owner, request.Items, request.ShipToAddress);
        return Results.Created($"api/my-orders#{order.OrderId}", order);
    }
}
