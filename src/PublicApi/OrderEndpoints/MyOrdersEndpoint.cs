using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

/// <summary>The caller's own orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint<IResult, ListMyOrdersRequest, OrderPaymentService>
{
    private readonly IPaymentGateway _gateway;

    public MyOrdersEndpoint(IPaymentGateway gateway)
    {
        _gateway = gateway;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, OrderPaymentService orders, HttpContext context) =>
            {
                return await HandleAsync(new ListMyOrdersRequest(user.GetBuyerId(), context.RequestAborted), orders);
            })
            .Produces<MyOrdersResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(ListMyOrdersRequest request, OrderPaymentService orders)
    {
        var list = await orders.ListOrdersAsync(request.BuyerId, request.CancellationToken);
        return Results.Ok(new MyOrdersResponse(request.CorrelationId())
        {
            Orders = list.OrderByDescending(o => o.Id).Select(o => OrderDto.From(o, _gateway.Currency)).ToList(),
        });
    }
}

public class MyOrdersResponse : BaseResponse
{
    public MyOrdersResponse(Guid correlationId) : base(correlationId)
    {
    }

    public MyOrdersResponse()
    {
    }

    public List<OrderDto> Orders { get; set; } = new();
}
