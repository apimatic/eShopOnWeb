using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.IdentityModel.Tokens.Jwt;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.IdentityModel.Tokens;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// JWTs for the subscription tests, minted the same way the app's authenticate endpoint
/// mints them (name claim = user name, signed with the app's key).
/// </summary>
public static class MaxioTestTokens
{
    public static string GetToken(string userName)
    {
        var claims = new List<Claim> { new(ClaimTypes.Name, userName) };

        var key = Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY);
        var tokenDescriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(key), SecurityAlgorithms.HmacSha256Signature)
        };

        var tokenHandler = new JwtSecurityTokenHandler();
        return tokenHandler.WriteToken(tokenHandler.CreateToken(tokenDescriptor));
    }

    public static void Authenticate(HttpClient client, string userName)
    {
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", GetToken(userName));
    }
}

/// <summary>
/// Provider payload builders in Maxio wire shape (snake_case, envelope-wrapped), matching
/// the response envelopes on the integration contract sheet.
/// </summary>
internal static class MaxioPayloads
{
    public static string Products(params (int Id, string Name, string Handle, long PriceInCents)[] products) =>
        "[" + string.Join(",", products.Select(p =>
            "{\"product\":{\"id\":" + p.Id + ",\"name\":\"" + p.Name + "\",\"handle\":\"" + p.Handle
            + "\",\"price_in_cents\":" + p.PriceInCents + ",\"interval\":1,\"interval_unit\":\"month\"}}")) + "]";

    public static string Customer(int id, string reference, string email) =>
        "{\"customer\":{\"id\":" + id + ",\"reference\":\"" + reference + "\",\"email\":\"" + email + "\"}}";

    public static string Subscription(int id, string state, string reference, string productHandle = "eshop-pro", string productName = "Pro Plan", long priceInCents = 29900) =>
        "{\"subscription\":{\"id\":" + id + ",\"state\":\"" + state + "\",\"reference\":\"" + reference
        + "\",\"product_price_in_cents\":" + priceInCents + ",\"currency\":\"USD\""
        + ",\"current_period_ends_at\":\"2027-01-22T00:00:00+00:00\",\"next_assessment_at\":\"2027-01-22T00:00:00+00:00\""
        + ",\"product\":{\"id\":7126957,\"name\":\"" + productName + "\",\"handle\":\"" + productHandle + "\"}}}";

    public static string ErrorList(params string[] errors) =>
        "{\"errors\":[" + string.Join(",", errors.Select(e => "\"" + e + "\"")) + "]}";
}