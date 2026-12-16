using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public class ListPaymentMethodsEndpoint : IEndpoint<IResult, ListPaymentMethodsResponse, IOrderPaymentService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public ListPaymentMethodsEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (IOrderPaymentService orderPaymentService) =>
            {
                return await HandleAsync(new ListPaymentMethodsResponse(), orderPaymentService);
            })
            .Produces<ListPaymentMethodsResponse>()
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(ListPaymentMethodsResponse response, IOrderPaymentService orderPaymentService)
    {
        var buyerId = UserIdentity.GetUserName(_httpContextAccessor.HttpContext);
        var paymentMethods = await orderPaymentService.GetPaymentMethodsAsync(buyerId, default);
        response.PaymentMethods = paymentMethods.Select(pm => new PaymentMethodDto
        {
            PaymentMethodId = pm.Id,
            Brand = pm.Brand,
            Last4 = pm.Last4,
            Expiry = pm.Expiry,
            CardholderName = pm.CardholderName,
            Alias = pm.Alias,
            CreatedAt = pm.CreatedAt
        }).ToList();

        return Results.Ok(response);
    }
}
