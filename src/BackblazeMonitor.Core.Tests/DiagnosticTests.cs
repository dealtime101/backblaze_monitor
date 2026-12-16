using Xunit;

namespace BackblazeMonitor.Core.Tests;

public class DiagnosticTests
{
    private static readonly DateTime Now = new(2026, 12, 16, 12, 0, 0);

    private static string Mask(string s, params (string, string)[] known) => Diagnostic.Mask(s, known);

    [Theory]
    [InlineData(@"Could not find file 'D:\Photos\Noel chez Dany's\a b.jpg'.", "Could not find file '<path>'.")]
    [InlineData(@"The process cannot access the file 'E:\x y\z.txt' because it is being used", "The process cannot access the file '<path>' because it is being used")]
    [InlineData(@"Access to the path 'C:\Users\dany\x' is denied.", "Access to the path '<path>' is denied.")]
    [InlineData(@"   at A.B() in C:\src dir\Foo.cs:line 12", "   at A.B() in <path>:line 12")]
    [InlineData(@"Le chemin 'D:\a b' est refuse", "Le chemin '<path>' est refuse")]
    [InlineData(@"Could not move 'D:\a b' to 'E:\c d', it doesn't exist", "Could not move '<path>' to '<path>', it doesn't exist")]
    [InlineData(@"File 'D:\Girls' photo.jpg' is locked", "File '<path>' is locked")]
    [InlineData(@"File 'D:\Girls' photos\x.jpg' is locked", "File '<path>' is locked")]
    [InlineData(@"Identity file C:\my keys\id not accessible: No such file", "Identity file <path>: No such file")]
    [InlineData(@"copy D:\a b to E:\c d", "copy <path>")]
    [InlineData("opened D:/My files/a b.txt and more", "opened <path>")]
    [InlineData(@"\\nas\famille\impots 2026.pdf", "<path>")]
    [InlineData("\"D:\\a b\" then", "\"<path>\" then")]
    [InlineData("file:///C:/a/b", "<path>")]
    [InlineData(@"C:\ProgramData\Backblaze\bzdata\bzinfo.xml locked", @"C:\ProgramData\Backblaze\bzdata\bzinfo.xml locked")]
    [InlineData(@"C:\ProgramData\Backup of Dany\x", "<path>")]
    [InlineData(@"C:\WindowsOld\x", "<path>")]
    [InlineData("connect to host 192.168.1.20 port 22", "connect to host <ip> port 22")]
    [InlineData("Version=10.0.0.0, https://example.org/x", "Version=10.0.0.0, https://example.org/x")]
    [InlineData("root@nas: Permission denied", "<address> Permission denied")]
    public void Personal_text_is_hidden(string text, string want) => Assert.Equal(want, Mask(text));

    [Fact]
    public void Every_line_is_masked_and_the_line_ends_stay() =>
        Assert.Equal("a <path>\r\nb <path>\r\nc", Mask("a D:\\x y\r\nb E:\\z\r\nc"));

    [Fact]
    public void Known_values_whole_words_longest_first()
    {
        var known = new[] { ("dan", "<user>"), (@"C:\Users\Dan\Tile", "<tile folder>"), ("", "<empty>"), ("DAN-PC", "<computer>") };
        Assert.Equal(@"<tile folder>\error.log <computer> <user> standard", Mask(@"c:\users\dan\tile\error.log dan-pc Dan standard", known));
    }

    [Fact]
    public void Settings_show_that_the_private_lines_are_filled_in_only()
    {
        var s = new Settings { VacationHost = "dany@nas", VacationKey = @"C:\k\id", AlertUrl = "https://ntfy.sh/topic", IgnoreDisks = "E" };
        var text = Diagnostic.Build(
            new[] { "Windows 10.0.1.2" },
            new (string, IEnumerable<string>)[] { ("settings.txt", Diagnostic.SettingsLines(s)), ("error.log", new[] { "dany nas https://ntfy.sh/topic nasal" }) },
            Diagnostic.Secrets(s));
        Assert.StartsWith("Windows 10.0.1.2\r\n\r\n== settings.txt ==\r\nTopMost=", text);
        Assert.Contains("VacationHost=(set, hidden)\r\nVacationKey=(set, hidden)\r\nAlertUrl=(set, hidden)\r\nIgnoreDisks=E\r\n", text);
        Assert.EndsWith("== error.log ==\r\n<host> <host> <alert address> nasal\r\n", text);
        Assert.DoesNotContain(Diagnostic.SettingsLines(new Settings()), l => l.Contains("hidden"));
    }

    [Fact]
    public void Tail_of_the_error_log()
    {
        Assert.Equal("(empty)", Diagnostic.Tail(null));
        Assert.Equal("a\r\nb", Diagnostic.Tail("a\nb\r\n\r\n"));
        var tail = Diagnostic.Tail(string.Join("\r\n", Enumerable.Range(1, 100)));
        Assert.StartsWith("(last 80 of 100 lines)\r\n21\r\n", tail);
        Assert.EndsWith("\r\n100", tail);
    }

    [Fact]
    public void Ages_and_task_states()
    {
        Assert.Equal("unknown", Diagnostic.Age(null, Now));
        Assert.Equal("2026-12-16 11:55 (5 min ago)", Diagnostic.Age(Now.AddMinutes(-5), Now));
        Assert.Equal("2026-12-15 10:00 (26 h ago)", Diagnostic.Age(Now.AddHours(-26), Now));
        Assert.Equal("2026-12-06 12:00 (10 d ago)", Diagnostic.Age(Now.AddDays(-10), Now));
        Assert.Equal("ready, last run 2026-12-16 11:00 (1 h ago), result 0x1", Diagnostic.TaskText(3, Now.AddHours(-1), 1, Now));
        Assert.Equal("disabled, never run", Diagnostic.TaskText(1, new DateTime(1999, 11, 30), 0x41303, Now));
    }
}
