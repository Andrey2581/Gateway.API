using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;

namespace Gateway.Api.Sessions;

public static class SessionEndpoints
{
    public static void MapSession(this IEndpointRouteBuilder app)
    {
        var auth = app.MapGroup("/api/auth");

        auth.MapPost("/login", LoginAsync);

        auth.MapGet("/session", (HttpContext context) => context.Features.GetRequiredFeature<Session>().ToUser())
            .RequireAuthorization();

        auth.MapPost("/logout", async (HttpContext context, SessionService sessions) =>
        {
            if (SessionCookie.Read(context.Request) is { } id)
                await sessions.EndAsync(id, context);
            SessionCookie.Delete(context.Response);

            return Results.NoContent();
        });
    }

    private static async Task<IResult> LoginAsync(LoginRequest login, HttpContext context,
        AuthenticationClient authentication, SessionService sessions)
    {
        using var response = await authentication.LoginAsync(login, context);
        if (!response.IsSuccessStatusCode)
            return await RelayAsync(response, context);

        var tokens = (await response.Content.ReadFromJsonAsync<TokenResponse>())!;
        if (SessionCookie.Read(context.Request) is { } previous)
            await sessions.EndAsync(previous, context);

        var (id, session) = await sessions.StartAsync(tokens);
        SessionCookie.Write(context.Response, id, session.ExpiresAt);

        return Results.Ok(session.ToUser());
    }

    // Repassa a recusa como veio, com a mensagem e, no 429, o tempo de espera.
    private static async Task<IResult> RelayAsync(HttpResponseMessage response, HttpContext context)
    {
        if (response.Headers.RetryAfter is RetryConditionHeaderValue retryAfter)
            context.Response.Headers.RetryAfter = new StringValues(retryAfter.ToString());

        return Results.Text(await response.Content.ReadAsStringAsync(),
            response.Content.Headers.ContentType?.ToString(), statusCode: (int)response.StatusCode);
    }
}
