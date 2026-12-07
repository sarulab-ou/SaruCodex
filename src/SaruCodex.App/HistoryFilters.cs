using System.Collections.Generic;
using SaruCodex.Core;

namespace SaruCodex.App;

public sealed record HistoryFilterChoice(ViewFilter Value, string Label);
public enum SourceFilter { All, Codex, ChatGpt }
public sealed record SourceFilterChoice(SourceFilter Value, string Label);
public sealed record ChatGptAccountChoice(string? HostId, string Label);

public static class HistoryFilters
{
    public static IReadOnlyList<SourceFilterChoice> Sources { get; } = new[]
    {
        new SourceFilterChoice(SourceFilter.All, "Codex + ChatGPT"),
        new SourceFilterChoice(SourceFilter.Codex, "Codexのみ"),
        new SourceFilterChoice(SourceFilter.ChatGpt, "ChatGPTのみ")
    };
    // Stable values avoid coupling the reduced dropdown to the broader Core enum's ordinals.
    public static IReadOnlyList<HistoryFilterChoice> Choices { get; } = new[]
    {
        new HistoryFilterChoice(ViewFilter.All, "すべて（未アーカイブ）"),
        new HistoryFilterChoice(ViewFilter.Recent, "最近更新（7日以内）"),
        new HistoryFilterChoice(ViewFilter.Archived, "アーカイブ")
    };
}
