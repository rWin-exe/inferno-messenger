using Avalonia.Headless;
using Microsoft.Extensions.DependencyInjection;
using Inferno.Client.Models;
using Inferno.Client.Services;
using Inferno.Client.ViewModels;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Xunit;

namespace Inferno.Client.Mobile.Tests;

/// <summary>
/// The mobile shell (<c>MobileShellViewModel.cs</c>, the part of
/// <see cref="ShellViewModel"/> only the Android and iOS heads compile) built
/// from the mobile app's own container, signed in to a
/// <see cref="StubServer"/>. Each test runs on Avalonia's headless UI thread,
/// as the view model posts its work there.
/// </summary>
public sealed class MobileShellViewModelTests
{
    internal static readonly UserDto User = new(
        Guid.Parse("00000000-0000-0000-0000-00000000a11c"),
        "anna",
        "Anna",
        InfernoRoles.Member,
        "#F2A65A",
        string.Empty,
        DateTimeOffset.UtcNow.AddDays(-30),
        TwoFactorEnabled: false);

    private static readonly Uri ServerUri = new("https://inferno.test/");

    [Fact]
    public Task Back_closes_the_topmost_layer_first_and_leaves_the_rest_to_the_view() => RunAsync(shell =>
    {
        var vm = shell.ViewModel;
        vm.IsMemberPanelOpen = true;
        vm.ToggleEmojiPickerCommand.Execute(null);

        Assert.True(vm.CloseTopmostLayer());
        Assert.False(vm.IsEmojiPickerOpen);
        Assert.True(vm.IsMemberPanelOpen);

        Assert.True(vm.CloseTopmostLayer());
        Assert.False(vm.IsMemberPanelOpen);

        // Nothing of the conversation's own is open: the view goes back a page.
        Assert.False(vm.CloseTopmostLayer());
        return Task.CompletedTask;
    });

    [Fact]
    public Task The_profile_shows_what_is_stored_and_refuses_what_the_server_would() => RunAsync(async shell =>
    {
        var vm = shell.ViewModel;
        vm.PrepareMobileProfile();
        Assert.Equal("Anna", vm.MobileDisplayName);
        // The stored status, not the "Online" shown for an empty one.
        Assert.Equal(string.Empty, vm.MobileStatus);

        vm.MobileDisplayName = "A";
        await vm.SaveMobileProfileCommand.ExecuteAsync(null);
        Assert.Equal("Der Anzeigename muss 2–32 Zeichen lang sein.", vm.MobileProfileError);

        vm.MobileDisplayName = "Anna B.";
        vm.MobileStatus = new string('x', 65);
        await vm.SaveMobileProfileCommand.ExecuteAsync(null);
        Assert.Equal("Der Status darf maximal 64 Zeichen enthalten.", vm.MobileProfileError);
        Assert.DoesNotContain("PATCH /api/me", shell.Server.Requests);

        vm.MobileStatus = "  Bereit  ";
        await vm.SaveMobileProfileCommand.ExecuteAsync(null);

        Assert.Contains("PATCH /api/me", shell.Server.Requests);
        Assert.Null(vm.MobileProfileError);
        Assert.Equal("Anna B.", vm.UserDisplayName);
        Assert.Equal("Bereit", vm.UserStatus);
        Assert.Equal("Anna B.", shell.Session.User!.DisplayName);
        Assert.Equal("Profil gespeichert.", vm.ToastMessage);

        // Shown again, the tab drops what was wrong last time.
        vm.MobileDisplayName = "A";
        await vm.SaveMobileProfileCommand.ExecuteAsync(null);
        vm.PrepareMobileProfile();
        Assert.Null(vm.MobileProfileError);
        Assert.Equal("Anna B.", vm.MobileDisplayName);
    });

    [Fact]
    public Task The_chat_list_holds_every_room_with_unread_ones_first_and_follows_changes() => RunAsync(async shell =>
    {
        var lobby = Room("lobby", position: 0, unread: 0);
        var raid = Room("raid", position: 1, unread: 4);
        var afk = Room("afk", position: 2, unread: 0);
        shell.Server.Channels.AddRange([lobby, raid, afk]);
        var vm = shell.ViewModel;
        vm.AttachChatList();
        vm.SetConversationOnScreen(false);

        await vm.OpenRoomFromMobileAsync(afk.Id);
        vm.UpdateChatList();

        // Unread first; the rest in the server's order (no messages yet).
        Assert.Equal(["raid", "lobby", "afk"], vm.ChatList.Cast<RoomItemViewModel>().Select(room => room.Name));

        // A favorite goes to the top; read, the raid keeps its place by its
        // newest message, ahead of the lobby without any.
        var afkItem = vm.Rooms.Single(room => room.Name == "afk");
        afkItem.IsFavorite = true;
        vm.Rooms.Single(room => room.Name == "raid").UnreadCount = 0;
        await UntilAsync(() => vm.ChatList.Cast<RoomItemViewModel>().Select(room => room.Name).SequenceEqual(["afk", "raid", "lobby"]));
    });

    [Fact]
    public Task A_conversation_counts_as_read_only_once_it_is_on_screen() => RunAsync(async shell =>
    {
        var lobby = Room("lobby", position: 0, unread: 3);
        shell.Server.Channels.Add(lobby);
        var vm = shell.ViewModel;
        vm.SetWindowActive(true);

        // The phone shows the list: opening the room in the view model
        // alone (at start) does not read it.
        vm.SetConversationOnScreen(false);
        await vm.OpenRoomFromMobileAsync(lobby.Id);
        var room = vm.Rooms.Single();
        Assert.Equal(lobby.Id, vm.SelectedRoom?.Id);
        Assert.Equal(3, room.UnreadCount);

        // Its page is shown: now it is read.
        vm.SetConversationOnScreen(true);
        Assert.Equal(0, room.UnreadCount);
    });

    [Fact]
    public Task Push_to_talk_comes_from_the_settings_and_is_saved_when_switched() => RunAsync(shell =>
    {
        var settings = shell.Settings.Current;
        settings.VoiceMode = AppSettings.VoiceModePtt;
        shell.Settings.Save(settings);

        var vm = shell.ViewModel;
        vm.LoadMobileSettings();
        Assert.True(vm.IsPttEnabled);

        vm.IsPttEnabled = false;
        Assert.Equal(AppSettings.VoiceModeVad, shell.Settings.Current.VoiceMode);
        Assert.Equal(AppSettings.VoiceModeVad, new SettingsStore(shell.Paths).Current.VoiceMode);
        Assert.Equal("Voice-Aktivierung", vm.InputModeLabel);

        vm.IsPttEnabled = true;
        Assert.Equal(AppSettings.VoiceModePtt, new SettingsStore(shell.Paths).Current.VoiceMode);
        Assert.Equal("Push-to-Talk", vm.InputModeLabel);
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_room_not_in_the_list_yet_is_loaded_before_it_opens_and_unread_counts_show_as_badges() => RunAsync(async shell =>
    {
        var lobby = Room("lobby", position: 0, unread: 3);
        var raid = Room("raid", position: 1, unread: 150);
        shell.Server.Channels.AddRange([lobby, raid]);
        var vm = shell.ViewModel;
        vm.SetWindowActive(true);

        await vm.OpenRoomFromMobileAsync(lobby.Id);

        Assert.Equal(["lobby", "raid"], vm.Rooms.Select(room => room.Name));
        Assert.Equal(lobby.Id, vm.SelectedRoom?.Id);
        Assert.Equal("lobby", vm.RoomTitle);
        var shownRoom = vm.Rooms[0];
        var otherRoom = vm.Rooms[1];
        // What is on screen while the app is in front is read.
        Assert.False(shownRoom.HasUnread);
        Assert.True(otherRoom.HasUnread);
        Assert.Equal("99+", otherRoom.UnreadBadge);

        vm.MarkAllReadCommand.Execute(null);
        Assert.Equal(0, otherRoom.UnreadCount);
        Assert.False(otherRoom.HasUnread);

        // A room that is gone by now opens nothing.
        await vm.OpenRoomFromMobileAsync(Guid.NewGuid());
        Assert.Equal(lobby.Id, vm.SelectedRoom?.Id);
    });

    [Fact]
    public Task A_room_list_that_cannot_be_loaded_is_said_and_opens_nothing() => RunAsync(async shell =>
    {
        shell.Server.FailChannels = true;
        var vm = shell.ViewModel;

        await vm.OpenRoomFromMobileAsync(Guid.NewGuid());

        Assert.Null(vm.SelectedRoom);
        Assert.True(vm.ToastVisible);
        Assert.True(vm.IsToastError);
        Assert.False(string.IsNullOrWhiteSpace(vm.ToastMessage));
    });

    [Fact]
    public Task Signing_out_ends_the_session_on_the_server_and_on_the_device_once() => RunAsync(async shell =>
    {
        var vm = shell.ViewModel;
        var signedOut = 0;
        vm.SignedOut += () => signedOut++;
        shell.Sessions.Save(new PersistedSession
        {
            ServerUrl = ServerUri.ToString(),
            Username = User.Username,
            DisplayName = User.DisplayName,
            RefreshToken = "refresh-token",
            RefreshTokenExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
            SessionId = shell.Session.SessionId!.Value
        });
        Assert.True(File.Exists(shell.Paths.SessionFile));

        await vm.LogoutCommand.ExecuteAsync(null);
        await vm.LogoutCommand.ExecuteAsync(null);

        Assert.Equal(1, signedOut);
        Assert.Single(shell.Server.Requests, request => request == "POST /api/auth/logout");
        Assert.False(shell.Session.IsAuthenticated);
        Assert.False(File.Exists(shell.Paths.SessionFile));
        Assert.False(vm.Voice.IsActive);
    });

    [Fact]
    public Task An_expired_session_signs_out_once_and_says_why() => RunAsync(async shell =>
    {
        var vm = shell.ViewModel;
        var signedOut = 0;
        vm.SignedOut += () => signedOut++;

        // Ended elsewhere (password changed, device removed): reported by
        // the API client each time a request is refused.
        shell.Session.NotifyExpired();
        shell.Session.NotifyExpired();
        await UntilAsync(() => signedOut > 0);
        await Task.Delay(100);

        Assert.Equal(1, signedOut);
        Assert.Equal("Dieses Gerät ist nicht mehr angemeldet. Melde dich erneut an.", vm.ToastMessage);
        Assert.True(vm.IsToastError);
        Assert.False(shell.Session.IsAuthenticated);
        // Nothing to revoke: the server ended the session already.
        Assert.DoesNotContain("POST /api/auth/logout", shell.Server.Requests);
    });

    private static ChannelDto Room(string name, int position, int unread) => new(
        Guid.NewGuid(),
        name,
        string.Empty,
        position,
        IsDefault: position == 0,
        CreatedAt: DateTimeOffset.UtcNow.AddDays(-1),
        UnreadCount: unread,
        NewestUnreadAt: unread > 0 ? DateTimeOffset.UtcNow.AddMinutes(-5) : null);

    internal static Task RunAsync(Func<Shell, Task> test) =>
        HeadlessUnitTestSession.GetOrStartForAssembly(typeof(MobileShellViewModelTests).Assembly).Dispatch(
            async () =>
            {
                await using var shell = Shell.SignIn();
                await test(shell);
                return true;
            },
            CancellationToken.None);

    private static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The shell did not get there in time.");
            await Task.Delay(20);
        }
    }

    /// <summary>A signed-in mobile shell with its own profile directory.</summary>
    internal sealed class Shell : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        private readonly string _directory;

        private Shell(ServiceProvider services, string directory)
        {
            _services = services;
            _directory = directory;
            Paths = services.GetRequiredService<AppPaths>();
            Session = services.GetRequiredService<AppSession>();
            Settings = services.GetRequiredService<SettingsStore>();
            Sessions = services.GetRequiredService<SessionStore>();
            services.GetRequiredService<InfernoApiClient>().Configure(ServerUri, Server);
            Session.Set(
                new AuthResponse(
                    "access-token",
                    DateTimeOffset.UtcNow.AddHours(1),
                    "refresh-token",
                    DateTimeOffset.UtcNow.AddDays(30),
                    User,
                    Guid.NewGuid()),
                new ServerInfoDto(
                    "Test",
                    InfernoInfo.Version,
                    InfernoInfo.ProtocolVersion,
                    SetupRequired: false,
                    RegistrationRequiresInvite: true,
                    RegistrationOpen: false,
                    Motd: null,
                    VoicePort: 5444,
                    MaxVoiceUsersPerChannel: 16,
                    StartedAt: DateTimeOffset.UtcNow,
                    Limits: new InfernoLimits()),
                ServerUri,
                certificateFingerprint: null);
            ViewModel = services.GetRequiredService<ShellViewModel>();
            // As ShellView does: the member list starts closed on a phone.
            ViewModel.IsMemberPanelOpen = false;
        }

        public StubServer Server { get; } = new();

        /// <summary>The app's own container, signed in to <see cref="Server"/>.</summary>
        public IServiceProvider Services => _services;

        /// <summary>The shell's view, built as the app builds it (MobileRootView).</summary>
        public Views.ShellView CreateView() => new(
            ViewModel,
            _services.GetRequiredService<DialogService>(),
            _services.GetRequiredService<ScreenShareViewerViewModel>(),
            _services.GetRequiredService<SettingsViewModel>(),
            _services.GetRequiredService<AdminViewModel>(),
            _services.GetRequiredService<SearchViewModel>(),
            _services.GetRequiredService<PrivateRoomViewModel>(),
            _services.GetRequiredService<ManageRoomViewModel>());
        public AppPaths Paths { get; }
        public AppSession Session { get; }
        public SettingsStore Settings { get; }
        public SessionStore Sessions { get; }
        public ShellViewModel ViewModel { get; }

        public static Shell SignIn()
        {
            var directory = Path.Combine(Path.GetTempPath(), $"inferno-mobile-shell-{Guid.NewGuid():N}");
            var previous = Environment.GetEnvironmentVariable("INFERNO_CONFIG_DIR");
            Environment.SetEnvironmentVariable("INFERNO_CONFIG_DIR", directory);
            try
            {
                var services = new ServiceCollection();
                App.ConfigureServices(services);
                // No native audio engine in these tests (SilentAudioEngine).
                services.AddSingleton(new AudioDeviceService(() => new SilentAudioEngine()));
                var provider = services.BuildServiceProvider();
                // Created while the variable points at the test's directory.
                provider.GetRequiredService<AppPaths>();
                return new Shell(provider, directory);
            }
            finally
            {
                Environment.SetEnvironmentVariable("INFERNO_CONFIG_DIR", previous);
            }
        }

        public async ValueTask DisposeAsync()
        {
            ViewModel.Dispose();
            await _services.DisposeAsync();
            try
            {
                Directory.Delete(_directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
