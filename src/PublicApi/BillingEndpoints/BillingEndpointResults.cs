using System;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>Turns a billing failure into the status and reason the caller sees.</summary>
public static class BillingEndpointResults
{
    public static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (BillingException ex)
        {
            return Results.Text(new ErrorDetails { StatusCode = ex.Status, Message = ex.Message }.ToString(), "application/json", statusCode: ex.Status);
        }
    }
}
