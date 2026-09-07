using MessageService.Services;

namespace MessageService.Tests.TestSupport;

public class FakeLineProfileClient : ILineProfileClient
{
    public List<string> GroupSummaryCalls { get; } = [];
    public List<(string GroupId, string UserId)> MemberProfileCalls { get; } = [];

    public Func<string, GroupSummary?> OnGetGroupSummary { get; set; } =
        groupId => new GroupSummary(groupId, "Test Group", null);

    public Func<string, string, MemberProfile?> OnGetGroupMemberProfile { get; set; } =
        (_, userId) => new MemberProfile(userId, "Test User", null);

    public Func<string?, string?, bool, ProfilePictureFetch> OnDownloadPicture { get; set; } =
        (_, _, _) => ProfilePictureFetch.NotAttempted;

    public Func<string, int?> OnGetGroupMemberCount { get; set; } =
        _ => null;

    public Task<GroupSummary?> GetGroupSummaryAsync(string groupId, CancellationToken cancellationToken)
    {
        GroupSummaryCalls.Add(groupId);
        return Task.FromResult(OnGetGroupSummary(groupId));
    }

    public Task<MemberProfile?> GetGroupMemberProfileAsync(string groupId, string userId, CancellationToken cancellationToken)
    {
        MemberProfileCalls.Add((groupId, userId));
        return Task.FromResult(OnGetGroupMemberProfile(groupId, userId));
    }

    public Task<ProfilePictureFetch> DownloadPictureAsync(
        string? pictureUrl, string? knownPictureUrl, bool hasPicture, CancellationToken cancellationToken)
    {
        return Task.FromResult(OnDownloadPicture(pictureUrl, knownPictureUrl, hasPicture));
    }

    public Task<int?> GetGroupMemberCountAsync(string groupId, CancellationToken cancellationToken)
    {
        return Task.FromResult(OnGetGroupMemberCount(groupId));
    }
}
