using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;

namespace HookBastion.Web.Auth;

/// <summary>
/// Authorization policies that map API routes to key scopes (SEC-008).
/// </summary>
public static class ScopePolicies
{
    /// <summary>Publish webhook messages: scope <c>publish</c>.</summary>
    public const string Publish = "Publish";

    /// <summary>Administrative operations: scope <c>admin</c>.</summary>
    public const string Admin = "Admin";

    /// <summary>Registers the API-key scheme and the scope policies.</summary>
    public static IServiceCollection AddApiKeyAuth(this IServiceCollection services)
    {
        services.AddAuthentication(ApiKeyAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(ApiKeyAuthenticationHandler.SchemeName, null);
        services.AddAuthorizationBuilder()
            .AddPolicy(Publish, policy => Require(policy, "publish"))
            .AddPolicy(Admin, policy => Require(policy, "admin"));
        return services;
    }

    private static void Require(AuthorizationPolicyBuilder policy, params string[] scopes) => policy
        .AddAuthenticationSchemes(ApiKeyAuthenticationHandler.SchemeName)
        .RequireAuthenticatedUser()
        .RequireClaim(ApiKeyAuthenticationHandler.ScopeClaim, scopes);
}
