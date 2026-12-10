using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class MyOrdersRequest : BaseRequest
{
    public MyOrdersRequest(string buyerId, CancellationToken cancellationToken)
    {
        BuyerId = buyerId;
        CancellationToken = cancellationToken;
    }

    public string BuyerId { get; }
    public CancellationToken CancellationToken { get; }
}

public class MyOrdersResponse : BaseResponse
{
    public MyOrdersResponse(System.Guid correlationId) : base(correlationId) { }
    public List<OrderDto> Orders { get; set; } = new();
}

/// <summary>The caller's orders with their payment state, newest first.</summary>
public class MyOrdersEndpoint : IEndpoint<IResult, MyOrdersRequest, OrderPaymentService>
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
            (ClaimsPrincipal user, OrderPaymentService service, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(new MyOrdersRequest(user.BuyerId(), cancellationToken), service);
            })
            .Produces<MyOrdersResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(MyOrdersRequest request, OrderPaymentService service)
    {
        var orders = await service.ListBuyerOrdersAsync(request.BuyerId, request.CancellationToken);
        return Results.Ok(new MyOrdersResponse(request.CorrelationId())
        {
            Orders = orders.Select(o => o.ToDto(_gateway.Currency)).ToList(),
        });
    }
}
