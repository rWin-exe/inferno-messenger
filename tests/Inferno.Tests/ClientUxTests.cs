using Microsoft.AspNetCore.SignalR;
using Xunit;
using Inferno.Client.Localization;
using Inferno.Client.Models;
using Inferno.Client.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;

namespace Inferno.Tests;

public sealed partial class ClientUxTests
{
    [Fact]
    public async Task AttachmentDownloadsUseConfiguredDirectoryAndUniqueNames()
    {
        var root = Path.Combine(Path.GetTempPath(), $"inferno-download-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var source = Path.Combine(root, "source.bin");
        await File.WriteAllBytesAsync(source, [1, 2, 3]);
        try
        {
            var service = new AttachmentDownloadService();
            var first = await service.SaveAsync(source, "bericht.txt", Path.Combine(root, "out"));
            var second = await service.SaveAsync(source, "bericht.txt", Path.Combine(root, "out"));

            Assert.Equal("bericht.txt", first.FileName);
            Assert.True(File.Exists(first.Location));
            Assert.True(File.Exists(second.Location));
            Assert.NotEqual(first.Location, second.Location);
            Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(first.Location));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void NotificationItemsExposeReplyMetadata()
    {
        var item = new NotificationItemViewModel(
            "#Lobby · Ada Lovelace",
            "Hallo",
            "12:00",
            "room:1",
            new CommunityToolkit.Mvvm.Input.RelayCommand(() => { }),
            new CommunityToolkit.Mvvm.Input.RelayCommand(() => { }));

        Assert.Equal("#Lobby", item.Conversation);
        Assert.Equal("Ada Lovelace", item.Sender);
        Assert.Equal("AL", item.Initials);
        Assert.True(item.CanReply);
    }

    [Fact]
    public void CloneDeepCopiesUxCollections()
    {
        var original = new AppSettings
        {
            MutedRoomIds = ["room-1"],
            MutedWhisperIds = ["whisper-1"],
            FavoriteRoomIds = ["room-2"],
            FavoriteWhisperIds = ["whisper-2"],
            Drafts = { ["room:1"] = "Hallo" },
            LastReadAt = { ["room:1"] = DateTimeOffset.Parse("2026-10-29T12:00:00Z") },
            Language = "en",
            DoNotDisturb = true,
            NotificationDisplaySeconds = 5
        };

        var clone = original.Clone();
        clone.MutedRoomIds.Add("room-3");
        clone.MutedWhisperIds.Add("whisper-3");
        clone.FavoriteRoomIds.Add("room-3");
        clone.FavoriteWhisperIds.Add("whisper-3");
        clone.Drafts["room:1"] = "Geändert";
        clone.Drafts["room:2"] = "Neu";
        clone.LastReadAt["room:1"] = DateTimeOffset.Parse("2026-10-29T13:00:00Z");

        Assert.Equal(["room-1"], original.MutedRoomIds);
        Assert.Equal(["whisper-1"], original.MutedWhisperIds);
        Assert.Equal(["room-2"], original.FavoriteRoomIds);
        Assert.Equal(["whisper-2"], original.FavoriteWhisperIds);
        Assert.Equal("Hallo", original.Drafts["room:1"]);
        Assert.False(original.Drafts.ContainsKey("room:2"));
        Assert.Equal("en", clone.Language);
        Assert.True(clone.DoNotDisturb);
        Assert.Equal(5, clone.NotificationDisplaySeconds);
        Assert.Equal(
            DateTimeOffset.Parse("2026-10-29T12:00:00Z"),
            original.LastReadAt["room:1"]);
    }

    [Fact]
    public void An_Edit_Event_Cannot_Replace_The_Text_Of_An_Encrypted_Message()
    {
        var dto = new MessageDto(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            "Autor",
            "#F2A65A",
            InfernoRoles.Member,
            "Treffen um acht",
            DateTimeOffset.UtcNow,
            null,
            null);
        var encrypted = new MessageViewModel(dto, Guid.NewGuid(), false, isEncrypted: true);
        var plain = new MessageViewModel(dto, Guid.NewGuid(), false);

        // Only the server can send this; it cannot produce an encrypted edit.
        Assert.False(encrypted.MarkEdited("Treffen um neun", DateTimeOffset.UtcNow));
        Assert.Equal("Treffen um acht", encrypted.Content);
        Assert.Null(encrypted.EditedAt);

        Assert.True(plain.MarkEdited("Treffen um neun", DateTimeOffset.UtcNow));
        Assert.Equal("Treffen um neun", plain.Content);
    }

    [Fact]
    public void CloneCopiesEverySetting()
    {
        // SettingsStore.Save keeps the clone as the current settings, so a
        // property missing from Clone() is silently reset by the next save.
        // Fill every property with a non-default value and compare.
        var original = new AppSettings();
        foreach (var property in typeof(AppSettings).GetProperties())
        {
            if (!property.CanWrite)
            {
                continue;
            }

            var value = property.GetValue(original);
            switch (value)
            {
                case bool flag:
                    property.SetValue(original, !flag);
                    break;
                case int number:
                    property.SetValue(original, number + 1);
                    break;
                case double number:
                    property.SetValue(original, number + 0.25);
                    break;
                case string or null when property.PropertyType == typeof(string):
                    property.SetValue(original, $"value-of-{property.Name}");
                    break;
                case Dictionary<string, string> map:
                    map["key"] = "value";
                    break;
                case Dictionary<string, double> map:
                    map["key"] = 0.5;
                    break;
                case Dictionary<string, DateTimeOffset> map:
                    map["key"] = DateTimeOffset.Parse("2026-11-17T12:00:00Z");
                    break;
                case List<string> list:
                    list.Add("entry");
                    break;
                default:
                    Assert.Fail($"CloneCopiesEverySetting does not know how to fill {property.Name} ({property.PropertyType.Name}).");
                    break;
            }
        }

        var clone = original.Clone();

        Assert.Equal(
            System.Text.Json.JsonSerializer.Serialize(original),
            System.Text.Json.JsonSerializer.Serialize(clone));
        // The copy keeps the comparer: server addresses match in any case.
        Assert.Equal("value", clone.TrustedFingerprints["KEY"]);
    }

    [Fact]
    public void ImageAttachmentsCanBePreviewed()
    {
        var attachment = new AttachmentDto(
            Guid.NewGuid(),
            "Screenshot.PNG",
            "application/octet-stream",
            128,
            "hash",
            DateTimeOffset.UtcNow);
        var viewModel = new AttachmentViewModel(
            attachment,
            _ => Task.CompletedTask,
            _ => Task.CompletedTask);

        Assert.True(viewModel.IsImage);
        Assert.True(viewModel.CanPreview);
        Assert.NotNull(viewModel.PreviewCommand);
    }

    [Fact]
    public void Localization_Translates_Static_Labels_And_Falls_Back()
    {
        try
        {
            AppLocalization.SetLanguage("en");
            Assert.Equal("ROOMS", AppLocalization.Translate("RÄUME"));
            Assert.Equal("Settings", AppLocalization.Translate("Einstellungen"));
            Assert.Equal("Unbekannter Testtext", AppLocalization.Translate("Unbekannter Testtext"));
        }
        finally
        {
            AppLocalization.SetLanguage("de");
        }
    }

    [Fact]
    public void Localization_Translates_Dynamic_Status_And_Error_Text()
    {
        try
        {
            AppLocalization.SetLanguage("en");
            Assert.Equal("Connected", AppLocalization.Translate("Verbunden"));
            Assert.Equal("End-to-end encrypted", AppLocalization.Translate(VoiceE2eeManager.ActiveText));
            Assert.Equal("3 people are typing…", AppLocalization.Format("{0} Personen tippen …", 3));
            Assert.Equal(
                "Encryption is not ready on this device yet.",
                ErrorMessages.For(new E2eeException("Die Verschlüsselung ist auf diesem Gerät noch nicht bereit.")));
        }
        finally
        {
            AppLocalization.SetLanguage("de");
        }
    }

    [Fact]
    public void Failures_Of_The_Shared_Crypto_Code_Are_Shown_In_The_Users_Language()
    {
        // The shared code has no translations: it used to hand its English
        // exception text straight to the user.
        var nobody = new E2eeException("The recipient device has no usable keys.", E2eeErrorCodes.NoUsableRecipient);
        var tooLong = new E2eeException("The message is too long for an encrypted whisper.", E2eeErrorCodes.PayloadTooLong);
        var internalError = new E2eeException("The voice key is invalid.", E2eeErrorCodes.Internal);
        try
        {
            AppLocalization.SetLanguage("de");
            Assert.StartsWith("Für dieses Gespräch ist kein Gerät angemeldet", ErrorMessages.For(nobody), StringComparison.Ordinal);
            Assert.Equal("Die Nachricht ist zu lang, um sie zu verschlüsseln. Kürze den Text.", ErrorMessages.For(tooLong));
            Assert.Equal("Die Verschlüsselung ist fehlgeschlagen. Versuche es noch einmal.", ErrorMessages.For(internalError));

            AppLocalization.SetLanguage("en");
            Assert.StartsWith("No device that can read encrypted messages", ErrorMessages.For(nobody), StringComparison.Ordinal);
            Assert.Equal("The message is too long to encrypt. Shorten the text.", ErrorMessages.For(tooLong));
            Assert.Equal("Encryption failed. Please try again.", ErrorMessages.For(internalError));
        }
        finally
        {
            AppLocalization.SetLanguage("de");
        }
    }

    [Fact]
    public void Every_Failure_The_Message_Encryption_Throws_Has_A_Code()
    {
        var signing = E2eeCrypto.GenerateSigningKeyPair();
        var context = new E2eeSenderKeyContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "whisper");
        var chainKey = E2eeV2Crypto.NewChainKey();

        var tooLong = Assert.Throws<E2eeException>(() => E2eeV2Crypto.Encrypt(
            new string('x', E2eeCrypto.MaxPayloadLength + 1), context, signing.PrivateKey, chainKey, 0));
        Assert.Equal(E2eeErrorCodes.PayloadTooLong, tooLong.Code);

        var unusable = Assert.Throws<E2eeException>(() => E2eeV2Crypto.WrapSenderKey(
            chainKey, context, Guid.NewGuid(), new HybridRecipient("bm90LWEta2V5", HybridKem.GenerateKemKeyPair().PublicKey)));
        Assert.Equal(E2eeErrorCodes.NoUsableRecipient, unusable.Code);
    }

    [Fact]
    public void ErrorMessages_Localize_Domain_Codes_And_Do_Not_Leak_Raw_Hub_Text()
    {
        try
        {
            AppLocalization.SetLanguage("en");
            Assert.Equal("This reaction is not allowed.", ErrorMessages.ForCode("reaction_invalid"));
            Assert.Equal("Unknown error.", ErrorMessages.ForCode("unknown_server_code"));
            Assert.Equal(
                "This reaction is not allowed.",
                ErrorMessages.For(new HubException(
                    "An unexpected error occurred invoking 'ToggleReaction' on the server. " +
                    "HubException: reaction_invalid")));
        }
        finally
        {
            AppLocalization.SetLanguage("de");
        }
    }

    [Fact]
    public void MessageVm_Exposes_Reply_And_Reactions()
    {
        var parentId = Guid.NewGuid();
        var message = new MessageDto(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            "Autor",
            "#F2A65A",
            InfernoRoles.Member,
            "Antworttext",
            DateTimeOffset.UtcNow,
            null,
            null,
            null,
            null,
            parentId,
            [new ReactionDto("🔥", 2, true)]);

        var viewModel = new MessageViewModel(
            message,
            Guid.NewGuid(),
            false);
        viewModel.ApplyReactions(message.Reactions, _ => Task.CompletedTask);

        Assert.True(viewModel.HasReply);
        Assert.Equal(parentId, viewModel.ReplyToMessageId);
        Assert.True(viewModel.CanReply);
        Assert.True(viewModel.HasReactions);
        var reaction = Assert.Single(viewModel.Reactions);
        Assert.Equal("🔥 2", reaction.DisplayText);
        Assert.True(reaction.ReactedByMe);
    }

    [Fact]
    public void NonImageAttachmentsDoNotOfferPreview()
    {
        var attachment = new AttachmentDto(
            Guid.NewGuid(),
            "notes.txt",
            "text/plain",
            128,
            "hash",
            DateTimeOffset.UtcNow);
        var viewModel = new AttachmentViewModel(
            attachment,
            _ => Task.CompletedTask,
            _ => Task.CompletedTask);

        Assert.False(viewModel.IsImage);
        Assert.False(viewModel.CanPreview);
        Assert.Null(viewModel.PreviewCommand);
    }

    [Fact]
    public async Task A_removal_is_armed_by_the_first_click_and_disarms_itself()
    {
        var device = new Inferno.Client.Models.AccountDeviceItemViewModel(
            new AccountDeviceDto(Guid.NewGuid(), "Laptop", true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, Guid.NewGuid(), DateTimeOffset.UtcNow, false),
            isCurrent: false,
            canRemoveOthers: true,
            DateTimeOffset.UtcNow);
        var labelBefore = device.RemoveLabel;

        var armed = Inferno.Client.ViewModels.SettingsViewModel.ArmRemovalAsync(
            confirming => device.IsConfirmingRemoval = confirming,
            TimeSpan.FromMilliseconds(50));
        Assert.True(device.IsConfirmingRemoval);
        Assert.NotEqual(labelBefore, device.RemoveLabel);

        await armed;
        Assert.False(device.IsConfirmingRemoval);
        Assert.Equal(labelBefore, device.RemoveLabel);
    }

    [Fact]
    public async Task The_second_click_on_remove_reaches_the_command_while_it_asks_for_confirmation()
    {
        var device = new Inferno.Client.Models.AccountDeviceItemViewModel(
            new AccountDeviceDto(Guid.NewGuid(), "Laptop", true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, Guid.NewGuid(), DateTimeOffset.UtcNow, false),
            isCurrent: false,
            canRemoveOthers: true,
            DateTimeOffset.UtcNow);
        var removed = 0;
        // What the settings bind to the "remove" button of a device or passkey.
        var command = new CommunityToolkit.Mvvm.Input.AsyncRelayCommand(() =>
        {
            if (Inferno.Client.ViewModels.SettingsViewModel.ConfirmOrArmRemoval(
                    device.IsConfirmingRemoval,
                    confirming => device.IsConfirmingRemoval = confirming,
                    TimeSpan.FromSeconds(30)))
            {
                removed++;
            }

            return Task.CompletedTask;
        });

        await command.ExecuteAsync(null);
        Assert.True(device.IsConfirmingRemoval);
        Assert.Equal(0, removed);

        // An asynchronous command is disabled while it runs. With the
        // confirmation window awaited inside it, the button was disabled
        // exactly while it asked "really remove?": nothing could be removed.
        Assert.True(command.CanExecute(null));

        await command.ExecuteAsync(null);
        Assert.Equal(1, removed);
        Assert.False(device.IsConfirmingRemoval);
    }

    [Fact]
    public void Relay_figures_are_shown_only_when_the_server_reports_them()
    {
        // A moderator, or a server that does not report the counters.
        Assert.Null(Inferno.Client.ViewModels.AdminViewModel.DescribeVoiceRelay(null));

        var culture = System.Globalization.CultureInfo.CurrentCulture;
        var line = Inferno.Client.ViewModels.AdminViewModel.DescribeVoiceRelay(
            new VoiceRelayStatsDto(
                PacketsReceived: 20_000,
                PacketsRelayed: 12_345,
                PacketsDropped: 67,
                BytesReceived: 4_000_000,
                BytesRelayed: 3 * 1024 * 1024));

        Assert.NotNull(line);
        Assert.Contains(12_345.ToString("N0", culture), line);
        Assert.Contains(67.ToString("N0", culture), line);
        Assert.Contains(string.Create(culture, $"{3d:0.#} MB"), line);
    }
}
