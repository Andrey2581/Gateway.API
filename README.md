# Gateway.API

Porta de entrada do e-commerce. O navegador só fala com o gateway, que guarda a sessão no Redis e encaminha as requisições para as APIs internas.

```
Ecommerce.UI ── cookie ──> Gateway.API ── token ──> Authentication.API
                               │          └───────> Products.API
                             Redis
```

- **Sessão:** o navegador recebe um código aleatório num cookie `HttpOnly`, `Secure` e `SameSite=Strict`. Os tokens ficam no Redis, cifrados, e nunca chegam à página. A sessão termina 7 dias depois do login.
- **Renovação e corte:** o token é renovado sozinho. Quando a Authentication.API inativa alguém ou muda suas permissões, a mudança vale na requisição seguinte.
- **Proteções:** cabeçalho `X-CSRF` obrigatório em toda gravação, limite de requisições por usuário, HTTPS, CSP e demais cabeçalhos de segurança. O CORS não é liberado para ninguém.

As APIs continuam conferindo o token e a permissão de cada requisição.

É um projeto só, sem as camadas e o CQRS das outras APIs, porque não tem banco nem regra de negócio.

## Como rodar

Requisitos: .NET SDK 11, o Redis da [Products.API](https://github.com/Andrey2581/Products.API) no ar (`docker compose up -d` naquela pasta) e as duas APIs rodando.

1. Configure o Redis, usando a senha `REDIS_PASSWORD` do `.env` da Products.API:

   ```
   dotnet user-secrets set "ConnectionStrings:Redis" "127.0.0.1:6379,password=<senha>" --project src/Gateway.Api
   ```
2. Confie no certificado local (só na primeira vez): `dotnet dev-certs https --trust`
3. Rode: `dotnet run --project src/Gateway.Api` e confira https://localhost:7070/health

Testes: `dotnet test` (o Docker precisa estar aberto; os testes usam um Redis descartável)

## Nova rota

Todo endereço novo das APIs precisa de uma entrada em `ReverseProxy:Routes`, no `appsettings.json`. O que não está lá responde 404.

## Publicação

- Preencha `UiPath` com a pasta da [Ecommerce.UI](https://github.com/Andrey2581/Ecommerce.UI) compilada (`dist/ecommerce-ui/browser`): o gateway a entrega no mesmo endereço.
- Só o gateway deve ficar acessível de fora. As APIs, o SQL Server e o Redis ficam na rede interna.
- Em contêiner, guarde as chaves do Data Protection em um volume; sem isso, reiniciar o gateway encerra as sessões.
- Se houver outro proxy na frente do gateway, configure `ForwardedHeaders` para o IP real chegar aqui.
