using Microsoft.Extensions.Caching.Memory;

namespace TgChannelSearch;

/// <summary>
/// Хранит поисковые запросы (prompt) по короткому id, который уезжает в callback_data кнопок.
/// Запись живёт <see cref="Expiration"/> (час): старые кнопки перестают работать («запрос устарел»),
/// размер записи — 1, чтобы укладываться в SizeLimit кэша (1024 записи).
/// </summary>
public sealed class PromptCache(IMemoryCache cache)
{
    public static readonly TimeSpan Expiration = TimeSpan.FromHours(1);

    private const int ENTRY_SIZE = 1;

    /// <summary>Сохраняет prompt и возвращает новый id запроса (Guid N, 32 символа).</summary>
    public string Store(string prompt)
    {
        var queryId = Guid.NewGuid().ToString("N");
        cache.Set(queryId, prompt, new MemoryCacheEntryOptions()
        {
            AbsoluteExpirationRelativeToNow = Expiration,
            Size = ENTRY_SIZE,
        });
        return queryId;
    }

    /// <summary>Ищет prompt по id; неизвестный/истёкший id (или пустой prompt) — false.</summary>
    public bool TryGet(string queryId, out string prompt)
    {
        prompt = null;

        if (string.IsNullOrEmpty(queryId))
            return false;

        if (!cache.TryGetValue(queryId, out string value) || string.IsNullOrWhiteSpace(value))
            return false;

        prompt = value;
        return true;
    }
}
