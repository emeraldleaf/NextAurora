using System.Net;
using System.Security.Claims;
using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NextAurora.ServiceDefaults;
using Xunit;

namespace OrderService.Tests.Integration;

/// <summary>
/// Requests go through the real pipeline of ServiceDefaults, over HTTP. That is the point: the error
/// handler runs outside CorrelationIdMiddleware, so a test of either class alone can't see what a
/// failed request loses on its way out. It needs no database, so these tests start a small app of
/// their own instead of <see cref="OrderApiFactory"/>.
/// </summary>
public sealed class FailedRequestCorrelationTests
{
    [Theory]
    [InlineData("/works", HttpStatusCode.OK)]
    [InlineData("/fails", HttpStatusCode.Conflict)]
    public async Task The_response_names_the_correlation_id(string path, HttpStatusCode expected)
    {
        // ARRANGE — One endpoint that answers, and one that throws. The storefront keeps this ID with
        // the error it reports (shared/api/http.ts), so the failed request is the one that matters.
        using var log = new ScopedLog();
        await using var app = await StartAppAsync(log);

        // ACT — The caller brings its own ID, so we know which one to expect.
        using var response = await SendAsync(app, path);

        // ASSERT 1 — The request took the path this case is about. Without this, a route that answers
        // 200 by mistake would pass as a failed request.
        response.StatusCode.Should().Be(expected);

        // ASSERT 2 — The header is there in both cases. UseExceptionHandler clears the response before
        // it writes the error, so a header that was set too early is gone exactly when it is needed.
        response.Headers.GetValues("X-Correlation-Id").Should().Equal("caller-1");
    }

    [Theory]
    [InlineData("user-1")]
    [InlineData(null)]
    public async Task The_error_line_carries_the_ids_of_the_request(string? user)
    {
        // ARRANGE — An endpoint that throws, and a log that keeps each line's scope. Once somebody is
        // signed in, once nobody is.
        using var log = new ScopedLog();
        await using var app = await StartAppAsync(log);

        // ACT — The exception leaves CorrelationIdMiddleware, which ends its logger scope. Only then
        // does the error handler, further out, write its line.
        using var response = await SendAsync(app, "/fails", user: user);

        // ASSERT 1 — The failure is reported once. Two lines would count one failure twice in an alert.
        var line = log.Lines.Should().ContainSingle(l => l.Level == LogLevel.Error).Subject;

        // ASSERT 2 — That line has the IDs by which someone will search for it. Without them, every
        // line of the request can be found except the one that says what went wrong.
        line.Scope.Should().Contain("CorrelationId", "caller-1").And.Contain("SessionId", "session-1");

        // ASSERT 3 — It names the user who was signed in, and nobody otherwise: no empty field either.
        line.Scope.ContainsKey("UserId").Should().Be(user is not null);
        line.Scope.GetValueOrDefault("UserId").Should().Be(user);
    }

    [Fact]
    public async Task An_id_that_does_not_fit_into_a_header_is_replaced()
    {
        // ARRANGE — .NET refuses such a character in a response header. The header is written when the
        // work is done, so without a check the order is saved and its buyer gets a 500.
        using var log = new ScopedLog();
        await using var app = await StartAppAsync(log);

        // ACT — A caller sends "é" in its ID, to an endpoint that works.
        using var response = await SendAsync(app, "/works", correlationId: "café");

        // ASSERT 1 — The caller is told the truth: the work was done. After a 500 it would try again.
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        // ASSERT 2 — There is still an ID to search by, one of our own: the trace ID, 32 hex digits.
        response.Headers.GetValues("X-Correlation-Id").Should().ContainSingle().Which.Should().MatchRegex("^[0-9a-f]{32}$");
    }

    private static async Task<WebApplication> StartAppAsync(ScopedLog log)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.AddServiceDefaults();
        builder.Logging.AddProvider(log);

        var app = builder.Build();
        app.Urls.Add("http://127.0.0.1:0"); // any free port
        // Stands in for the JWT: what matters here is that the user is on the request before the IDs are read.
        app.Use((context, next) =>
        {
            if (context.Request.Headers["Test-User"].FirstOrDefault() is { } user)
                context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user)], "test"));
            return next(context);
        });
        app.MapDefaultEndpoints();
        app.MapGet("/works", () => "ok");
        app.MapGet("/fails", string () => throw new InvalidOperationException("boom"));
        await app.StartAsync();
        return app;
    }

    private static async Task<HttpResponseMessage> SendAsync(
        WebApplication app, string path, string correlationId = "caller-1", string? user = null)
    {
        using var handler = new SocketsHttpHandler { RequestHeaderEncodingSelector = (_, _) => Encoding.UTF8 };
        using var client = new HttpClient(handler) { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Add("X-Correlation-Id", correlationId);
        client.DefaultRequestHeaders.Add("X-Session-Id", "session-1");
        if (user is not null) client.DefaultRequestHeaders.Add("Test-User", user);
        return await client.GetAsync(new Uri(path, UriKind.Relative));
    }

    /// <summary>Keeps every line together with the scope values that were open when it was written.</summary>
    private sealed class ScopedLog : ILoggerProvider, ISupportExternalScope, ILogger
    {
        private readonly List<(LogLevel Level, Dictionary<string, object?> Scope)> _lines = [];
        private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();

        public IReadOnlyList<(LogLevel Level, Dictionary<string, object?> Scope)> Lines
        {
            get { lock (_lines) { return [.. _lines]; } }
        }

        public ILogger CreateLogger(string categoryName) => this;

        public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => _scopes.Push(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var values = new Dictionary<string, object?>(StringComparer.Ordinal);
            _scopes.ForEachScope((scope, all) =>
            {
                foreach (var (key, value) in scope as IEnumerable<KeyValuePair<string, object?>> ?? []) all[key] = value;
            }, values);
            lock (_lines) { _lines.Add((logLevel, values)); }
        }

        public void Dispose()
        {
            // Nothing to release: the lines live as long as the test.
        }
    }
}
