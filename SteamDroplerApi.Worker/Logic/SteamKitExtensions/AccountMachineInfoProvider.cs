using System.Buffers.Binary;
using System.Security.Cryptography;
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

    public static uint GetLoginId(string accountName)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{accountName.Trim().ToLowerInvariant()}-SteamDropler-LoginId"));
        var id = BinaryPrimitives.ReadUInt32LittleEndian(hash);
        return id == 0 ? 1u : id;
    }

    public byte[] GetMachineGuid() =>
        Encoding.UTF8.GetBytes($"{_normalizedAccountName}-SteamDropler-MachineGuid");

    public byte[] GetMacAddress() =>
        Encoding.UTF8.GetBytes($"{_normalizedAccountName}-SteamDropler-MacAddress");

    public byte[] GetDiskId() =>
        Encoding.UTF8.GetBytes($"{_normalizedAccountName}-SteamDropler-DiskId");
}
