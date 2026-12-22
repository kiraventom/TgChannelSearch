namespace TgChannelSearch;

/// <summary>
/// Формат callback_data кнопок пагинации: «{queryId}:{page}».
/// <para>
/// Сам поисковый запрос в callback_data не попадает: у Telegram лимит 64 байта на callback_data,
/// а запрос пользователя может быть длинным или содержать разделитель ':' (например «@username»),
/// поэтому prompt хранится в <see cref="PromptCache"/> под коротким queryId (Guid N — 32 символа),
/// а в кнопке едет только «{queryId}:{page}» (заведомо меньше 64 байт).
/// </para>
/// </summary>
public static class CallbackData
{
    public const char Separator = ':';

    /// <summary>Собирает callback_data кнопки для страницы <paramref name="page"/> запроса <paramref name="queryId"/>.</summary>
    public static string Format(string queryId, int page) => $"{queryId}{Separator}{page}";

    /// <summary>
    /// Разбирает callback_data: ровно две части «{queryId}:{page}», id не пустой,
    /// page — неотрицательное целое. Всё остальное (пустая строка, нет ':', лишние ':',
    /// нечисловой или отрицательный page, пустой id) — false.
    /// </summary>
    public static bool TryParse(string data, out string queryId, out int page)
    {
        queryId = null;
        page = 0;

        if (string.IsNullOrWhiteSpace(data))
            return false;

        var parts = data.Split(Separator);
        if (parts.Length != 2
            || string.IsNullOrWhiteSpace(parts[0])
            || !int.TryParse(parts[1], out var parsed)
            || parsed < 0)
            return false;

        queryId = parts[0];
        page = parsed;
        return true;
    }
}
