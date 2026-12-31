using System.Net;
using System.Net.Http.Headers;
using MessageService.Options;
using MessageService.Services;
using MessageService.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MessageService.Web.Tests.Services;

public class LineProfileClientTests
{
    private static IOptionsMonitor<LineOptions> CreateOptions(LineOptions? options = null) => 
        new FakeOptionsMonitor<LineOptions>(options ?? new LineOptions { ChannelAccessToken = "test-token" });

    [Fact]
    public async Task GetGroupSummaryAsync_MakesSingleHttpRequest_ReturnsSummaryWithoutPictureOrMemberCount()
    {
        var requests = new List<HttpRequestMessage>();
        var handler = new FakeHttpMessageHandler(req =>
        {
            requests.Add(req);
            if (req.RequestUri!.AbsolutePath.Contains("/v2/bot/group/123/summary"))
            {
                var content = new StringContent("""{"groupId":"123", "groupName":"Test Group", "pictureUrl":"https://example.com/pic.jpg"}""");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var factory = new FakeHttpClientFactory(handler);
        var client = new LineProfileClient(factory, CreateOptions(), NullLogger<LineProfileClient>.Instance);

        var result = await client.GetGroupSummaryAsync("123", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("123", result.GroupId);
        Assert.Equal("Test Group", result.GroupName);
        Assert.Equal("https://example.com/pic.jpg", result.PictureUrl);
        Assert.Null(result.PictureBytes);
        Assert.Null(result.PictureContentType);
        Assert.False(result.PictureDownloadFailed);
        Assert.False(result.PicturePermanentlyUnavailable);
        Assert.Null(result.MemberCount);

        Assert.Single(requests);
        Assert.Contains("summary", requests[0].RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task GetGroupSummaryAsync_WhenNotFound_ReturnsNull()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var factory = new FakeHttpClientFactory(handler);
        var client = new LineProfileClient(factory, CreateOptions(), NullLogger<LineProfileClient>.Instance);

        var result = await client.GetGroupSummaryAsync("123", CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task GetGroupMemberProfileAsync_MakesSingleHttpRequest_ReturnsProfileWithoutPicture()
    {
        var requests = new List<HttpRequestMessage>();
        var handler = new FakeHttpMessageHandler(req =>
        {
            requests.Add(req);
            if (req.RequestUri!.AbsolutePath.Contains("/v2/bot/group/123/member/u123"))
            {
                var content = new StringContent("""{"userId":"u123", "displayName":"Test User", "pictureUrl":"https://example.com/member.jpg"}""");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var factory = new FakeHttpClientFactory(handler);
        var client = new LineProfileClient(factory, CreateOptions(), NullLogger<LineProfileClient>.Instance);

        var result = await client.GetGroupMemberProfileAsync("123", "u123", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("u123", result.UserId);
        Assert.Equal("Test User", result.DisplayName);
        Assert.Equal("https://example.com/member.jpg", result.PictureUrl);
        Assert.Null(result.PictureBytes);
        Assert.Null(result.PictureContentType);
        Assert.False(result.PictureDownloadFailed);
        Assert.False(result.PicturePermanentlyUnavailable);

        Assert.Single(requests);
        Assert.Contains("member", requests[0].RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task GetGroupMemberProfileAsync_WhenNotFound_ReturnsNull()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var factory = new FakeHttpClientFactory(handler);
        var client = new LineProfileClient(factory, CreateOptions(), NullLogger<LineProfileClient>.Instance);

        var result = await client.GetGroupMemberProfileAsync("123", "u123", CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task DownloadPictureAsync_SamePictureUrlAndHasPicture_MakesZeroHttpRequestsAndReturnsNotAttempted()
    {
        var callCount = 0;
        var handler = new FakeHttpMessageHandler(req =>
        {
            callCount++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
        });

        var factory = new FakeHttpClientFactory(handler);
        var client = new LineProfileClient(factory, CreateOptions(), NullLogger<LineProfileClient>.Instance);

        var result = await client.DownloadPictureAsync("https://example.com/pic.jpg", "https://example.com/pic.jpg", true, CancellationToken.None);

        Assert.Equal(0, callCount);
        Assert.Equal(ProfilePictureFetch.NotAttempted, result);
    }

    [Fact]
    public async Task DownloadPictureAsync_NullPictureUrl_SkipsDownload()
    {
        var callCount = 0;
        var handler = new FakeHttpMessageHandler(req =>
        {
            callCount++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
        });

        var factory = new FakeHttpClientFactory(handler);
        var client = new LineProfileClient(factory, CreateOptions(), NullLogger<LineProfileClient>.Instance);

        var result = await client.DownloadPictureAsync(null, "https://example.com/pic.jpg", true, CancellationToken.None);

        Assert.Equal(0, callCount);
        Assert.Equal(ProfilePictureFetch.NotAttempted, result);
    }

    [Fact]
    public async Task DownloadPictureAsync_WhenValidPictureUrl_DownloadsPicture()
    {
        var pictureBytes = new byte[] { 1, 2, 3 };
        var handler = new FakeHttpMessageHandler(req =>
        {
            if (req.RequestUri!.ToString() == "https://example.com/pic.jpg")
            {
                var content = new ByteArrayContent(pictureBytes);
                content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var factory = new FakeHttpClientFactory(handler);
        var client = new LineProfileClient(factory, CreateOptions(), NullLogger<LineProfileClient>.Instance);

        var result = await client.DownloadPictureAsync("https://example.com/pic.jpg", null, false, CancellationToken.None);

        Assert.Equal(pictureBytes, result.Bytes);
        Assert.Equal("image/jpeg", result.ContentType);
        Assert.False(result.TransientFailure);
        Assert.False(result.PermanentlyUnavailable);
    }

    [Fact]
    public async Task DownloadPictureAsync_WhenServerFails_ReportsTransientFailure()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            if (req.RequestUri!.ToString() == "https://example.com/pic.jpg")
            {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var factory = new FakeHttpClientFactory(handler);
        var client = new LineProfileClient(factory, CreateOptions(), NullLogger<LineProfileClient>.Instance);

        var result = await client.DownloadPictureAsync("https://example.com/pic.jpg", null, false, CancellationToken.None);

        Assert.Null(result.Bytes);
        Assert.Null(result.ContentType);
        Assert.True(result.TransientFailure);
        Assert.False(result.PermanentlyUnavailable);
    }

    [Fact]
    public async Task DownloadPictureAsync_WhenBadGateway_ReportsTransientFailure()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            if (req.RequestUri!.ToString() == "https://example.com/member.jpg")
            {
                return new HttpResponseMessage(HttpStatusCode.BadGateway);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var factory = new FakeHttpClientFactory(handler);
        var client = new LineProfileClient(factory, CreateOptions(), NullLogger<LineProfileClient>.Instance);

        var result = await client.DownloadPictureAsync("https://example.com/member.jpg", null, false, CancellationToken.None);

        Assert.Null(result.Bytes);
        Assert.Null(result.ContentType);
        Assert.True(result.TransientFailure);
        Assert.False(result.PermanentlyUnavailable);
    }

    [Fact]
    public async Task DownloadPictureAsync_PictureTooLarge_ReportsPermanentlyUnavailable()
    {
        // 過大的圖重試多少次都一樣，必須回報成「永久不可得」——回報成暫時失敗的話，
        // staleness 的缺圖條件會讓同一張圖被無限期地每 10 分鐘重抓
        var handler = new FakeHttpMessageHandler(request =>
        {
            var oversized = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[16])
            };
            oversized.Content.Headers.ContentLength = LineProfileClient.MaxImageSize + 1;
            return oversized;
        });

        var client = new LineProfileClient(
            new FakeHttpClientFactory(handler), CreateOptions(), NullLogger<LineProfileClient>.Instance);

        var result = await client.DownloadPictureAsync("https://profile.line-scdn.net/big.png", null, false, CancellationToken.None);

        Assert.Null(result.Bytes);
        Assert.True(result.PermanentlyUnavailable);
        Assert.False(result.TransientFailure);
    }

    [Fact]
    public async Task DownloadPictureAsync_PictureNotFound_ReportsPermanentlyUnavailable()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        var client = new LineProfileClient(
            new FakeHttpClientFactory(handler), CreateOptions(), NullLogger<LineProfileClient>.Instance);

        var result = await client.DownloadPictureAsync("https://profile.line-scdn.net/gone.png", null, false, CancellationToken.None);

        Assert.True(result.PermanentlyUnavailable);
        Assert.False(result.TransientFailure);
    }

    [Fact]
    public async Task DownloadPictureAsync_PictureConnectionFails_ReportsTransientFailure()
    {
        // 連不上是暫時性的（防火牆修好就會成功），必須維持重試路徑
        var handler = new FakeHttpMessageHandler(_ =>
        {
            throw new HttpRequestException("connection refused",
                new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused));
        });

        var client = new LineProfileClient(
            new FakeHttpClientFactory(handler), CreateOptions(), NullLogger<LineProfileClient>.Instance);

        var result = await client.DownloadPictureAsync("https://profile.line-scdn.net/pic.png", null, false, CancellationToken.None);

        Assert.True(result.TransientFailure);
        Assert.False(result.PermanentlyUnavailable);
    }

    [Fact]
    public async Task DownloadPictureAsync_HotReloads_WhenOptionsChange()
    {
        var monitor = new FakeOptionsMonitor<LineOptions>(new LineOptions
        {
            OutboundVia = LineOutboundVia.Direct
        });

        var requestedUrls = new List<string>();
        var handler = new FakeHttpMessageHandler(req =>
        {
            requestedUrls.Add(req.RequestUri!.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        });

        var factory = new FakeHttpClientFactory(handler);
        var client = new LineProfileClient(factory, monitor, NullLogger<LineProfileClient>.Instance);

        // 1. Direct -> requests original picture URL directly
        await client.DownloadPictureAsync("https://profile.line-scdn.net/pic.jpg", null, false, CancellationToken.None);
        Assert.Contains("https://profile.line-scdn.net/pic.jpg", requestedUrls);

        // 2. Change to EdgeProxy
        requestedUrls.Clear();
        monitor.CurrentValue = new LineOptions
        {
            OutboundVia = LineOutboundVia.EdgeProxy,
            OutboundProxyBaseUrl = "https://proxy.example/MSLine/"
        };

        await client.DownloadPictureAsync("https://profile.line-scdn.net/pic.jpg", null, false, CancellationToken.None);
        Assert.Contains("https://proxy.example/MSLine/line/image/profile.line-scdn.net/pic.jpg", requestedUrls);

        // 3. Change back to Direct
        requestedUrls.Clear();
        monitor.CurrentValue = new LineOptions
        {
            OutboundVia = LineOutboundVia.Direct
        };

        await client.DownloadPictureAsync("https://profile.line-scdn.net/pic.jpg", null, false, CancellationToken.None);
        Assert.Contains("https://profile.line-scdn.net/pic.jpg", requestedUrls);
    }

    [Fact]
    public async Task DownloadPictureAsync_DirectWithMalformedProxyUrl_StillDownloadsDirectly()
    {
        var requestedUrls = new List<string>();
        var handler = new FakeHttpMessageHandler(req =>
        {
            requestedUrls.Add(req.RequestUri!.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        });
        var client = new LineProfileClient(
            new FakeHttpClientFactory(handler),
            CreateOptions(new LineOptions { OutboundVia = LineOutboundVia.Direct, OutboundProxyBaseUrl = "192.0.2.10/x" }),
            NullLogger<LineProfileClient>.Instance);

        await client.DownloadPictureAsync("https://profile.line-scdn.net/pic.jpg", null, false, CancellationToken.None);

        Assert.Equal(["https://profile.line-scdn.net/pic.jpg"], requestedUrls);
    }

    [Fact]
    public async Task DownloadPictureAsync_PictureOversizedWithoutContentLength_ReportsPermanentlyUnavailable()
    {
        // LINE 回應若未帶 Content-Length，但在 ReadAsByteArrayAsync 讀取後發現超過 MaxImageSize，
        // 必須判定為 Permanent 永久失敗，避免無限期重抓
        var handler = new FakeHttpMessageHandler(request =>
        {
            var oversized = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[LineProfileClient.MaxImageSize + 10])
            };
            oversized.Content.Headers.ContentLength = null; // 刻意不帶 Content-Length
            return oversized;
        });

        var client = new LineProfileClient(
            new FakeHttpClientFactory(handler), CreateOptions(), NullLogger<LineProfileClient>.Instance);

        var result = await client.DownloadPictureAsync("https://profile.line-scdn.net/chunked-big.png", null, false, CancellationToken.None);

        Assert.Null(result.Bytes);
        Assert.True(result.PermanentlyUnavailable);
        Assert.False(result.TransientFailure);
    }

    [Fact]
    public async Task DownloadPictureAsync_PictureBufferOverflow_ReportsPermanentlyUnavailable()
    {
        // 即使留有餘量，若圖檔遠大於 MaxResponseContentBufferSize 導致 HttpClient 噴出緩衝溢位例外，
        // 亦必須正確判定為 Permanent 永久失敗
        var handler = new FakeHttpMessageHandler(request =>
        {
            throw new HttpRequestException(
                HttpRequestError.ConfigurationLimitExceeded,
                "Cannot write more bytes to the buffer than the configured maximum buffer size: 2098176.");
        });

        var client = new LineProfileClient(
            new FakeHttpClientFactory(handler), CreateOptions(), NullLogger<LineProfileClient>.Instance);

        var result = await client.DownloadPictureAsync("https://profile.line-scdn.net/huge.png", null, false, CancellationToken.None);

        Assert.Null(result.Bytes);
        Assert.True(result.PermanentlyUnavailable);
        Assert.False(result.TransientFailure);
    }

    [Fact]
    public async Task DownloadPictureAsync_PictureHttpClientTimeout_ReportsTransientFailure()
    {
        // HttpClient 逾時實際上丟的是 TaskCanceledException（OperationCanceledException 的子類），
        // 而不是 HttpRequestException。若 catch 無條件重拋 OperationCanceledException，
        // 這條路徑會讓一次逾時把整個群組刷新中斷、名稱也寫不進去——判斷依據必須看取消權杖
        var handler = new FakeHttpMessageHandler(request =>
        {
            throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout",
                new TimeoutException());
        });

        var client = new LineProfileClient(
            new FakeHttpClientFactory(handler), CreateOptions(), NullLogger<LineProfileClient>.Instance);

        var result = await client.DownloadPictureAsync("https://profile.line-scdn.net/timeout.png", null, false, CancellationToken.None);

        Assert.True(result.TransientFailure);
        Assert.False(result.PermanentlyUnavailable);
    }

    [Fact]
    public async Task DownloadPictureAsync_PictureTimeout_ReportsTransientFailure()
    {
        // 連線逾時屬於暫時性網路問題，必須維持 TransientFailure
        var handler = new FakeHttpMessageHandler(request =>
        {
            throw new HttpRequestException("The request was canceled due to the configured HttpClient.Timeout",
                new TimeoutException());
        });

        var client = new LineProfileClient(
            new FakeHttpClientFactory(handler), CreateOptions(), NullLogger<LineProfileClient>.Instance);

        var result = await client.DownloadPictureAsync("https://profile.line-scdn.net/timeout.png", null, false, CancellationToken.None);

        Assert.True(result.TransientFailure);
        Assert.False(result.PermanentlyUnavailable);
    }

    [Fact]
    public async Task GetGroupMemberCountAsync_WhenCountEndpointSucceeds_ReturnsCount()
    {
        var handler = new FakeHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("/v2/bot/group/G1/members/count"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"count":42}""")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var client = new LineProfileClient(
            new FakeHttpClientFactory(handler), CreateOptions(), NullLogger<LineProfileClient>.Instance);

        var count = await client.GetGroupMemberCountAsync("G1", CancellationToken.None);

        Assert.Equal(42, count);
    }

    [Fact]
    public async Task GetGroupMemberCountAsync_WhenMemberCountEndpointFails_ReturnsNull()
    {
        var handler = new FakeHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("/v2/bot/group/G1/members/count"))
            {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var client = new LineProfileClient(
            new FakeHttpClientFactory(handler), CreateOptions(), NullLogger<LineProfileClient>.Instance);

        var count = await client.GetGroupMemberCountAsync("G1", CancellationToken.None);

        Assert.Null(count);
    }
}
