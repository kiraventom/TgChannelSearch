using Xunit;

namespace TgChannelSearch.Tests;

/// <summary>
/// callback_data кнопок пагинации — «{queryId}:{page}»; разбор не должен ломаться на
/// произвольных данных от Telegram (лишние ':', пробелы, отрицательный page и т.п.).
/// </summary>
public class CallbackDataTests
{
    private const string QueryId = "0123456789abcdef0123456789abcdef";

    [Fact]
    public void Format_Produces_QueryId_And_Page()
    {
        Assert.Equal("abc:0", CallbackData.Format("abc", 0));
        Assert.Equal("abc:2", CallbackData.Format("abc", 2));
        Assert.Equal($"{QueryId}:17", CallbackData.Format(QueryId, 17));
    }

    [Theory]
    [InlineData("abc:0", "abc", 0)]
    [InlineData("abc:2", "abc", 2)]
    [InlineData("0123456789abcdef0123456789abcdef:17", "0123456789abcdef0123456789abcdef", 17)]
    [InlineData("abc:2147483647", "abc", 2147483647)]
    public void TryParse_Valid_Data(string data, string expectedQueryId, int expectedPage)
    {
        Assert.True(CallbackData.TryParse(data, out var queryId, out var page));

        Assert.Equal(expectedQueryId, queryId);
        Assert.Equal(expectedPage, page);
    }

    [Fact]
    public void Roundtrip_With_Generated_QueryId()
    {
        var queryId = Guid.NewGuid().ToString("N");
        var data = CallbackData.Format(queryId, 5);

        Assert.True(CallbackData.TryParse(data, out var parsedId, out var page));

        Assert.Equal(queryId, parsedId);
        Assert.Equal(5, page);
    }

    [Theory]
    [InlineData(null)]                  // нет данных
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]                 // нет ':'
    [InlineData(":1")]                  // пустой id
    [InlineData("  :1")]                // id из одних пробелов
    [InlineData("abc:")]                // пустой page
    [InlineData("abc:x")]               // нечисловой page
    [InlineData("abc:1.5")]
    [InlineData("abc:-1")]              // отрицательный page
    [InlineData("abc:1:2")]             // лишний ':'
    [InlineData("кофе:на:столе:1")]     // старый формат с ':' в prompt не разбирается
    [InlineData("abc:2147483648")]      // page за пределами int
    public void TryParse_Invalid_Data(string data)
    {
        Assert.False(CallbackData.TryParse(data, out var queryId, out var page));

        Assert.Null(queryId);
        Assert.Equal(0, page);
    }
}
