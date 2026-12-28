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

public class DeletePaymentMethodRequest : BaseRequest
{
    public string Shopper { get; init; } = string.Empty;
    public string PaymentMethodId { get; init; } = string.Empty;
}

/// <summary>Removes one of the caller's saved cards.</summary>
public class DeletePaymentMethodEndpoint : IEndpoint<IResult, DeletePaymentMethodRequest, ISavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string paymentMethodId, ClaimsPrincipal user, ISavedCardService service) =>
            {
                return await HandleAsync(new DeletePaymentMethodRequest { Shopper = PaymentResults.Shopper(user), PaymentMethodId = paymentMethodId }, service);
            })
            .Produces(204)
            .WithTags("PaymentEndpoints");
    }

    public Task<IResult> HandleAsync(DeletePaymentMethodRequest request, ISavedCardService service) =>
        PaymentResults.RunAsync(async () =>
        {
            await service.DeleteAsync(request.Shopper, request.PaymentMethodId);
            return Results.NoContent();
        });
}
