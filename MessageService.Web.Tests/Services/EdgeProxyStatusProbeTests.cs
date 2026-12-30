using System.Net;
using System.Text;
using MessageService.Options;
using MessageService.Services;
using MessageService.Tests.TestSupport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MessageService.Web.Tests.Services;

public class EdgeProxyStatusProbeTests
{
    private sealed class FakeTimeProvider : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
        public void Advance(TimeSpan duration) => Now = Now.Add(duration);
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class TestCountingLogger : ILogger<EdgeProxyStatusProbe>
    {
        public int Warnings { get; private set; }
        public int Infos { get; private set; }
        public List<string> WarningMessages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings++;
                WarningMessages.Add(formatter(state, exception));
            }
            if (logLevel == LogLevel.Information) Infos++;
        }
    }

    [Fact]
    public async Task GetStatusAsync_OutboundViaNotEdgeProxy_ReturnsNotApplicableAndZeroHttpRequests()
    {
        var callCount = 0;
        var handler = new FakeHttpMessageHandler(_ =>
        {
            callCount++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var options = new LineOptions
        {
            OutboundVia = LineOutboundVia.Direct,
            OutboundProxyBaseUrl = "http://192.0.2.10/MSLine"
        };
        var probe = new EdgeProxyStatusProbe(
            new StubHttpClientFactory(handler),
            new FakeOptionsMonitor<LineOptions>(options),
            TimeProvider.System,
            NullLogger<EdgeProxyStatusProbe>.Instance);

        var status = await probe.GetStatusAsync(CancellationToken.None);

        Assert.Same(EdgeProxyStatus.NotApplicable, status);
        Assert.Null(status.Reachable);
        Assert.Null(status.ProcessStartedAt);
        Assert.Equal(0, callCount);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task GetStatusAsync_OutboundProxyBaseUrlBlank_ReturnsNotApplicableAndZeroHttpRequests(string? baseUrl)
    {
        var callCount = 0;
        var handler = new FakeHttpMessageHandler(_ =>
        {
            callCount++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var options = new LineOptions
        {
            OutboundVia = LineOutboundVia.EdgeProxy,
            OutboundProxyBaseUrl = baseUrl!
        };
        var probe = new EdgeProxyStatusProbe(
            new StubHttpClientFactory(handler),
            new FakeOptionsMonitor<LineOptions>(options),
            TimeProvider.System,
            NullLogger<EdgeProxyStatusProbe>.Instance);

        var status = await probe.GetStatusAsync(CancellationToken.None);

        Assert.Same(EdgeProxyStatus.NotApplicable, status);
        Assert.Null(status.Reachable);
        Assert.Null(status.ProcessStartedAt);
        Assert.Equal(0, callCount);
    }

    [Fact]
    public async Task GetStatusAsync_Success2xxWithProcessStartTime_ReturnsReachableTrueAndProcessStartedAt()
    {
        var startTime = new DateTimeOffset(2026, 9, 4, 8, 15, 30, TimeSpan.Zero);
        var responseJson = $$"""{"machineName":"proxy-alpha","processStartTimeUtc":"{{startTime:O}}","entries":[]}""";
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
        });
        var options = new LineOptions
        {
            OutboundVia = LineOutboundVia.EdgeProxy,
            OutboundProxyBaseUrl = "http://192.0.2.10/MSLine"
        };
        var probe = new EdgeProxyStatusProbe(
            new StubHttpClientFactory(handler),
            new FakeOptionsMonitor<LineOptions>(options),
            TimeProvider.System,
            NullLogger<EdgeProxyStatusProbe>.Instance);

        var status = await probe.GetStatusAsync(CancellationToken.None);

        Assert.True(status.Reachable);
        Assert.Equal(startTime, status.ProcessStartedAt);
    }

    [Fact]
    public async Task GetStatusAsync_NginxResponseWithoutProcessStartTime_ReturnsReachableTrueAndNull()
    {
        // nginx 前端沒有「行程啟動時間」可回（內容見 deploy/nginx/conf/ms/line-direct.conf）。
        // 不可以因此顯示成西元 1 年
        const string responseJson = """{"machineName":"nginx (see logs/error.log on that host)","entries":[]}""";
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
        });
        var options = new LineOptions
        {
            OutboundVia = LineOutboundVia.EdgeProxy,
            OutboundProxyBaseUrl = "http://192.0.2.10/MSLine"
        };
        var probe = new EdgeProxyStatusProbe(
            new StubHttpClientFactory(handler),
            new FakeOptionsMonitor<LineOptions>(options),
            TimeProvider.System,
            NullLogger<EdgeProxyStatusProbe>.Instance);

        var status = await probe.GetStatusAsync(CancellationToken.None);

        Assert.True(status.Reachable);
        Assert.Null(status.ProcessStartedAt);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task GetStatusAsync_Non2xx_ReturnsReachableFalseAndProcessStartedAtNull(HttpStatusCode statusCode)
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(statusCode));
        var options = new LineOptions
        {
            OutboundVia = LineOutboundVia.EdgeProxy,
            OutboundProxyBaseUrl = "http://192.0.2.10/MSLine"
        };
        var probe = new EdgeProxyStatusProbe(
            new StubHttpClientFactory(handler),
            new FakeOptionsMonitor<LineOptions>(options),
            TimeProvider.System,
            NullLogger<EdgeProxyStatusProbe>.Instance);

        var status = await probe.GetStatusAsync(CancellationToken.None);

        Assert.False(status.Reachable);
        Assert.Null(status.ProcessStartedAt);
    }

    [Fact]
    public async Task GetStatusAsync_ConnectionException_ReturnsReachableFalseAndDoesNotThrow()
    {
        var handler = new FakeHttpMessageHandler(_ => throw new HttpRequestException("Connection refused"));
        var options = new LineOptions
        {
            OutboundVia = LineOutboundVia.EdgeProxy,
            OutboundProxyBaseUrl = "http://192.0.2.10/MSLine"
        };
        var probe = new EdgeProxyStatusProbe(
            new StubHttpClientFactory(handler),
            new FakeOptionsMonitor<LineOptions>(options),
            TimeProvider.System,
            NullLogger<EdgeProxyStatusProbe>.Instance);

        var status = await probe.GetStatusAsync(CancellationToken.None);

        Assert.False(status.Reachable);
        Assert.Null(status.ProcessStartedAt);
    }

    [Fact]
    public async Task GetStatusAsync_Caching_Within60SecondsReturnsCachedResult_After60SecondsProbesAgain()
    {
        var callCount = 0;
        var time = new FakeTimeProvider { Now = DateTimeOffset.UnixEpoch };
        var startTime = new DateTimeOffset(2026, 9, 4, 8, 0, 0, TimeSpan.Zero);
        var responseJson = $$"""{"machineName":"proxy-alpha","processStartTimeUtc":"{{startTime:O}}","entries":[]}""";
        var handler = new FakeHttpMessageHandler(_ =>
        {
            callCount++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
        });
        var options = new LineOptions
        {
            OutboundVia = LineOutboundVia.EdgeProxy,
            OutboundProxyBaseUrl = "http://192.0.2.10/MSLine"
        };
        var probe = new EdgeProxyStatusProbe(
            new StubHttpClientFactory(handler),
            new FakeOptionsMonitor<LineOptions>(options),
            time,
            NullLogger<EdgeProxyStatusProbe>.Instance);

        // 第 1 次呼叫：發出請求
        var status1 = await probe.GetStatusAsync(CancellationToken.None);
        Assert.True(status1.Reachable);
        Assert.Equal(1, callCount);

        // 推進 30 秒後第 2 次呼叫（在 60 秒快取內）：回傳快取結果，未發出新請求
        time.Advance(TimeSpan.FromSeconds(30));
        var status2 = await probe.GetStatusAsync(CancellationToken.None);
        Assert.True(status2.Reachable);
        Assert.Equal(1, callCount);

        // 再推進 31 秒（累計 61 秒，已逾 60 秒）後第 3 次呼叫：發出第 2 次請求
        time.Advance(TimeSpan.FromSeconds(31));
        var status3 = await probe.GetStatusAsync(CancellationToken.None);
        Assert.True(status3.Reachable);
        Assert.Equal(2, callCount);
    }

    [Fact]
    public async Task GetStatusAsync_HttpClientTimeout_IsTreatedAsFailureNotCancelled()
    {
        var handler = new FakeHttpMessageHandler(_ => throw new TaskCanceledException("timeout", new TimeoutException()));
        var options = new LineOptions
        {
            OutboundVia = LineOutboundVia.EdgeProxy,
            OutboundProxyBaseUrl = "http://192.0.2.10/MSLine"
        };
        var probe = new EdgeProxyStatusProbe(
            new StubHttpClientFactory(handler),
            new FakeOptionsMonitor<LineOptions>(options),
            TimeProvider.System,
            NullLogger<EdgeProxyStatusProbe>.Instance);

        var status = await probe.GetStatusAsync(CancellationToken.None);

        Assert.False(status.Reachable);
        Assert.Null(status.ProcessStartedAt);
    }

    [Fact]
    public async Task GetStatusAsync_CallerCancelled_ThrowsOperationCanceledException()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var options = new LineOptions
        {
            OutboundVia = LineOutboundVia.EdgeProxy,
            OutboundProxyBaseUrl = "http://192.0.2.10/MSLine"
        };
        var probe = new EdgeProxyStatusProbe(
            new StubHttpClientFactory(handler),
            new FakeOptionsMonitor<LineOptions>(options),
            TimeProvider.System,
            NullLogger<EdgeProxyStatusProbe>.Instance);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe.GetStatusAsync(cts.Token));
    }

    [Fact]
    public async Task GetStatusAsync_FailureLogThrottling_LogsWarningOnceThenTenMinutesLaterAndLogsInfoOnRecovery()
    {
        var time = new FakeTimeProvider { Now = DateTimeOffset.UnixEpoch };
        var logger = new TestCountingLogger();
        var shouldFail = true;
        var startTime = new DateTimeOffset(2026, 9, 4, 8, 0, 0, TimeSpan.Zero);
        var okJson = $$"""{"machineName":"proxy-alpha","processStartTimeUtc":"{{startTime:O}}","entries":[]}""";
        var handler = new FakeHttpMessageHandler(_ =>
        {
            if (shouldFail)
            {
                return new HttpResponseMessage(HttpStatusCode.BadGateway);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(okJson, Encoding.UTF8, "application/json")
            };
        });
        var options = new LineOptions
        {
            OutboundVia = LineOutboundVia.EdgeProxy,
            OutboundProxyBaseUrl = "http://192.0.2.10/MSLine"
        };
        var probe = new EdgeProxyStatusProbe(
            new StubHttpClientFactory(handler),
            new FakeOptionsMonitor<LineOptions>(options),
            time,
            logger);

        // 第一次失敗：記 1 則 Warning
        await probe.GetStatusAsync(CancellationToken.None);
        Assert.Equal(1, logger.Warnings);

        // 推進 65 秒（超過快取 60 秒，但未達 10 分鐘節流）：探測再次失敗，但不應多記 Warning
        time.Advance(TimeSpan.FromSeconds(65));
        await probe.GetStatusAsync(CancellationToken.None);
        Assert.Equal(1, logger.Warnings);

        // 推進至累計 11 分鐘：再次探測失敗，記第 2 則 Warning
        time.Advance(TimeSpan.FromMinutes(10));
        await probe.GetStatusAsync(CancellationToken.None);
        Assert.Equal(2, logger.Warnings);

        // 恢復正常（超過快取 60 秒後探測成功）：記 1 則 Information
        shouldFail = false;
        time.Advance(TimeSpan.FromSeconds(65));
        var okStatus = await probe.GetStatusAsync(CancellationToken.None);
        Assert.True(okStatus.Reachable);
        Assert.Equal(1, logger.Infos);

        // 再次成功（超過快取後）：不記任何 log
        time.Advance(TimeSpan.FromSeconds(65));
        await probe.GetStatusAsync(CancellationToken.None);
        Assert.Equal(1, logger.Infos);
        Assert.Equal(2, logger.Warnings);
    }
}
