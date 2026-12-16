using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;
using Microsoft.eShopWeb.PublicApi.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodsEndpoints;

public class DeletePaymentMethodEndpoint : IEndpoint<IResult, PaymentMethodIdRequest, PaymentService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public DeletePaymentMethodEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId:int}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int paymentMethodId, PaymentService paymentService) =>
            {
                return await HandleAsync(new PaymentMethodIdRequest(paymentMethodId), paymentService);
            })
            .Produces(StatusCodes.Status204NoContent)
            .WithTags("PaymentMethods");
    }

    public async Task<IResult> HandleAsync(PaymentMethodIdRequest request, PaymentService paymentService)
    {
        var username = EndpointIdentity.GetUsername(_httpContextAccessor);
        if (string.IsNullOrWhiteSpace(username))
        {
            return Results.Unauthorized();
        }

        var cancellationToken = _httpContextAccessor.HttpContext?.RequestAborted ?? default;
        await paymentService.DeletePaymentMethodAsync(username, request.PaymentMethodId, cancellationToken);
        return Results.NoContent();
    }
}

