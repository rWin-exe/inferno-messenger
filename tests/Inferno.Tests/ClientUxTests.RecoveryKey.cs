using Inferno.Client.Services;
using Inferno.Client.ViewModels;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// The recovery key on screen (copy, save, confirm as kept) and the entry
/// with which a device without any other confirms itself. Kept in this
/// class because the texts checked are German and the language tests here
/// switch the language for a moment: tests of one class never run at the
/// same time.
/// </summary>
public sealed partial class ClientUxTests
{
    private const string SampleRecoveryKey = "ABCD-EFGH-IJKL-MNOP-QRST-UVWX-YZ23-4567";

    [Fact]
    public void Done_Confirms_The_Key_Only_Once_It_Is_Ticked_As_Kept()
    {
        var confirmed = 0;
        var closed = 0;
        var viewModel = new RecoveryKeyViewModel(SampleRecoveryKey, () => confirmed++, _ => Task.FromResult(true));
        viewModel.CloseRequested += () => closed++;

        Assert.False(viewModel.DoneCommand.CanExecute(null));

        viewModel.IsKept = true;
        Assert.True(viewModel.DoneCommand.CanExecute(null));
        viewModel.DoneCommand.Execute(null);

        Assert.Equal(1, confirmed);
        Assert.Equal(1, closed);
    }

    [Fact]
    public void Later_Closes_Without_Confirming()
    {
        var confirmed = 0;
        var closed = 0;
        var viewModel = new RecoveryKeyViewModel(SampleRecoveryKey, () => confirmed++, _ => Task.FromResult(true)) { IsKept = true };
        viewModel.CloseRequested += () => closed++;

        viewModel.LaterCommand.Execute(null);

        Assert.Equal(0, confirmed);
        Assert.Equal(1, closed);
    }

    [Fact]
    public async Task Copy_Puts_The_Key_On_The_Clipboard_And_Says_Whether_It_Worked()
    {
        string? copied = null;
        var viewModel = new RecoveryKeyViewModel(SampleRecoveryKey, () => { }, text =>
        {
            copied = text;
            return Task.FromResult(true);
        });

        await viewModel.CopyCommand.ExecuteAsync(null);
        Assert.Equal(SampleRecoveryKey, copied);
        Assert.Equal("Kopiert.", viewModel.Status);

        var failing = new RecoveryKeyViewModel(SampleRecoveryKey, () => { }, _ => throw new InvalidOperationException("no clipboard"));
        await failing.CopyCommand.ExecuteAsync(null);
        Assert.Equal("Der Schlüssel konnte nicht kopiert werden.", failing.Status);
    }

    [Fact]
    public async Task The_Saved_File_Holds_The_Key_And_What_It_Is_For()
    {
        string? name = null;
        string? content = null;
        var viewModel = new RecoveryKeyViewModel(SampleRecoveryKey, () => { }, _ => Task.FromResult(true))
        {
            SaveTextFileAsync = (_, suggestedName, text) =>
            {
                name = suggestedName;
                content = text;
                return Task.FromResult(true);
            }
        };

        await viewModel.SaveCommand.ExecuteAsync(null);

        Assert.Equal("Inferno-Wiederherstellungsschlüssel.txt", name);
        Assert.NotNull(content);
        Assert.StartsWith("Mit diesem Wiederherstellungsschlüssel holst du dein Inferno-Konto", content, StringComparison.Ordinal);
        Assert.Equal(SampleRecoveryKey, content.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)[^1]);
        Assert.Equal("Als Datei gespeichert.", viewModel.Status);
    }

    [Fact]
    public async Task A_Cancelled_Or_Impossible_Save_Says_So_Or_Nothing()
    {
        var cancelled = new RecoveryKeyViewModel(SampleRecoveryKey, () => { }, _ => Task.FromResult(true))
        {
            SaveTextFileAsync = (_, _, _) => Task.FromResult(false)
        };
        await cancelled.SaveCommand.ExecuteAsync(null);
        Assert.False(cancelled.HasStatus);

        var unsupported = new RecoveryKeyViewModel(SampleRecoveryKey, () => { }, _ => Task.FromResult(true))
        {
            SaveTextFileAsync = (_, _, _) => throw new NotSupportedException()
        };
        await unsupported.SaveCommand.ExecuteAsync(null);
        Assert.Equal("Dateien können hier nicht gespeichert werden.", unsupported.Status);

        var failing = new RecoveryKeyViewModel(SampleRecoveryKey, () => { }, _ => Task.FromResult(true))
        {
            SaveTextFileAsync = (_, _, _) => throw new IOException("disk full")
        };
        await failing.SaveCommand.ExecuteAsync(null);
        Assert.Equal("Die Datei konnte nicht gespeichert werden.", failing.Status);
    }

    [Fact]
    public void The_Key_Is_Shown_In_Two_Lines_Of_Four_Groups()
    {
        var key = AccountVaultCrypto.NewRecoveryKey();
        var viewModel = new RecoveryKeyViewModel(key, () => { }, _ => Task.FromResult(true));

        var lines = viewModel.RecoveryKeyLines.Split('\n');

        Assert.Equal(2, lines.Length);
        Assert.All(lines, line => Assert.Equal(4, line.Split('-').Length));
        // Read back as typed, it is the same key.
        Assert.Equal(key, AccountVaultCrypto.NormalizeRecoveryKey(viewModel.RecoveryKeyLines));
    }

    [Fact]
    public async Task A_Wrong_Recovery_Key_Shows_Why_And_Stays_For_Correction()
    {
        var viewModel = new AccountRecoveryViewModel(_ => throw new E2eeException(E2eeService.RecoveryKeyWrongText));

        Assert.False(viewModel.RecoverCommand.CanExecute(null));
        viewModel.RecoveryKeyInput = "ABCD-EFGH";
        Assert.True(viewModel.RecoverCommand.CanExecute(null));

        await viewModel.RecoverCommand.ExecuteAsync(null);

        Assert.True(viewModel.HasError);
        Assert.Equal(E2eeService.RecoveryKeyWrongText, viewModel.Error);
        Assert.Equal("ABCD-EFGH", viewModel.RecoveryKeyInput);
    }

    [Fact]
    public async Task A_Recovery_Key_That_Confirms_The_Device_Is_Forgotten()
    {
        string? used = null;
        var viewModel = new AccountRecoveryViewModel(key =>
        {
            used = key;
            return Task.CompletedTask;
        })
        {
            RecoveryKeyInput = SampleRecoveryKey.ToLowerInvariant(),
            Error = "von vorhin"
        };

        await viewModel.RecoverCommand.ExecuteAsync(null);

        Assert.Equal(SampleRecoveryKey.ToLowerInvariant(), used);
        Assert.Empty(viewModel.RecoveryKeyInput);
        Assert.False(viewModel.HasError);

        viewModel.RecoveryKeyInput = SampleRecoveryKey;
        viewModel.Reset();
        Assert.Empty(viewModel.RecoveryKeyInput);
    }
}
