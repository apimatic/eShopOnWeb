namespace Microsoft.eShopWeb.ApplicationCore.Constants;

public class AuthorizationConstants
{
    public const string AUTH_KEY = "AuthKeyOfDoomThatMustBeAMinimumNumberOfBytes";

    // TODO: Don't use this in production
    public const string DEFAULT_PASSWORD = "Pass@word1";

    // Both the storefront and PublicApi issue tokens. Keep the sample key for local demos only.
    public static readonly string JWT_SECRET_KEY = System.Environment.GetEnvironmentVariable("ESHOP_JWT_SIGNING_KEY")
        ?? "SecretKeyOfDoomThatMustBeAMinimumNumberOfBytes";
}
