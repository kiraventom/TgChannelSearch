using System.Text.Json;
using Xunit;

namespace TgChannelSearch.Tests;

public sealed class ConfigTests : IDisposable
{
    private const string DefaultToken = "123456:ABC-DEF1234ghIkl-zyx57W2v1u123ew11";

    private readonly string _dir;
    private readonly string _configPath;

    public ConfigTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"tgchannelsearch_config_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        _configPath = Path.Combine(_dir, "config.json");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void Missing_File_Is_Created_With_Example_Token()
    {
        Assert.False(File.Exists(_configPath));

        Assert.True(Config.TryLoad(_dir, out var config));

        Assert.True(File.Exists(_configPath));
        Assert.Equal(DefaultToken, config.Token);

        // Созданный файл — валидный JSON, десериализуется в тот же токен.
        var fromFile = JsonSerializer.Deserialize<Config>(File.ReadAllText(_configPath));
        Assert.Equal(DefaultToken, fromFile.Token);
    }

    [Fact]
    public void Created_File_Is_Readable_By_Owner_Only_On_Unix()
    {
        Assert.True(Config.TryLoad(_dir, out _));

        if (OperatingSystem.IsWindows())
            return;

        // 600: в файле лежит токен бота.
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_configPath));
    }

    [Fact]
    public void Existing_File_Is_Read_But_Not_Overwritten()
    {
        const string content = "{\n  \"Token\": \"999:custom-token\"\n}";
        File.WriteAllText(_configPath, content);

        var modeBefore = UnixFileMode.None;
        if (!OperatingSystem.IsWindows())
        {
            // Права, отличные от 600: TryLoad не должен их трогать.
            modeBefore = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
            File.SetUnixFileMode(_configPath, modeBefore);
        }

        var writeTimeBefore = File.GetLastWriteTimeUtc(_configPath);

        Assert.True(Config.TryLoad(_dir, out var config));

        Assert.Equal("999:custom-token", config.Token);
        Assert.Equal(content, File.ReadAllText(_configPath));
        Assert.Equal(writeTimeBefore, File.GetLastWriteTimeUtc(_configPath));

        if (!OperatingSystem.IsWindows())
            Assert.Equal(modeBefore, File.GetUnixFileMode(_configPath));
    }

    [Fact]
    public void Broken_Json_Returns_False()
    {
        File.WriteAllText(_configPath, "{ это не json");

        Assert.False(Config.TryLoad(_dir, out var config));
        Assert.Null(config);
    }

    [Fact]
    public void Trailing_Commas_Are_Allowed_In_Existing_File()
    {
        File.WriteAllText(_configPath, "{ \"Token\": \"777:trailing\", }");

        Assert.True(Config.TryLoad(_dir, out var config));
        Assert.Equal("777:trailing", config.Token);
    }
}
