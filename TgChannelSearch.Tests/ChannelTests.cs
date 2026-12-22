using TgChannelLib;
using Xunit;

namespace TgChannelSearch.Tests;

public class ChannelTests
{
    [Fact]
    public void Numeric_File_Name_Parses_Id_And_Keeps_Path()
    {
        var path = Path.Combine(Path.DirectorySeparatorChar.ToString(), "data", "123456789.db");

        Assert.True(Channel.TryParse(path, out var channel));

        Assert.Equal(123456789L, channel.Id);
        Assert.Equal(path, channel.DbPath);
        Assert.Equal(123456789L, ((IChannelInfo)channel).ChannelId);
        Assert.Null(((IChannelInfo)channel).DiscussionGroupId);
        Assert.Null(channel.ChannelTag);
    }

    [Fact]
    public void Channel_Tag_Is_Visible_Through_IChannelInfo()
    {
        Assert.True(Channel.TryParse("/data/123456789.db", out var channel));

        channel.ChannelTag = "@testchannel";

        Assert.Equal("@testchannel", ((IChannelInfo)channel).ChannelTag);
    }

    [Theory]
    [InlineData("/data/abc123.db")]
    [InlineData("/data/channel.db")]
    [InlineData("/data/123456789.db.bak")]
    [InlineData("/data/.db")]
    [InlineData("")]
    [InlineData(null)]
    public void Non_Numeric_File_Name_Returns_False(string path)
    {
        Assert.False(Channel.TryParse(path, out var channel));
        Assert.Null(channel);
    }
}
