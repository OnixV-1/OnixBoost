using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OnixBoost.Services;

/// <summary>
/// Network profile (endpoints / templates) is NOT in public source.
/// Downloaded as encrypted pack from CDN mirrors, cached under dpi/core/.profile/.
/// </summary>
public static class RemoteTunnelProfile
{
    private const string PackFileName = "tunnel.pack";
    private const uint PackVersion = 1;
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("OBTP");

    // Pack transport key only (not HY2 password). Obfuscated so it is not a bare string in IL.
    private static readonly byte[] PackKeyXor =
    {
        0x1A, 0x6B, 0x2C, 0x4D, 0x5E, 0x0F, 0x71, 0x82, 0x93, 0xA4, 0xB5, 0xC6, 0xD7, 0xE8, 0xF9, 0x0A,
        0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x10
    };
    private static readonly byte[] PackKeyMask = Encoding.UTF8.GetBytes("OnixBoost.PackKey.v1!!!!!!!!");

    private static readonly object Gate = new();
    private static bool _ready;
    private static string _host = "";
    private static string _password = "";
    private static int _portTg = 3443;
    private static int _portMedia = 4443;
    private static readonly Dictionary<string, string> Templates =
        new(StringComparer.OrdinalIgnoreCase);

    private static string CacheDir => Path.Combine(AppPaths.CoreDir, ".profile");
    private static string CachePackPath => Path.Combine(CacheDir, PackFileName);
    private static string CacheMetaPath => Path.Combine(CacheDir, "meta.json");

    public static string Hy2Host
    {
        get { EnsureLoaded(); return _host; }
    }

    public static string Hy2Password
    {
        get { EnsureLoaded(); return _password; }
    }

    public static int Hy2PortTelegram
    {
        get { EnsureLoaded(); return _portTg; }
    }

    public static int Hy2PortMedia
    {
        get { EnsureLoaded(); return _portMedia; }
    }

    public static string[] Hy2ServerCidrs => new[] { Hy2Host + "/32" };

    public static bool TryGetTemplate(string fileName, out string json)
    {
        EnsureLoaded();
        lock (Gate)
        {
            if (Templates.TryGetValue(fileName, out json!) && !string.IsNullOrEmpty(json))
                return true;
        }
        json = "";
        return false;
    }

    /// <summary>Download/refresh pack if needed. Safe to call often — uses cache.</summary>
    public static async Task EnsureAsync(CancellationToken ct = default)
    {
        lock (Gate)
        {
            if (_ready && Templates.Count > 0 && !string.IsNullOrEmpty(_host))
                return;
        }

        // 1) Try local cache
        if (TryLoadFromCache())
            return;

        // 2) Dev fallback: dpi/core on disk (private tree / old installs)
        if (TryLoadFromDevDisk())
            return;

        // 3) CDN
        var bytes = await DownloadPackAsync(ct).ConfigureAwait(false);
        if (bytes == null || bytes.Length < 64)
            throw new InvalidOperationException(
                "Не удалось загрузить сетевой профиль. Проверьте интернет и зеркала обновлений.");

        Directory.CreateDirectory(CacheDir);
        await File.WriteAllBytesAsync(CachePackPath, bytes, ct).ConfigureAwait(false);
        if (!TryLoadPackBytes(bytes))
            throw new InvalidOperationException("Сетевой профиль повреждён или устарел.");
    }

    private static void EnsureLoaded()
    {
        lock (Gate)
        {
            if (_ready && Templates.Count > 0 && !string.IsNullOrEmpty(_host))
                return;
        }
        if (TryLoadFromCache()) return;
        if (TryLoadFromDevDisk()) return;
        throw new InvalidOperationException(
            "Сетевой профиль ещё не загружен. Включите питание при доступе в интернет.");
    }

    private static bool TryLoadFromCache()
    {
        try
        {
            if (!File.Exists(CachePackPath)) return false;
            var bytes = File.ReadAllBytes(CachePackPath);
            return TryLoadPackBytes(bytes);
        }
        catch (Exception ex)
        {
            Logger.Info("tunnel profile cache: " + ex.Message);
            return false;
        }
    }

    /// <summary>Private/dev builds may still ship placeholder JSON under dpi/core.</summary>
    private static bool TryLoadFromDevDisk()
    {
        try
        {
            var host = Environment.GetEnvironmentVariable("ONIXBOOST_HY2_HOST");
            var pass = Environment.GetEnvironmentVariable("ONIXBOOST_HY2_PASSWORD");
            var svc = Path.Combine(AppPaths.CoreDir, "client-svc.json");
            if (!File.Exists(svc)) return false;
            // Without env secrets, disk placeholders are not enough for a live profile.
            if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(pass))
                return false;

            lock (Gate)
            {
                Templates.Clear();
                foreach (var f in Directory.GetFiles(AppPaths.CoreDir, "client*.json"))
                    Templates[Path.GetFileName(f)] = File.ReadAllText(f);
                _host = host.Trim();
                _password = pass.Trim();
                _portTg = 3443;
                _portMedia = 4443;
                _ready = true;
            }
            Logger.Info("tunnel profile: DEV disk + env");
            return true;
        }
        catch { return false; }
    }

    private static bool TryLoadPackBytes(byte[] pack)
    {
        try
        {
            if (pack.Length < 4 + 4 + 4 + 32) return false;
            for (var i = 0; i < 4; i++)
                if (pack[i] != Magic[i]) return false;

            var ver = BitConverter.ToUInt32(pack, 4);
            if (ver != PackVersion) return false;
            var payloadLen = BitConverter.ToInt32(pack, 8);
            if (payloadLen <= 0 || 12 + payloadLen + 32 != pack.Length) return false;

            var payload = new byte[payloadLen];
            Buffer.BlockCopy(pack, 12, payload, 0, payloadLen);
            var expectHash = new byte[32];
            Buffer.BlockCopy(pack, 12 + payloadLen, expectHash, 0, 32);

            var key = DecodePackKey();
            // Integrity over ciphertext: SHA256(key || xor_payload)
            var check = SHA256.HashData(Concat(key, payload));
            if (!CryptographicOperations.FixedTimeEquals(check, expectHash))
            {
                Logger.Info("tunnel profile: hash mismatch");
                return false;
            }

            XorInPlace(payload, key);
            using var ms = new MemoryStream(payload);
            using var zip = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);
            string? metaJson = null;
            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in zip.Entries)
            {
                using var s = entry.Open();
                using var r = new StreamReader(s, Encoding.UTF8);
                var text = r.ReadToEnd();
                if (entry.FullName.Equals("meta.json", StringComparison.OrdinalIgnoreCase))
                    metaJson = text;
                else
                    files[Path.GetFileName(entry.FullName)] = text;
            }
            if (string.IsNullOrEmpty(metaJson)) return false;
            using var doc = JsonDocument.Parse(metaJson);
            var root = doc.RootElement;
            var host = root.GetProperty("host").GetString() ?? "";
            var password = root.GetProperty("password").GetString() ?? "";
            if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(password))
                return false;
            var portTg = root.TryGetProperty("port_tg", out var pt) ? pt.GetInt32() : 3443;
            var portMedia = root.TryGetProperty("port_media", out var pm) ? pm.GetInt32() : 4443;

            lock (Gate)
            {
                Templates.Clear();
                foreach (var kv in files)
                    Templates[kv.Key] = kv.Value;
                _host = host;
                _password = password;
                _portTg = portTg;
                _portMedia = portMedia;
                _ready = true;
            }
            try
            {
                Directory.CreateDirectory(CacheDir);
                File.WriteAllText(CacheMetaPath, "{\"ok\":true,\"host_set\":true}");
            }
            catch { }
            Logger.Info($"tunnel profile loaded (templates={files.Count})");
            return true;
        }
        catch (Exception ex)
        {
            Logger.Info("tunnel profile parse: " + ex.Message);
            return false;
        }
    }

    private static async Task<byte[]?> DownloadPackAsync(CancellationToken ct)
    {
        var mirrors = new List<string>
        {
            "https://in.v-onix.com/onixboost",
            "https://get.v-onix.com/onixboost",
            "https://lk.v-onix.com/onixboost",
            "http://31.42.177.124/onixboost",
            "http://111.88.82.71/onixboost",
        };
        try
        {
            // Prefer mirrors from version.json next to install if present
            var vpath = Path.Combine(AppPaths.Root, "version.json");
            if (!File.Exists(vpath))
                vpath = Path.Combine(AppPaths.Root, "dpi", "version.json");
            // Also try CDN version for tunnel URL
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
            foreach (var baseUrl in mirrors.ToList())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var vj = await http.GetStringAsync(baseUrl.TrimEnd('/') + "/version.json", ct)
                        .ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(vj);
                    if (doc.RootElement.TryGetProperty("mirrors", out var arr) &&
                        arr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var m in arr.EnumerateArray())
                        {
                            var s = m.GetString();
                            if (!string.IsNullOrWhiteSpace(s) && !mirrors.Contains(s))
                                mirrors.Add(s!);
                        }
                    }
                    if (doc.RootElement.TryGetProperty("tunnel", out var tun))
                    {
                        var direct = tun.GetString();
                        if (!string.IsNullOrWhiteSpace(direct))
                        {
                            var b = await http.GetByteArrayAsync(direct, ct).ConfigureAwait(false);
                            if (b.Length > 64) return b;
                        }
                    }
                }
                catch { /* try next */ }
            }

            foreach (var baseUrl in mirrors)
            {
                ct.ThrowIfCancellationRequested();
                var url = baseUrl.TrimEnd('/') + "/" + PackFileName;
                try
                {
                    var b = await http.GetByteArrayAsync(url, ct).ConfigureAwait(false);
                    if (b.Length > 64)
                    {
                        Logger.Info("tunnel pack from " + baseUrl);
                        return b;
                    }
                }
                catch (Exception ex)
                {
                    Logger.Info("tunnel pack miss " + baseUrl + ": " + ex.Message);
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Info("tunnel pack download: " + ex.Message);
        }
        return null;
    }

    private static byte[] DecodePackKey()
    {
        var key = new byte[32];
        for (var i = 0; i < 32; i++)
            key[i] = (byte)(PackKeyXor[i] ^ PackKeyMask[i % PackKeyMask.Length]);
        return key;
    }

    private static void XorInPlace(byte[] data, byte[] key)
    {
        for (var i = 0; i < data.Length; i++)
            data[i] ^= key[i % key.Length];
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var len = parts.Sum(p => p.Length);
        var buf = new byte[len];
        var o = 0;
        foreach (var p in parts)
        {
            Buffer.BlockCopy(p, 0, buf, o, p.Length);
            o += p.Length;
        }
        return buf;
    }
}
