using System.Text.Json.Serialization;
using MessageService.Models;

namespace MessageService.Web.Dtos;

public record ViewerRuleDto(
    int Id,
    [property: JsonConverter(typeof(JsonStringEnumConverter))]
    ViewerRuleKind Kind,
    string? Keyword,
    string? UserId,
    bool ApplyToAllGroups,
    List<string> GroupIds,
    string? DisplayName,
    string? GroupName);

public record UpsertViewerRuleDto(
    [property: JsonConverter(typeof(JsonStringEnumConverter))]
    ViewerRuleKind Kind,
    string? Keyword,
    string? UserId,
    bool ApplyToAllGroups,
    List<string>? GroupIds);
