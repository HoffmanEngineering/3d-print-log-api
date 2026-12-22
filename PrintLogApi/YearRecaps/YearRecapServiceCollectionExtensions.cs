namespace PrintLogApi.YearRecaps;

public static class YearRecapServiceCollectionExtensions
{
    /// <summary>The year recap ("Sliced"): options, the calculator, the snapshot, recap and goal services, and the nightly job.</summary>
    public static IServiceCollection AddYearRecaps(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<YearRecapOptions>()
            .Bind(configuration.GetSection(YearRecapOptions.SectionName))
            .Validate(o => o.RunHourUtc is >= 0 and <= 23, "YearRecap:RunHourUtc must be 0-23.")
            .Validate(o => o.BatchSize > 0, "YearRecap:BatchSize must be positive.")
            .ValidateOnStart();
        services.AddScoped<YearRecapCalculator>();
        services.AddScoped<IYearRecapCalculator>(sp => sp.GetRequiredService<YearRecapCalculator>());
        services.AddScoped<YearRecapSnapshotService>();
        services.AddScoped<YearRecapService>();
        services.AddScoped<PrintGoalService>();
        services.AddScoped<PublicYearRecapService>();
        services.AddScoped<YearRecapImageStore>();
        services.AddHostedService<YearRecapJob>();
        return services;
    }
}
