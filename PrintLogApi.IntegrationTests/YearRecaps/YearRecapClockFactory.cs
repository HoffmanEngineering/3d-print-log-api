using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PrintLogApi.IntegrationTests.Analytics;
using PrintLogApi.YearRecaps;

namespace PrintLogApi.IntegrationTests.YearRecaps;

/// <summary>
/// A host whose clock is pinned to December 10 2026, mid-recap season, so the endpoints' "now"
/// never depends on when the suite runs. It also counts calculator runs per user, so a test can
/// show the on-request path does not recompute on every request.
/// </summary>
public sealed class YearRecapClockFactory : CustomWebApplicationFactory
{
    public static readonly DateTimeOffset Pinned = new(2026, 12, 10, 15, 0, 0, TimeSpan.Zero);

    public SettableTimeProvider Clock { get; } = new(Pinned);

    public ConcurrentDictionary<long, int> CalculatorRuns { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Clock);
            services.RemoveAll<IYearRecapCalculator>();
            services.AddScoped<IYearRecapCalculator>(sp => new CountingCalculator(sp.GetRequiredService<YearRecapCalculator>(), CalculatorRuns));
        });
    }

    private sealed class CountingCalculator(IYearRecapCalculator inner, ConcurrentDictionary<long, int> runs) : IYearRecapCalculator
    {
        public Task<YearRecapStats?> ComputeAsync(long userId, int year, TimeZoneInfo zone, DateTimeOffset now, CancellationToken ct)
        {
            runs.AddOrUpdate(userId, 1, (_, n) => n + 1);
            return inner.ComputeAsync(userId, year, zone, now, ct);
        }
    }
}
