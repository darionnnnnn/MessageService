namespace MessageService.Services;

/// <summary>群組摘要／成員資料是否已經過期、需要重新打一次 LINE profile API。分開查是刻意的：
/// TTL 判斷一定要在打 LINE API 之前完成才能省下配額，不能跟 upsert 合併成一次操作。</summary>
public record ProfileStaleness(
    bool GroupStale,
    bool MemberStale,
    string? GroupPictureFetchedUrl = null,
    string? MemberPictureFetchedUrl = null,
    bool HasGroupPicture = false,
    bool HasMemberPicture = false,
    bool? GroupNameStale = null,
    bool? MemberNameStale = null,
    bool? GroupPictureStale = null,
    bool? MemberPictureStale = null,
    string? GroupPictureUrl = null,
    string? MemberPictureUrl = null)
{
    /// <summary>有效群組名稱過期旗標。若舊版對端未提供細分旗標（GroupNameStale 為 null），
    /// 退回舊版粗略的 GroupStale 旗標，行為與拆分前相同（兩個階段都會跑）。</summary>
    public bool EffectiveGroupNameStale => GroupNameStale ?? GroupStale;

    /// <summary>有效成員名稱過期旗標。若舊版對端未提供細分旗標（MemberNameStale 為 null），
    /// 退回舊版粗略的 MemberStale 旗標，行為與拆分前相同（兩個階段都會跑）。</summary>
    public bool EffectiveMemberNameStale => MemberNameStale ?? MemberStale;

    /// <summary>有效群組圖檔過期旗標。若舊版對端未提供細分旗標（GroupPictureStale 為 null），
    /// 退回舊版粗略的 GroupStale 旗標，行為與拆分前相同（兩個階段都會跑）。</summary>
    public bool EffectiveGroupPictureStale => GroupPictureStale ?? GroupStale;

    /// <summary>有效成員圖檔過期旗標。若舊版對端未提供細分旗標（MemberPictureStale 為 null），
    /// 退回舊版粗略的 MemberStale 旗標，行為與拆分前相同（兩個階段都會跑）。</summary>
    public bool EffectiveMemberPictureStale => MemberPictureStale ?? MemberStale;
}
