using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OnixBoost.Services;

/// <summary>Lightweight Soft heartbeat + download reports for admin OnixBoost tab.</summary>
public static class PresenceClient
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };
    private static readonly string[] Bases =
    {
        "https://lk.v-onix.com",
        "https://get.v-onix.com",
        "https://in.v-onix.com",
    };

    private static string OsName()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return "windows";
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return "linux";
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) return "macos";
        return "other";
    }

    public static async Task PingAsync(string clientId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(clientId) || !clientId.StartsWith("ob-", StringComparison.Ordinal))
            return;
        var payload = JsonSerializer.Serialize(new
        {
            client_id = clientId,
            app_version = AppUpdateChecker.CurrentVersion,
            os = OsName()
        });
        foreach (var b in Bases)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, b.TrimEnd('/') + "/api/onixboost/ping");
                req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                using var resp = await Http.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode) return;
            }
            catch (OperationCanceledException) { throw; }
            catch { /* try next mirror */ }
        }
    }

    public static async Task ReportDownloadAsync(
        string kind, string? version = null, string? clientId = null, string? source = null,
        CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new
        {
            kind = string.IsNullOrWhiteSpace(kind) ? "update" : kind,
            version,
            client_id = clientId,
            source = source ?? "soft",
            app_version = AppUpdateChecker.CurrentVersion,
            os = OsName()
        });
        foreach (var b in Bases)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, b.TrimEnd('/') + "/api/onixboost/download");
                req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                using var resp = await Http.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode) return;
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }
    }
}
