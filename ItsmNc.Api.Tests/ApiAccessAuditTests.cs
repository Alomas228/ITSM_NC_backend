using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ItsmNc.Api.Tests;

[TestClass]
public sealed class ApiAccessAuditTests
{
    [TestMethod]
    public async Task RecordsAccessOutcomesWithoutLoggingTokens()
    {
        using var provider = new AuditLogProvider();
        using var factory = new KeycloakApiFactory();
        using var host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureLogging(logging => logging.AddProvider(provider)));
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });

        var expired = factory.Token(expired: true);
        var withoutRole = factory.Token(otherClientOnly: true);
        var allowed = factory.Token();
        var cases = new[]
        {
            (Token: (string?)null, Status: HttpStatusCode.Unauthorized),
            (Token: (string?)expired, Status: HttpStatusCode.Unauthorized),
            (Token: (string?)withoutRole, Status: HttpStatusCode.Forbidden),
            (Token: (string?)allowed, Status: HttpStatusCode.OK)
        };

        foreach (var (token, status) in cases)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
            if (token is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await client.SendAsync(request);
            Assert.AreEqual(status, response.StatusCode);
        }

        var events = provider.Events.ToArray();
        CollectionAssert.AreEqual(new[] { 4100, 4100, 4101, 4102 }, events.Select(item => item.Id).ToArray());
        StringAssert.Contains(events[0].Message, "credentials_missing");
        StringAssert.Contains(events[1].Message, "token_expired");
        Assert.IsFalse(events.Any(item => item.Message.Contains("integration-subject") && item.Id == 4100));

        foreach (var token in new[] { expired, withoutRole, allowed })
            Assert.IsFalse(events.Any(item => item.Message.Contains(token)), "JWT не должен попадать в журнал.");
    }

    [TestMethod]
    public async Task HealthIsAvailableWithoutTokenInProduction()
    {
        using var factory = new KeycloakApiFactory();
        using var production = factory.WithWebHostBuilder(builder => builder.UseEnvironment("Production"));
        using var client = production.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });

        using var response = await client.GetAsync("/health");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual("ok", body.GetProperty("status").GetString());
    }

    private sealed class AuditLogProvider : ILoggerProvider
    {
        public ConcurrentQueue<(int Id, string Message)> Events { get; } = new();

        public ILogger CreateLogger(string categoryName) =>
            new AuditLogger(this, categoryName == "ItsmNc.Api.Authentication.AccessAudit");

        public void Dispose() { }

        private sealed class AuditLogger(AuditLogProvider provider, bool isAuditCategory) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => isAuditCategory;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
                Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (isAuditCategory)
                    provider.Events.Enqueue((eventId.Id, formatter(state, exception)));
            }
        }
    }
}
