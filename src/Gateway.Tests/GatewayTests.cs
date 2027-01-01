using System.Net;
using System.Net.Http.Json;
using Gateway.Api.Sessions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace Gateway.Tests;

public class GatewayTests(GatewayFixture gateway) : IClassFixture<GatewayFixture>
{
    private IDatabase Redis => gateway.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();

    [Fact]
    public async Task Browser_only_receives_an_opaque_protected_cookie()
    {
        var client = gateway.CreateClient();
        var login = await Login(client, Unique());

        var cookie = Assert.Single(login.Headers.GetValues("Set-Cookie"));
        foreach (var attribute in new[] { "httponly", "secure", "samesite=strict", "path=/api" })
            Assert.Contains(attribute, cookie, StringComparison.OrdinalIgnoreCase);
        // Todo JWT começa com "eyJ".
        Assert.DoesNotContain("eyJ", cookie);

        var user = await login.Content.ReadFromJsonAsync<SessionUser>();
        Assert.Equal("João Ação", user!.Name);
        Assert.Equal(["admin", "products.view"], user.Permissions.Order());

        foreach (var body in new[]
                 {
                     await login.Content.ReadAsStringAsync(), await client.GetStringAsync("/api/auth/session")
                 })
        {
            Assert.DoesNotContain("eyJ", body);
            Assert.DoesNotContain("token", body, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Redis_holds_neither_the_cookie_nor_readable_tokens()
    {
        var login = await Login(gateway.CreateClient(), Unique());
        var id = login.Headers.GetValues("Set-Cookie").Single().Split(';')[0].Split('=')[1];

        var multiplexer = gateway.Services.GetRequiredService<IConnectionMultiplexer>();
        var keys = multiplexer.GetServers().Single().Keys(pattern: "session:*").ToList();
        Assert.NotEmpty(keys);
        foreach (var key in keys)
        {
            Assert.DoesNotContain(id, key.ToString());
            Assert.DoesNotContain("eyJ", (await Redis.StringGetAsync(key)).ToString());
            Assert.True(await Redis.KeyTimeToLiveAsync(key) > TimeSpan.Zero);
        }
    }

    [Fact]
    public async Task Api_receives_the_token_instead_of_the_cookie()
    {
        var client = await LoggedIn(Unique());
        client.DefaultRequestHeaders.Add("Authorization", "Bearer forjado");
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "6.6.6.6");

        var echo = await client.GetFromJsonAsync<Echo>("/api/products");

        Assert.StartsWith("Bearer eyJ", echo!.Authorization);
        Assert.Empty(echo.Cookie);
        Assert.DoesNotContain("6.6.6.6", echo.ForwardedFor);
    }

    [Fact]
    public async Task Without_a_valid_session_nothing_reaches_the_apis()
    {
        var client = gateway.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/products")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/auth/session")).StatusCode);

        client.DefaultRequestHeaders.Add("Cookie", "session=inventado");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/products")).StatusCode);
    }

    [Fact]
    public async Task Token_endpoints_of_the_authentication_api_are_not_published()
    {
        var client = await LoggedIn(Unique());

        Assert.Equal(HttpStatusCode.NotFound,
            (await client.PostAsJsonAsync("/api/auth/refresh", new { RefreshToken = "x" })).StatusCode);
    }

    [Theory]
    [InlineData("POST", "/api/auth/login")]
    [InlineData("POST", "/api/auth/logout")]
    [InlineData("PUT", "/api/products/1")]
    [InlineData("PATCH", "/api/products/1/deactivate")]
    [InlineData("DELETE", "/api/products/1")]
    public async Task Writing_without_the_csrf_header_is_refused(string method, string url)
    {
        var client = await LoggedIn(Unique());
        client.DefaultRequestHeaders.Remove("X-CSRF");

        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), url));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/products")).StatusCode);
    }

    [Fact]
    public async Task Refused_login_keeps_the_message_and_the_waiting_time()
    {
        var client = gateway.CreateClient();

        var wrong = await client.PostAsJsonAsync("/api/auth/login", new { Email = "a", Password = "errada" });
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Contains("inválidos", await wrong.Content.ReadAsStringAsync());
        Assert.False(wrong.Headers.Contains("Set-Cookie"));

        var limited = await client.PostAsJsonAsync("/api/auth/login", new { Email = "a", Password = "limite" });
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal("60", limited.Headers.RetryAfter?.ToString());
    }

    [Fact]
    public async Task Simultaneous_requests_renew_the_token_only_once()
    {
        var user = Unique();
        var client = await LoggedIn(user);
        await Revoke(user);

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => client.GetAsync("/api/products")));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Equal(1, gateway.Apis.Refreshes[user]);
    }

    [Fact]
    public async Task Change_of_permissions_applies_to_the_next_request()
    {
        var user = Unique();
        var client = await LoggedIn(user);
        gateway.Apis.Permissions[user] = ["stock.view"];
        await Revoke(user);

        var session = await client.GetFromJsonAsync<SessionUser>("/api/auth/session");

        Assert.Equal(["admin", "stock.view"], session!.Permissions.Order());
    }

    [Fact]
    public async Task Deactivated_user_loses_access_on_the_next_request()
    {
        var user = Unique();
        var client = await LoggedIn(user);
        gateway.Apis.EndSessions(user);
        await Revoke(user);

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/products")).StatusCode);
    }

    [Fact]
    public async Task Request_abandoned_during_the_renewal_does_not_lose_the_session()
    {
        var user = Unique();
        var client = await LoggedIn(user);
        await Revoke(user);

        using var abandoned = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync("/api/products", abandoned.Token));

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/products")).StatusCode);
    }

    [Fact]
    public async Task Logout_ends_the_session_here_and_in_the_authentication_api()
    {
        var user = Unique();
        var login = await Login(gateway.CreateClient(), user);
        var stolen = login.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        var client = gateway.CreateDefaultClient();
        client.BaseAddress = new Uri("https://localhost");
        client.DefaultRequestHeaders.Add("Cookie", stolen);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/products")).StatusCode);

        client.DefaultRequestHeaders.Add("User-Agent", "Navegador/1.0");
        (await client.PostAsync("/api/auth/logout", null)).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/products")).StatusCode);
        Assert.False(gateway.Apis.HasSession(user));
        // O registro de acessos precisa do navegador de quem saiu, e não do gateway.
        Assert.Equal("Navegador/1.0", gateway.Apis.LastLogoutBrowser);
    }

    [Fact]
    public async Task New_login_never_reuses_the_code_sent_by_the_browser()
    {
        var client = gateway.CreateClient();
        var (first, second) = (Unique(), Unique());
        var before = (await Login(client, first)).Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        var after = (await Login(client, second)).Headers.GetValues("Set-Cookie").Single().Split(';')[0];

        Assert.NotEqual(before, after);
        Assert.False(gateway.Apis.HasSession(first));
        Assert.True(gateway.Apis.HasSession(second));
    }

    [Fact]
    public async Task Every_response_has_security_headers_and_no_cors()
    {
        var client = await LoggedIn(Unique());
        client.DefaultRequestHeaders.Add("Origin", "https://site-malicioso.example");

        foreach (var url in new[] { "/api/products", "/api/nao-existe", "/health" })
        {
            var headers = (await client.GetAsync(url)).Headers;
            Assert.Contains("script-src 'self';", headers.GetValues("Content-Security-Policy").Single());
            Assert.Equal("nosniff", headers.GetValues("X-Content-Type-Options").Single());
            Assert.Equal("DENY", headers.GetValues("X-Frame-Options").Single());
            Assert.DoesNotContain(headers, h => h.Key.StartsWith("Access-Control"));
        }
    }

    [Fact]
    public async Task Too_many_requests_are_refused_per_user()
    {
        using var limited = gateway.WithWebHostBuilder(b => b.UseSetting("RequestsPerMinute", "3"));
        var client = limited.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Add("X-CSRF", "1");
        (await Login(client, Unique())).EnsureSuccessStatusCode();

        for (var i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/products")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.GetAsync("/api/products")).StatusCode);
    }

    [Fact]
    public async Task Unavailable_redis_answers_503_and_not_a_generic_error()
    {
        using var broken = gateway.WithWebHostBuilder(b => b.UseSetting("ConnectionStrings:Redis", "127.0.0.1:1"));
        var client = broken.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), HandleCookies = false
        });
        client.DefaultRequestHeaders.Add("Cookie", "session=qualquer");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/api/products")).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/health")).StatusCode);
    }

    [Fact]
    public async Task Ui_is_served_for_its_routes_but_not_for_unknown_api_addresses()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(folder.FullName, "index.html"), "<app-root>");
            using var published = gateway.WithWebHostBuilder(b => b.UseSetting("UiPath", folder.FullName));
            var client = published.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

            foreach (var url in new[] { "/", "/products/1/stock" })
            {
                var page = await client.GetAsync(url);
                Assert.Equal("<app-root>", await page.Content.ReadAsStringAsync());
                Assert.True(page.Headers.CacheControl!.NoCache);
            }

            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/nao-existe")).StatusCode);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private async Task<HttpClient> LoggedIn(string user)
    {
        var client = gateway.CreateClient();
        (await Login(client, user)).EnsureSuccessStatusCode();
        return client;
    }

    private static Task<HttpResponseMessage> Login(HttpClient client, string user) =>
        client.PostAsJsonAsync("/api/auth/login", new { Email = user, FakeApis.Password });

    // O que a Authentication.API faz ao mudar o acesso de alguém. A espera faz o token renovado ser de um segundo
    // posterior ao da marca; no mesmo segundo ele seria renovado de novo, o que é inofensivo.
    private async Task Revoke(string user)
    {
        await Redis.StringSetAsync($"revoked:{user}", DateTimeOffset.UtcNow.ToUnixTimeSeconds(), TimeSpan.FromMinutes(20));
        await Task.Delay(1100);
    }

    private static string Unique() => Guid.NewGuid().ToString("N");
}
