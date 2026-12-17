using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.Extensions.Options;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class MyOrdersEndpoint : IEndpoint<IResult, IPaymentService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly IOptions<PayPalSettings> _payPalSettings;

    public MyOrdersEndpoint(IHttpContextAccessor httpContextAccessor, IOptions<PayPalSettings> payPalSettings)
    {
        _httpContextAccessor = httpContextAccessor;
        _payPalSettings = payPalSettings;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (IPaymentService paymentService) => await HandleAsync(paymentService))
            .Produces<MyOrdersResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(IPaymentService paymentService)
    {
        var buyerId = PaymentEndpointMapping.GetCallerIdentity(_httpContextAccessor.HttpContext!);
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "IDENTITY_REQUIRED", "A signed-in shopper identity is required.");
        }

        var orders = await paymentService.GetOrdersAsync(buyerId);
        var response = new MyOrdersResponse
        {
            Orders = orders.Select(o => PaymentEndpointMapping.ToDto(o, _payPalSettings.Value.Currency)).ToList()
        };
        return Results.Ok(response);
    }
}
