using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TgChannelLib.Model;
using Xunit;

namespace TgChannelSearch.Tests;

/// <summary>
/// Бот открывает базу с «Mode=ReadOnly;Default Timeout=30» (см. Program.cs): поиск по ней
/// работает, а любые попытки записи отклоняются SQLite; сам поиск файл базы не меняет.
/// </summary>
[Collection(SearchDatabaseCollection.Name)]
public class ReadOnlyDatabaseTests(SearchDatabaseFixture db)
{
    [Fact]
    public async Task ReadOnly_Context_Rejects_Raw_Insert()
    {
        using var ctx = db.CreateReadOnlyContext();

        await Assert.ThrowsAsync<SqliteException>(() =>
            ctx.Database.ExecuteSqlRawAsync("INSERT INTO \"ChannelMetadata\" (\"ChannelId\", \"Username\") VALUES (1, 'x')"));
    }

    [Fact]
    public async Task ReadOnly_Context_Rejects_SaveChanges()
    {
        using var ctx = db.CreateReadOnlyContext();

        ctx.Posts.Add(new Post
        {
            DirPath = "/readonly/post",
            TelegramId = 999_999_999,
            DT = new DateTime(2026, 2, 1, 0, 0, 0),
            Text = "readonly",
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => ctx.SaveChangesAsync());
    }

    [Fact]
    public async Task Search_Does_Not_Modify_Database_File()
    {
        using (var ctx = db.CreateReadOnlyContext())
        {
            var service = new SearchService(new ChannelInfoStub(), ctx);

            foreach (var prompt in new[] { "кофе", "скидка на кофе", "коф", "%кофе_", "распродажа" })
            {
                await service.GetResult(new SearchQuery(prompt, 0));
                await service.GetResult(new SearchQuery(prompt, 1));
            }
        }

        SqliteConnection.ClearAllPools();

        Assert.Equal(db.FileHashAfterFill, SearchDatabaseFixture.HashFile(db.DbPath));
    }

    [Fact]
    public async Task ReadOnly_Search_Works_On_Wal_Database_With_Active_Writer()
    {
        // Сценарий прода: TgChannelRecognize держит базу в WAL и пишет в неё, бот читает её
        // через Mode=ReadOnly. Копия базы, чтобы не трогать общую фикстуру.
        var walPath = Path.Combine(db.DirPath, "wal-writer.db");
        File.Copy(db.DbPath, walPath);

        await using var writer = new SqliteConnection($"Data Source={walPath};Default Timeout=30");
        await writer.OpenAsync();

        await using (var pragma = writer.CreateCommand())
        {
            pragma.CommandText = "PRAGMA journal_mode=WAL;";
            Assert.Equal("wal", await pragma.ExecuteScalarAsync());
        }

        // Писатель добавляет пост с медиа и распознаванием (триггеры FTS5 индексируют его сами).
        long itemId;

        await using (var ins = writer.CreateCommand())
        {
            ins.CommandText = """
                INSERT INTO "Item" ("DirPath", "TelegramId", "DT", "Text", "Discriminator")
                    VALUES ('/wal/post_1', 987654321, '2026-06-01 12:00:00', 'wal пост', 'Post');
                SELECT last_insert_rowid();
                """;
            itemId = (long)(await ins.ExecuteScalarAsync());
        }

        long mediaId;

        await using (var ins = writer.CreateCommand())
        {
            ins.CommandText = """
                INSERT INTO "Media" ("ItemId", "TelegramId", "DT", "FilePath", "Type")
                    VALUES ($item, 987654321, '2026-06-01 12:00:00', '/wal/1.jpg', 1);
                SELECT last_insert_rowid();
                """;
            ins.Parameters.AddWithValue("$item", itemId);
            mediaId = (long)(await ins.ExecuteScalarAsync());
        }

        await using (var ins = writer.CreateCommand())
        {
            ins.CommandText = "INSERT INTO \"Recognitions\" (\"MediaId\", \"Confidence\", \"Text\") VALUES ($media, 0.5, 'уникальное вал кофе')";
            ins.Parameters.AddWithValue("$media", mediaId);
            await ins.ExecuteNonQueryAsync();
        }

        var readOnlyOptions = new DbContextOptionsBuilder<ChannelContext>()
            .UseSqlite($"Data Source={walPath};Mode=ReadOnly;Default Timeout=30")
            .Options;

        await using var readCtx = new ChannelContext(readOnlyOptions);

        var result = await new SearchService(new ChannelInfoStub(), readCtx)
            .GetResult(new SearchQuery("уникальное вал", 0));

        Assert.Equal(SearchResultError.None, result.Error);
        Assert.Equal(1, result.TotalCount);
        Assert.Equal(50, result.Confidence);
        Assert.Equal("https://t.me/testchannel/987654321", result.Link);
    }
}
