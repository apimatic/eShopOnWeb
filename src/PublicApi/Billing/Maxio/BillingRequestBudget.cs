using System.Threading;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing.Maxio;

/// <summary>
/// The one home of the total Maxio budget for an inbound request: every billing endpoint passes this token
/// to the subscription service, so all SDK calls made while serving the request share one deadline, and a
/// disconnected client stops the outbound work too.
/// </summary>
public static class BillingRequestBudget
{
    public static CancellationTokenSource Start(HttpContext httpContext)
    {
        var options = httpContext.RequestServices.GetRequiredService<IOptions<MaxioOptions>>().Value;
        var budget = CancellationTokenSource.CreateLinkedTokenSource(httpContext.RequestAborted);
        budget.CancelAfter(options.RequestBudget);
        return budget;
    }
}
