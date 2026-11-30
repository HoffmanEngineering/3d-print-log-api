using Microsoft.Extensions.DependencyInjection.Extensions;
using PrintLogApi.IntegrationTests.Analytics;

namespace PrintLogApi.IntegrationTests.YearRecaps;

/// <summary>A host whose clock is pinned to December 10 2026, mid-recap season, so the endpoints' "now" never depends on when the suite runs.</summary>
public sealed class YearRecapClockFactory : CustomWebApplicationFactory
{
    public static readonly DateTimeOffset Pinned = new(2026, 12, 10, 15, 0, 0, TimeSpan.Zero);

    public SettableTimeProvider Clock { get; } = new(Pinned);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Clock);
        });
    }
}
