using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// Connection failures against the real sandbox, produced through Mindbody:BaseUrl. The relay forwards every
/// request to the real service and returns its real answers; for one chosen write it forwards the request
/// (so the write really lands) and then drops the connection without answering.
/// </summary>
[TestClass]
public class StudioUnknownOutcomeTest
{
    private const string Onboarding =
        "\"homeLocationId\":1,\"address\":\"1 Main St\",\"city\":\"San Luis Obispo\",\"state\":\"CA\",\"postalCode\":\"93401\"," +
        "\"birthDate\":\"1990-04-23\",\"mobilePhone\":\"8055550100\",\"referralSource\":\"Google\"";

    private static WebApplicationFactory<Program> FactoryFor(string baseUrl) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Mindbody:ApiKey"] = Environment.GetEnvironmentVariable("MINDBODY_API_KEY"),
                ["Mindbody:SiteId"] = Environment.GetEnvironmentVariable("MINDBODY_SITE_ID"),
                ["Mindbody:Username"] = Environment.GetEnvironmentVariable("MINDBODY_USERNAME"),
                ["Mindbody:Password"] = Environment.GetEnvironmentVariable("MINDBODY_PASSWORD"),
                ["Mindbody:BaseUrl"] = baseUrl,
            })));

    private static HttpClient Shopper(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    [TestMethod]
    public async Task UnreachableStudioIsAGatewayTimeoutNotAServerCrash()
    {
        if (!ProgramTest.HasSandboxCredentials) Assert.Inconclusive("MINDBODY_* sandbox environment variables are not set.");
        var free = new TcpListener(IPAddress.Loopback, 0);
        free.Start();
        var port = ((IPEndPoint)free.LocalEndpoint).Port;
        free.Stop();

        using var factory = FactoryFor($"http://localhost:{port}");
        var response = await Shopper(factory).GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.GatewayTimeout, response.StatusCode);
    }

    [TestMethod]
    public async Task BookingWhoseAnswerIsLostIsSettledAgainstTheStudio()
    {
        if (!ProgramTest.HasSandboxCredentials) Assert.Inconclusive("MINDBODY_* sandbox environment variables are not set.");
        using var relay = new DroppingRelay("addclienttoclass");
        using var factory = FactoryFor(relay.BaseUrl);
        var shopper = Shopper(factory);

        var day = DateTime.UtcNow.AddDays(7).ToString("yyyy-MM-dd");
        var list = await shopper.GetAsync($"api/studio/classes?from={day}&to={day}");
        Assert.AreEqual(HttpStatusCode.OK, list.StatusCode);
        var classId = JsonDocument.Parse(await list.Content.ReadAsStringAsync()).RootElement
            .GetProperty("classes").EnumerateArray().Last().GetProperty("id").GetInt32();

        var body = new StringContent($"{{\"classId\":{classId},{Onboarding}}}", Encoding.UTF8, "application/json");
        var first = await shopper.PostAsync("api/studio/class-bookings", body);
        Assert.AreEqual(1, relay.Dropped, "the relay dropped the answer to the booking");
        // The write landed at the studio although its answer never arrived: the app must settle it, not fail it.
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode, await first.Content.ReadAsStringAsync());
        var bookingId = JsonDocument.Parse(await first.Content.ReadAsStringAsync()).RootElement.GetProperty("bookingId").GetInt64();

        var again = await shopper.PostAsync("api/studio/class-bookings",
            new StringContent($"{{\"classId\":{classId}}}", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.AreEqual(bookingId, JsonDocument.Parse(await again.Content.ReadAsStringAsync()).RootElement.GetProperty("bookingId").GetInt64());

        Assert.AreEqual(HttpStatusCode.NoContent, (await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);
    }

    private sealed class DroppingRelay : IDisposable
    {
        private const string Upstream = "https://api.mindbodyonline.com";
        private readonly HttpListener _listener = new();
        private readonly HttpClient _upstream = new(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All });
        private readonly string _dropPath;
        private int _dropped;

        public string BaseUrl { get; }
        public int Dropped => _dropped;

        public DroppingRelay(string dropPathContains)
        {
            _dropPath = dropPathContains;
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            BaseUrl = $"http://localhost:{port}";
            _listener.Prefixes.Add(BaseUrl + "/");
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync(); }
                    catch { return; }
                    _ = Task.Run(() => Forward(ctx));
                }
            });
        }

        private async Task Forward(HttpListenerContext ctx)
        {
            try
            {
                var request = new HttpRequestMessage(new HttpMethod(ctx.Request.HttpMethod), Upstream + ctx.Request.RawUrl);
                if (ctx.Request.HasEntityBody)
                {
                    using var ms = new System.IO.MemoryStream();
                    await ctx.Request.InputStream.CopyToAsync(ms);
                    request.Content = new ByteArrayContent(ms.ToArray());
                    if (ctx.Request.ContentType is not null) request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(ctx.Request.ContentType);
                }
                foreach (string name in ctx.Request.Headers)
                {
                    if (name.Equals("Host", StringComparison.OrdinalIgnoreCase) || name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) || name.Equals("Connection", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase) || name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("Expect", StringComparison.OrdinalIgnoreCase)) continue;
                    request.Headers.TryAddWithoutValidation(name, ctx.Request.Headers[name]);
                }

                var response = await _upstream.SendAsync(request);
                if (ctx.Request.RawUrl!.Contains(_dropPath, StringComparison.OrdinalIgnoreCase) && Interlocked.Increment(ref _dropped) == 1)
                {
                    ctx.Response.Abort(); // the write has been made; its answer is lost
                    return;
                }

                var bytes = await response.Content.ReadAsByteArrayAsync();
                ctx.Response.StatusCode = (int)response.StatusCode;
                ctx.Response.ContentType = response.Content.Headers.ContentType?.ToString();
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
            catch
            {
                try { ctx.Response.Abort(); } catch { }
            }
        }

        public void Dispose()
        {
            _listener.Close();
            _upstream.Dispose();
        }
    }
}
