using Headroom.Core.Optimization;

namespace Headroom.Tests.Optimization;

public sealed class CommandLineParserTests
{
    private static readonly HashSet<string> Files = new(StringComparer.OrdinalIgnoreCase)
    {
        @"C:\Program Files\Acme App\acme.exe",
        @"C:\Windows\system32\svchost.exe",
        @"C:\Tools\svc.exe",
    };

    private static ParsedCommand Parse(string? text) => CommandLineParser.Parse(text, Files.Contains);

    [Fact]
    public void Quoted_path_with_arguments()
    {
        var parsed = Parse("\"C:\\Program Files\\Acme App\\acme.exe\" -service /x");
        Assert.Equal(@"C:\Program Files\Acme App\acme.exe", parsed.ExecutablePath);
        Assert.Equal("-service /x", parsed.Arguments);
    }

    [Fact]
    public void Unquoted_path_with_spaces_is_resolved_against_disk()
    {
        var parsed = Parse(@"C:\Program Files\Acme App\acme.exe -run");
        Assert.Equal(@"C:\Program Files\Acme App\acme.exe", parsed.ExecutablePath);
        Assert.Equal("-run", parsed.Arguments);
    }

    [Fact]
    public void Path_without_extension_gets_exe()
    {
        var parsed = Parse(@"C:\Tools\svc /flag");
        Assert.Equal(@"C:\Tools\svc.exe", parsed.ExecutablePath);
        Assert.Equal("/flag", parsed.Arguments);
    }

    [Fact]
    public void Svchost_group_is_extracted()
    {
        var parsed = Parse(@"C:\Windows\system32\svchost.exe -k netsvcs -p");
        Assert.Equal(@"C:\Windows\system32\svchost.exe", parsed.ExecutablePath);
        Assert.Equal("netsvcs", CommandLineParser.GetSvchostGroup(parsed.Arguments));
        Assert.Equal("LocalServiceNetworkRestricted", CommandLineParser.GetSvchostGroup("-k \"LocalServiceNetworkRestricted\" -p"));
        Assert.Null(CommandLineParser.GetSvchostGroup("-service"));
    }

    [Fact]
    public void Environment_variables_and_nt_prefixes_are_expanded()
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Assert.Equal(windows + @"\system32\a.exe", CommandLineParser.Parse(@"%SystemRoot%\system32\a.exe -x", _ => true).ExecutablePath);
        Assert.Equal(windows + @"\system32\a.exe", CommandLineParser.Parse(@"\SystemRoot\system32\a.exe", _ => true).ExecutablePath);
        Assert.Equal(@"C:\x\a.exe", CommandLineParser.Parse(@"\??\C:\x\a.exe", _ => true).ExecutablePath);
    }

    [Fact]
    public void Missing_program_falls_back_to_first_exe_in_text()
    {
        var parsed = Parse(@"D:\Gone Away\prog.exe --opt");
        Assert.Equal(@"D:\Gone Away\prog.exe", parsed.ExecutablePath);
        Assert.Equal("--opt", parsed.Arguments);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Blank_input_gives_no_executable(string? text)
    {
        Assert.Null(Parse(text).ExecutablePath);
    }

    [Fact]
    public void Quoted_without_closing_quote_is_tolerated()
    {
        Assert.Equal(@"C:\Tools\svc.exe", Parse("\"C:\\Tools\\svc.exe").ExecutablePath);
    }
}
