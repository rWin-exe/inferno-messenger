using Inferno.Client.Services;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// What the desktop app writes so that the system hands it <c>inferno:</c>
/// links: the Windows registry values, the Linux desktop entry and the
/// default in mimeapps.list. The Linux files are only written into
/// temporary directories here, never into the real profile.
/// </summary>
public sealed class UriSchemeRegistrationTests : IDisposable
{
    private const string Entry = "x-scheme-handler/inferno=inferno-messenger.desktop";

    private readonly string _home = Path.Combine(Path.GetTempPath(), $"inferno-scheme-{Guid.NewGuid():N}");

    [Fact]
    public void Windows_starts_the_executable_with_the_link_as_one_argument()
    {
        const string executable = @"C:\Users\Ana Lena\Inferno\client\Inferno.Client.exe";

        Assert.Equal(
            "\"C:\\Users\\Ana Lena\\Inferno\\client\\Inferno.Client.exe\" \"%1\"",
            UriSchemeRegistration.WindowsOpenCommand(executable));
        Assert.Equal(
            new (string, string, string)[]
            {
                (@"Software\Classes\inferno", "", "URL:Inferno"),
                (@"Software\Classes\inferno", "URL Protocol", ""),
                (@"Software\Classes\inferno\DefaultIcon", "", $"\"{executable}\",0"),
                (@"Software\Classes\inferno\shell\open\command", "", $"\"{executable}\" \"%1\"")
            },
            UriSchemeRegistration.WindowsRegistryValues(executable));
    }

    [Fact]
    public void Only_the_published_app_registers_itself()
    {
        Assert.True(UriSchemeRegistration.IsPublishedExecutable(Path.Combine(_home, "client", "Inferno.Client")));
        Assert.True(UriSchemeRegistration.IsPublishedExecutable(Path.Combine(_home, "client", "Inferno.Client.exe")));
        Assert.False(UriSchemeRegistration.IsPublishedExecutable(Path.Combine(_home, "dotnet", "dotnet")));
        Assert.False(UriSchemeRegistration.IsPublishedExecutable(Path.Combine(_home, "dotnet", "dotnet.exe")));
        Assert.False(UriSchemeRegistration.IsPublishedExecutable(Path.Combine(_home, "testhost")));
        Assert.False(UriSchemeRegistration.IsPublishedExecutable(null));
    }

    [Fact]
    public void The_desktop_entry_opens_links_with_the_executable()
    {
        Assert.Equal(
            """
            [Desktop Entry]
            Type=Application
            Name=Inferno
            Exec="/opt/inferno/client/Inferno.Client" %u
            MimeType=x-scheme-handler/inferno;
            Terminal=false
            Categories=Network;InstantMessaging;

            """.ReplaceLineEndings("\n"),
            UriSchemeRegistration.DesktopEntry("/opt/inferno/client/Inferno.Client"));
    }

    [Theory]
    [InlineData("/home/ana lena/Inferno.Client", "\"/home/ana lena/Inferno.Client\"")]
    [InlineData("/home/a$b/In\"ferno`/Inferno.Client", "\"/home/a\\\\$b/In\\\\\"ferno\\\\`/Inferno.Client\"")]
    [InlineData("/home/back\\slash/Inferno.Client", "\"/home/back\\\\\\\\slash/Inferno.Client\"")]
    [InlineData("/home/100%/Inferno.Client", "\"/home/100%%/Inferno.Client\"")]
    public void The_path_is_quoted_for_the_exec_key(string path, string expected) =>
        Assert.Equal(expected, UriSchemeRegistration.ExecQuote(path));

    [Fact]
    public void A_path_with_a_line_break_gets_no_desktop_entry() =>
        Assert.Null(UriSchemeRegistration.DesktopEntry("/home/odd\nname/Inferno.Client"));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Without_a_mimeapps_list_one_is_created(string? mimeapps) =>
        Assert.Equal($"[Default Applications]\n{Entry}\n", UriSchemeRegistration.WithDefaultHandler(mimeapps));

    [Fact]
    public void Other_entries_and_groups_stay_and_the_group_is_added()
    {
        const string mimeapps = "# my associations\n[Added Associations]\ntext/plain=gedit.desktop;\n";

        Assert.Equal(
            $"# my associations\n[Added Associations]\ntext/plain=gedit.desktop;\n\n[Default Applications]\n{Entry}\n",
            UriSchemeRegistration.WithDefaultHandler(mimeapps));
    }

    [Fact]
    public void The_entry_goes_into_the_existing_group_before_the_next_one()
    {
        const string mimeapps =
            "[Default Applications]\ntext/html=firefox.desktop\nx-scheme-handler/https=firefox.desktop\n\n" +
            "[Added Associations]\ntext/plain=gedit.desktop;\n";

        Assert.Equal(
            "[Default Applications]\ntext/html=firefox.desktop\nx-scheme-handler/https=firefox.desktop\n" +
            $"{Entry}\n\n[Added Associations]\ntext/plain=gedit.desktop;\n",
            UriSchemeRegistration.WithDefaultHandler(mimeapps));
    }

    [Fact]
    public void Another_handler_for_the_scheme_is_replaced_in_place()
    {
        const string mimeapps =
            "[Default Applications]\ntext/html=firefox.desktop\nx-scheme-handler/inferno = old-inferno.desktop;\ntext/plain=gedit.desktop\n";

        Assert.Equal(
            $"[Default Applications]\ntext/html=firefox.desktop\n{Entry}\ntext/plain=gedit.desktop\n",
            UriSchemeRegistration.WithDefaultHandler(mimeapps));
    }

    [Theory]
    [InlineData($"[Default Applications]\n{Entry}\n")]
    [InlineData("[Default Applications]\nx-scheme-handler/inferno=inferno-messenger.desktop;other.desktop;\n")]
    public void An_entry_that_names_this_app_first_is_left_alone(string mimeapps) =>
        Assert.Equal(mimeapps, UriSchemeRegistration.WithDefaultHandler(mimeapps));

    [Fact]
    public void Writing_the_default_twice_changes_nothing_the_second_time()
    {
        const string mimeapps = "[Added Associations]\ntext/plain=gedit.desktop;";

        var once = UriSchemeRegistration.WithDefaultHandler(mimeapps);

        Assert.Equal(once, UriSchemeRegistration.WithDefaultHandler(once));
    }

    [Fact]
    public void Linux_writes_the_entry_and_the_default_and_rewrites_only_what_differs()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var variables = Variables(("XDG_DATA_HOME", "relative/is/ignored"));
        var mimeapps = Path.Combine(_home, ".config", "mimeapps.list");
        var desktopFile = Path.Combine(_home, ".local", "share", "applications", UriSchemeRegistration.DesktopFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(mimeapps)!);
        File.WriteAllText(mimeapps, "[Default Applications]\ntext/html=firefox.desktop\n");
        File.SetUnixFileMode(mimeapps, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        UriSchemeRegistration.RegisterLinux("/opt/inferno/client/Inferno.Client", variables, _home);

        Assert.Equal(UriSchemeRegistration.DesktopEntry("/opt/inferno/client/Inferno.Client"), File.ReadAllText(desktopFile));
        Assert.Equal($"[Default Applications]\ntext/html=firefox.desktop\n{Entry}\n", File.ReadAllText(mimeapps));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(mimeapps));

        // The next start writes nothing; a moved folder rewrites the entry.
        var written = File.GetLastWriteTimeUtc(desktopFile);
        File.SetLastWriteTimeUtc(desktopFile, written - TimeSpan.FromDays(1));
        File.SetLastWriteTimeUtc(mimeapps, written - TimeSpan.FromDays(1));
        UriSchemeRegistration.RegisterLinux("/opt/inferno/client/Inferno.Client", variables, _home);
        Assert.Equal(written - TimeSpan.FromDays(1), File.GetLastWriteTimeUtc(desktopFile));
        Assert.Equal(written - TimeSpan.FromDays(1), File.GetLastWriteTimeUtc(mimeapps));

        UriSchemeRegistration.RegisterLinux("/srv/moved/Inferno.Client", variables, _home);
        Assert.Contains("Exec=\"/srv/moved/Inferno.Client\" %u\n", File.ReadAllText(desktopFile), StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFiles(_home, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public void Linux_uses_the_xdg_directories_and_follows_a_linked_mimeapps_list()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var data = Path.Combine(_home, "data");
        var config = Path.Combine(_home, "config");
        var dotfiles = Path.Combine(_home, "dotfiles", "mimeapps.list");
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(Path.GetDirectoryName(dotfiles)!);
        File.WriteAllText(dotfiles, "[Default Applications]\n");
        File.CreateSymbolicLink(Path.Combine(config, "mimeapps.list"), dotfiles);

        UriSchemeRegistration.RegisterLinux(
            "/opt/inferno/client/Inferno.Client",
            Variables(("XDG_DATA_HOME", data), ("XDG_CONFIG_HOME", config)),
            _home);

        Assert.True(File.Exists(Path.Combine(data, "applications", UriSchemeRegistration.DesktopFileName)));
        Assert.Equal(dotfiles, new FileInfo(Path.Combine(config, "mimeapps.list")).LinkTarget);
        Assert.Equal($"[Default Applications]\n{Entry}\n", File.ReadAllText(dotfiles));
        Assert.False(Directory.Exists(Path.Combine(_home, ".local")));
    }

    [Theory]
    [InlineData("FLATPAK_ID", "net.inferno.Messenger")]
    [InlineData("SNAP", "/snap/inferno/12")]
    public void Linux_leaves_registering_to_a_flatpak_or_snap(string variable, string value)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        UriSchemeRegistration.RegisterLinux("/app/bin/Inferno.Client", Variables((variable, value)), _home);

        Assert.False(Directory.Exists(_home));
    }

    private static Func<string, string?> Variables(params (string Name, string Value)[] variables) =>
        name => variables.FirstOrDefault(variable => variable.Name == name).Value;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_home, recursive: true);
        }
        catch (Exception)
        {
        }
    }
}
