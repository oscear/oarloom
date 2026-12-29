using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Oarloom.Core.Abstractions;

namespace Oarloom.App.Services;

/// <summary>
/// 连接配置的本地持久化。
///
/// 密码不明文落盘：Windows 上用 DPAPI 绑当前用户加密，其它平台用一份本机密钥做 AES。
/// 非 Windows 平台的密钥与配置同目录，请保护整个目录。默认只在当前会话中保留密码。
/// </summary>
public sealed class ProfileStore
{
    private static string Dir => AppPaths.Root;

    private static string FilePath => Path.Combine(Dir, "connections.json");
    private static string KeyPath => Path.Combine(Dir, ".key");

    private sealed class Stored
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public DbEngine Engine { get; set; }
        public string Host { get; set; } = "";
        public int Port { get; set; }
        public string User { get; set; } = "";
        public string? PasswordCipher { get; set; }
        public string Database { get; set; } = "";
        public string? ColorTag { get; set; }
        public string? ExtraCipher { get; set; }
    }

    public List<ConnectionProfile> Load()
    {
        if (!File.Exists(FilePath)) return new List<ConnectionProfile>();
        try
        {
            var items = JsonSerializer.Deserialize<List<Stored>>(File.ReadAllText(FilePath)) ?? new();
            var result = new List<ConnectionProfile>();
            foreach (var s in items)
                result.Add(new ConnectionProfile
                {
                    Id = s.Id, Name = s.Name, Engine = s.Engine, Host = s.Host, Port = s.Port,
                    User = s.User, Database = s.Database, ColorTag = s.ColorTag, Extra = ReadExtra(s.ExtraCipher),
                    SavePassword = !string.IsNullOrEmpty(s.PasswordCipher), Password = Decrypt(s.PasswordCipher)
                });
            return result;
        }
        catch
        {
            // 配置损坏时不让程序起不来，退回空列表
            return new List<ConnectionProfile>();
        }
    }

    public void Save(IEnumerable<ConnectionProfile> profiles)
    {
        EnsureDirectory();
        var items = new List<Stored>();
        foreach (var p in profiles)
            items.Add(new Stored
            {
                Id = p.Id, Name = p.Name, Engine = p.Engine, Host = p.Host, Port = p.Port,
                User = p.User, Database = p.Database, ColorTag = p.ColorTag,
                ExtraCipher = p.Extra.Count == 0 ? null : Encrypt(JsonSerializer.Serialize(p.Extra)),
                PasswordCipher = p.SavePassword ? Encrypt(p.Password) : null
            });
        File.WriteAllText(FilePath,
            JsonSerializer.Serialize(items, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static Dictionary<string, string> ReadExtra(string? cipher)
    {
        var value = Decrypt(cipher);
        return value.Length == 0 ? new() : JsonSerializer.Deserialize<Dictionary<string, string>>(value) ?? new();
    }

    private static void EnsureDirectory()
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(Dir);
        else Directory.CreateDirectory(Dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    // ---- 加密 ----

    private static string? Encrypt(string? plain)
    {
        if (string.IsNullOrEmpty(plain)) return null;
        var bytes = Encoding.UTF8.GetBytes(plain);

        if (OperatingSystem.IsWindows())
            return Convert.ToBase64String(ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));

        using var aes = Aes.Create();
        aes.Key = LocalKey();
        aes.GenerateIV();
        using var enc = aes.CreateEncryptor();
        var cipher = enc.TransformFinalBlock(bytes, 0, bytes.Length);
        var packed = new byte[aes.IV.Length + cipher.Length];
        Buffer.BlockCopy(aes.IV, 0, packed, 0, aes.IV.Length);
        Buffer.BlockCopy(cipher, 0, packed, aes.IV.Length, cipher.Length);
        return Convert.ToBase64String(packed);
    }

    private static string Decrypt(string? cipherText)
    {
        if (string.IsNullOrEmpty(cipherText)) return "";
        try
        {
            var raw = Convert.FromBase64String(cipherText);

            if (OperatingSystem.IsWindows())
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(raw, null, DataProtectionScope.CurrentUser));

            using var aes = Aes.Create();
            aes.Key = LocalKey();
            var iv = new byte[16];
            Buffer.BlockCopy(raw, 0, iv, 0, 16);
            aes.IV = iv;
            using var dec = aes.CreateDecryptor();
            return Encoding.UTF8.GetString(dec.TransformFinalBlock(raw, 16, raw.Length - 16));
        }
        catch
        {
            return "";   // 换机器/换用户解不开，当作没保存密码，让用户重输
        }
    }

    /// <summary>非 Windows 平台的本机密钥，权限设为仅当前用户可读。</summary>
    private static byte[] LocalKey()
    {
        EnsureDirectory();
        if (File.Exists(KeyPath)) return File.ReadAllBytes(KeyPath);

        var key = RandomNumberGenerator.GetBytes(32);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var stream = new FileStream(KeyPath, options);
        stream.Write(key);
        return key;
    }
}
