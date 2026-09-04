namespace MessageService.Services;

/// <summary>
/// EdgeProxy 存活探測結果。
/// </summary>
/// <param name="Reachable">是否可連線至 EdgeProxy。null 代表本主機未使用 EdgeProxy（未配置或不需要）。</param>
/// <param name="ProcessStartedAt">EdgeProxy 遠端行程的啟動時間。探測失敗或未配置時為 null。</param>
public record EdgeProxyStatus(bool? Reachable, DateTimeOffset? ProcessStartedAt)
{
    /// <summary>
    /// 代表「這台沒有使用 EdgeProxy」，與「探測過但連不上」（<c>Reachable = false</c>）
    /// 是不同的狀態，畫面上要能分辨。
    /// </summary>
    public static readonly EdgeProxyStatus NotApplicable = new(null, null);
}
