namespace PrintLogApi.YearRecaps;

public static class YearRecapServiceCollectionExtensions
{
    /// <summary>Year in Prints: the per-user calculator.</summary>
    public static IServiceCollection AddYearRecaps(this IServiceCollection services)
    {
        services.AddScoped<YearRecapCalculator>();
        return services;
    }
}
