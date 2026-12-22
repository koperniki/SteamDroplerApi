using System.Text;
using SteamKit2;

namespace SteamDroplerApi.Worker.Logic.SteamKitExtensions;

public sealed class AccountMachineInfoProvider : IMachineInfoProvider
{
    private readonly string _normalizedAccountName;

    public AccountMachineInfoProvider(string accountName)
    {
        if (string.IsNullOrWhiteSpace(accountName))
        {
            throw new ArgumentException("Account name must not be empty.", nameof(accountName));
        }

        _normalizedAccountName = accountName.Trim().ToLowerInvariant();
    }

    public static string GetMachineName(string accountName) => $"{accountName.Trim()}pc";

    public byte[] GetMachineGuid() =>
        Encoding.UTF8.GetBytes($"{_normalizedAccountName}-SteamDropler-MachineGuid");

    public byte[] GetMacAddress() =>
        Encoding.UTF8.GetBytes($"{_normalizedAccountName}-SteamDropler-MacAddress");

    public byte[] GetDiskId() =>
        Encoding.UTF8.GetBytes($"{_normalizedAccountName}-SteamDropler-DiskId");
}
