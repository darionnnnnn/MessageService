using System.Net.Http.Json;
using MessageService.Options;
using MessageService.Web.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MessageService.Services;

/// <summary>
/// EdgeProxy 存活探測服務（單例）。
/// 當主機設定經由 EdgeProxy 對外連線時，定期探測 proxy 的存活狀態與行程啟動時間。
/// </summary>
public class EdgeProxyStatusProbe(
    IHttpClientFactory httpClientFactory,
    IOptionsMonitor<LineOptions> lineOptionsMonitor,
    TimeProvider timeProvider,
    ILogger<EdgeProxyStatusProbe> logger)
{
    private static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private readonly FailureLogThrottle _throttle = new(timeProvider);

    private DateTimeOffset? _lastProbeCompletedAt;
    private EdgeProxyStatus? _cachedStatus;

    /// <summary>
    /// 取得目前 EdgeProxy 狀態。
    /// 未使用 EdgeProxy 時直接回傳 NotApplicable；否則在 60 秒內回傳快取結果，逾期發動探測。
    /// </summary>
    public async Task<EdgeProxyStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var options = lineOptionsMonitor.CurrentValue;
        if (options.OutboundVia is not LineOutboundVia.EdgeProxy || string.IsNullOrWhiteSpace(options.OutboundProxyBaseUrl))
        {
            return EdgeProxyStatus.NotApplicable;
        }

        var now = timeProvider.GetUtcNow();
        if (_cachedStatus is not null && _lastProbeCompletedAt is { } last && now - last < CacheDuration)
        {
            return _cachedStatus;
        }

        await _semaphore.WaitAsync(cancellationToken);
        try
        {
            options = lineOptionsMonitor.CurrentValue;
            if (options.OutboundVia is not LineOutboundVia.EdgeProxy || string.IsNullOrWhiteSpace(options.OutboundProxyBaseUrl))
            {
                return EdgeProxyStatus.NotApplicable;
            }

            now = timeProvider.GetUtcNow();
            if (_cachedStatus is not null && _lastProbeCompletedAt is { } lastInLock && now - lastInLock < CacheDuration)
            {
                return _cachedStatus;
            }

            var status = await ProbeAsync(options.OutboundProxyBaseUrl, cancellationToken);
            _cachedStatus = status;
            _lastProbeCompletedAt = timeProvider.GetUtcNow();
            return status;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private async Task<EdgeProxyStatus> ProbeAsync(string outboundProxyBaseUrl, CancellationToken cancellationToken)
    {
        string? targetDescription = null;
        try
        {
            var client = httpClientFactory.CreateClient("edge-proxy-errors");
            var baseUri = HttpBaseAddress.Create(outboundProxyBaseUrl);
            var requestUri = new Uri(baseUri, "proxy-admin/errors");
            targetDescription = requestUri.ToString();

            using var response = await client.GetAsync(requestUri, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException(
                    $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}",
                    inner: null,
                    statusCode: response.StatusCode);
            }

            var data = await response.Content.ReadFromJsonAsync<ProxyAdminErrorsResponse>(cancellationToken: cancellationToken);
            if (data is null)
            {
                throw new InvalidOperationException("EdgeProxy 回應內容為空。");
            }

            if (_throttle.RecordSuccess())
            {
                logger.LogInformation("EdgeProxy 探測已恢復正常。");
            }

            return new EdgeProxyStatus(true, data.ProcessStartTimeUtc);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogFailure(ex, targetDescription ?? outboundProxyBaseUrl);
            return new EdgeProxyStatus(false, null);
        }
    }

    private void LogFailure(Exception ex, string target)
    {
        var decision = _throttle.RecordFailure();
        if (decision == FailureLogDecision.InitialFailure)
        {
            logger.LogWarning(ex,
                "EdgeProxy 探測失敗（目標 {Target}）：{FailureReason}；持續失敗期間這則告警每 10 分鐘最多再記一次。",
                target,
                OutboundFailureClassifier.Classify(ex, target));
        }
        else if (decision == FailureLogDecision.PeriodicFailure)
        {
            logger.LogWarning(
                "EdgeProxy 探測失敗（目標 {Target}，仍然失敗）：{FailureReason}",
                target,
                OutboundFailureClassifier.Classify(ex, target));
        }
    }
}
