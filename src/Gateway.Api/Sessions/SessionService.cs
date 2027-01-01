namespace Gateway.Api.Sessions;

public class SessionService(
    SessionStore store, AuthenticationClient authentication, ILogger<SessionService> logger)
{
    private static readonly TimeSpan RenewBefore = TimeSpan.FromMinutes(1);

    // O refresh token só vale uma vez: requisições simultâneas da mesma sessão precisam renovar uma de cada vez.
    // shortcut: trava só neste processo; com mais de uma instância do gateway, travar no Redis.
    private static readonly SemaphoreSlim[] Locks =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<(string Id, Session Session)> StartAsync(TokenResponse tokens)
    {
        // Sempre um código novo: reaproveitar o que o navegador enviou permitiria fixar a sessão de outra pessoa.
        var id = SessionStore.NewId();
        var session = new Session(tokens.AccessToken, tokens.RefreshToken, tokens.RefreshTokenExpiresAt);
        await store.SetAsync(id, session);

        return (id, session);
    }

    public async Task<Session?> GetAsync(string id)
    {
        var session = await store.GetAsync(id);
        if (session is null || !await NeedsRenewalAsync(session))
            return session;

        var gate = Locks[(uint)id.GetHashCode() % Locks.Length];
        await gate.WaitAsync();
        try
        {
            // Outra requisição pode ter renovado enquanto esta esperava.
            session = await store.GetAsync(id);
            if (session is null || !await NeedsRenewalAsync(session))
                return session;

            var tokens = await authentication.RefreshAsync(session.RefreshToken);
            if (tokens is null)
            {
                await store.RemoveAsync(id);
                return null;
            }

            // ExpiresAt não muda: a sessão termina 7 dias depois do login, mesmo em uso.
            session = new Session(tokens.AccessToken, tokens.RefreshToken, session.ExpiresAt);
            await store.SetAsync(id, session);
            return session;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task EndAsync(string id, HttpContext context)
    {
        var session = await store.GetAsync(id);
        if (session is null)
            return;

        await store.RemoveAsync(id);
        try
        {
            await authentication.LogoutAsync(session.RefreshToken, context);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            // A sessão já não existe aqui, e o token que sobrou só o gateway conhecia.
            logger.LogWarning(exception, "Refresh token não foi revogado na Authentication.API");
        }
    }

    private async Task<bool> NeedsRenewalAsync(Session session) =>
        session.Token.ValidTo <= DateTime.UtcNow + RenewBefore
        || await store.GetRevokedAtAsync(session.UserId) is { } revokedAt && session.Token.IssuedAt <= revokedAt.UtcDateTime;
}
