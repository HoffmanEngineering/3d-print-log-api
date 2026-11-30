using System.Collections.Concurrent;
using Microsoft.ApplicationInsights.Channel;
using Microsoft.ApplicationInsights.DataContracts;
using Microsoft.ApplicationInsights.Extensibility;
using Xunit;

namespace PrintLogApi.IntegrationTests.Telemetry;

/// <summary>
/// AutoMapper (16.3+) checks its license on a background task it starts from the
/// <c>MapperConfiguration</c> constructor, and logs a warning from that task. The task inherits
/// the execution context of whoever builds the configuration. Built lazily, that was the first
/// request to resolve <c>IMapper</c> (<c>ApiKeyMiddleware</c>'s <c>IUserApiKeyService</c>), so the
/// warning was logged on another thread while that request was still running, and Application
/// Insights' telemetry initializers read the request's <c>HttpContext</c> through
/// <c>IHttpContextAccessor</c> from that thread. <c>HttpContext</c> is not thread-safe: the two
/// threads' feature-cache refreshes raced, and the request thread intermittently threw a
/// <c>NullReferenceException</c> from <c>HttpRequest.Query</c> in <c>ApiKeyMiddleware</c>.
/// Startup now builds the configuration before the host serves anything.
/// </summary>
public class RequestExecutionContextLeakTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AutoMappersLicenseCheck_DoesNotRunInsideARequestsExecutionContext()
    {
        using var factory = new ProbedFactory();
        var client = factory.CreateClient();

        // No credentials: the request passes through ApiKeyMiddleware, which resolves
        // IUserApiKeyService and so IMapper, as every first request to /api used to.
        await client.GetAsync("/api/UserApiKeys", Ct);

        // The check runs on its own task; wait for its log line, bounded.
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (ProbedFactory.AutoMapperTraces(factory).Count == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20, Ct);
        }

        var traces = ProbedFactory.AutoMapperTraces(factory);
        Assert.NotEmpty(traces);
        Assert.All(traces, t => Assert.False(
            t.InsideARequest,
            "AutoMapper logged from a task that inherited a request's execution context, so telemetry " +
            "initializers read that request's HttpContext on another thread while it was running."));
    }

    /// <summary>
    /// Marks every request's execution context, so a telemetry item can tell whether it was
    /// produced by code that flowed out of a request (on any thread, at any time later).
    /// </summary>
    private sealed class ProbedFactory : CustomWebApplicationFactory
    {
        internal static readonly AsyncLocal<object?> RequestMarker = new();

        public ExecutionContextProbe Probe { get; } = new();

        public static IReadOnlyList<(string Category, bool InsideARequest)> AutoMapperTraces(ProbedFactory factory)
            => factory.Probe.Traces.Where(t => t.Category.Contains("AutoMapper", StringComparison.Ordinal)).ToList();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<ITelemetryInitializer>(Probe);
                services.AddSingleton<IStartupFilter, MarkRequestsStartupFilter>();
            });
        }
    }

    private sealed class MarkRequestsStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                ProbedFactory.RequestMarker.Value = context;
                return nextMiddleware(context);
            });
            next(app);
        };
    }

    private sealed class ExecutionContextProbe : ITelemetryInitializer
    {
        private readonly ConcurrentQueue<(string Category, bool InsideARequest)> _traces = new();

        public IReadOnlyCollection<(string Category, bool InsideARequest)> Traces => _traces.ToArray();

        public void Initialize(ITelemetry telemetry)
        {
            if (telemetry is TraceTelemetry trace && trace.Properties.TryGetValue("CategoryName", out var category))
            {
                _traces.Enqueue((category, ProbedFactory.RequestMarker.Value is not null));
            }
        }
    }
}
