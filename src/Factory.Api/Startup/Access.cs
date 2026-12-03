using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace Factory.Api.Startup;

/// <summary>
/// Who may use the factory (ADR-0017, T-025). Local mode has no sign-in: the API listens on loopback only. Server mode
/// signs people in through Entra ID with OpenID Connect and keeps them in a cookie; everything but the health checks
/// (the REST API, the live hub, the OpenAPI description and the UI) needs a signed-in user. A page of the UI sends the
/// browser to sign in; a call under <c>/api</c> gets 401, which the UI answers by loading the page again.
/// </summary>
public static class Access
{
    /// <summary>Chooses the sign-in for a challenge: a page goes to Entra ID, an API call gets 401.</summary>
    public const string ChallengeScheme = "Factory";

    public const string SignOutPath = "/auth/sign-out";

    /// <summary>The actor of a human action when nobody signs in (local mode).</summary>
    public const string LocalActor = "local";

    /// <summary>The claim Entra ID puts the user's sign-in name (UPN) into, in v2.0 tokens.</summary>
    public const string NameClaim = "preferred_username";

    public static IServiceCollection AddFactoryAccess(this IServiceCollection services, IConfiguration configuration)
    {
        var factory = configuration.GetSection(FactoryOptions.Section).Get<FactoryOptions>() ?? new FactoryOptions();
        if (factory.Mode != FactoryMode.Server)
        {
            return services;
        }

        var auth = factory.Auth;
        services.AddAuthentication(options =>
            {
                options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = ChallengeScheme;
            })
            .AddPolicyScheme(ChallengeScheme, "Factory sign-in", options =>
            {
                // Only challenges come here (DefaultChallengeScheme); the cookie authenticates and forbids.
                options.ForwardDefaultSelector = context => IsApi(context.Request)
                    ? CookieAuthenticationDefaults.AuthenticationScheme
                    : OpenIdConnectDefaults.AuthenticationScheme;
            })
            .AddCookie(options =>
            {
                options.Cookie.Name = "factory.auth";
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                options.ExpireTimeSpan = auth.SessionLifetime;
                options.SlidingExpiration = true;

                // No sign-in page of its own: an API call learns it is signed out, the UI reloads and Entra ID asks.
                options.Events.OnRedirectToLogin = context => Status(context.Response, StatusCodes.Status401Unauthorized);
                options.Events.OnRedirectToAccessDenied = context => Status(context.Response, StatusCodes.Status403Forbidden);
            })
            .AddOpenIdConnect(options =>
            {
                options.Authority = auth.Authority;
                options.ClientId = auth.ClientId;
                options.ClientSecret = auth.ClientSecret;
                options.ResponseType = OpenIdConnectResponseType.Code;
                options.UsePkce = true;
                options.CallbackPath = auth.CallbackPath;
                options.SignedOutCallbackPath = auth.SignedOutCallbackPath;
                options.SignedOutRedirectUri = "/";
                options.SaveTokens = false;

                // Claims keep Entra ID's names (preferred_username, name, oid, groups) instead of the WS-Federation URIs.
                options.MapInboundClaims = false;
                options.TokenValidationParameters.NameClaimType = NameClaim;
                options.Scope.Clear();
                options.Scope.Add("openid");
                options.Scope.Add("profile");
                options.Scope.Add("email");
            });

        services.AddAuthorizationBuilder().SetFallbackPolicy(Policy(auth));
        return services;
    }

    /// <summary>A signed-in user and, when <see cref="AuthOptions.AllowedGroup"/> is set, a member of that group.</summary>
    public static AuthorizationPolicy Policy(AuthOptions auth)
    {
        var policy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser();
        if (!string.IsNullOrWhiteSpace(auth.AllowedGroup))
        {
            policy.RequireClaim("groups", auth.AllowedGroup.Trim());
        }

        return policy.Build();
    }

    /// <summary>
    /// In server mode: authentication and the fallback policy before the API and the UI's files, and the sign-out
    /// address. The health checks are mapped anonymous: a load balancer probes them without signing in.
    /// </summary>
    public static WebApplication UseFactoryAccess(this WebApplication app)
    {
        var factory = app.Configuration.GetSection(FactoryOptions.Section).Get<FactoryOptions>() ?? new FactoryOptions();
        if (factory.Mode != FactoryMode.Server)
        {
            return app;
        }

        app.UseAuthentication();
        app.UseAuthorization();
        // POST, so another site cannot sign the user out with a link (a top-level GET carries the Lax cookie).
        app.MapPost(SignOutPath, () => Results.SignOut(
            new AuthenticationProperties { RedirectUri = "/" },
            [CookieAuthenticationDefaults.AuthenticationScheme, OpenIdConnectDefaults.AuthenticationScheme]))
            .ExcludeFromDescription();
        return app;
    }

    /// <summary>
    /// The name a human action is recorded with: the signed-in user's sign-in name (UPN) in server mode, <c>local</c>
    /// when nobody signs in.
    /// </summary>
    public static string ActorOf(ClaimsPrincipal? user)
    {
        if (user?.Identity is not { IsAuthenticated: true } identity)
        {
            return LocalActor;
        }

        return new[] { identity.Name, user.FindFirstValue("name"), user.FindFirstValue("oid"), user.FindFirstValue(ClaimTypes.NameIdentifier) }
            .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? "unknown";
    }

    private static bool IsApi(HttpRequest request) => request.Path.StartsWithSegments("/api");

    private static Task Status(HttpResponse response, int status)
    {
        response.StatusCode = status;
        return Task.CompletedTask;
    }
}
