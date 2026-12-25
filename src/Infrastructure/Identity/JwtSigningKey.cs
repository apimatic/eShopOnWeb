using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class JwtSigningKey
{
    public JwtSigningKey(IConfiguration configuration)
    {
        var configured = configuration["Jwt:SigningKey"];
        IsPrivate = !string.IsNullOrWhiteSpace(configured)
            && configured != AuthorizationConstants.JWT_SECRET_KEY
            && Encoding.UTF8.GetByteCount(configured) >= 32;
        Key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(IsPrivate ? configured! : AuthorizationConstants.JWT_SECRET_KEY));
    }

    public bool IsPrivate { get; }
    public SymmetricSecurityKey Key { get; }
}
