using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SteamDroplerApi.Core.Services;

public sealed class MaFileSecretResolver
{
    private readonly string? _folderPath;
    private readonly ILogger _logger;
    private readonly bool _folderAvailable;
    private readonly bool _manifestEncrypted;
    private readonly string? _folderError;
    private readonly Dictionary<string, string> _secretsByAccount = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _invalidByAccount = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _invalidByFileName = new(StringComparer.OrdinalIgnoreCase);

    public MaFileSecretResolver(string? folderPath, ILogger logger)
    {
        _folderPath = folderPath;
        _logger = logger;

        if (string.IsNullOrWhiteSpace(folderPath))
        {
            _folderError = "MapFileFolderAbsolutePath is not configured in MainConfig.json";
            _logger.LogError("{Reason}", _folderError);
            return;
        }

        if (!Directory.Exists(folderPath))
        {
            _folderError = $"MaFile folder does not exist: '{folderPath}'";
            _logger.LogError("{Reason}", _folderError);
            return;
        }

        _folderAvailable = true;
        _manifestEncrypted = CheckManifestEncrypted(folderPath);
        LoadMaFiles(folderPath);
    }

    public bool TryResolveSharedSecret(string accountName, out string? sharedSecret, out string? errorReason)
    {
        sharedSecret = null;

        if (!_folderAvailable)
        {
            errorReason = _folderError ?? "MaFile folder is unavailable";
            return false;
        }

        if (_secretsByAccount.TryGetValue(accountName, out var foundSecret))
        {
            sharedSecret = foundSecret;
            errorReason = null;
            return true;
        }

        if (_invalidByAccount.TryGetValue(accountName, out var accountError))
        {
            errorReason = accountError;
            return false;
        }

        if (_invalidByFileName.TryGetValue(accountName, out var fileError))
        {
            errorReason = fileError;
            return false;
        }

        if (_manifestEncrypted)
        {
            errorReason = $"MaFile folder '{_folderPath}' is encrypted (manifest.json encrypted=true) and account '{accountName}' cannot be decrypted";
            return false;
        }

        errorReason = $"Valid maFile with account_name '{accountName}' was not found in '{_folderPath}'";
        return false;
    }

    private bool CheckManifestEncrypted(string folderPath)
    {
        var manifestPath = Path.Combine(folderPath, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            return false;
        }

        try
        {
            var raw = File.ReadAllText(manifestPath);
            var manifest = JObject.Parse(raw);
            var encrypted = manifest["encrypted"]?.Value<bool>() == true;
            if (encrypted)
            {
                _logger.LogWarning("SDA manifest.json in '{Folder}' indicates encrypted maFiles (encrypted=true)", folderPath);
            }

            return encrypted;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse manifest.json in '{Folder}'", folderPath);
            return false;
        }
    }

    private void LoadMaFiles(string folderPath)
    {
        string[] files;
        try
        {
            files = Directory.GetFiles(folderPath, "*.maFile", SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to enumerate *.maFile files in '{Folder}'", folderPath);
            return;
        }

        foreach (var filePath in files)
        {
            var fileName = Path.GetFileName(filePath);
            var fileNameWithoutExt = Path.GetFileNameWithoutExtension(filePath);

            try
            {
                var content = File.ReadAllText(filePath);
                if (string.IsNullOrWhiteSpace(content))
                {
                    var reason = $"maFile '{fileName}' is empty";
                    _invalidByFileName[fileNameWithoutExt] = reason;
                    _logger.LogWarning("{Reason}", reason);
                    continue;
                }

                var trimmed = content.TrimStart();
                if (!trimmed.StartsWith('{'))
                {
                    var reason = $"maFile '{fileName}' appears to be encrypted or not valid JSON";
                    _invalidByFileName[fileNameWithoutExt] = reason;
                    _logger.LogWarning("{Reason}", reason);
                    continue;
                }

                var parsed = JsonConvert.DeserializeObject<MaFileData>(content);
                if (parsed == null || string.IsNullOrWhiteSpace(parsed.AccountName))
                {
                    var reason = $"maFile '{fileName}' is invalid: missing account_name";
                    _invalidByFileName[fileNameWithoutExt] = reason;
                    _logger.LogWarning("{Reason}", reason);
                    continue;
                }

                if (string.IsNullOrWhiteSpace(parsed.SharedSecret) || !IsValidSharedSecret(parsed.SharedSecret))
                {
                    var reason = $"maFile '{fileName}' for account '{parsed.AccountName}' has missing or invalid shared_secret";
                    _invalidByAccount[parsed.AccountName] = reason;
                    _logger.LogWarning("{Reason}", reason);
                    continue;
                }

                _secretsByAccount[parsed.AccountName] = parsed.SharedSecret;
            }
            catch (JsonException ex)
            {
                var reason = $"maFile '{fileName}' is encrypted or contains invalid JSON: {ex.Message}";
                _invalidByFileName[fileNameWithoutExt] = reason;
                _logger.LogWarning("{Reason}", reason);
            }
            catch (Exception ex)
            {
                var reason = $"Failed to read maFile '{fileName}': {ex.Message}";
                _invalidByFileName[fileNameWithoutExt] = reason;
                _logger.LogWarning(ex, "Failed to read maFile '{FileName}'", fileName);
            }
        }
    }

    private static bool IsValidSharedSecret(string secret)
    {
        try
        {
            var unescaped = Regex.Unescape(secret);
            var bytes = Convert.FromBase64String(unescaped);
            return bytes.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private sealed class MaFileData
    {
        [JsonProperty("account_name")]
        public string? AccountName { get; set; }

        [JsonProperty("shared_secret")]
        public string? SharedSecret { get; set; }
    }
}
