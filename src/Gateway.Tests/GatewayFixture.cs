using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Testcontainers.Redis;

namespace Gateway.Tests;

public class GatewayFixture : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly RedisContainer _redis = new RedisBuilder("redis:8-alpine").Build();

    public FakeApis Apis { get; } = new();

    // O cookie da sessão é Secure: só trafega em https.
    public GatewayFixture() => ClientOptions.BaseAddress = new Uri("https://localhost");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Fora de "Development" o user-secrets não é carregado.
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Redis", _redis.GetConnectionString());
        builder.UseSetting("ReverseProxy:Clusters:authentication:Destinations:default:Address", Apis.Address);
        builder.UseSetting("ReverseProxy:Clusters:products:Destinations:default:Address", Apis.Address);
        builder.UseSetting("RequestsPerMinute", "1000");
    }

    protected override void ConfigureClient(HttpClient client) => client.DefaultRequestHeaders.Add("X-CSRF", "1");

    public async Task InitializeAsync() => await Task.WhenAll(_redis.StartAsync(), Apis.StartAsync());

    async Task IAsyncLifetime.DisposeAsync()
    {
        await DisposeAsync();
        await Apis.DisposeAsync();
        await _redis.DisposeAsync();
    }
}
