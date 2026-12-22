using TgChannelLib;
using Xunit;

namespace TgChannelSearch.Tests;

/// <summary>
/// Поиск через FTS5 на временной базе (см. <see cref="SearchDatabaseFixture"/>): кириллица,
/// регистр, фраза, пагинация, фильтр Post/Comment/All, ссылки по тегу канала.
/// </summary>
[Collection(SearchDatabaseCollection.Name)]
public class SearchServiceTests(SearchDatabaseFixture db)
{
    private const string Coffee = "кофе";
    private const int CoffeePostsTotal = 4;

    private static DateTime Dt(int day, int hour = 10) => new(2026, 1, day, hour, 0, 0);

    private static string PostLink(int telegramId) => $"https://t.me/testchannel/{telegramId}";

    private static string CommentLink(long telegramId, long discussionGroupId = ChannelInfoStub.DefaultDiscussionGroupId)
        => $"https://t.me/c/{discussionGroupId}/{telegramId}";

    private static void AssertMatch(SearchResult result, string expectedLink, int expectedConfidence, DateTime expectedDt, int expectedTotalCount)
    {
        Assert.Equal(SearchResultError.None, result.Error);
        Assert.Equal(expectedLink, result.Link);
        Assert.Equal(expectedConfidence, result.Confidence);
        Assert.Equal(expectedDt, result.DT);
        Assert.Equal(expectedTotalCount, result.TotalCount);
    }

    [Fact]
    public async Task Short_Substring_Finds_Cyrillic_Word()
    {
        var result = await db.SearchAsync("коф");

        AssertMatch(result, PostLink(103), 75, Dt(3), CoffeePostsTotal);
    }

    [Theory]
    [InlineData("кофе")]
    [InlineData("КОФЕ")]
    [InlineData("Кофе")]
    [InlineData("кОфЕ")]
    [InlineData("  кофе  ")]
    public async Task Search_Is_Case_Insensitive_And_Ignores_Surrounding_Spaces(string prompt)
    {
        var result = await db.SearchAsync(prompt);

        AssertMatch(result, PostLink(103), 75, Dt(3), CoffeePostsTotal);
    }

    [Fact]
    public async Task Uppercase_Text_In_Database_Found_By_Lowercase_Prompt()
    {
        // В базе «РАСПРОДАЖА»: старый LIKE на SQLite регистронезависим только для ASCII,
        // FTS5 trigram (case folding для Unicode) находит.
        var result = await db.SearchAsync("распродажа");

        AssertMatch(result, PostLink(104), 50, Dt(4), 1);
    }

    [Fact]
    public async Task Lowercase_Text_In_Database_Found_By_Uppercase_Prompt()
    {
        // В базе «утренний КОФЕ», ищем «УТРЕННИЙ».
        var result = await db.SearchAsync("УТРЕННИЙ");

        AssertMatch(result, PostLink(106), 25, Dt(6), 1);
    }

    [Fact]
    public async Task Phrase_Finds_Words_In_Order()
    {
        var result = await db.SearchAsync("скидка на кофе");

        AssertMatch(result, PostLink(102), 50, Dt(2), 1);
    }

    [Fact]
    public async Task Phrase_With_Another_Word_Order_Finds_Nothing()
    {
        var result = await db.SearchAsync("скидка кофе");

        Assert.Equal(SearchResultError.NothingFound, result.Error);
        Assert.Equal(0, result.TotalCount);
        Assert.Null(result.Link);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("к")]
    [InlineData("ко")]
    [InlineData("  ко  ")]
    public async Task Short_Or_Empty_Prompt_Is_PromptTooShort(string prompt)
    {
        var result = await db.SearchAsync(prompt);

        Assert.Equal(SearchResultError.PromptTooShort, result.Error);
        Assert.Equal(0, result.TotalCount);
        Assert.Null(result.Link);
    }

    [Fact]
    public async Task Unknown_Word_Is_NothingFound()
    {
        var result = await db.SearchAsync("неттакогослова");

        Assert.Equal(SearchResultError.NothingFound, result.Error);
        Assert.Equal(0, result.TotalCount);
        Assert.Null(result.Link);
    }

    [Fact]
    public async Task Pagination_Returns_Each_Post_Once_Ordered_By_Confidence_Then_Date()
    {
        // У поста 103 два распознавания «кофе» (0.25 и 0.75) — в выдаче он один раз, с максимумом 75.
        var expected = new[]
        {
            (Link: PostLink(103), Confidence: 75, DT: Dt(3)),
            (Link: PostLink(102), Confidence: 50, DT: Dt(2)),
            (Link: PostLink(101), Confidence: 50, DT: Dt(1)),
            (Link: PostLink(106), Confidence: 25, DT: Dt(6)),
        };

        var links = new List<string>();

        for (var offset = 0; offset < expected.Length; offset++)
        {
            var result = await db.SearchAsync(Coffee, offset);

            AssertMatch(result, expected[offset].Link, expected[offset].Confidence, expected[offset].DT, CoffeePostsTotal);
            links.Add(result.Link);
        }

        Assert.Equal(expected.Length, links.Distinct().Count());
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(100)]
    public async Task Offset_Beyond_Last_Result_Is_NothingFound(int offset)
    {
        var result = await db.SearchAsync(Coffee, offset);

        Assert.Equal(SearchResultError.NothingFound, result.Error);
        Assert.Equal(0, result.TotalCount);
        Assert.Null(result.Link);
    }

    [Fact]
    public async Task Comment_Item_Searches_Only_Comments()
    {
        var first = await db.SearchAsync(Coffee, 0, SearchItem.Comment);
        AssertMatch(first, CommentLink(201), 50, Dt(1, 11), 2);

        var second = await db.SearchAsync(Coffee, 1, SearchItem.Comment);
        AssertMatch(second, CommentLink(202), 25, Dt(2, 11), 2);

        var beyond = await db.SearchAsync(Coffee, 2, SearchItem.Comment);
        Assert.Equal(SearchResultError.NothingFound, beyond.Error);
        Assert.Equal(0, beyond.TotalCount);
    }

    [Fact]
    public async Task Post_Item_Does_Not_Include_Comments()
    {
        // «скидка на кофе» есть и у поста 102, и у комментария 202.
        var post = await db.SearchAsync("скидка на кофе", 0, SearchItem.Post);
        AssertMatch(post, PostLink(102), 50, Dt(2), 1);

        var comment = await db.SearchAsync("скидка на кофе", 0, SearchItem.Comment);
        AssertMatch(comment, CommentLink(202), 25, Dt(2, 11), 1);
    }

    [Fact]
    public async Task All_Item_Returns_Posts_And_Comments_Together()
    {
        var expected = new[]
        {
            (Link: PostLink(103), Confidence: 75, DT: Dt(3)),
            (Link: PostLink(102), Confidence: 50, DT: Dt(2)),
            (Link: CommentLink(201), Confidence: 50, DT: Dt(1, 11)),
            (Link: PostLink(101), Confidence: 50, DT: Dt(1)),
            (Link: PostLink(106), Confidence: 25, DT: Dt(6)),
            (Link: CommentLink(202), Confidence: 25, DT: Dt(2, 11)),
        };

        for (var offset = 0; offset < expected.Length; offset++)
        {
            var result = await db.SearchAsync(Coffee, offset, SearchItem.All);

            AssertMatch(result, expected[offset].Link, expected[offset].Confidence, expected[offset].DT, expected.Length);
        }

        var beyond = await db.SearchAsync(Coffee, expected.Length, SearchItem.All);
        Assert.Equal(SearchResultError.NothingFound, beyond.Error);
    }

    [Theory]
    [InlineData("@testchannel")]
    [InlineData("@TESTCHANNEL")]
    [InlineData("пишите @")]
    public async Task Prompt_With_At_Sign_Finds_Post(string prompt)
    {
        var result = await db.SearchAsync(prompt);

        AssertMatch(result, PostLink(107), 50, Dt(7), 1);
    }

    [Fact]
    public async Task Special_Characters_Are_Safe_And_Do_Not_Break_Search()
    {
        // Ни один из этих запросов не должен упасть на разборе MATCH-выражения FTS5
        // (кавычки/операторы/спецсимволы внутри фразы — обычный текст) и ничего не находит.
        var prompts = new[]
        {
            "%кофе_",
            "кофе%",
            "\"кофе\"",
            "кофе\"",
            "\"\"\"",
            "'кофе'",
            "*кофе*",
            "кофе*",
            "-кофе",
            "кофе OR чай",
            "___",
            "кофе; DROP TABLE \"Item\";--",
        };

        foreach (var prompt in prompts)
        {
            var result = await db.SearchAsync(prompt);

            Assert.Equal(SearchResultError.NothingFound, result.Error);
            Assert.Equal(0, result.TotalCount);
        }

        // Таблица Item на месте, обычный поиск работает как раньше.
        AssertMatch(await db.SearchAsync(Coffee), PostLink(103), 75, Dt(3), CoffeePostsTotal);
    }

    [Theory]
    [InlineData("@testchannel", "https://t.me/testchannel/101")]
    [InlineData("testchannel", "https://t.me/testchannel/101")]
    [InlineData("@@testchannel", "https://t.me/testchannel/101")]
    [InlineData(null, "https://t.me/c/123456789/101")]
    [InlineData("", "https://t.me/c/123456789/101")]
    [InlineData("@", "https://t.me/c/123456789/101")]
    public async Task Post_Link_Depends_On_Channel_Tag(string channelTag, string expectedLink)
    {
        // Пост 101 — третий результат «кофе» (offset 2).
        var result = await db.SearchAsync(Coffee, 2, SearchItem.Post, new ChannelInfoStub(channelTag));

        AssertMatch(result, expectedLink, 50, Dt(1), CoffeePostsTotal);
    }

    [Fact]
    public async Task Comment_Link_Uses_Discussion_Group_Id()
    {
        var info = new ChannelInfoStub(discussionGroupId: -1009876543210L);

        var result = await db.SearchAsync(Coffee, 0, SearchItem.Comment, info);

        AssertMatch(result, CommentLink(201, -1009876543210L), 50, Dt(1, 11), 2);
    }
}
