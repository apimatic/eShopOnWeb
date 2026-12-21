using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.Tokens;

namespace PublicApiIntegrationTests.DebtEndpoints;

internal static class DebtTestSupport
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Creates a fresh shopper account (so tests never share a link) and returns a client signed in as it.</summary>
    public static async Task<HttpClient> NewShopperClientAsync(WebApplicationFactory<Program> factory)
    {
        var userName = $"shopper-{Guid.NewGuid():N}@example.com";
        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var result = await users.CreateAsync(new ApplicationUser { UserName = userName, Email = userName }, AuthorizationConstants.DEFAULT_PASSWORD);
            if (!result.Succeeded)
            {
                throw new InvalidOperationException("Could not create the test shopper.");
            }
        }

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TokenFor(userName));
        return client;
    }

    public static string TokenFor(string userName)
    {
        var key = Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY);
        var handler = new JwtSecurityTokenHandler();
        var token = handler.CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, userName) }),
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(key), SecurityAlgorithms.HmacSha256Signature),
        });
        return handler.WriteToken(token);
    }

    public static StringContent JsonBody(object body) =>
        new(JsonSerializer.Serialize(body, Json), Encoding.UTF8, "application/json");

    public static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text).RootElement.Clone();
    }
}

/// <summary>
/// Test double for the HTTP transport underneath the Spinwheel SDK, for the paths the sandbox key cannot reach live
/// (a connected user with debts, the secure host, a refresh in progress). Payloads follow the SDK's model shapes.
/// </summary>
internal sealed class SpinwheelTransportStub : HttpMessageHandler
{
    private readonly object _gate = new();
    public Func<HttpRequestMessage, string?, HttpResponseMessage> Responder { get; set; } =
        (_, _) => new HttpResponseMessage(HttpStatusCode.NotImplemented);

    public List<(HttpMethod Method, Uri Uri, string? Body)> Requests { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_gate)
        {
            Requests.Add((request.Method, request.RequestUri!, body));
        }
        var response = Responder(request, body);
        response.RequestMessage = request;
        return response;
    }

    public int Count(HttpMethod method, string pathFragment)
    {
        lock (_gate)
        {
            return Requests.FindAll(r => r.Method == method && r.Uri.AbsolutePath.Contains(pathFragment, StringComparison.Ordinal)).Count;
        }
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

/// <summary>The PublicApi host with the Spinwheel SDK's transport replaced by <see cref="SpinwheelTransportStub"/> and a fake clock.</summary>
internal sealed class StubbedSpinwheelFactory : WebApplicationFactory<Program>
{
    public SpinwheelTransportStub Stub { get; } = new();
    public FakeTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);

    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient(SpinwheelApi.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => Stub);
            services.AddSingleton<TimeProvider>(Clock);
        });
    }
}
