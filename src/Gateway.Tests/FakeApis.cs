using System.Collections.Concurrent;
using Gateway.Api.Sessions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Gateway.Tests;

// Imita as APIs: refresh token de uso único e um endpoint que devolve o que recebeu do gateway.
public class FakeApis : IAsyncDisposable
{
    public const string Password = "senha-certa";

    private readonly WebApplication _app;
    private readonly ConcurrentDictionary<string, string> _refreshTokens = new();

    public string Address => _app.Urls.Single();
    public ConcurrentDictionary<string, int> Refreshes { get; } = new();
    public ConcurrentDictionary<string, string[]> Permissions { get; } = new();
    public TimeSpan TokenLifetime { get; set; } = TimeSpan.FromMinutes(15);
    public string? LastLoginIp { get; private set; }
    public string? LastLogoutBrowser { get; private set; }

    public FakeApis()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        _app = builder.Build();
        _app.Urls.Add("http://127.0.0.1:0");

        _app.MapPost("/api/auth/login", (LoginRequest login, HttpContext context) =>
        {
            LastLoginIp = context.Request.Headers["X-Forwarded-For"];
            if (login.Password == "limite")
            {
                context.Response.Headers.RetryAfter = "60";
                return Results.StatusCode(429);
            }

            return login.Password == Password
                ? Results.Ok(Issue(login.Email!))
                : Results.Problem("E-mail ou senha inválidos.", statusCode: 401);
        });
        _app.MapPost("/api/auth/refresh", async (RefreshRequest request) =>
        {
            // Dá tempo para requisições simultâneas chegarem juntas.
            await Task.Delay(100);
            if (!_refreshTokens.TryRemove(request.RefreshToken, out var user))
                return Results.Unauthorized();

            Refreshes.AddOrUpdate(user, 1, (_, count) => count + 1);
            return Results.Ok(Issue(user));
        });
        _app.MapPost("/api/auth/logout", (RefreshRequest request, HttpContext context) =>
        {
            LastLogoutBrowser = context.Request.Headers.UserAgent;
            _refreshTokens.TryRemove(request.RefreshToken, out _);
            return Results.NoContent();
        });
        _app.Map("/api/products/{**rest}", (HttpContext context) => new Echo(
            context.Request.Headers.Authorization.ToString(), context.Request.Headers.Cookie.ToString(),
            context.Request.Headers["X-Forwarded-For"].ToString()));
    }

    public Task StartAsync() => _app.StartAsync();

    public bool HasSession(string user) => _refreshTokens.Values.Contains(user);

    public void EndSessions(string user)
    {
        foreach (var (token, owner) in _refreshTokens)
            if (owner == user)
                _refreshTokens.TryRemove(token, out _);
    }

    private TokenResponse Issue(string user)
    {
        var now = DateTimeOffset.UtcNow;
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = (now + TokenLifetime).UtcDateTime,
            Claims = new Dictionary<string, object>
            {
                ["sub"] = user, ["name"] = "João Ação", ["role"] = "admin",
                ["permission"] = Permissions.GetValueOrDefault(user, ["products.view"])
            }
        });
        var refreshToken = Guid.NewGuid().ToString("N");
        _refreshTokens[refreshToken] = user;

        return new TokenResponse(token, now + TokenLifetime, refreshToken, now.AddDays(7));
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private record RefreshRequest(string RefreshToken);
}

public record Echo(string Authorization, string Cookie, string ForwardedFor);
