using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class ListPaymentMethodsEndpoint : IEndpoint<IResult, ListPaymentMethodsRequest, PaymentMethodService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, PaymentMethodService service) =>
            {
                return await HandleAsync(new ListPaymentMethodsRequest { BuyerId = user.GetCallerId() }, service);
            })
            .Produces<ListPaymentMethodsResponse>()
            .WithTags("PaymentMethods");
    }

    public async Task<IResult> HandleAsync(ListPaymentMethodsRequest request, PaymentMethodService service)
    {
        var methods = await service.GetPaymentMethodsAsync(request.BuyerId!);
        var dtos = methods.Select(PaymentDtoMapper.ToDto).ToList();
        var response = new ListPaymentMethodsResponse
        {
            PaymentMethods = dtos,
            Count = dtos.Count
        };
        return Results.Ok(response);
    }
}
