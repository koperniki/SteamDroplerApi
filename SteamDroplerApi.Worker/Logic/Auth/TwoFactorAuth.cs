using SteamKit2.Authentication;

namespace SteamDroplerApi.Worker.Logic.Auth;

public class TwoFactorAuth : IAuthenticator
{
    private readonly string _secret;

    public TwoFactorAuth(string secret)
    {
        _secret = secret;
    }

    public async Task<string> GetDeviceCodeAsync(bool previousCodeWasIncorrect)
    {
        if (previousCodeWasIncorrect)
        {
            return await SteamGuardAuthenticator.GetGuardCodeLongTimeValid(_secret).ConfigureAwait(false);
        }

        return await SteamGuardAuthenticator.GetGuardCode(_secret).ConfigureAwait(false);
    }

    public Task<string> GetEmailCodeAsync(string email, bool previousCodeWasIncorrect)
    {
        return Task.FromResult(string.Empty);
    }

    public Task<bool> AcceptDeviceConfirmationAsync()
    {
        // Return false so SteamKit falls back to DeviceCode and calls GetDeviceCodeAsync.
        return Task.FromResult(false);
    }
}
