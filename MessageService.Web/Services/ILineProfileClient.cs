namespace MessageService.Services;

public interface ILineProfileClient
{
    /// <summary>Null if the group summary is unavailable (e.g. bot no longer in the group).</summary>
    Task<GroupSummary?> GetGroupSummaryAsync(string groupId, CancellationToken cancellationToken);

    /// <summary>Null if the member profile is unavailable (e.g. member left, privacy settings).</summary>
    Task<MemberProfile?> GetGroupMemberProfileAsync(string groupId, string userId, CancellationToken cancellationToken);

    Task<ProfilePictureFetch> DownloadPictureAsync(
        string? pictureUrl, string? knownPictureUrl, bool hasPicture, CancellationToken cancellationToken);

    Task<int?> GetGroupMemberCountAsync(string groupId, CancellationToken cancellationToken);
}
