using System.Diagnostics;
using Inferno.Shared.Contracts;
using Inferno.Shared.Validation;
using Inferno.Client.Localization;

namespace Inferno.Client.Services;

public sealed class PasskeyClientService(InfernoApiClient api)
{
    public Task<PasskeyCeremonyDto> BeginRegistrationAsync(
        string nickname,
        string currentPassword,
        string? totpCode,
        CancellationToken cancellationToken = default) =>
        api.BeginPasskeyRegistrationAsync(nickname, currentPassword, totpCode, cancellationToken);

    public Task<PasskeyCeremonyDto> BeginLoginAsync(
        string username,
        CancellationToken cancellationToken = default) =>
        api.BeginPasskeyLoginAsync(username, cancellationToken);

    public string BrowserUrl(PasskeyCeremonyDto ceremony)
    {
        if (api.BaseUri is null)
        {
            throw new InvalidOperationException(
                AppLocalization.Translate("Der Server ist nicht konfiguriert."));
        }

        // AbsoluteUri, not ToString(): the latter un-escapes, and a quote or
        // space that the server put into the path as %22 or %20 would reach
        // the system's URL handler as a literal one.
        return PasskeyBrowserUrl.Build(api.BaseUri, ceremony.BrowserPath, ceremony.PollSecret).AbsoluteUri;
    }

    public void OpenBrowser(string url)
    {
        // Shell execution hands the string to whatever handler the OS has for
        // its scheme; only ever open web pages.
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
        {
            throw new InvalidOperationException(
                AppLocalization.Translate("Der Browser konnte nicht geöffnet werden. Öffne die Passkey-Seite manuell im Browser."));
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = uri.AbsoluteUri,
                UseShellExecute = true
            });
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                AppLocalization.Translate("Der Browser konnte nicht geöffnet werden. Öffne die Passkey-Seite manuell im Browser."),
                exception);
        }
    }

    public async Task<PasskeyStatusDto?> WaitForStatusAsync(
        PasskeyCeremonyDto ceremony,
        bool registration,
        CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; attempt < 300; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var status = registration
                ? await api.GetPasskeyRegistrationStatusAsync(ceremony.CeremonyId, ceremony.PollSecret, cancellationToken)
                : await api.GetPasskeyLoginStatusAsync(ceremony.CeremonyId, ceremony.PollSecret, cancellationToken);
            if (status is null)
            {
                return null;
            }

            if (!string.Equals(status.State, "pending", StringComparison.OrdinalIgnoreCase))
            {
                return status;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }

        return new PasskeyStatusDto("failed", AppLocalization.Translate("Die Passkey-Anfrage ist abgelaufen."));
    }
}
