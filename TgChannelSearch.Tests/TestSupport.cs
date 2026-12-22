using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TgChannelLib;
using TgChannelLib.Model;
using Xunit;

namespace TgChannelSearch.Tests;

/// <summary>Стаб <see cref="IChannelInfo"/>: тег канала и id группы обсуждения задаёт тест.</summary>
public sealed class ChannelInfoStub(string channelTag = "@testchannel",
                                   long channelId = ChannelInfoStub.DefaultChannelId,
                                   long? discussionGroupId = ChannelInfoStub.DefaultDiscussionGroupId) : IChannelInfo
{
    public const long DefaultChannelId = 123456789L;
    public const long DefaultDiscussionGroupId = -1001234567890L;

    public long ChannelId { get; } = channelId;
    public long? DiscussionGroupId { get; } = discussionGroupId;
    public string ChannelTag { get; } = channelTag;
}

/// <summary>
/// Общая на все тесты поиска временная SQLite-база: настоящие миграции TgChannelLib (включая
/// FTS5-индекс RecognitionsFts), посты/комментарии/медиа/распознавания с кириллицей.
/// База наполняется один раз, тесты читают её через контекст с <c>Mode=ReadOnly</c>, как бот.
/// <para>Данные (Confidence — доли, кратные 0.25, чтобы CAST(Confidence*100) был без сюрпризов):</para>
/// <list type="bullet">
/// <item>Пост 101 (01.01 10:00): «кофе», 0.5</item>
/// <item>Пост 102 (02.01 10:00): «скидка на кофе», 0.5</item>
/// <item>Пост 103 (03.01 10:00): «кофе», 0.25 и «кофе», 0.75 (максимум — 75)</item>
/// <item>Пост 104 (04.01 10:00): «РАСПРОДАЖА», 0.5</item>
/// <item>Пост 105 (05.01 10:00): «чай и пирожок», 0.75</item>
/// <item>Пост 106 (06.01 10:00): «утренний КОФЕ», 0.25</item>
/// <item>Пост 107 (07.01 10:00): «пишите @testchannel», 0.5</item>
/// <item>Комментарий 201 к посту 101 (01.01 11:00): «кофе в комментарии», 0.5</item>
/// <item>Комментарий 202 к посту 102 (02.01 11:00): «скидка на кофе», 0.25</item>
/// </list>
/// </summary>
public sealed class SearchDatabaseFixture : IDisposable
{
    public string DirPath { get; }
    public string DbPath { get; }
    public string FileHashAfterFill { get; }

    private readonly DbContextOptions<ChannelContext> _readOnlyOptions;
    private readonly DbContextOptions<ChannelContext> _readWriteOptions;

    public SearchDatabaseFixture()
    {
        DirPath = Path.Combine(Path.GetTempPath(), $"tgchannelsearch_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(DirPath);
        DbPath = Path.Combine(DirPath, "123456789.db");

        _readWriteOptions = new DbContextOptionsBuilder<ChannelContext>()
            .UseSqlite($"Data Source={DbPath};")
            .Options;

        // Ровно как в Program.cs: бот открывает базу только на чтение.
        _readOnlyOptions = new DbContextOptionsBuilder<ChannelContext>()
            .UseSqlite($"Data Source={DbPath};Mode=ReadOnly;Default Timeout=30")
            .Options;

        using (var ctx = new ChannelContext(_readWriteOptions))
        {
            ctx.Database.Migrate();
            Fill(ctx);
            // Тесты копируют файл базы целиком (напр. для WAL-сценария), а в WAL-режиме
            // часть данных лежит в -wal; переводим базу обратно в rollback-journal и
            // дожидаемся чекпоинта, чтобы все данные были в основном файле.
            ctx.Database.ExecuteSqlRaw("PRAGMA wal_checkpoint(TRUNCATE);");
            ctx.Database.ExecuteSqlRaw("PRAGMA journal_mode=DELETE;");
        }
        SqliteConnection.ClearAllPools();

        FileHashAfterFill = HashFile(DbPath);
    }

    public ChannelContext CreateReadOnlyContext() => new(_readOnlyOptions);

    public ChannelContext CreateReadWriteContext() => new(_readWriteOptions);

    public static string HashFile(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();

        try
        {
            Directory.Delete(DirPath, recursive: true);
        }
        catch (IOException)
        {
            // Временный каталог теста: не смогли убрать — не валим тесты.
        }
    }

    private static void Fill(ChannelContext ctx)
    {
        var posts = new Dictionary<int, Post>();

        void AddPost(int telegramId, DateTime dt, string text, params (string Text, float Confidence)[] recognitions)
        {
            var post = new Post
            {
                DirPath = $"/backup/day/post_{telegramId}",
                TelegramId = telegramId,
                DT = dt,
                Text = text,
            };

            for (var i = 0; i < recognitions.Length; i++)
            {
                post.Media.Add(NewMedia(
                    telegramId * 10L + i + 1,
                    dt,
                    $"/backup/day/{telegramId}_{i + 1}.jpg",
                    recognitions[i].Text,
                    recognitions[i].Confidence));
            }

            ctx.Posts.Add(post);
            posts[telegramId] = post;
        }

        ctx.ChannelMetadata.Add(new ChannelMetadata
        {
            ChannelId = ChannelInfoStub.DefaultChannelId,
            Username = "testchannel",
        });

        AddPost(101, Dt(1), "Пост 101", ("кофе", 0.5f));
        AddPost(102, Dt(2), "Пост 102", ("скидка на кофе", 0.5f));
        AddPost(103, Dt(3), "Пост 103", ("кофе", 0.25f), ("кофе", 0.75f));
        AddPost(104, Dt(4), "Пост 104", ("РАСПРОДАЖА", 0.5f));
        AddPost(105, Dt(5), "Пост 105", ("чай и пирожок", 0.75f));
        AddPost(106, Dt(6), "Пост 106", ("утренний КОФЕ", 0.25f));
        AddPost(107, Dt(7), "Пост 107", ("пишите @testchannel", 0.5f));

        ctx.SaveChanges();

        // Комментарии ссылаются на пост по PostId, который известен только после SaveChanges.
        ctx.Comments.AddRange(
            NewComment(posts[101].ItemId, 201, Dt(1, 11), "кофе в комментарии", 0.5f),
            NewComment(posts[102].ItemId, 202, Dt(2, 11), "скидка на кофе", 0.25f));

        ctx.SaveChanges();
    }

    private static DateTime Dt(int day, int hour = 10) => new(2026, 1, day, hour, 0, 0);

    private static Media NewMedia(long telegramId, DateTime dt, string filePath, string recognitionText, float confidence)
        => new()
        {
            TelegramId = telegramId,
            DT = dt,
            FilePath = filePath,
            Type = MediaType.Photo,
            Recognitions = { new Recognition { Text = recognitionText, Confidence = confidence } },
        };

    private static Comment NewComment(int postId, int telegramId, DateTime dt, string recognitionText, float confidence)
    {
        var comment = new Comment
        {
            PostId = postId,
            DirPath = $"/backup/day/comment_{telegramId}",
            TelegramId = telegramId,
            DT = dt,
            Text = "комментарий",
        };

        comment.Media.Add(NewMedia(
            telegramId * 10L + 1,
            dt,
            $"/backup/day/comment_{telegramId}_1.jpg",
            recognitionText,
            confidence));

        return comment;
    }
}

/// <summary>Одна база на все тесты поиска/ReadOnly (xunit создаёт фикстуру на коллекцию).</summary>
[CollectionDefinition(Name)]
public sealed class SearchDatabaseCollection : ICollectionFixture<SearchDatabaseFixture>
{
    public const string Name = "search database";
}

public static class SearchTestExtensions
{
    /// <summary>Один поиск через отдельный ReadOnly-контекст (как запрос бота).</summary>
    public static async Task<SearchResult> SearchAsync(this SearchDatabaseFixture db,
                                                      string prompt,
                                                      int offset = 0,
                                                      SearchItem item = SearchItem.Post,
                                                      IChannelInfo channelInfo = null)
    {
        using var ctx = db.CreateReadOnlyContext();
        return await new SearchService(channelInfo ?? new ChannelInfoStub(), ctx)
            .GetResult(new SearchQuery(prompt, offset), item);
    }
}
