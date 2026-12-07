namespace SaruCodex.Core.History;

public static class PinnedHistoryReader
{
    private const int BatchSize = 500;
    // A correctly progressing provider needs at most one page per requested ID.
    private const int MaxPagesPerBatch = BatchSize;

    public static async Task<IReadOnlyList<ChatRecord>> ReadAsync(IHistoryProvider provider, HistoryQuery query,
        Func<IReadOnlyCollection<string>> getPinnedIds, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(getPinnedIds);

        while (true)
        {
            token.ThrowIfCancellationRequested();
            string[] selected = CaptureIds(getPinnedIds, token);
            if (selected.Length == 0) return [];
            var records = new Dictionary<string, ChatRecord>(StringComparer.Ordinal);
            bool selectionChanged = false;

            foreach (string[] batch in selected.Chunk(BatchSize))
            {
                var batchIds = batch.ToHashSet(StringComparer.Ordinal);
                var cursors = new HashSet<string>(StringComparer.Ordinal);
                string? cursor = null;
                int pages = 0;
                do
                {
                    token.ThrowIfCancellationRequested();
                    if (++pages > MaxPagesPerBatch)
                        throw new IntegrationException("固定チャットのページ数が上限を超えました。一覧を再読み込みしてください。");
                    // Preserve the caller's synchronization context: getPinnedIds may read UI-owned state.
                    var page = await provider.ReadPageAsync(query with
                    {
                        Cursor = cursor, PageSize = BatchSize, ThreadIds = batch
                    }, token).WaitAsync(token);
                    token.ThrowIfCancellationRequested();
                    if (!selected.SequenceEqual(CaptureIds(getPinnedIds, token), StringComparer.Ordinal))
                    {
                        selectionChanged = true;
                        break;
                    }

                    foreach (var chat in page.Chats)
                        if (batchIds.Contains(chat.Id)) records[chat.Id] = chat;
                    cursor = page.NextCursor;
                    if (cursor is not null && (string.IsNullOrWhiteSpace(cursor) || !cursors.Add(cursor)))
                        throw new IntegrationException("固定チャットのページ情報が繰り返されたか無効です。一覧を再読み込みしてください。");
                } while (cursor is not null);
                if (selectionChanged) break;
            }

            if (!selectionChanged && selected.SequenceEqual(CaptureIds(getPinnedIds, token), StringComparer.Ordinal))
                return records.Values.ToArray();

            // Discard every record from the outdated selection, then capture the new IDs on the same context.
            await Task.Yield();
        }
    }

    private static string[] CaptureIds(Func<IReadOnlyCollection<string>> getPinnedIds, CancellationToken token)
    {
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (string? id in getPinnedIds())
        {
            token.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(id)) unique.Add(id.Trim());
        }
        return unique.Order(StringComparer.Ordinal).ToArray();
    }
}
