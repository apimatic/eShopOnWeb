using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Payments;
using Microsoft.Extensions.Options;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class MyOrdersEndpoint : IEndpoint<IResult, ListOrdersRequest>
{
    private readonly PaymentService _payments;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly PayPalOptions _payPalOptions;

    public MyOrdersEndpoint(
        PaymentService payments,
        IHttpContextAccessor httpContextAccessor,
        IOptions<PayPalOptions> payPalOptions)
    {
        _payments = payments;
        _httpContextAccessor = httpContextAccessor;
        _payPalOptions = payPalOptions.Value;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async () =>
            {
                return await HandleAsync(new ListOrdersRequest());
            })
            .Produces<ListOrdersResponse>()
            .WithTags("Orders");
    }

    public async Task<IResult> HandleAsync(ListOrdersRequest request)
    {
        var buyerId = EndpointIdentity.RequireBuyerId(_httpContextAccessor);
        var orders = await _payments.GetOrdersAsync(
            buyerId,
            _httpContextAccessor.HttpContext?.RequestAborted ?? default);

        return Results.Ok(new ListOrdersResponse
        {
            Orders = orders
                .Select(o => PaymentApiMapping.ToOrderResponse(o, _payPalOptions.Currency))
                .ToList()
        });
    }
}
