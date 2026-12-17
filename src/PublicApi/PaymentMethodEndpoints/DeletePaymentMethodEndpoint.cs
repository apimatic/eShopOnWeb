using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public class DeletePaymentMethodEndpoint : IEndpoint<IResult, PaymentEndpoints.DeletePaymentMethodRequest>
{
    private readonly PaymentService _payments;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public DeletePaymentMethodEndpoint(PaymentService payments, IHttpContextAccessor httpContextAccessor)
    {
        _payments = payments;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId:int}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int paymentMethodId) =>
            {
                return await HandleAsync(new PaymentEndpoints.DeletePaymentMethodRequest { PaymentMethodId = paymentMethodId });
            })
            .WithTags("PaymentMethods");
    }

    public async Task<IResult> HandleAsync(PaymentEndpoints.DeletePaymentMethodRequest request)
    {
        var buyerId = PaymentEndpoints.EndpointIdentity.RequireBuyerId(_httpContextAccessor);
        await _payments.DeletePaymentMethodAsync(
            buyerId,
            request.PaymentMethodId,
            _httpContextAccessor.HttpContext?.RequestAborted ?? default);

        return Results.Ok(new { paymentMethodId = request.PaymentMethodId, deleted = true });
    }
}
