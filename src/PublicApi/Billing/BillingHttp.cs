using System;
using System.Linq;
using System.Threading;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingHttp
{
    public static string CurrentUser(IHttpContextAccessor httpContextAccessor)
    {
        var name = httpContextAccessor.HttpContext?.User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new BillingException(401, "A signed-in shopper is required.");
        }

        return name;
    }

    public static string IdempotencyKey(IHttpContextAccessor httpContextAccessor)
    {
        var value = httpContextAccessor.HttpContext?.Request.Headers["Idempotency-Key"].FirstOrDefault();
        return string.IsNullOrWhiteSpace(value) ? Guid.NewGuid().ToString("N") : value.Trim();
    }

    public static CancellationToken RequestAborted(IHttpContextAccessor httpContextAccessor) =>
        httpContextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None;

    public static IResult Problem(BillingException exception) =>
        Results.Json(new BillingProblem { Reason = exception.Message }, statusCode: exception.StatusCode);
}
