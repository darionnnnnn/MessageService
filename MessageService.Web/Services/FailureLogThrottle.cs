namespace MessageService.Services;

/// <summary>
/// 失敗告警判定結果。
/// </summary>
public enum FailureLogDecision
{
    /// <summary>節流中，不需記錄告警。</summary>
    None,

    /// <summary>由成功轉為失敗（或初次失敗），需記錄完整告警。</summary>
    InitialFailure,

    /// <summary>持續失敗且距離上次記錄已達節流間隔（10 分鐘），需記錄摘要告警。</summary>
    PeriodicFailure
}

/// <summary>
/// 失敗告警記錄節流器。
/// 負責判定「這次要不要記 log」，不負責實際寫 log。
/// 規則：轉為失敗時記一次、持續失敗期間每 10 分鐘最多再記一次；由失敗恢復成功時記一次。
///
/// 為什麼需要節流：有些對外呼叫的失敗是**穩態**而不是異常。單向防火牆拓撲（只開通
/// core→edge）下 Edge 送不到心跳就是這種情況，每個週期噴一次完整堆疊，一天就是上千筆
/// 雜訊，真正的問題反而被埋掉。EdgeProxy 探測同理（proxy 停機期間每分鐘一次）。
/// </summary>
public sealed class FailureLogThrottle(TimeProvider timeProvider)
{
    private static readonly TimeSpan ThrottleInterval = TimeSpan.FromMinutes(10);
    private readonly object _lock = new();
    private DateTimeOffset? _lastFailureLogAt;
    private bool _failing;

    /// <summary>
    /// 記錄一次失敗並回傳告警判定。
    /// </summary>
    public FailureLogDecision RecordFailure()
    {
        lock (_lock)
        {
            var now = timeProvider.GetUtcNow();
            if (!_failing)
            {
                _failing = true;
                _lastFailureLogAt = now;
                return FailureLogDecision.InitialFailure;
            }

            if (_lastFailureLogAt is { } last && now - last >= ThrottleInterval)
            {
                _lastFailureLogAt = now;
                return FailureLogDecision.PeriodicFailure;
            }

            return FailureLogDecision.None;
        }
    }

    /// <summary>
    /// 記錄一次成功。若先前處於失敗狀態，重設內部失敗狀態並回傳 true（代表剛自失敗恢復）；
    /// 若先前並未失敗，回傳 false。
    /// </summary>
    public bool RecordSuccess()
    {
        lock (_lock)
        {
            if (_failing)
            {
                _failing = false;
                _lastFailureLogAt = null;
                return true;
            }

            return false;
        }
    }
}
