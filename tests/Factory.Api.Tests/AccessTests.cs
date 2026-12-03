using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Factory.Api.Startup;
using Factory.Data;
using Factory.Domain;
using Factory.Domain.Profiles;
using Factory.Testing;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Npgsql;

namespace Factory.Api.Tests;

/// <summary>
/// Access modes (T-025, ADR-0017). Server mode runs with a made-up app registration; Entra ID itself is replaced by a
/// test scheme that signs in whoever the <c>X-Test-User</c> header names, and by a fixed authorization endpoint, so no
/// request leaves the machine.
/// </summary>
public sealed class AccessTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string TestScheme = "Test";
    private const string UserHeader = "X-Test-User";
    private const string GroupHeader = "X-Test-Group";
    private const string SignInEndpoint = "https://login.example.test/tenant/oauth2/v2.0/authorize";
    private const string Group = "11111111-2222-3333-4444-555555555555";

    private readonly string _webRoot = Directory.CreateTempSubdirectory("factory-access-").FullName;
    private string _db = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        File.WriteAllText(Path.Combine(_webRoot, "index.html"), "<!doctype html><div id=\"root\"></div>");
        _db = await postgres.CreateDatabaseAsync();
    }

    public ValueTask DisposeAsync()
    {
        Directory.Delete(_webRoot, recursive: true);
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Server_mode_without_sign_in_serves_only_the_health_checks()
    {
        await using var app = Server();
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        foreach (var path in new[] { "/api/projects", "/api/tasks", "/api/openapi.json", "/api/nothing-here" })
        {
            using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
            Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{path}: {response.StatusCode}");
        }

        using (var create = await client.PostAsJsonAsync("/api/tasks", new { projectId = "1", title = "x", description = "" }, Ct))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, create.StatusCode);
        }

        // The live hub: SignalR's negotiate is refused like any other API call.
        using (var negotiate = await client.PostAsync(new Uri("/api/live/negotiate?negotiateVersion=1", UriKind.Relative), null, Ct))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, negotiate.StatusCode);
        }

        // A page of the UI sends the browser to Entra ID, coming back to the same page.
        foreach (var path in new[] { "/", "/tasks/42", "/index.html" })
        {
            using var page = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
            Assert.True(page.StatusCode == HttpStatusCode.Redirect, $"{path}: {page.StatusCode}");
            Assert.StartsWith(SignInEndpoint, page.Headers.Location!.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("id=\"root\"", await page.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        using var health = await client.GetAsync(new Uri("/health", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Equal("Healthy", await health.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Signed_in_user_uses_the_api_and_the_ui_and_human_actions_record_them()
    {
        await using var app = Server();
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add(UserHeader, "ada.lovelace@acme.example");
        var projectId = await AddProjectAsync(app);

        using (var page = await client.GetAsync(new Uri("/tasks/42", UriKind.Relative), Ct))
        {
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.Contains("id=\"root\"", await page.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        using (var openApi = await client.GetAsync(new Uri("/api/openapi.json", UriKind.Relative), Ct))
        {
            Assert.Equal(HttpStatusCode.OK, openApi.StatusCode);
        }

        using (var negotiate = await client.PostAsync(new Uri("/api/live/negotiate?negotiateVersion=1", UriKind.Relative), null, Ct))
        {
            Assert.Equal(HttpStatusCode.OK, negotiate.StatusCode);
        }

        var taskId = await CreateTaskAsync(client, projectId);
        using (var pause = await client.PostAsync(new Uri($"/api/tasks/{taskId}/pause", UriKind.Relative), null, Ct))
        {
            Assert.True(pause.IsSuccessStatusCode || pause.StatusCode == HttpStatusCode.Conflict, $"{pause.StatusCode}");
        }

        using (var fact = await client.PostAsJsonAsync($"/api/projects/{projectId}/memory", new
        {
            type = "command",
            area = "Build",
            text = "Build with `dotnet build`.",
            scope = Array.Empty<string>(),
            evidence = new[] { new { kind = "doc", @ref = "README.md" } },
        }, Ct))
        {
            Assert.True(fact.IsSuccessStatusCode, await fact.Content.ReadAsStringAsync(Ct));
        }

        Assert.Equal(["ada.lovelace@acme.example"], await ScalarsAsync("SELECT actor FROM human_actions"));
        Assert.Equal(["ada.lovelace@acme.example"], await ScalarsAsync("SELECT detail->>'actor' FROM task_events WHERE kind = 'created'"));
        Assert.Equal(["ada.lovelace@acme.example"], await ScalarsAsync("SELECT actor_name FROM memory_events WHERE kind = 'added'"));
    }

    [Fact]
    public async Task Allowed_group_keeps_other_signed_in_users_out()
    {
        await using var app = Server(allowedGroup: Group);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add(UserHeader, "guest@acme.example");

        using (var outsider = await client.GetAsync(new Uri("/api/projects", UriKind.Relative), Ct))
        {
            Assert.Equal(HttpStatusCode.Forbidden, outsider.StatusCode);
        }

        client.DefaultRequestHeaders.Add(GroupHeader, Group);
        using var member = await client.GetAsync(new Uri("/api/projects", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, member.StatusCode);
    }

    [Fact]
    public async Task Local_mode_needs_no_sign_in_and_records_local()
    {
        await using var app = new FactoryAppFactory(_db, migrate: true);
        using var client = app.CreateClient();
        var projectId = await AddProjectAsync(app);

        var taskId = await CreateTaskAsync(client, projectId);
        using (var pause = await client.PostAsync(new Uri($"/api/tasks/{taskId}/pause", UriKind.Relative), null, Ct))
        {
            Assert.True(pause.IsSuccessStatusCode || pause.StatusCode == HttpStatusCode.Conflict, $"{pause.StatusCode}");
        }

        Assert.Equal([Access.LocalActor], await ScalarsAsync("SELECT actor FROM human_actions"));
        Assert.Equal([Access.LocalActor], await ScalarsAsync("SELECT detail->>'actor' FROM task_events WHERE kind = 'created'"));
    }

    [Fact]
    public void Actor_is_the_sign_in_name_then_the_display_name_then_local_without_sign_in()
    {
        Assert.Equal("local", Access.ActorOf(null));
        Assert.Equal("local", Access.ActorOf(new ClaimsPrincipal(new ClaimsIdentity())));
        Assert.Equal("ada@acme.example", Access.ActorOf(Principal(new Claim(Access.NameClaim, "ada@acme.example"), new Claim("name", "Ada"))));
        Assert.Equal("Ada", Access.ActorOf(Principal(new Claim("name", "Ada"), new Claim("oid", "42"))));
        Assert.Equal("42", Access.ActorOf(Principal(new Claim("oid", "42"))));
    }

    private static ClaimsPrincipal Principal(params Claim[] claims) =>
        new(new ClaimsIdentity(claims, "test", Access.NameClaim, "roles"));

    private WebApplicationFactory<Program> Server(string? allowedGroup = null) =>
        new FactoryAppFactory(_db, migrate: true).WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Factory:Mode", "Server");
            builder.UseSetting("Factory:WebRoot", _webRoot);
            builder.UseSetting("Factory:Auth:TenantId", "00000000-0000-0000-0000-000000000001");
            builder.UseSetting("Factory:Auth:ClientId", "00000000-0000-0000-0000-000000000002");
            builder.UseSetting("Factory:Auth:ClientSecret", "not-a-secret");
            if (allowedGroup is not null)
            {
                builder.UseSetting("Factory:Auth:AllowedGroup", allowedGroup);
            }

            builder.ConfigureTestServices(services =>
            {
                services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, HeaderUser>(TestScheme, null);
                services.PostConfigure<AuthenticationOptions>(options => options.DefaultAuthenticateScheme = TestScheme);

                // Entra ID's discovery document is not fetched: the challenge goes to a fixed address.
                services.Configure<OpenIdConnectOptions>(OpenIdConnectDefaults.AuthenticationScheme, options =>
                    options.Configuration = new OpenIdConnectConfiguration { AuthorizationEndpoint = SignInEndpoint });
            });
        });

    private static async Task<long> AddProjectAsync(WebApplicationFactory<Program> app)
    {
        var projects = app.Services.GetRequiredService<ProjectRepository>();
        var project = await projects.AddAsync(
            new NewProject("orders-api", "#5e6ad2", Domain.Scm.GitHub, "https://github.com/acme/orders-api.git", "main"), ProfileSource.Default,
            ProfileLoader.Defaults().Document!.ToJsonString(), cancellationToken: Ct);
        return project.Id;
    }

    private static async Task<string> CreateTaskAsync(HttpClient client, long projectId)
    {
        using var created = await client.PostAsJsonAsync(
            "/api/tasks", new { projectId = projectId.ToString(CultureInfo.InvariantCulture), title = "Add retries", description = "" }, Ct);
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        return (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetString()!;
    }

    private async Task<List<string?>> ScalarsAsync(string sql)
    {
        await using var dataSource = NpgsqlDataSource.Create(_db);
        await using var command = dataSource.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var values = new List<string?>();
        while (await reader.ReadAsync(Ct))
        {
            values.Add(reader.IsDBNull(0) ? null : reader.GetString(0));
        }

        return values;
    }

    /// <summary>Signs in whoever <c>X-Test-User</c> names, with the claims Entra ID would give; no header, no user.</summary>
    private sealed class HeaderUser(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (Request.Headers[UserHeader].ToString() is not { Length: > 0 } user)
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            List<Claim> claims = [new(Access.NameClaim, user), new("name", user), new("oid", Guid.NewGuid().ToString())];
            if (Request.Headers[GroupHeader].ToString() is { Length: > 0 } group)
            {
                claims.Add(new Claim("groups", group));
            }

            var identity = new ClaimsIdentity(claims, TestScheme, Access.NameClaim, "roles");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), TestScheme)));
        }
    }
}
