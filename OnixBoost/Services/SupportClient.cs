using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OnixBoost.Services;

public sealed record SupportMessage(string Sender, string Body, DateTime? At);

public static class SupportClient
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly string[] Bases =
    {
        "https://lk.v-onix.com",
        "https://get.v-onix.com",
        "https://in.v-onix.com",
    };

    public static async Task<(bool Ok, string Detail, int? TicketId)> SendAsync(
        string clientId, string text, string appVersion, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new
        {
            client_id = clientId,
            text,
            app_version = appVersion
        });
        Exception? last = null;
        foreach (var b in Bases)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, b.TrimEnd('/') + "/api/onixboost/support");
                req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                using var resp = await Http.SendAsync(req, ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                    return (false, ExtractDetail(body) ?? ("HTTP " + (int)resp.StatusCode), null);
                using var doc = JsonDocument.Parse(body);
                var tid = doc.RootElement.TryGetProperty("ticket_id", out var t) ? t.GetInt32() : (int?)null;
                return (true, "отправлено", tid);
            }
            catch (Exception ex) { last = ex; }
        }
        return (false, last?.Message ?? "нет сети", null);
    }

    public static async Task<List<SupportMessage>> FetchAsync(string clientId, CancellationToken ct = default)
    {
        var list = new List<SupportMessage>();
        foreach (var b in Bases)
        {
            try
            {
                var url = b.TrimEnd('/') + "/api/onixboost/support?client_id=" + Uri.EscapeDataString(clientId);
                using var resp = await Http.GetAsync(url, ct);
                if (!resp.IsSuccessStatusCode) continue;
                var body = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(body);
                if (!doc.RootElement.TryGetProperty("messages", out var msgs) ||
                    msgs.ValueKind != JsonValueKind.Array)
                    return list;
                foreach (var m in msgs.EnumerateArray())
                {
                    var sender = m.TryGetProperty("sender", out var s) ? s.GetString() ?? "" : "";
                    var text = "";
                    if (m.TryGetProperty("text", out var tx)) text = tx.GetString() ?? "";
                    else if (m.TryGetProperty("body", out var bb)) text = bb.GetString() ?? "";
                    DateTime? at = null;
                    if (m.TryGetProperty("created_at", out var c) && c.ValueKind == JsonValueKind.String &&
                        DateTime.TryParse(c.GetString(), out var dt))
                        at = dt;
                    if (!string.IsNullOrWhiteSpace(text))
                        list.Add(new SupportMessage(sender, text, at));
                }
                return list;
            }
            catch { /* try next mirror */ }
        }
        return list;
    }

    private static string? ExtractDetail(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("detail", out var d))
                return d.GetString();
        }
        catch { }
        return null;
    }
}
