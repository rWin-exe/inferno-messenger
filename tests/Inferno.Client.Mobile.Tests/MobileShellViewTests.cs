using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Inferno.Client.Models;
using Inferno.Client.Services;
using Inferno.Client.ViewModels;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Xunit;

namespace Inferno.Client.Mobile.Tests;

/// <summary>
/// The mobile shell's view (<c>ShellView.axaml.cs</c>): the pages (chat list,
/// tabs, the conversation pushed over them), the message sheet and the Back
/// button, which the view handles before the view model's layers. Each test
/// puts the view into a phone-sized headless window.
/// </summary>
public sealed class MobileShellViewTests
{
    // A 1×1 PNG, enough for the image viewer.
    private static readonly byte[] TinyPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    [Fact]
    public Task A_chat_opens_as_a_page_over_the_tabs_and_back_returns_to_the_list() =>
        MobileShellViewModelTests.RunAsync(async shell =>
        {
            var lobby = Room("lobby", unread: 2);
            shell.Server.Channels.Add(lobby);
            var (window, view) = Show(shell);
            var vm = shell.ViewModel;
            vm.SetWindowActive(true);
            await vm.OpenRoomFromMobileAsync(lobby.Id);
            var navigation = view.FindControl<NavigationPage>("Navigation")!;
            Assert.Equal(1, navigation.StackDepth);

            // Opened in the background at start, the room is not read yet.
            var room = vm.Rooms.Single();
            Assert.Equal(2, room.UnreadCount);

            await OpenChatAsync(window, view, room);
            Assert.Equal(2, navigation.StackDepth);
            Assert.Equal(0, room.UnreadCount);

            // Back: from the conversation to the list, then the platform's.
            Assert.True(MobileBackNavigation.TryHandle());
            await UntilAsync(window, () => navigation.StackDepth == 1);
            Assert.False(MobileBackNavigation.TryHandle());
            window.Close();
        });

    [Fact]
    public Task Back_on_another_tab_returns_to_the_chats() =>
        MobileShellViewModelTests.RunAsync(shell =>
        {
            var (window, view) = Show(shell);
            var tabs = view.GetVisualDescendants().OfType<TabbedPage>().Single();
            tabs.SelectedIndex = 2;
            Dispatcher.UIThread.RunJobs();

            Assert.True(MobileBackNavigation.TryHandle());
            Assert.Equal(0, tabs.SelectedIndex);
            Assert.False(MobileBackNavigation.TryHandle());
            window.Close();
            return Task.CompletedTask;
        });

    [Fact]
    public Task A_long_press_or_right_click_on_a_message_opens_its_actions_and_back_closes_them() =>
        MobileShellViewModelTests.RunAsync(async shell =>
        {
            var lobby = Room("lobby", unread: 0);
            shell.Server.Channels.Add(lobby);
            shell.Server.Messages.Add(new MessageDto(
                Guid.NewGuid(), lobby.Id, Guid.NewGuid(), "Bert", "#F2A65A", InfernoRoles.Member, "Hallo",
                DateTimeOffset.UtcNow.AddMinutes(-3), null, null));
            var (window, view) = Show(shell);
            var vm = shell.ViewModel;
            await vm.OpenRoomFromMobileAsync(lobby.Id);
            await OpenChatAsync(window, view, vm.Rooms.Single());
            await UntilAsync(window, () => view.GetVisualDescendants().OfType<Border>().Any(border => border.Classes.Contains("message")));

            var message = view.GetVisualDescendants().OfType<Border>().First(border => border.Classes.Contains("message"));
            message.RaiseEvent(new ContextRequestedEventArgs());
            var sheet = view.FindControl<Control>("MessageSheet")!;
            Assert.True(sheet.IsVisible);
            Assert.Same(message.DataContext, view.FindControl<Control>("MessageSheetPanel")!.DataContext);

            Assert.True(MobileBackNavigation.TryHandle());
            Assert.False(sheet.IsVisible);
            window.Close();
        });

    [Fact]
    public Task The_settings_open_as_pages_and_leaving_them_saves() =>
        MobileShellViewModelTests.RunAsync(async shell =>
        {
            var (window, view) = Show(shell);
            var dialogs = shell.Services.GetRequiredService<DialogService>();
            var navigation = view.FindControl<NavigationPage>("Navigation")!;

            // A notice leads to a part: the list, and the part over it.
            _ = dialogs.ShowSettingsAsync(SettingsSection.Password);
            await UntilAsync(window, () => navigation.StackDepth == 3 && !navigation.IsNavigating);
            Assert.Contains(
                view.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Text == "Passwort" && text.IsEffectivelyVisible);

            // Back: to the list, then out of the settings, which saves them.
            Assert.True(MobileBackNavigation.TryHandle());
            await UntilAsync(window, () => navigation.StackDepth == 2 && !navigation.IsNavigating);
            var settings = (SettingsViewModel)view.GetVisualDescendants().OfType<Views.MobileSettingsView>().Single().DataContext!;
            settings.SelectedTheme = settings.ThemeOptions.First(option => option.Value == "light");
            Assert.True(MobileBackNavigation.TryHandle());
            await UntilAsync(window, () => navigation.StackDepth == 1 && !navigation.IsNavigating);
            await UntilAsync(window, () => new SettingsStore(shell.Paths).Current.Theme == "light");
            Assert.False(MobileBackNavigation.TryHandle());
            window.Close();
        });

    [Fact]
    public Task Back_closes_an_image_preview_and_answers_an_open_question_with_no() =>
        MobileShellViewModelTests.RunAsync(async shell =>
        {
            var (window, view) = Show(shell);
            var dialogs = shell.Services.GetRequiredService<DialogService>();
            var preview = view.FindControl<Control>("ImageViewerHost")!;
            var question = view.FindControl<Control>("ConfirmOverlay")!;

            await dialogs.ShowImagePreviewAsync("karte.png", TinyPng);
            Assert.True(preview.IsVisible);
            Assert.True(MobileBackNavigation.TryHandle());
            Assert.False(preview.IsVisible);

            var answer = dialogs.ConfirmAsync("Nachricht löschen", "Diese Nachricht wird für alle entfernt.");
            Dispatcher.UIThread.RunJobs();
            Assert.True(question.IsVisible);
            Assert.True(MobileBackNavigation.TryHandle());
            Assert.False(await answer.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(question.IsVisible);

            // Nothing of the app's is open: Back is the platform's (Android: twice to minimize).
            Assert.False(MobileBackNavigation.TryHandle());
            window.Close();
        });

    [Fact]
    public Task A_change_of_the_timer_shows_as_a_line_among_the_messages() =>
        MobileShellViewModelTests.RunAsync(async shell =>
        {
            var owner = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            var timer = new DisappearingTimerDto(86_400, owner, now.AddMinutes(-5), "signature");
            var room = new ChannelDto(
                Guid.NewGuid(),
                "bunker",
                string.Empty,
                0,
                IsDefault: true,
                CreatedAt: now.AddDays(-1),
                IsPrivate: true,
                OwnerId: owner,
                Timer: timer);
            shell.Server.Channels.Add(room);
            shell.Server.Messages.Add(new MessageDto(
                Guid.NewGuid(), room.Id, owner, "Bert", "#F2A65A", InfernoRoles.Member, "Hallo", now.AddMinutes(-10), null, null));
            shell.Server.TimerChanges.Add(new DisappearingTimerChangeDto(timer, "Bert"));
            var (window, view) = Show(shell);
            var vm = shell.ViewModel;

            await vm.OpenRoomFromMobileAsync(room.Id);
            await OpenChatAsync(window, view, vm.Rooms.Single());
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (!vm.HistoryItems.OfType<TimerChangeViewModel>().Any() || !vm.HistoryItems.OfType<MessageViewModel>().Any())
            {
                Assert.True(DateTime.UtcNow < deadline, "The room's history did not load.");
                await Task.Delay(20);
            }

            // After the message it follows; the messages themselves stay without it.
            Assert.IsType<MessageViewModel>(vm.HistoryItems[0]);
            var line = Assert.IsType<TimerChangeViewModel>(vm.HistoryItems[1]);
            Assert.Single(vm.Messages);

            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            var list = view.FindControl<ItemsControl>("HistoryList")!;
            var shown = list.GetVisualDescendants()
                .OfType<TextBlock>()
                .Where(text => text.IsEffectivelyVisible)
                .ToList();
            var texts = shown.Select(text => text.Text).ToList();
            Assert.Contains("Bert hat selbstlöschende Nachrichten auf 1 Tag gestellt.", texts);
            Assert.Contains(line.TimeLabel, texts);

            // The stub knows no keys of Bert's: the line stays, with the warning in words.
            Assert.Contains("Diese Änderung trägt keine gültige Signatur von Bert.", texts);

            // In the middle of the list, as wide as its text needs (a long one wraps).
            var row = (Control)shown.First(text => text.Text == line.Text).GetVisualParent()!;
            var left = row.TranslatePoint(new Point(0, 0), list)!.Value.X;
            var right = list.Bounds.Width - left - row.Bounds.Width;
            Assert.True(row.Bounds.Width < list.Bounds.Width);
            Assert.InRange(left - right, -1, 1);
            window.Close();
        });

    private static (Window Window, Views.ShellView View) Show(MobileShellViewModelTests.Shell shell)
    {
        var view = shell.CreateView();
        var window = new Window { Width = 400, Height = 800, Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, view);
    }

    /// <summary>A tap on the room's row of the chat list, until its page is shown.</summary>
    private static async Task OpenChatAsync(Window window, Views.ShellView view, object item)
    {
        await UntilAsync(window, () => view.GetVisualDescendants().OfType<Button>()
            .Any(button => button.Classes.Contains("chatRow") && ReferenceEquals(button.DataContext, item)));
        var row = view.GetVisualDescendants().OfType<Button>()
            .First(button => button.Classes.Contains("chatRow") && ReferenceEquals(button.DataContext, item));
        row.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        var navigation = view.FindControl<NavigationPage>("Navigation")!;
        await UntilAsync(window, () => navigation.StackDepth == 2 && !navigation.IsNavigating);
    }

    private static async Task UntilAsync(Window window, Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (true)
        {
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            if (condition())
            {
                return;
            }

            Assert.True(DateTime.UtcNow < deadline, "The view did not get there in time.");
            await Task.Delay(20);
        }
    }

    private static ChannelDto Room(string name, int unread) => new(
        Guid.NewGuid(),
        name,
        string.Empty,
        0,
        IsDefault: true,
        CreatedAt: DateTimeOffset.UtcNow.AddDays(-1),
        UnreadCount: unread,
        NewestUnreadAt: unread > 0 ? DateTimeOffset.UtcNow.AddMinutes(-5) : null);
}
