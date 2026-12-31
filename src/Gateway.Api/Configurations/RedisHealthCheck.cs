using Microsoft.Extensions.Diagnostics.HealthChecks;
using StackExchange.Redis;

namespace Gateway.Api.Configurations;

// Diferente das APIs, aqui o Redis é indispensável: sem ele não há sessão.
public class RedisHealthCheck(IConnectionMultiplexer redis) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        // Uma exceção aqui já é registrada pelo ASP.NET como "Unhealthy".
        await redis.GetDatabase().PingAsync();
        return HealthCheckResult.Healthy();
    }
}
