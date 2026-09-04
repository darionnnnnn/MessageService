namespace MessageService.Models;

/// <summary>ApplyToAllGroups=false 時，檢視端規則套用的群組勾選清單。</summary>
public class ViewerRuleGroup
{
    public int ViewerRuleId { get; set; }
    public ViewerRule? ViewerRule { get; set; }
    public string GroupId { get; set; } = string.Empty;
}
