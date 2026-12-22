using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;
using TgChannelLib.Model;

namespace TgChannelSearch;

public class AppService(ILogger logger, TelegramBotClient client, Channel channel, IServiceScopeFactory spf, IMemoryCache cache) : BackgroundService
{
    // callback_data is "{queryId}:{page}" (always far below Telegram's 64-byte limit); the prompt
    // itself is kept in IMemoryCache under queryId, so it does not travel in every callback.
    private const char CALLBACK_QUERY_SEPARATOR = ':';

    private static readonly TimeSpan PROMPT_CACHE_EXPIRATION = TimeSpan.FromHours(1);
    private static readonly TimeSpan CHANNEL_TAG_REFRESH_INTERVAL = TimeSpan.FromMinutes(5);

    private DateTime _lastTagRefreshUtc = DateTime.MinValue;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var receiverOptions = new ReceiverOptions()
        {
            AllowedUpdates = [UpdateType.Message, UpdateType.CallbackQuery],
        };

        client.StartReceiving(OnUpdate, OnError, receiverOptions, ct);
        await RefreshChannelTag();
        logger.Information("Initialized, ready to search");
    }

    private async Task RefreshChannelTag()
    {
        var utcNow = DateTime.UtcNow;

        if (utcNow - _lastTagRefreshUtc < CHANNEL_TAG_REFRESH_INTERVAL)
            return;

        _lastTagRefreshUtc = utcNow;

        using var scope = spf.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ChannelContext>();

        var metadata = await context.ChannelMetadata.FirstOrDefaultAsync();
        var channelTag = string.IsNullOrEmpty(metadata?.Username) ? null : $"@{metadata.Username}";

        if (channelTag == channel.ChannelTag)
            return;

        logger.Information("Channel tag is {tag}", channelTag ?? "not set");
        channel.ChannelTag = channelTag;
    }

    private async Task OnUpdate(ITelegramBotClient client, Update update, CancellationToken ct)
    {
        await RefreshChannelTag();

        if (update.Message is { Text: not null } message)
            await HandleMessage(message, ct);
        else if (update.CallbackQuery is { Message: not null } callbackQuery)
            await HandleCallbackQuery(callbackQuery, ct);
    }

    private async Task HandleMessage(Message message, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(message.Text))
            return;

        logger.Information("Chat {chat}: received text \"{text}\"", message.Chat.Id, message.Text);

        if (message.Text == "/start")
        {
            await StartCommand(message, ct);
            return;
        }

        var prompt = message.Text.Trim().ToLowerInvariant();
        await HandleMessagePrompt(message.Chat.Id, null, prompt, 0, ct);
    }

    private async Task HandleCallbackQuery(CallbackQuery query, CancellationToken ct)
    {
        var data = query.Data;

        if (data is null || string.IsNullOrWhiteSpace(data))
        {
            logger.Warning("Chat {chat}: received invalid query \"{data}\"", query.Message.Chat.Id, data);
            await client.AnswerCallbackQuery(query.Id, "Ошибка, отправьте новый запрос");
            return;
        }

        var dataSplit = data.Split(CALLBACK_QUERY_SEPARATOR);
        if (dataSplit.Length != 2
            || string.IsNullOrWhiteSpace(dataSplit[0])
            || !int.TryParse(dataSplit[1], out var pageIndex)
            || pageIndex < 0)
        {
            logger.Warning("Chat {chat}: received invalid query \"{data}\"", query.Message.Chat.Id, data);
            await client.AnswerCallbackQuery(query.Id, "Ошибка, отправьте новый запрос");
            return;
        }

        var queryId = dataSplit[0];

        if (!cache.TryGetValue(queryId, out string prompt) || string.IsNullOrWhiteSpace(prompt))
        {
            logger.Information("Chat {chat}: query {id} expired", query.Message.Chat.Id, queryId);
            await client.AnswerCallbackQuery(query.Id, "Запрос устарел, отправьте новый запрос");
            return;
        }

        logger.Information("Chat {chat}: received query {id} page {page}", query.Message.Chat.Id, queryId, pageIndex);

        await HandleMessagePrompt(query.Message.Chat.Id, queryId, prompt, pageIndex, ct, query.Message?.MessageId);
        await client.AnswerCallbackQuery(query.Id);
    }

    private async Task HandleMessagePrompt(ChatId chatId, string queryId, string prompt, int postIndex, CancellationToken ct, int? messageId = null)
    {
        var postNumber = postIndex + 1;
        logger.Information("Chat {chat}: received prompt \"{prompt}\", post number {postNumber}", chatId, prompt, postNumber);

        var query = new SearchQuery(prompt, postIndex, 1);
        var result = await HandleSearchQuery(query);

        if (result.Error == SearchResultError.NothingFound)
        {
            await client.SendMessage(chatId, $"Поиск по запросу \"{prompt}\" не дал результатов");
            logger.Information("Chat {chat}: no results for prompt \"{prompt}\" found", chatId, prompt);
            return;
        }

        if (result.Error == SearchResultError.PromptTooShort)
        {
            await client.SendMessage(chatId, $"Запросы короче трёх символов не поддерживаются");
            logger.Information("Chat {chat}: prompt \"{prompt}\" is too short", chatId, prompt);
            return;
        }

        var postsCount = result.TotalCount;

        logger.Information("Chat {chat}: showing result {link} with confidence {conf}, {num} out of {total}", chatId, result.Link, result.Confidence, postNumber, postsCount);

        var stringBuilder = new StringBuilder()
            .Append(postsCount == 1 ? "Результат" : "Результаты").Append(" по запросу \"").Append(prompt).AppendLine("\":");

        if (postsCount > 1)
            stringBuilder.Append("Пост ").Append(postNumber).Append(" из ").Append(postsCount).AppendLine();
        
        stringBuilder.Append("Уверенность: ").Append(result.Confidence).Append('%').AppendLine();
        stringBuilder.Append(result.Link).AppendLine();

        // A new message starts a new query and gets its own cache id; a button press reuses the id
        // of the query it was built for (and the prompt resolved from the cache).
        queryId ??= StorePrompt(prompt);

        var buttons = new List<InlineKeyboardButton>();

        if (postIndex > 0)
            buttons.Add(new InlineKeyboardButton($"\u2b05\ufe0f {postNumber - 1}", $"{queryId}{CALLBACK_QUERY_SEPARATOR}{postIndex - 1}"));

        if (postIndex < postsCount - 1)
            buttons.Add(new InlineKeyboardButton($"{postNumber + 1} \u27a1\ufe0f", $"{queryId}{CALLBACK_QUERY_SEPARATOR}{postIndex + 1}"));

        var keyboard = new InlineKeyboardMarkup(buttons);

        if (messageId == null)
        {
            await client.SendMessage(chatId, stringBuilder.ToString(), replyMarkup: keyboard, linkPreviewOptions: new LinkPreviewOptions());
        }
        else
        {
            try
            {
                await client.EditMessageText(chatId, messageId.Value, stringBuilder.ToString(), replyMarkup: keyboard, linkPreviewOptions: new LinkPreviewOptions());
            }
            catch (ApiRequestException ex) when (ex.Message.Contains("message is not modified", StringComparison.OrdinalIgnoreCase))
            {
                // Pressing the same page button twice: Telegram rejects an edit with identical content.
                logger.Debug("Chat {chat}: message is not modified, nothing to edit", chatId);
            }
        }
    }

    private string StorePrompt(string prompt)
    {
        var queryId = Guid.NewGuid().ToString("N");
        cache.Set(queryId, prompt, new MemoryCacheEntryOptions()
        {
            AbsoluteExpirationRelativeToNow = PROMPT_CACHE_EXPIRATION,
            Size = 1,
        });
        return queryId;
    }

    private async Task StartCommand(Message message, CancellationToken ct)
    {
        var fileInfo = new FileInfo(channel.DbPath);
        var lastWriteDT = fileInfo.LastWriteTimeUtc;
        var utcNow = DateTime.UtcNow;
        var timeSpan = utcNow - lastWriteDT;
        var timeSpanStr = timeSpan switch
        {
            TimeSpan ts when ts.TotalMinutes < 1 => "Только что",
            TimeSpan ts when ts.TotalHours < 1 => $"{(int)ts.TotalMinutes} мин. назад",
            TimeSpan ts => $"{(int)ts.TotalHours} ч. назад",
        };

        int photoCount, videoCount;

        using (var scope = spf.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<ChannelContext>();
            
            var recognizedMedia = context.Recognitions
                .Where(r => !string.IsNullOrWhiteSpace(r.Text))
                .Select(r => r.Media);

            photoCount = recognizedMedia
                .Where(m => m.Type == MediaType.Photo)
                .Select(m => m.MediaId)
                .Distinct()
                .Count();

            videoCount = recognizedMedia
                .Where(m => m.Type == MediaType.Document)
                .Select(m => m.MediaId)
                .Distinct()
                .Count();
        }

        var stringBuilder = new StringBuilder()
            .Append("Канал ").Append(channel.ChannelTag is null ? $"https://t.me/c/{channel.Id}" : channel.ChannelTag).AppendLine()
            .Append("Изображений распознано: ").Append(photoCount).AppendLine()
            .Append("Видео распознано: ").Append(videoCount).AppendLine()
            .Append("Последнее обновление базы: ").Append(timeSpanStr).AppendLine();

        var text = stringBuilder.ToString();
        await client.SendMessage(message.Chat.Id, text);

        logger.Information("Chat {chat}: sent text {text}", message.Chat.Id, text);
    }

    private async Task<SearchResult> HandleSearchQuery(SearchQuery query)
    {
        using var scope = spf.CreateScope();
        var searchService = scope.ServiceProvider.GetRequiredService<SearchService>();
        var result = await searchService.GetResult(query);
        return result;
    }

    private Task OnError(ITelegramBotClient client, Exception exception, HandleErrorSource source, CancellationToken token)
    {
        logger.Error(exception, "Telegram bot error ({source})", source);
        return Task.CompletedTask;
    }
}
