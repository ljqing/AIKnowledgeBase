namespace AIKnowledgeBase.Infrastructure.Security;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIKnowledgeBase.Core.Abstractions;

/// <summary>
/// 跨平台凭据存储：AES-256 + 从机器名/用户名派生的密钥（PBKDF2），密文落本地文件。
/// 不依赖 DPAPI/Keychain/libsecret，三平台一致；密文文件换机器/用户无法解密。
/// 数据目录由构造注入，便于测试用临时目录。
/// 注意：此为自包含实现，密钥派生材料非高熵，生产场景建议换系统凭据库。
/// </summary>
public sealed class CredentialStore : ICredentialStore
{
    private const string FileName = "credentials.dat";
    private static readonly byte[] Salt = Encoding.UTF8.GetBytes("AIKnowledgeBase.Credential.v1");
    private readonly string _filePath;
    private readonly byte[] _key;
    private readonly object _gate = new();

    public CredentialStore(string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        _filePath = Path.Combine(dataDirectory, FileName);
        var material = $"{Environment.MachineName}|{Environment.UserName}|AIKnowledgeBase";
        _key = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(material), Salt,
            iterations: 100_000, HashAlgorithmName.SHA256, outputLength: 32);
    }

    public Task SaveAsync(string key, string value, CancellationToken ct)
    {
        lock (_gate)
        {
            var all = Load();
            all[key] = Encrypt(value);
            Persist(all);
        }
        return Task.CompletedTask;
    }

    public Task<string?> GetAsync(string key, CancellationToken ct)
    {
        lock (_gate)
        {
            var all = Load();
            if (!all.TryGetValue(key, out var encoded) || string.IsNullOrEmpty(encoded))
                return Task.FromResult<string?>(null);

            try
            {
                return Task.FromResult<string?>(Decrypt(encoded));
            }
            catch (CryptographicException)
            {
                // 密文损坏或换机器/用户，视为无凭据
                return Task.FromResult<string?>(null);
            }
        }
    }

    public Task DeleteAsync(string key, CancellationToken ct)
    {
        lock (_gate)
        {
            var all = Load();
            if (all.Remove(key))
                Persist(all);
        }
        return Task.CompletedTask;
    }

    private Dictionary<string, string> Load()
    {
        if (!File.Exists(_filePath))
            return new Dictionary<string, string>(StringComparer.Ordinal);

        try
        {
            var json = File.ReadAllText(_filePath);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json)
                   ?? new Dictionary<string, string>(StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    private string Encrypt(string plain)
    {
        using var aes = Aes.Create();
        aes.Key = _key;
        aes.GenerateIV();
        using var transform = aes.CreateEncryptor();
        var bytes = Encoding.UTF8.GetBytes(plain);
        var cipher = transform.TransformFinalBlock(bytes, 0, bytes.Length);
        // 存格式：base64(IV || ciphertext)
        return Convert.ToBase64String(aes.IV.Concat(cipher).ToArray());
    }

    private string Decrypt(string encoded)
    {
        var blob = Convert.FromBase64String(encoded);
        using var aes = Aes.Create();
        aes.Key = _key;
        aes.IV = blob[..16];
        using var transform = aes.CreateDecryptor();
        var plain = transform.TransformFinalBlock(blob, 16, blob.Length - 16);
        return Encoding.UTF8.GetString(plain);
    }

    private void Persist(Dictionary<string, string> all)
    {
        var json = JsonSerializer.Serialize(all);
        var tmp = _filePath + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, _filePath, overwrite: true);
    }
}
