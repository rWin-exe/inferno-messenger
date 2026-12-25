using Android.Content;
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

        return PasskeyBrowserUrl.Build(api.BaseUri, ceremony.BrowserPath, ceremony.PollSecret).ToString();
    }

    public void OpenBrowser(string url)
    {
        var intent = new Intent(Intent.ActionView, global::Android.Net.Uri.Parse(url));
        intent.AddFlags(ActivityFlags.NewTask);
        global::Android.App.Application.Context.StartActivity(intent);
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
                ? await api.GetPasskeyRegistrationStatusAsync(
                    ceremony.CeremonyId, ceremony.PollSecret, cancellationToken)
                : await api.GetPasskeyLoginStatusAsync(
                    ceremony.CeremonyId, ceremony.PollSecret, cancellationToken);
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
