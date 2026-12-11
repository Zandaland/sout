using System;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Sout.Core.Shared;

public interface ICredentialVault
{
    string? GetSecret(string key);
    void SetSecret(string key, string? value);
}

/// <summary>
/// Stores API keys and tokens encrypted with Windows DPAPI (CurrentUser scope).
/// </summary>
public sealed class WindowsCredentialVault : ICredentialVault
{
    private readonly string _secretsDirectory;
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Sout.Windows.Vault.v1");

    public WindowsCredentialVault(AppPaths paths)
    {
        _secretsDirectory = paths.SecretsDirectory;
        Directory.CreateDirectory(_secretsDirectory);
    }

    public string? GetSecret(string key)
    {
        var path = PathForKey(key);
        if (!File.Exists(path)) return null;
        try
        {
            var encrypted = File.ReadAllBytes(path);
            var decrypted = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
            var value = Encoding.UTF8.GetString(decrypted);
            return string.IsNullOrEmpty(value) ? null : value;
        }
        catch
        {
            return null;
        }
    }

    public void SetSecret(string key, string? value)
    {
        var path = PathForKey(key);
        if (string.IsNullOrWhiteSpace(value))
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }

        Directory.CreateDirectory(_secretsDirectory);
        var bytes = Encoding.UTF8.GetBytes(value.Trim());
        var encrypted = ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser);
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, encrypted);
        File.Move(temp, path, overwrite: true);
    }

    private string PathForKey(string key)
    {
        var safe = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
        return Path.Combine(_secretsDirectory, $"{safe}.bin");
    }
}

public sealed class InMemoryCredentialVault : ICredentialVault
{
    private readonly ConcurrentDictionary<string, string> _items = new();

    public string? GetSecret(string key) => _items.TryGetValue(key, out var val) ? val : null;

    public void SetSecret(string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            _items.TryRemove(key, out _);
        else
            _items[key] = value.Trim();
    }
}
