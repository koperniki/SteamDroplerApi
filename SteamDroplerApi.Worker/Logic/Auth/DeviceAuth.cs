using SteamKit2.Authentication;

namespace SteamDroplerApi.Worker.Logic.Auth;

public class DeviceAuth : IAuthenticator
{
    public Task<string> GetDeviceCodeAsync(bool previousCodeWasIncorrect)
    {
        return Task.FromResult(string.Empty);
    }

    public Task<string> GetEmailCodeAsync(string email, bool previousCodeWasIncorrect)
    {
        return Task.FromResult(string.Empty);
    }

    public Task<bool> AcceptDeviceConfirmationAsync()
    {
        return Task.FromResult(true);
    }
}
