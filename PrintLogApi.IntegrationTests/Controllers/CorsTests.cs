using Xunit;

namespace PrintLogApi.IntegrationTests.Controllers;

public class CorsTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly HttpClient _client;

    public CorsTests(CustomWebApplicationFactory factory)
    {
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task Cors_ExposesRequestContextHeader()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/health");
        request.Headers.Add("Origin", "https://www.3dprintlog.com");

        var response = await _client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.True(response.Headers.TryGetValues("Access-Control-Expose-Headers", out var values));
        Assert.Contains("Request-Context", string.Join(",", values));
    }

    /// <summary>
    /// The web app is on another origin and sends an Authorization header, so every call is
    /// preflighted. The answer has to say how long it may be reused, or the browser asks again
    /// before nearly every request.
    /// </summary>
    [Theory]
    [InlineData("GET", "/api/Prints/summary")]
    [InlineData("PUT", "/api/Prints/1")]
    public async Task Preflight_CanBeCachedForTwoHours(string method, string path)
    {
        var request = new HttpRequestMessage(HttpMethod.Options, path);
        request.Headers.Add("Origin", "https://www.3dprintlog.com");
        request.Headers.Add("Access-Control-Request-Method", method);
        request.Headers.Add("Access-Control-Request-Headers", "authorization,content-type");

        var response = await _client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.True(response.IsSuccessStatusCode);
        Assert.Equal("7200", Assert.Single(response.Headers.GetValues("Access-Control-Max-Age")));
    }

    [Fact]
    public async Task AnOrdinaryResponse_CarriesNoPreflightMaxAge()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/health");
        request.Headers.Add("Origin", "https://www.3dprintlog.com");

        var response = await _client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.False(response.Headers.Contains("Access-Control-Max-Age"));
    }
}
