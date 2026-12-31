using System.Diagnostics.CodeAnalysis;
using MessageService.Options;

namespace MessageService.Services;

/// <summary>組出具名 HttpClient 的 BaseAddress。
///
/// **一定要保留結尾斜線**：HttpClient 把相對位址（本專案一律用 "api/xxx" 這種不帶開頭斜線的
/// 寫法）依 RFC 3986 對 BaseAddress 做解析，而該規則會把基底最後一個「非目錄」路徑段換掉。
/// 站台部署在 IIS 子應用程式底下時（例如 http://host/MSLine），少了結尾斜線就會變成
/// http://host/api/xxx——子應用路徑整段消失、對方回 404，而錯誤訊息完全看不出原因。
/// 設定值有沒有寫斜線不該由使用者記得，在這裡統一補上。</summary>
public static class HttpBaseAddress
{
    /// <summary>診斷 log 要顯示「這次實際打向哪個 host」。走 EdgeProxy 時打的是 proxy，
    /// 不是 LINE 的網域——顯示 proxy 才能分辨「Edge 到 proxy 不通」與「proxy 到 LINE 不通」。
    /// 直連時的網域由呼叫端傳入（名稱查詢、媒體內容、貼圖各不同）。</summary>
    public static string ResolveOutboundHost(LineOptions? options, string directHost)
    {
        if (options?.OutboundVia is LineOutboundVia.EdgeProxy
            && !string.IsNullOrWhiteSpace(options.OutboundProxyBaseUrl))
        {
            return Create(options.OutboundProxyBaseUrl).Host;
        }

        return directHost;
    }

    /// <summary>值是 http/https 絕對位址才回傳 true，<paramref name="uri"/> 與 <see cref="Create"/> 的結果相同。</summary>
    public static bool TryCreateHttp(string baseUrl, [NotNullWhen(true)] out Uri? uri)
    {
        uri = Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var parsed)
            && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps)
                ? Create(baseUrl)
                : null;
        return uri is not null;
    }

    /// <summary>只供 log 顯示：解析不了就原樣印出。用不到這個網址的角色也會建立持有它的服務，
    /// 寫錯不能讓啟動失敗。</summary>
    public static string ForDisplay(string baseUrl, string relativePath) =>
        TryCreateHttp(baseUrl, out var uri) ? new Uri(uri, relativePath).ToString() : baseUrl;

    /// <inheritdoc cref="ForDisplay"/>
    public static string HostForDisplay(string baseUrl) =>
        TryCreateHttp(baseUrl, out var uri) ? uri.Host : baseUrl;

    public static Uri Create(string baseUrl)
    {
        var trimmed = baseUrl.Trim();

        // 帶 query／fragment 的基底位址本來就不該出現，補斜線只會更錯——原樣交給 Uri 判斷
        if (!trimmed.EndsWith('/') && !trimmed.Contains('?') && !trimmed.Contains('#'))
        {
            trimmed += "/";
        }

        return new Uri(trimmed);
    }
}
