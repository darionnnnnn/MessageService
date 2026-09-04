namespace MessageService.Models;

/// <summary>檢視端規則的種類列舉。</summary>
public enum ViewerRuleKind
{
    /// <summary>高亮關鍵字：命中關鍵字的訊息以醒目樣式顯示。</summary>
    HighlightKeyword = 0,

    /// <summary>高亮人員：特定發言人員的訊息以醒目樣式顯示。</summary>
    HighlightUser = 1,

    /// <summary>合併關鍵字：連續命中同一關鍵字的訊息收成一列。</summary>
    MergeKeyword = 2,

    /// <summary>隱藏關鍵字：命中關鍵字的訊息在檢視端隱藏。</summary>
    HideKeyword = 3,

    /// <summary>隱藏人員：特定發言人員的訊息在檢視端隱藏。</summary>
    HideUser = 4
}
