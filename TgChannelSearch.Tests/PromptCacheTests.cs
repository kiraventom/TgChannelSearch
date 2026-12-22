using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Internal;
using Xunit;

namespace TgChannelSearch.Tests;

/// <summary>
/// Кэш prompt'ов под короткий queryId: длинные запросы и запросы с '@' больше не едут
/// в callback_data (лимит Telegram — 64 байта), а живут в IMemoryCache час.
/// </summary>
public class PromptCacheTests
{
    private sealed class FakeClock : ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
    }

    private static (MemoryCache Cache, FakeClock Clock) CreateCache()
    {
        var clock = new FakeClock();
        var cache = new MemoryCache(new MemoryCacheOptions() { SizeLimit = 1024, Clock = clock });
        return (cache, clock);
    }

    [Fact]
    public void Store_Returns_Short_Id_Without_Separator_And_Roundtrips_Prompt()
    {
        var (cache, _) = CreateCache();
        var prompts = new PromptCache(cache);

        var queryId = prompts.Store("кофе");

        Assert.Equal(32, queryId.Length);
        Assert.DoesNotContain(CallbackData.Separator, queryId);
        Assert.True(prompts.TryGet(queryId, out var prompt));
        Assert.Equal("кофе", prompt);
    }

    [Fact]
    public void Store_Generates_Distinct_Ids()
    {
        var (cache, _) = CreateCache();
        var prompts = new PromptCache(cache);

        var ids = Enumerable.Range(0, 10).Select(_ => prompts.Store("кофе")).ToList();

        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    [Fact]
    public void TryGet_Unknown_Or_Empty_Id_Returns_False()
    {
        var (cache, _) = CreateCache();
        var prompts = new PromptCache(cache);

        Assert.False(prompts.TryGet(Guid.NewGuid().ToString("N"), out var unknown));
        Assert.Null(unknown);

        Assert.False(prompts.TryGet(null, out _));
        Assert.False(prompts.TryGet("", out _));
        Assert.False(prompts.TryGet("   ", out _));
    }

    [Fact]
    public void Expired_Query_Id_Is_Not_Found()
    {
        var (cache, clock) = CreateCache();
        var prompts = new PromptCache(cache);

        var queryId = prompts.Store("кофе");
        Assert.True(prompts.TryGet(queryId, out _));

        // Запись живёт час: через час с секундой старая кнопка уже не работает.
        clock.UtcNow += PromptCache.Expiration + TimeSpan.FromSeconds(1);

        Assert.False(prompts.TryGet(queryId, out var prompt));
        Assert.Null(prompt);
    }

    [Fact]
    public void At_Sign_Prompt_Works_For_New_Query_And_For_Pagination()
    {
        var (cache, _) = CreateCache();
        var prompts = new PromptCache(cache);
        const string prompt = "@username";

        // Новый запрос: prompt в кэше под queryId.
        var queryId = prompts.Store(prompt);
        Assert.True(prompts.TryGet(queryId, out var cachedPrompt));
        Assert.Equal(prompt, cachedPrompt);

        // Пагинация: кнопка «вперёд» несёт «{queryId}:1» — '@' в callback_data не попадает,
        // prompt снова берётся из кэша по queryId.
        var nextPage = CallbackData.Format(queryId, 1);
        Assert.DoesNotContain("@", nextPage);
        Assert.True(CallbackData.TryParse(nextPage, out var parsedId, out var page));
        Assert.Equal(queryId, parsedId);
        Assert.Equal(1, page);
        Assert.True(prompts.TryGet(parsedId, out var pagedPrompt));
        Assert.Equal(prompt, pagedPrompt);
    }

    [Fact]
    public void Long_Cyrillic_Prompt_Produces_CallbackData_Within_Telegram_Limit()
    {
        var (cache, _) = CreateCache();
        var prompts = new PromptCache(cache);
        var prompt = string.Concat(Enumerable.Repeat("скидка на кофе ", 10));
        Assert.True(prompt.Length >= 100);
        Assert.True(Encoding.UTF8.GetByteCount(prompt) > 64);

        var queryId = prompts.Store(prompt);
        var callbackData = CallbackData.Format(queryId, 123);

        // В callback_data едет только «{queryId}:{page}» — заведомо меньше 64 байт.
        var bytes = Encoding.UTF8.GetByteCount(callbackData);
        Assert.True(bytes <= 64, $"callback_data «{callbackData}» — {bytes} байт, больше лимита Telegram (64)");
        Assert.DoesNotContain("кофе", callbackData);

        Assert.True(prompts.TryGet(queryId, out var cachedPrompt));
        Assert.Equal(prompt, cachedPrompt);

        Assert.True(CallbackData.TryParse(callbackData, out var parsedId, out var page));
        Assert.Equal(queryId, parsedId);
        Assert.Equal(123, page);
    }

    [Fact]
    public void Old_Format_Callback_With_Prompt_Is_Not_Found_In_Cache()
    {
        // Старый формат был «prompt:page»: кнопка «кофе:1» разберётся как queryId «кофе»,
        // которого в кэше нет — бот ответит «Запрос устарел, отправьте новый запрос».
        var (cache, _) = CreateCache();
        var prompts = new PromptCache(cache);
        prompts.Store("кофе");

        Assert.True(CallbackData.TryParse("кофе:1", out var queryId, out var page));
        Assert.Equal(1, page);
        Assert.False(prompts.TryGet(queryId, out _));
    }
}
