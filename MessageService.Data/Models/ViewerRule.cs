namespace MessageService.Models;

/// <summary>
/// 檢視端呈現規則實體。
/// 關鍵字類的種類使用 <see cref="Keyword"/>、人員類使用 <see cref="UserId"/>，另一者為 null；
/// <see cref="ApplyToAllGroups"/> 為 false 時由 <see cref="Groups"/> 決定適用群組範圍。
/// </summary>
public class ViewerRule
{
    public int Id { get; set; }
    public ViewerRuleKind Kind { get; set; }
    public string? Keyword { get; set; }
    public string? UserId { get; set; }
    public bool ApplyToAllGroups { get; set; } = true;
    public List<ViewerRuleGroup> Groups { get; set; } = [];
}
