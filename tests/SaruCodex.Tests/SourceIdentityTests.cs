using SaruCodex.Core;

namespace SaruCodex.Tests;

internal static class SourceIdentityTests
{
    public static void Register(Action<string, Func<Task>> add)
    {
        var codex = new ChatRecord("00000000-0000-4000-8000-000000000001", "Title", "", "", DateTimeOffset.UtcNow, false, false);
        add("identity distinguishes Codex and separate ChatGPT account caches for the same ID", () =>
        {
            var web = codex with { Source = ChatSource.ChatGpt, AccountScope = "chatgpt:account:user" };
            var other = web with { AccountScope = "chatgpt:another:user" };
            Program.Equal(3, new[] { codex, web, other }.Select(chat => chat.Key).Distinct().Count());
            var merged = ChatMerge.Combine([codex, web, other], new(ConnectionState.HistoryOnly, [], "", DateTimeOffset.UtcNow), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
            Program.Equal(3, merged.Count);
            return Task.CompletedTask;
        });
        add("source-specific URLs preserve the ID and only use fixed application destinations", () =>
        {
            Program.Equal("codex://threads/" + codex.Id, ChatLink.Create(codex).AbsoluteUri);
            var web = codex with { Source = ChatSource.ChatGpt, AccountScope = "chatgpt:account:user" };
            Program.Equal("https://chatgpt.com/c/" + codex.Id, ChatLink.Create(web).AbsoluteUri);
            return Task.CompletedTask;
        });
        add("ChatGPT URL rejects invalid IDs and absent account context", async () =>
        {
            foreach (var id in new[] { "../../outside", "https://other.example", "bad\0id", codex.Id + "?next=other" })
                await Program.Throws<IntegrationException>(() => Task.FromResult(ChatLink.Create(codex with { Id = id, Source = ChatSource.ChatGpt, AccountScope = "scope" })));
            await Program.Throws<IntegrationException>(() => Task.FromResult(ChatLink.Create(codex with { Source = ChatSource.ChatGpt })));
            await Program.Throws<IntegrationException>(() => Task.FromResult(ChatLink.Create(codex with { Source = (ChatSource)999 })));
        });
    }
}
