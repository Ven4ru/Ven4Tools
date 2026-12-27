using System.Net;
using System.Net.Http;
using Ven4Tools.Services;

namespace Ven4Tools.Tests;

public class StatisticsDeliveryTests
{
    private sealed class Stub(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
        {
            Calls++;
            return send(req, token);
        }
    }

    private const string Body = "{\"consent\":\"2026-12-16.1\",\"app\":\"vlc\"}";
    private readonly List<string> notes = new();
    private readonly List<double> pauses = new();

    private async Task Run(Stub stub, Func<bool>? allowed = null, CancellationToken token = default,
        Func<TimeSpan,CancellationToken,Task>? wait = null)
    {
        using var client = new HttpClient(stub);
        await InstallStatistics.DeliverAsync(client, Body, allowed ?? (() => true), notes.Add,
            wait ?? ((delay, _) => { pauses.Add(delay.TotalSeconds); return Task.CompletedTask; }), token);
    }

    [Fact]
    public async Task RecreatesBodyAndStopsAfterAcceptance()
    {
        var codes = new Queue<int>(new[] { 503, 429, 204 });
        var stub = new Stub(async (req, token) =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("https://ven4tools.ru/api/install-stat.php", req.RequestUri!.AbsoluteUri);
            Assert.Equal(Body, await req.Content!.ReadAsStringAsync(token));
            return new HttpResponseMessage((HttpStatusCode)codes.Dequeue());
        });
        await Run(stub);
        Assert.Equal(3, stub.Calls);
        Assert.Equal(new double[] {1,3}, pauses);
        Assert.Equal("ok", notes.Last());
    }

    [Theory]
    [InlineData(400)]
    [InlineData(403)]
    [InlineData(422)]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(504)]
    public async Task NoReplayAfterRejectionOrAmbiguousServerError(int code)
    {
        var stub = new Stub((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)code)));
        await Run(stub);
        Assert.Equal(code.ToString(),notes.Last());
        Assert.Equal(1, stub.Calls);
    }

    [Fact]
    public async Task LostResponseDoesNotDuplicate()
    {
        var stub = new Stub(async (req, token) =>
        {
            await req.Content!.CopyToAsync(System.IO.Stream.Null, token);
            throw new HttpRequestException("private details");
        });
        await Run(stub);
        Assert.Equal(1, stub.Calls);
        Assert.Equal("unknown", notes.Last());
        Assert.DoesNotContain("private", string.Join("",notes));
    }

    [Fact]
    public async Task BoundedBeforeBody()
    {
        var stub = new Stub((_,_) => throw new HttpRequestException(HttpRequestError.NameResolutionError));
        await Run(stub);
        Assert.Equal(3,stub.Calls);
        Assert.Equal("network",notes.Last());
    }

    [Fact]
    public async Task NeverRetriesTlsFailure()
    {
        var stub = new Stub((_,_) => throw new HttpRequestException(HttpRequestError.SecureConnectionError));
        await Run(stub);
        Assert.Equal(1,stub.Calls);
        Assert.Equal("tls",notes.Last());
    }

    [Fact]
    public async Task ChecksPermissionAgainAfterPause()
    {
        bool enabled = true;
        var stub = new Stub((_,_) => throw new HttpRequestException());
        await Run(stub, () => enabled, wait: (_,_) => { enabled=false; return Task.CompletedTask; });
        Assert.Equal(1,stub.Calls);
        Assert.Equal("blocked",notes.Last());
    }

    [Fact]
    public async Task RevokedAttemptCannotResumeOnRegrant()
    {
        using var session = new CancellationTokenSource();
        var stub = new Stub((_,_) => throw new HttpRequestException());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(stub, token: session.Token,
            wait: (_,_) => { session.Cancel(); return Task.CompletedTask; }));
        Assert.Equal(1,stub.Calls);
    }

    [Fact]
    public async Task RevocationCancelsActiveRequest()
    {
        using var session = new CancellationTokenSource();
        var stub = new Stub(async (_,token) =>
        {
            session.Cancel();
            await Task.Delay(TimeSpan.FromSeconds(1),token);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(stub, token: session.Token));
        Assert.Equal(1,stub.Calls);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(202)]
    [InlineData(301)]
    [InlineData(307)]
    [InlineData(308)]
    [InlineData(401)]
    [InlineData(408)]
    [InlineData(413)]
    [InlineData(500)]
    [InlineData(429)]
    [InlineData(503)]
    public async Task OnlyExpectedCodesAreRetried(int code)
    {
        var stub = new Stub((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)code)));
        await Run(stub);
        Assert.Equal(code is 429 or 503 ? 3 : 1, stub.Calls);
        Assert.Equal(code.ToString(), notes.Last());
    }

    [Theory]
    [InlineData(429)]
    [InlineData(503)]
    public async Task NoImmediateRetryWhenServerRequestsDelay(int code)
    {
        var stub = new Stub((_, _) =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)code);
            response.Headers.RetryAfter = new(TimeSpan.FromMinutes(10));
            return Task.FromResult(response);
        });
        await Run(stub);
        Assert.Empty(pauses);
        Assert.Equal(code.ToString(), notes.Last());
    }

    [Fact]
    public async Task PermissionLostBeforeSerializationWritesNothing()
    {
        bool enabled = true;
        using var buffer = new System.IO.MemoryStream();
        var stub = new Stub(async (req, token) =>
        {
            enabled = false;
            await req.Content!.CopyToAsync(buffer, token);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        await Run(stub, () => enabled);
        Assert.Equal(0, buffer.Length);
        Assert.Equal("blocked", notes.Last());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TimeoutCanOnlyBeRepeatedBeforeBody(bool written)
    {
        var stub = new Stub(async (req, token) =>
        {
            if (written) await req.Content!.ReadAsStringAsync(token);
            throw new TaskCanceledException();
        });
        await Run(stub);
        Assert.Equal(written ? 1 : 3, stub.Calls);
        Assert.Equal(written ? "unknown" : "network", notes.Last());
    }

    [Fact]
    public void EditorialOrderUsesKnownCatalogIds()
    {
        string[] ids = { "google-chrome", "yandex-browser", "adobe-acrobat-reader", "winrar" };
        for (int i = 0; i < ids.Length; i++)
        {
            Assert.NotNull(InstallStatistics.Payload(ids[i]));
            Assert.Equal(i, PopularApps.Rank(ids[i]));
        }
    }
}
