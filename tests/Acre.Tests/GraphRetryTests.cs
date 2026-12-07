using System.Net;
using System.Text;
using Acre.Data;
using Acre.Directory;
using Acre.Infrastructure;
using Acre.Localization;
using Microsoft.AspNetCore.DataProtection;
using Xunit;

namespace Acre.Tests;

/// <summary>A Graph request that times out, loses its connection or meets a gateway error is tried again before it fails a sync.</summary>
public sealed class GraphRetryTests
{
    private const string User = "11111111-2222-3333-4444-555555555555";
    private readonly SecretBox secrets = new(new EphemeralDataProtectionProvider());

    /// <summary>Answers the token request, then fails the Graph request a set number of times before answering it.</summary>
    private sealed class FlakyGraph(params Func<HttpResponseMessage>[] failures) : HttpMessageHandler, IHttpClientFactory
    {
        public int GraphRequests;

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "login.microsoftonline.com")
                return Task.FromResult(Json("""{"access_token":"graph-token","expires_in":3600}"""));
            var attempt = GraphRequests++;
            return attempt < failures.Length
                ? Task.FromResult(failures[attempt]())
                : Task.FromResult(Json($$"""{"id":"{{User}}","accountEnabled":true,"mail":"max@example.test"}"""));
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    /// <summary>Lets the pauses between retries pass at once.</summary>
    private sealed class InstantTime : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, dueTime == Timeout.InfiniteTimeSpan ? dueTime : TimeSpan.Zero, period);
    }

    private static HttpResponseMessage TimedOut() => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.");
    private static HttpResponseMessage Dropped() => throw new HttpRequestException("Connection reset by peer");
    private static HttpResponseMessage Gateway() => new(HttpStatusCode.GatewayTimeout);

    private DirectorySource Source() => new()
    {
        Id = 3, Kind = DirectoryKind.Entra, Name = "tenant", TenantId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
        ClientId = "ffffffff-0000-1111-2222-333333333333", Secret = secrets.Protect("client-secret")
    };

    [Fact]
    public async Task Two_transient_failures_are_retried_and_the_third_one_fails()
    {
        var time = new InstantTime();
        var flaky = new FlakyGraph(TimedOut, Dropped);
        var owner = await new EntraConnector(flaky, secrets, time, new GraphThrottle(time)).LookupOwnerAsync(Source(), User, CancellationToken.None);
        Assert.Equal((OwnerStatus.Enabled, "max@example.test"), (owner.Status, owner.Address));
        Assert.Equal(3, flaky.GraphRequests);

        var broken = new FlakyGraph(Gateway, TimedOut, TimedOut);
        var failure = await Assert.ThrowsAsync<DirectoryFailure>(() =>
            new EntraConnector(broken, secrets, time, new GraphThrottle(time)).LookupOwnerAsync(Source(), User, CancellationToken.None));
        Assert.True(Msg.TryDecode(failure.Message, out var message));
        Assert.Equal("graph.timeout", message!.Key);
        Assert.Equal(3, broken.GraphRequests);
    }
}
