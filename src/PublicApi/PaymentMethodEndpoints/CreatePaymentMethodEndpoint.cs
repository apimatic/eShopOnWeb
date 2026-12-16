using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Services;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public class CreatePaymentMethodEndpoint : IEndpoint<IResult, CreatePaymentMethodEndpoint.CreatePaymentMethodRequest, PayPalPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePaymentMethodRequest request, PayPalPaymentService service) =>
            {
                return await HandleAsync(request, service);
            })
            .Produces<PaymentMethodResponse>()
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(CreatePaymentMethodRequest request, PayPalPaymentService service)
    {
        var paymentMethod = await service.SaveCardAsync(request, System.Threading.CancellationToken.None);
        var response = PaymentMethodResponseMapper.Map(paymentMethod);
        return Results.Created($"api/payment-methods/{response.PaymentMethodId}", response);
    }

    public class CreatePaymentMethodRequest : CreateSavedCardCommand
    {
    }
}
