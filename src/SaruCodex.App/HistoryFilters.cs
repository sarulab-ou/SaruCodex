using System.Collections.Generic;
using SaruCodex.Core;

namespace SaruCodex.App;

public sealed record HistoryFilterChoice(ViewFilter Value, string Label);

public static class HistoryFilters
{
    // Stable values avoid coupling the reduced dropdown to the broader Core enum's ordinals.
    public static IReadOnlyList<HistoryFilterChoice> Choices { get; } = new[]
    {
        new HistoryFilterChoice(ViewFilter.All, "すべて（未アーカイブ）"),
        new HistoryFilterChoice(ViewFilter.Recent, "最近更新（7日以内）"),
        new HistoryFilterChoice(ViewFilter.Archived, "アーカイブ")
    };
}
