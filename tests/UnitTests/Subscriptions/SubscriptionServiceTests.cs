using System.Net;
using System.Text;
using MaxioAdvancedBilling;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Subscriptions;

/// <summary>Stand-in for Maxio: counts requests and answers from a tiny in-memory state.</summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    public List<(HttpMethod Method, string Path)> Requests { get; } = new();
    public List<string> Hosts { get; } = new();
    public Func<HttpRequestMessage, HttpResponseMessage?>? Override { get; set; }

    public bool CustomerExists;
    public List<(int Id, string Handle, string State)> Subs { get; } = new();
    private int _next = 100;

    public int Count(HttpMethod m, string pathContains) =>
        Requests.Count(r => r.Method == m && r.Path.Contains(pathContains));

    public (int Id, string Handle, string State) AddSub(string handle, string state = "active")
    {
        var s = (++_next, handle, state);
        Subs.Add(s);
        return s;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        Requests.Add((request.Method, path));
        Hosts.Add(request.RequestUri.Host);
        var body = request.Content?.ReadAsStringAsync(ct).Result ?? "";
        var over = Override?.Invoke(request);
        var response = over ?? Route(request.Method, path, body);
        response.RequestMessage = request;
        return Task.FromResult(response);
    }

    private HttpResponseMessage Route(HttpMethod m, string path, string body)
    {
        if (path.EndsWith("/products.json")) return Json(200, $"[{Plan("eshop-pro", 29900)},{Plan("basic-plan", 2900)}]");
        if (path.EndsWith("/customers/lookup.json"))
            return CustomerExists ? Json(200, """{"customer":{"id":7,"reference":"u"}}""") : Json(404, """{"errors":["not found"]}""");
        if (m == HttpMethod.Post && path.EndsWith("/customers.json")) { CustomerExists = true; return Json(201, """{"customer":{"id":7,"reference":"u"}}"""); }
        if (path.EndsWith("/customers/7/subscriptions.json")) return Json(200, "[" + string.Join(",", Subs.Select(s => Wrap(s))) + "]");
        if (m == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
        {
            var handle = body.Contains("basic-plan") ? "basic-plan" : "eshop-pro";
            return Json(201, Wrap(AddSub(handle)));
        }
        var idText = path.Split('/').Last().Replace(".json", "");
        if (path.Contains("/migrations.json"))
        {
            var id = int.Parse(path.Split('/')[^2]);
            var i = Subs.FindIndex(s => s.Id == id);
            Subs[i] = (id, body.Contains("basic-plan") ? "basic-plan" : "eshop-pro", Subs[i].State);
            return Json(200, Wrap(Subs[i]));
        }
        if (m == HttpMethod.Delete)
        {
            var i = Subs.FindIndex(s => s.Id == int.Parse(idText));
            Subs[i] = (Subs[i].Id, Subs[i].Handle, "canceled");
            return Json(200, Wrap(Subs[i]));
        }
        if (m == HttpMethod.Get && path.Contains("/subscriptions/"))
            return Json(200, Wrap(Subs.First(s => s.Id == int.Parse(idText))));
        return Json(404, "{}");
    }

    private static string Plan(string h, int cents) =>
        "{\"product\":{\"id\":1,\"handle\":\"" + h + "\",\"name\":\"" + h + "\",\"price_in_cents\":" + cents + ",\"interval\":1,\"interval_unit\":\"month\"}}";
    private static string Wrap((int Id, string Handle, string State) s) =>
        "{\"subscription\":{\"id\":" + s.Id + ",\"state\":\"" + s.State + "\",\"product\":{\"handle\":\"" + s.Handle + "\",\"name\":\"" + s.Handle + "\",\"price_in_cents\":2900}}}";
    public static HttpResponseMessage Json(int status, string json) =>
        new((HttpStatusCode)status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

public class SubscriptionServiceTests
{
    private static (SubscriptionService Service, FakeMaxio Maxio) Create()
    {
        var maxio = new FakeMaxio();
        var settings = new MaxioSettings { ApiKey = "test-key", Subdomain = "test", ProductFamilyHandle = "fam", BaseUrl = "https://maxio.test" };
        var client = new MaxioAdvancedBillingClient(new HttpClient(maxio), MaxioServiceCollectionExtensions.BuildOptions(settings, NullLoggerFactory.Instance));
        var store = Substitute.For<IUserStore<ApplicationUser>>();
        var users = Substitute.For<UserManager<ApplicationUser>>(store, null, null, null, null, null, null, null, null);
        users.FindByNameAsync("u").Returns(new ApplicationUser { UserName = "u", Email = "u@example.com" });
        return (new SubscriptionService(client, Options.Create(settings), users, NullLogger<SubscriptionService>.Instance), maxio);
    }

    [Fact]
    public async Task BaseUrlOverrideIsUsedVerbatim()
    {
        var (service, maxio) = Create();
        await service.ListPlansAsync(default);
        Assert.Equal("maxio.test", maxio.Hosts[0]);
        Assert.Contains("fam", maxio.Requests[0].Path);
    }

    [Fact]
    public async Task Subscribe_Twice_CreatesOneCustomerAndOneSubscription_AndBothSucceed()
    {
        var (service, maxio) = Create();
        var a = await service.SubscribeAsync("u", "eshop-pro", default);
        var b = await service.SubscribeAsync("u", "eshop-pro", default);
        Assert.Equal(a.SubscriptionId, b.SubscriptionId);
        Assert.Equal("active", b.State);
        Assert.Equal(1, maxio.Count(HttpMethod.Post, "/customers.json"));
        Assert.Equal(1, maxio.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [Fact]
    public async Task Subscribe_UnknownPlan_IsRejectedBeforeAnyWrite()
    {
        var (service, maxio) = Create();
        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => service.SubscribeAsync("u", "nope", default));
        Assert.Equal(400, ex.StatusCode);
        Assert.Equal(0, maxio.Requests.Count(r => r.Method != HttpMethod.Get));
    }

    [Fact]
    public async Task Subscribe_CreateAnswered503_IsSentOnce_AndCallerGetsCleanFiveXx()
    {
        var (service, maxio) = Create();
        maxio.Override = r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json")
            ? FakeMaxio.Json(503, "{}") : null;
        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => service.SubscribeAsync("u", "eshop-pro", default));
        Assert.Equal(502, ex.StatusCode);
        Assert.Equal(1, maxio.Count(HttpMethod.Post, "/subscriptions.json")); // retries off for writes
    }

    [Fact]
    public async Task Subscribe_ConnectionDropped_IsSentOnce_AndCallerGetsCleanFiveXx()
    {
        var (service, maxio) = Create();
        maxio.Override = r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json")
            ? throw new HttpRequestException("reset") : null;
        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => service.SubscribeAsync("u", "eshop-pro", default));
        Assert.Equal(502, ex.StatusCode);
        Assert.Equal(1, maxio.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [Fact]
    public async Task Subscribe_DroppedAfterMaxioActed_ReconcilesToSuccess()
    {
        var (service, maxio) = Create();
        maxio.Override = r =>
        {
            if (r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json"))
            {
                maxio.AddSub("eshop-pro"); // Maxio carried it out, then the connection died
                throw new HttpRequestException("reset");
            }
            return null;
        };
        var result = await service.SubscribeAsync("u", "eshop-pro", default);
        Assert.Equal("active", result.State);
        Assert.Equal(1, maxio.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [Fact]
    public async Task Read_503ThenOk_Succeeds()
    {
        var (service, maxio) = Create();
        var first = true;
        maxio.Override = r =>
        {
            if (first && r.Method == HttpMethod.Get) { first = false; return FakeMaxio.Json(503, "{}"); }
            return null;
        };
        var plans = await service.ListPlansAsync(default);
        Assert.Equal(2, plans.Plans.Count);
        Assert.Equal(2, maxio.Requests.Count);
    }

    [Fact]
    public async Task Switch_Repeat_MigratesOnce_AndSwitchToCurrentPlanSucceeds()
    {
        var (service, maxio) = Create();
        maxio.CustomerExists = true;
        var s = maxio.AddSub("eshop-pro");
        var a = await service.SwitchPlanAsync("u", s.Id.ToString(), "basic-plan", default);
        var b = await service.SwitchPlanAsync("u", s.Id.ToString(), "basic-plan", default);
        Assert.Equal("basic-plan", a.PlanHandle);
        Assert.Equal("basic-plan", b.PlanHandle);
        Assert.Equal(1, maxio.Count(HttpMethod.Post, "/migrations.json"));
    }

    [Fact]
    public async Task Switch_MigrateAnswered500_CallerGetsNoSuccess_AndWriteSentOnce()
    {
        var (service, maxio) = Create();
        maxio.CustomerExists = true;
        var s = maxio.AddSub("eshop-pro");
        maxio.Override = r => r.RequestUri!.AbsolutePath.EndsWith("/migrations.json") ? FakeMaxio.Json(500, "{}") : null;
        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => service.SwitchPlanAsync("u", s.Id.ToString(), "basic-plan", default));
        Assert.True(ex.StatusCode >= 500);
        Assert.Equal(1, maxio.Count(HttpMethod.Post, "/migrations.json"));
    }

    [Fact]
    public async Task Switch_OtherCustomersSubscription_IsNotFound_WithoutWrite()
    {
        var (service, maxio) = Create();
        maxio.CustomerExists = true;
        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => service.SwitchPlanAsync("u", "999", "basic-plan", default));
        Assert.Equal(404, ex.StatusCode);
        Assert.Equal(0, maxio.Count(HttpMethod.Post, "/migrations.json"));
    }

    [Fact]
    public async Task Cancel_Repeat_DeletesOnce_BothSucceed_AndDroppedCancelReconciles()
    {
        var (service, maxio) = Create();
        maxio.CustomerExists = true;
        var s = maxio.AddSub("eshop-pro");
        var a = await service.CancelAsync("u", s.Id.ToString(), default);
        var b = await service.CancelAsync("u", s.Id.ToString(), default);
        Assert.Equal("canceled", a.State);
        Assert.Equal("canceled", b.State);
        Assert.Equal(1, maxio.Count(HttpMethod.Delete, "/subscriptions/"));

        var s2 = maxio.AddSub("basic-plan");
        maxio.Override = r =>
        {
            if (r.Method == HttpMethod.Delete)
            {
                var i = maxio.Subs.FindIndex(x => x.Id == s2.Id);
                maxio.Subs[i] = (s2.Id, s2.Handle, "canceled");
                throw new HttpRequestException("reset");
            }
            return null;
        };
        var c = await service.CancelAsync("u", s2.Id.ToString(), default);
        Assert.Equal("canceled", c.State);
    }

    [Fact]
    public async Task Cancel_DeleteAnswered503_IsSentOnce_AndFails()
    {
        var (service, maxio) = Create();
        maxio.CustomerExists = true;
        var s = maxio.AddSub("eshop-pro");
        maxio.Override = r => r.Method == HttpMethod.Delete ? FakeMaxio.Json(503, "{}") : null;
        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => service.CancelAsync("u", s.Id.ToString(), default));
        Assert.Equal(502, ex.StatusCode);
        Assert.Equal(1, maxio.Count(HttpMethod.Delete, "/subscriptions/"));
    }

    [Fact]
    public void Settings_Validation_NamesTheMissingKey_NeverAValue()
    {
        Assert.Contains("Maxio:ApiKey", MaxioSettings.Validate(new MaxioSettings { Subdomain = "s", ProductFamilyHandle = "f" }));
        Assert.Contains("Maxio:Subdomain", MaxioSettings.Validate(new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", Subdomain = " " }));
        Assert.Null(MaxioSettings.Validate(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f" }));
    }
}
