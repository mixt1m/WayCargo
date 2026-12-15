using Microsoft.Extensions.Options;

using StackExchange.Redis;

using WayCargo.BuildingBlocks.Application;
using WayCargo.Routing.Contracts.V1;

namespace WayCargo.Routing.Infrastructure;

internal sealed class RedisGeoapifyState(IConnectionMultiplexer redis, IOptions<GeoapifyOptions> configuration)
    : IGeoapifyState
{
    // Use Redis time and a single key so API and Worker share a budget even with different local clocks.
    private const string BudgetScript = """
        local now = redis.call('TIME')
        local seconds = tonumber(now[1])
        local millis = seconds * 1000 + math.floor(tonumber(now[2]) / 1000)
        local day = math.floor(seconds / 86400)
        local state = redis.call('HMGET', KEYS[1], 'day', 'credits', 'next', 'retry_until', 'retry_kind')
        local credits = tonumber(state[1]) == day and tonumber(state[2]) or 0
        local next = tonumber(state[3]) or 0
        local cost = tonumber(ARGV[1])
        local chargeOnly = ARGV[4] == '1'
        local retryUntil = tonumber(state[4]) or 0
        if not chargeOnly then
            if retryUntil > millis then
                return state[5] == 'rate' and -2 or -3
            end
            if credits + cost > tonumber(ARGV[2]) then
                return -1
            end
            if next > millis then
                return next - millis
            end
            next = millis + tonumber(ARGV[3])
        end
        redis.call('HSET', KEYS[1], 'day', day, 'credits', credits + cost, 'next', next)
        redis.call('PEXPIRE', KEYS[1], math.max(172800000, retryUntil - millis))
        return 0
        """;
    private const string DeferScript = """
        local now = redis.call('TIME')
        local millis = tonumber(now[1]) * 1000 + math.floor(tonumber(now[2]) / 1000)
        local delay = tonumber(ARGV[1])
        local untilMillis = millis + delay
        if untilMillis > (tonumber(redis.call('HGET', KEYS[1], 'retry_until')) or 0) then
            redis.call('HSET', KEYS[1], 'retry_until', untilMillis, 'retry_kind', ARGV[2])
            redis.call('PEXPIRE', KEYS[1], math.max(172800000, delay))
        end
        """;

    private readonly GeoapifyOptions options = configuration.Value;
    private readonly IDatabase database = redis.GetDatabase();
    private readonly string prefix = $"waycargo:routing:geoapify:{configuration.Value.BudgetScope}:";

    public async Task<byte[]?> ReadAsync(string key, CancellationToken ct)
    {
        try
        {
            return (byte[]?)await database.StringGetAsync(prefix + "cache:" + key).WaitAsync(ct);
        }
        catch (RedisException)
        {
            return null;
        }
    }

    public async Task WriteAsync(string key, byte[] value, CancellationToken ct)
    {
        try
        {
            await database.StringSetAsync(prefix + "cache:" + key, value, options.CacheTtl).WaitAsync(ct);
        }
        catch (RedisException)
        {
            // The provider response is still usable when Redis cannot cache it.
        }
    }

    public Task<TimeSpan> ReserveAsync(int credits, CancellationToken ct) => UpdateAsync(credits, false, ct);

    public Task ChargeAsync(int credits, CancellationToken ct) => UpdateAsync(credits, true, ct);

    public async Task DeferAsync(TimeSpan delay, bool rateLimited, CancellationToken ct)
    {
        try
        {
            await database.ScriptEvaluateAsync(DeferScript, [prefix + "budget"],
                [(long)Math.Ceiling(delay.TotalMilliseconds), rateLimited ? "rate" : "unavailable"]).WaitAsync(ct);
        }
        catch (RedisException)
        {
            throw new ContractFailure(ErrorCodes.ProviderUnavailable);
        }
    }

    private async Task<TimeSpan> UpdateAsync(int credits, bool chargeOnly, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var value = await database.ScriptEvaluateAsync(BudgetScript, [prefix + "budget"],
                [credits, options.DailyCreditBudget - options.DailyCreditHeadroom,
                    (1000 + options.RequestsPerSecond - 1) / options.RequestsPerSecond,
                    chargeOnly ? 1 : 0]).WaitAsync(ct);
            long waitMillis = (long)value;
            if (waitMillis == -1)
                throw new ContractFailure(ErrorCodes.QuotaExceeded, reason: RoutingFailureReasons.DailyCreditBudget);
            if (waitMillis == -2)
                throw new ContractFailure(ErrorCodes.QuotaExceeded, reason: RoutingFailureReasons.ProviderRateLimit);
            if (waitMillis == -3)
                throw new ContractFailure(ErrorCodes.ProviderUnavailable);
            return TimeSpan.FromMilliseconds(waitMillis);
        }
        catch (RedisException)
        {
            // Avoid spending against an unknown shared budget.
            throw new ContractFailure(ErrorCodes.ProviderUnavailable);
        }
    }
}
