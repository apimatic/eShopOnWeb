using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Web.Controllers;

public record SubscriptionsViewModel(SubscriptionPlans Catalog, MySubscriptions Account);

[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class SubscriptionsController(IHttpClientFactory clients, ITokenClaimsService tokens) : Controller
{
    private async Task<HttpClient> ApiAsync()
    {
        var client = clients.CreateClient("SubscriptionApi");
        if (client.BaseAddress?.Scheme != Uri.UriSchemeHttps) throw new HttpRequestException();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            await tokens.GetTokenAsync(User.Identity!.Name!));
        return client;
    }

    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        try
        {
            using var api = await ApiAsync();
            var catalog = api.GetFromJsonAsync<SubscriptionPlans>("subscription-plans", ct);
            var account = api.GetFromJsonAsync<MySubscriptions>("my-subscriptions", ct);
            await Task.WhenAll(catalog, account);
            return View(new SubscriptionsViewModel((await catalog)!, (await account)!));
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            Response.StatusCode = 503;
            return View();
        }
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Subscribe(string productHandle, CancellationToken ct)
    {
        try
        {
            using var api = await ApiAsync();
            using var response = await api.PostAsJsonAsync("subscriptions", new { productHandle }, ct);
            TempData["Enrollment"] = response.StatusCode switch
            {
                HttpStatusCode.Created or HttpStatusCode.OK => "Your subscription details are below.",
                HttpStatusCode.Accepted => "Your request is still being confirmed. Refresh this page to check.",
                HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity => "This plan could not be added. Check the available plans.",
                _ => "We couldn't confirm the request. Check your subscriptions before trying again."
            };
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            TempData["Enrollment"] = "We couldn't confirm the request. Check your subscriptions before trying again.";
        }
        return RedirectToAction(nameof(Index));
    }
}
