using Inferno.Client.Models;
using Inferno.Shared.Contracts;
using Xunit;

namespace Inferno.Tests;

/// <summary>What a row of "Geräte und Anmeldungen" says and offers.</summary>
public sealed class AccountDeviceRowTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 15, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_confirmed_device_with_a_sign_in_is_signed_in_and_says_when_it_was_active()
    {
        var row = Row(Device(confirmed: true, session: Guid.NewGuid(), lastSeen: Now.AddMinutes(-10)));

        Assert.Equal(AccountDeviceState.SignedIn, row.State);
        Assert.Equal("Angemeldet · zuletzt aktiv vor 10 Min.", row.StateText);
        Assert.False(row.IsWarning);
        Assert.True(row.CanRemove);
    }

    [Fact]
    public void A_device_without_a_sign_in_is_signed_out()
    {
        var row = Row(Device(confirmed: true, session: null));

        Assert.Equal(AccountDeviceState.SignedOut, row.State);
        Assert.Equal("Abgemeldet", row.StateText);
        Assert.False(row.IsWarning);
    }

    [Fact]
    public void A_signed_in_device_nobody_confirmed_waits_for_confirmation_and_stands_out()
    {
        var row = Row(Device(confirmed: false, session: Guid.NewGuid()));

        Assert.Equal(AccountDeviceState.AwaitingConfirmation, row.State);
        Assert.Equal("Wartet auf Bestätigung", row.StateText);
        Assert.True(row.IsWarning);
    }

    [Fact]
    public void A_sign_in_without_a_device_is_named_as_such_and_stands_out()
    {
        var session = Guid.NewGuid();
        var row = Row(new AccountDeviceDto(null, "curl 8.5.0", false, Now.AddDays(-1), Now.AddDays(-1), session, Now.AddDays(-1), false));

        Assert.Equal(AccountDeviceState.WithoutEncryption, row.State);
        Assert.StartsWith("Anmeldung ohne Verschlüsselung · zuletzt aktiv gestern um ", row.StateText, StringComparison.Ordinal);
        Assert.True(row.IsWarning);
        Assert.Equal("curl 8.5.0", row.Name);
        Assert.Equal(session, row.SessionId);
        Assert.Null(row.DeviceId);
    }

    [Fact]
    public void A_sign_in_that_named_no_program_is_an_unknown_program()
    {
        var row = Row(new AccountDeviceDto(null, string.Empty, false, Now, Now, Guid.NewGuid(), Now, false));

        Assert.Equal("Unbekanntes Programm", row.Name);
    }

    [Fact]
    public void The_own_row_is_this_device_and_cannot_be_removed_here()
    {
        var row = new AccountDeviceItemViewModel(
            Device(confirmed: true, session: Guid.NewGuid(), lastSeen: Now.AddDays(-2)) with { IsCurrent = true },
            isCurrent: true,
            canRemoveOthers: true,
            Now);

        Assert.True(row.IsCurrent);
        Assert.False(row.CanRemove);
        Assert.Equal("Angemeldet", row.StateText);
    }

    [Theory]
    [InlineData(1, "zuletzt aktiv gerade eben")]
    [InlineData(59, "zuletzt aktiv vor 59 Min.")]
    public void Recent_activity_is_told_in_minutes(int minutesAgo, string expected)
    {
        Assert.Equal(expected, AccountDeviceItemViewModel.LastActiveText(Now.AddMinutes(-minutesAgo), Now));
    }

    [Fact]
    public void Older_activity_is_told_by_day()
    {
        var lastWeek = Now.AddDays(-7);

        Assert.Equal(
            $"zuletzt aktiv am {lastWeek.ToLocalTime():dd.MM.yyyy}",
            AccountDeviceItemViewModel.LastActiveText(lastWeek, Now));
    }

    [Fact]
    public void An_unconfirmed_device_offers_no_removal_of_others()
    {
        var row = new AccountDeviceItemViewModel(
            Device(confirmed: true, session: Guid.NewGuid()),
            isCurrent: false,
            canRemoveOthers: false,
            Now);

        Assert.False(row.CanRemove);
    }

    private static AccountDeviceItemViewModel Row(AccountDeviceDto dto) => new(dto, dto.IsCurrent, canRemoveOthers: true, Now);

    private static AccountDeviceDto Device(bool confirmed, Guid? session, DateTimeOffset? lastSeen = null) => new(
        Guid.NewGuid(),
        "Laptop · Linux",
        confirmed,
        Now.AddDays(-30),
        Now.AddDays(-1),
        session,
        session is null ? null : lastSeen ?? Now.AddMinutes(-10),
        false);
}
